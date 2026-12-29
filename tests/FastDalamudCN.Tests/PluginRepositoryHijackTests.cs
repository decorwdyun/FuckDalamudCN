using FastDalamudCN.Controllers;
using FastDalamudCN.Network;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FastDalamudCN.Tests;

public class PluginRepositoryHijackTests
{
    [Fact]
    public async Task PreexistingDownloaderUsesSharedClientImmediatelyAndReturnsToItsOwnClient()
    {
        using var original = new HttpClient(new TestHandler("host"));
        using var downloadClient = new HttpClient(new TestHandler("downloader"));
        var happy = new HappyClient(original);
        var manager = new Manager(downloadClient);

        using (var plugin = new Plugin(happy, manager))
        {
            Assert.Same(plugin.Clients.Shared, manager.Downloader.Client);
            Assert.Equal("plugin", await manager.Downloader.Client.GetStringAsync("https://example.invalid/a.zip"));
        }

        Assert.Same(original, happy.SharedHttpClient);
        Assert.Same(downloadClient, manager.Downloader.Client);
        Assert.Equal("downloader", await manager.Downloader.Client.GetStringAsync("https://example.invalid/a.zip"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryCreatedWhileEnabledSurvivesUnloadBeforeOrAfterPoll(bool poll)
    {
        using var original = new HttpClient(new TestHandler("host"));
        var happy = new HappyClient(original);
        var manager = new Manager(original);
        Repository repo;

        using (var plugin = new Plugin(happy, manager))
        {
            repo = new Repository(happy.SharedHttpClient);
            manager.Repos.Add(repo);
            if (poll) plugin.Controller.TryHijackPluginRepository();
            Assert.Same(poll ? plugin.Clients.Repository : plugin.Clients.Shared, repo.Client);
        }

        Assert.Same(original, repo.Client);
        Assert.Equal("host", await repo.Client.GetStringAsync(repo.PluginMasterUrl));
    }

    [Fact]
    public void ReenablingSameUrlRestoresBothInstancesAndIgnoresLatePoll()
    {
        using var original = new HttpClient();
        var happy = new HappyClient(original);
        var manager = new Manager(original);
        var plugin = new Plugin(happy, manager);
        var removed = new Repository(happy.SharedHttpClient);
        var added = new Repository(happy.SharedHttpClient);
        using (plugin)
        {
            manager.Repos.Add(removed);
            plugin.Controller.TryHijackPluginRepository();
            manager.Repos.Clear();
            manager.Repos.Add(added);
        }

        plugin.Controller.TryHijackPluginRepository();
        Assert.Same(original, removed.Client);
        Assert.Same(original, added.Client);
        Assert.Same(original, manager.Downloader.Client);
    }

    [Fact]
    public void LegacyManagerWithoutDownloaderRetainsIndependentRepositoryClient()
    {
        using var original = new HttpClient();
        using var independent = new HttpClient();
        var happy = new HappyClient(original);
        var manager = new LegacyManager();
        var repo = new Repository(independent);
        manager.Repos.Add(repo);

        using (var plugin = new Plugin(happy, manager))
        {
            plugin.Controller.TryHijackPluginRepository();
            Assert.Same(plugin.Clients.Repository, repo.Client);
        }

        Assert.Same(original, happy.SharedHttpClient);
        Assert.Same(independent, repo.Client);
    }

    [Fact]
    public void UnloadLeavesASubsequentDownloaderReplacementAlone()
    {
        using var original = new HttpClient();
        using var other = new HttpClient();
        var happy = new HappyClient(original);
        var manager = new Manager(original);

        using (new Plugin(happy, manager))
            manager.Downloader.Client = other;

        Assert.Same(other, manager.Downloader.Client);
    }

    private sealed class Plugin : IDisposable
    {
        private readonly TestHandler _handler = new("plugin");
        private readonly HappyHttpClientHijack _shared;

        public Plugin(HappyClient happy, LegacyManager manager)
        {
            Clients = new DalamudHttpClients(_handler);
            _shared = new HappyHttpClientHijack(happy, NullLogger<HappyHttpClientHijack>.Instance, Clients);
            Controller = new PluginRepositoryHijack(manager, NullLogger<PluginRepositoryHijack>.Instance,
                Clients, new HijackedPluginRepositoryStore(), _shared);
        }

        public DalamudHttpClients Clients { get; }
        public PluginRepositoryHijack Controller { get; }

        public void Dispose()
        {
            Controller.Dispose();
            _shared.Dispose();
            Clients.Dispose();
            _handler.Dispose();
        }
    }

    // 保留宿主的字段名与捕获时机，覆盖两个分支的反射契约。
    private sealed class HappyClient
    {
        public HappyClient(HttpClient client) => SharedHttpClient = client;
        public HttpClient SharedHttpClient { get; }
    }

    private class LegacyManager
    {
        public List<Repository> Repos { get; } = new();
    }

    private sealed class Manager : LegacyManager
    {
        public Manager(HttpClient client) => Downloader = new Downloader(client);
        public Downloader Downloader { get; }
    }

    private sealed class Downloader
    {
        private HttpClient httpClient;
        public Downloader(HttpClient client) => httpClient = client;
        public HttpClient Client { get => httpClient; set => httpClient = value; }
    }

    private sealed class Repository
    {
        private readonly HttpClient httpClient;
        public Repository(HttpClient client) => httpClient = client;
        public HttpClient Client => httpClient;
        public string PluginMasterUrl => "https://example.invalid/pluginmaster.json";
    }

    private sealed class TestHandler : HttpMessageHandler
    {
        private readonly string _value;

        public TestHandler(string value) => _value = value;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(_value) });
    }
}
