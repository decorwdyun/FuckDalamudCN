namespace FastDalamudCN.Network;

// DI 先释放接管控制器，再释放这两个客户端，最后释放共享 Handler。
internal sealed class DalamudHttpClients : IDisposable
{
    public DalamudHttpClients(HttpMessageHandler handler)
    {
        Shared = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) };
        Repository = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(18) };
    }

    public HttpClient Shared { get; }
    public HttpClient Repository { get; }

    public void Dispose()
    {
        Repository.Dispose();
        Shared.Dispose();
    }
}
