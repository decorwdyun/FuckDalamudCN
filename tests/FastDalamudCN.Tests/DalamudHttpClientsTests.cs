using FastDalamudCN.Network;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastDalamudCN.Tests;

public class DalamudHttpClientsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposingOneClientLeavesTheOtherUsable(bool disposeShared)
    {
        using var handler = new TrackingHandler();
        using var clients = new DalamudHttpClients(handler);
        Assert.Equal(TimeSpan.FromSeconds(60), clients.Shared.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(18), clients.Repository.Timeout);

        var disposed = disposeShared ? clients.Shared : clients.Repository;
        var remaining = disposeShared ? clients.Repository : clients.Shared;
        disposed.Dispose();

        using var response = await remaining.GetAsync("https://repo.example/");
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(0, handler.DisposeCount);
    }

    [Fact]
    public void ContainerDisposesBothClientsAndReleasesHandlerOnce()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TrackingHandler>();
        services.AddSingleton(sp => new DalamudHttpClients(sp.GetRequiredService<TrackingHandler>()));

        DalamudHttpClients clients;
        TrackingHandler handler;
        using (var provider = services.BuildServiceProvider())
        {
            clients = provider.GetRequiredService<DalamudHttpClients>();
            handler = provider.GetRequiredService<TrackingHandler>();
        }

        Assert.Throws<ObjectDisposedException>(clients.Shared.CancelPendingRequests);
        Assert.Throws<ObjectDisposedException>(clients.Repository.CancelPendingRequests);
        Assert.Equal(1, handler.DisposeCount);
    }

    private sealed class TrackingHandler : HttpMessageHandler
    {
        public int DisposeCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(DisposeCount != 0, this);
            return Task.FromResult(new HttpResponseMessage());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeCount++;
            base.Dispose(disposing);
        }
    }
}
