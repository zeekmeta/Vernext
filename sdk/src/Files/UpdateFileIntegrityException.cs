namespace Vernext;

/// <summary>
/// 表示更新文件的实际内容或长度不符合验证要求；不用于取消、权限或验证器配置错误。
/// </summary>
/// <param name="message">具体的不匹配原因。</param>
public sealed class UpdateFileIntegrityException(string message) : IOException(message);
