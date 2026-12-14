namespace Vernext.Server;

/// <summary>
/// 携带可向客户端返回的 HTTP 状态、稳定错误码与说明，由统一中间件生成问题响应。
/// </summary>
/// <param name="status">问题响应的 HTTP 状态码。</param>
/// <param name="code">客户端可稳定识别的业务错误码。</param>
/// <param name="detail">可向客户端返回的具体失败说明。</param>
internal sealed class ApiException(int status, string code, string detail) : Exception(detail)
{
    /// <summary>
    /// 响应采用的 HTTP 状态码，用于区分输入错误、权限不足与业务冲突。
    /// </summary>
    internal int Status { get; } = status;
    /// <summary>
    /// 供客户端识别的业务错误码，不依赖异常消息文本。
    /// </summary>
    internal string Code { get; } = code;
}
