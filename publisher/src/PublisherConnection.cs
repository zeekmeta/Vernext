using System.Net.Http;
using System.Net.Http.Headers;
using Vernext.Publisher.Api;

namespace Vernext.Publisher;

/// <summary>
/// 拥有一次连接的地址、HTTP 资源和管理客户端，避免显示目标与请求目标分离。
/// </summary>
internal sealed class PublisherConnection : IDisposable
{
    /// <summary>
    /// 本连接独占的客户端，连接失败、切换或窗口关闭时释放。
    /// </summary>
    private readonly HttpClient _http;

    /// <summary>
    /// 接管已配置基地址的客户端；连接验证成功前不交给窗口使用。
    /// </summary>
    internal PublisherConnection(HttpClient http)
    {
        _http = http;
        Address = http.BaseAddress ?? throw new ArgumentException("A service address is required.", nameof(http));
        Api = new ManagementClient(http);
    }

    /// <summary>
    /// 当前请求与确认界面共用的服务地址。
    /// </summary>
    internal Uri Address { get; }

    /// <summary>
    /// 使用本连接发送请求的生成客户端。
    /// </summary>
    internal ManagementClient Api { get; }

    /// <summary>
    /// 验证候选连接并读取应用；失败时释放候选，不留下可用于写入的半连接状态。
    /// </summary>
    internal static async Task<(PublisherConnection Connection, ICollection<AppView> Apps)> ConnectAsync(
        Uri address, string token, CancellationToken cancellationToken)
    {
        var http = new HttpClient { BaseAddress = address, Timeout = Timeout.InfiniteTimeSpan };
        var connection = new PublisherConnection(http);
        try
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var apps = await connection.Api.ListAppsAsync(cancellationToken);
            return (connection, apps);
        }
        catch { connection.Dispose(); throw; }
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();
}
