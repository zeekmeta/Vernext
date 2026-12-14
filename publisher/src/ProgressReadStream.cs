using System.IO;

namespace Vernext.Publisher;

/// <summary>
/// 包装上传输入流，按累计读取字节数报告百分比进度。
/// </summary>
/// <param name="input">支持读取长度的归档流，由包装流释放。</param>
/// <param name="progress">接收读取百分比的观察者。</param>
/// <remarks>进度表示请求体读取量；达到 100% 不代表服务端已完成校验或保存。</remarks>
internal sealed class ProgressReadStream(Stream input, IProgress<double> progress) : Stream
{
    /// <summary>
    /// 累计读取的字节数；上传按顺序读取，重新定位不会重置此计数。
    /// </summary>
    private long _read;
    /// <inheritdoc />
    public override bool CanRead => input.CanRead;
    /// <inheritdoc />
    public override bool CanSeek => input.CanSeek;
    /// <inheritdoc />
    public override bool CanWrite => false;
    /// <inheritdoc />
    public override long Length => input.Length;
    /// <inheritdoc />
    public override long Position { get => input.Position; set => input.Position = value; }
    /// <inheritdoc />
    /// <remarks>读取成功后按实际返回的字节数更新上传进度。</remarks>
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = input.Read(buffer, offset, count);
        Report(read);
        return read;
    }
    /// <inheritdoc />
    /// <remarks>读取成功后按实际返回的字节数更新上传进度。</remarks>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await input.ReadAsync(buffer, cancellationToken);
        Report(read);
        return read;
    }
    /// <inheritdoc />
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => await ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
    /// <summary>
    /// 累计本次实际读取量，并根据输入流总长度报告上传百分比。
    /// </summary>
    private void Report(int count) { _read += count; progress.Report(_read * 100d / input.Length); }
    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => input.Seek(offset, origin);
    /// <inheritdoc />
    /// <exception cref="NotSupportedException">该包装流只用于读取上传内容。</exception>
    public override void Flush() => throw new NotSupportedException();
    /// <inheritdoc />
    /// <exception cref="NotSupportedException">该包装流不允许修改输入长度。</exception>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <inheritdoc />
    /// <exception cref="NotSupportedException">该包装流不允许写入。</exception>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    /// <inheritdoc />
    /// <remarks>显式释放时同时释放输入流，使 StreamContent 的释放覆盖归档文件句柄。</remarks>
    protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
}
