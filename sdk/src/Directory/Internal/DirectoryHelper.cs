using System.Security.Cryptography;

namespace Vernext.Directory.Internal;

/// <summary>
/// 验证 native helper 的发布身份，并处理应用内与事务副本的签名文件布局。
/// </summary>
/// <remarks>发布公钥编入 SDK；事务旁的摘要只用于匹配副本，不能授权未知可执行文件。</remarks>
internal static class DirectoryHelper
{
    /// <summary>
    /// 从 Windows 内嵌资源或指定的已签名原生资产创建本次执行副本。
    /// </summary>
    internal static async Task<string> StageAsync(string? source, string destination, CancellationToken token)
    {
        if (source is null && (!OperatingSystem.IsWindows() ||
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64))
            throw new PlatformNotSupportedException("This SDK embeds a Windows x64 directory helper.");
        // 先验证外置资产，避免把损坏或不受信任的外置文件复制进安装目录。
        var expected = source is null ? null : await VerifyAsync(source, null, token).ConfigureAwait(false);
        foreach (var suffix in new[] { "", ".sig" })
        {
            var path = source is null ? null : suffix.Length == 0 ? source : SignaturePath(source);
            if (path is not null) DirectoryFiles.RejectLink(path);
            await using var input = path is not null ? File.OpenRead(path) :
                typeof(DirectoryHelper).Assembly.GetManifestResourceStream("Vernext.Windows.Vernext.Directory.Helper.exe" + suffix)
                    ?? throw new FileNotFoundException("The SDK has no embedded Windows x64 helper.");
            await using var output = new FileStream(destination + suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (suffix.Length == 0)
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            else
            {
                if (input.Length != 64) throw new CryptographicException("The native helper signature is invalid.");
                var signature = new byte[64];
                await input.ReadExactlyAsync(signature, token).ConfigureAwait(false);
                await output.WriteAsync(signature, token).ConfigureAwait(false);
            }
            output.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return await VerifyAsync(destination, expected, token).ConfigureAwait(false);
    }

    /// <summary>
    /// 定位 helper 的发布签名；macOS bundle 签名位于 Resources，其他布局与 helper 相邻。
    /// </summary>
    internal static string SignaturePath(string helperPath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(helperPath)!);
        // .app 的 MacOS 目录只放代码，分发签名属于 Resources；事务副本仍相邻存放。
        return OperatingSystem.IsMacOS() && directory.Name == "MacOS" &&
            directory.Parent?.Name == "Contents" && directory.Parent.Parent?.Name.EndsWith(".app", StringComparison.Ordinal) == true
            ? Path.Combine(directory.Parent.FullName, "Resources", Path.GetFileName(helperPath) + ".sig")
            : helperPath + ".sig";
    }

    /// <summary>
    /// 用 SDK 内嵌公钥验证 helper 签名，并按需核对其是否为本事务保存的副本。
    /// </summary>
    /// <param name="path">即将复制或执行的 helper 文件路径。</param>
    /// <param name="expectedHash">可选预期摘要，仅用于副本一致性检查，不作为信任根。</param>
    /// <param name="cancellationToken">取消 helper 内容和签名的读取。</param>
    /// <returns>已验签 helper 的大写 SHA-256 摘要。</returns>
    internal static async Task<string> VerifyAsync(string path, string? expectedHash, CancellationToken cancellationToken)
    {
        DirectoryFiles.RejectLink(path);
        var signaturePath = SignaturePath(path);
        DirectoryFiles.RejectLink(signaturePath);
        await using var input = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash);
        if (expectedHash is not null && !string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The native helper does not match this transaction.");

        await using var signatureFile = File.OpenRead(signaturePath);
        if (signatureFile.Length != 64)
            throw new CryptographicException("The native helper signature is invalid.");
        var signature = new byte[64];
        await signatureFile.ReadExactlyAsync(signature, cancellationToken).ConfigureAwait(false);
        using var resource = typeof(DirectoryHelper).Assembly.GetManifestResourceStream("Vernext.Directory.Helper.PublicKey")
            ?? throw new InvalidOperationException("The SDK has no native helper verification key. Build with signed helper assets.");
        using var keyBytes = new MemoryStream();
        resource.CopyTo(keyBytes);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(keyBytes.ToArray(), out _);
        if (key.KeySize != 256 || !key.VerifyHash(hash, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("The native helper signature is not trusted.");
        return actual;
    }
}
