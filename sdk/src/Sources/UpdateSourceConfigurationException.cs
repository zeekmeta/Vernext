namespace Vernext;

/// <summary>
/// 默认更新来源无法由本地参数构造。网络请求与已接收清单的验签失败由实际操作报告。
/// </summary>
public sealed class UpdateSourceConfigurationException : ArgumentException
{
    /// <summary>
    /// 记录无效的来源参数和可选的底层解析原因。
    /// </summary>
    /// <param name="message">指明要修正的来源配置。</param>
    /// <param name="innerException">可选的底层解析异常。</param>
    public UpdateSourceConfigurationException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}
