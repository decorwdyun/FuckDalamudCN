using System.Reflection;
using Dalamud.Plugin;
using FastDalamudCN.Network;
using Microsoft.Extensions.Logging;

namespace FastDalamudCN.Controllers;

internal sealed class HappyHttpClientHijack : IDisposable
{
    private readonly object? _happyHttpClient;
    private readonly ILogger<HappyHttpClientHijack> _logger;

    private readonly HttpClient _replacement;
    private readonly FieldInfo? _sharedHttpClientField;

    internal HttpClient? OriginalClient { get; }

    public HappyHttpClientHijack(
        IDalamudPluginInterface pluginInterface,
        ILogger<HappyHttpClientHijack> logger,
        DalamudHttpClients clients
    ) : this(GetHappyHttpClient(pluginInterface), logger, clients)
    {
    }

    internal HappyHttpClientHijack(
        object? happyHttpClient,
        ILogger<HappyHttpClientHijack> logger,
        DalamudHttpClients clients
    )
    {
        _logger = logger;
        _happyHttpClient = happyHttpClient;
        _replacement = clients.Shared;
        if (_happyHttpClient == null) return;

        _sharedHttpClientField = _happyHttpClient.GetType()
            .GetField("<SharedHttpClient>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        if (_sharedHttpClientField?.GetValue(_happyHttpClient) is not HttpClient original)
        {
            _logger.LogError("Failed to get SharedHttpClient field");
            return;
        }

        OriginalClient = original;
        _sharedHttpClientField.SetValue(_happyHttpClient, _replacement);
    }

    public void Dispose() => Restore();

    internal void Restore()
    {
        if (_sharedHttpClientField == null || OriginalClient == null) return;

        try
        {
            if (ReferenceEquals(_sharedHttpClientField.GetValue(_happyHttpClient), _replacement))
            {
                _sharedHttpClientField.SetValue(_happyHttpClient, OriginalClient);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "还原 HappyHttpClient 失败");
        }
    }

    private static object? GetHappyHttpClient(IDalamudPluginInterface pluginInterface)
    {
        var assembly = pluginInterface.GetType().Assembly;
        return assembly.GetType("Dalamud.Service`1", true)!
            .MakeGenericType(assembly.GetType("Dalamud.Networking.Http.HappyHttpClient", true)!)
            .GetMethod("Get")?.Invoke(null, null);
    }
}
