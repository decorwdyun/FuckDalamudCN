using System.Collections;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FastDalamudCN.Model;
using FastDalamudCN.Network;
using Microsoft.Extensions.Logging;

namespace FastDalamudCN.Controllers;

internal sealed class PluginRepositoryHijack : IDisposable
{
    private readonly IFramework? _framework;
    private readonly ILogger<PluginRepositoryHijack> _logger;
    private readonly HijackedPluginRepositoryStore _pluginRepositoryStore;
    private readonly DalamudHttpClients _clients;
    private readonly HappyHttpClientHijack _sharedHijack;
    private readonly object? _pluginManager;
    private readonly Lock _repoSyncLock;
    private readonly Dictionary<object, (HttpClient Original, HttpClient Replacement)> _originalClients =
        new(ReferenceEqualityComparer.Instance);
    private DateTime _nextCheckTime;
    private bool _disposed;

    public PluginRepositoryHijack(
        IDalamudPluginInterface pluginInterface,
        ILogger<PluginRepositoryHijack> logger,
        IFramework framework,
        DalamudHttpClients clients,
        HijackedPluginRepositoryStore pluginRepositoryStore,
        HappyHttpClientHijack sharedHijack
    ) : this(GetPluginManager(pluginInterface), logger, clients, pluginRepositoryStore, sharedHijack)
    {
        _framework = framework;
        if (_pluginManager != null) _framework.Update += Tick;
    }

    internal PluginRepositoryHijack(
        object? pluginManager,
        ILogger<PluginRepositoryHijack> logger,
        DalamudHttpClients clients,
        HijackedPluginRepositoryStore pluginRepositoryStore,
        HappyHttpClientHijack sharedHijack
    )
    {
        _logger = logger;
        _pluginManager = pluginManager;
        _clients = clients;
        _sharedHijack = sharedHijack;
        _pluginRepositoryStore = pluginRepositoryStore;

        // 土月在此锁内创建并发布仓库列表。旧版没有该字段，使用本地锁同步轮询和卸载。
        _repoSyncLock = pluginManager?.GetType()
            .GetField("repoSyncLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(pluginManager) as Lock ?? new Lock();

        try
        {
            // 新版在插件加载前就已构造下载器，单独替换 SharedHttpClient 不会影响它。
            var downloader = pluginManager?.GetType().GetProperty("Downloader")?.GetValue(pluginManager);
            if (downloader != null && !ReplaceClient(downloader, clients.Shared))
                _logger.LogWarning("未找到 PluginDownloader 的 HttpClient，保留原下载方式。");
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "接管 PluginDownloader 失败，保留原下载方式。");
        }
    }

    public void Dispose()
    {
        if (_framework != null) _framework.Update -= Tick;
        using var scope = _repoSyncLock.EnterScope();
        if (_disposed) return;
        _disposed = true;

        // 先阻止新仓库继续捕获插件的共享客户端，再还原已接管的下载器和仓库。
        _sharedHijack.Restore();
        foreach (var (owner, clients) in _originalClients)
            RestoreClient(owner, clients.Replacement, clients.Original);
        _originalClients.Clear();
        _pluginRepositoryStore.Clear();

        // 新增或重新启用的仓库可能还没等到第一次轮询。
        if (_pluginManager == null || _sharedHijack.OriginalClient is not { } original) return;
        try
        {
            foreach (var repo in GetRepositories(_pluginManager))
                RestoreClient(repo, _clients.Shared, original);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "还原新建仓库的共享 HttpClient 失败");
        }
    }

    private static object? GetPluginManager(IDalamudPluginInterface pluginInterface)
    {
        var assembly = pluginInterface.GetType().Assembly;
        return assembly.GetType("Dalamud.Service`1", true)!
            .MakeGenericType(assembly.GetType("Dalamud.Plugin.Internal.PluginManager", true)!)
            .GetMethod("Get")?.Invoke(null, null);
    }

    private void Tick(IFramework framework)
    {
        if (_nextCheckTime < DateTime.Now)
        {
            _nextCheckTime = DateTime.Now.AddSeconds(1);
            TryHijackPluginRepository();
        }
    }

    private static object[] GetRepositories(object pluginManager)
    {
        var repos = pluginManager.GetType().GetProperty("Repos")?.GetValue(pluginManager) as IList
                    ?? throw new InvalidOperationException("未找到插件仓库列表。");
        return repos.Cast<object>().ToArray();
    }

    internal void TryHijackPluginRepository()
    {
        using var scope = _repoSyncLock.EnterScope();
        if (_disposed || _pluginManager == null) return;

        try
        {
            var currentSnapshot = new List<HijackedPluginRepositoryInfo>();

            foreach (var thirdRepo in GetRepositories(_pluginManager))
            {
                var pluginMasterUrlProperty = thirdRepo.GetType()
                    .GetProperty("PluginMasterUrl", BindingFlags.Instance | BindingFlags.Public);
                if (pluginMasterUrlProperty == null) continue;

                var pluginMasterUrl = pluginMasterUrlProperty.GetValue(thirdRepo) as string;
                if (string.IsNullOrEmpty(pluginMasterUrl)) continue;

                var isThirdPartyProperty = thirdRepo.GetType()
                    .GetProperty("IsThirdParty", BindingFlags.Instance | BindingFlags.Public);
                var isThirdParty = false;
                if (isThirdPartyProperty?.GetValue(thirdRepo) is bool isThirdPartyValue)
                {
                    isThirdParty = isThirdPartyValue;
                }

                var info = new HijackedPluginRepositoryInfo(pluginMasterUrl, isThirdParty);
                if (ReplaceClient(thirdRepo, _clients.Repository, info)) currentSnapshot.Add(info);
            }

            _pluginRepositoryStore.MergeSnapshots(currentSnapshot);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "启用插件仓库加速失败。");
        }
    }

    private bool ReplaceClient(object owner, HttpClient replacement, HijackedPluginRepositoryInfo? repo = null)
    {
        var field = owner.GetType().GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(owner) is not HttpClient current) return false;
        if (ReferenceEquals(current, replacement)) return true;

        // 新版仓库在构造时缓存 SharedHttpClient，不能把即将随插件释放的客户端当成原值。
        var original = ReferenceEquals(current, _clients.Shared) ? _sharedHijack.OriginalClient : current;
        if (original == null) return false;
        field.SetValue(owner, replacement);
        _originalClients[owner] = (original, replacement);
        if (repo != null)
            _logger.LogTrace("已接管 {Url} isThirdParty: {IsThirdParty}", repo.PluginMasterUrl, repo.IsThirdParty);
        return true;
    }

    private void RestoreClient(object owner, HttpClient replacement, HttpClient original)
    {
        try
        {
            var field = owner.GetType().GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null && ReferenceEquals(field.GetValue(owner), replacement))
                field.SetValue(owner, original);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "还原 {Owner} 的 HttpClient 失败", owner.GetType().Name);
        }
    }
}
