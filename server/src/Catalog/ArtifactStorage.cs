using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Vernext.Server;

/// <summary>
/// 管理数据目录的归档和签名文件，在实例锁内先核验全部持久化引用，再清理遗留文件。
/// </summary>
internal sealed partial class CatalogStore
{
    /// <summary>
    /// 检查数据库之外的业务文件。空的会话密钥目录和暂存上传不构成业务数据。
    /// </summary>
    private bool HasBusinessFiles()
    {
        var apps = Path.Combine(Root, "apps");
        var security = Path.Combine(Root, "security");
        return System.IO.Directory.Exists(apps) && System.IO.Directory.EnumerateFileSystemEntries(apps).Any() ||
            System.IO.Directory.Exists(security) && System.IO.Directory.EnumerateFiles(security, "*", SearchOption.AllDirectories).Any();
    }

    /// <summary>
    /// 核对签名身份以及所有已封存平台的归档，撤回后仍允许下载的文件同样受保护。
    /// </summary>
    private void VerifyStorage(SqliteConnection connection)
    {
        foreach (var (appId, publicKey) in ReadIdentities(connection))
        {
            ValidateAppId(appId);
            using var key = ReadKey(appId);
            SigningKeyPool.ValidatePrivateKey(key);
            if (key.ExportSubjectPublicKeyInfoPem() != publicKey)
                throw new InvalidDataException($"Application signing identity mismatch: {appId}.");
        }

        foreach (var (appId, releaseId, rid, artifactId, format, size) in ReadSealedArtifacts(connection))
        {
            if (artifactId is null || !HasExpectedSize(ArtifactPath(appId, artifactId, format!), size))
                throw new InvalidDataException($"Missing or invalid sealed archive: appId={appId}, releaseId={releaseId}, " +
                    $"rid={rid ?? "<missing>"}, artifactId={artifactId ?? "<missing>"}, expected size={size}.");
        }
    }

    /// <summary>
    /// 比较持久化记录与对应文件的实际长度，文件缺失时直接拒绝。
    /// </summary>
    private static bool HasExpectedSize(string path, long size)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == size;
    }

    /// <summary>
    /// 首次封存时流式复核实际文件。允许并发上传回收旧文件，提交时再核对归档身份。
    /// </summary>
    private async Task<bool> MatchesStoredArtifactAsync(string appId, ArtifactView artifact, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(ArtifactPath(appId, artifact.Id, artifact.Format),
                FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != artifact.Size) return false;
            var hash = await SHA256.HashDataAsync(stream, token);
            return string.Equals(Convert.ToHexString(hash), artifact.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// 创建应用的归档目录与签名身份，重试时复用上次提交前已落盘的私钥。
    /// </summary>
    private string PrepareApplication(string appId)
    {
        System.IO.Directory.CreateDirectory(Path.Combine(AppRoot(appId), "artifacts"));
        var path = KeyPath(appId);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path)) key.ImportFromPem(File.ReadAllText(path));
        else WriteKey(path, key.ExportPkcs8PrivateKeyPem());
        SigningKeyPool.ValidatePrivateKey(key);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    /// <summary>
    /// 边接收边计算 SHA-256，刷盘并校验归档头后才允许写事务接管暂存文件。
    /// </summary>
    private static async Task<ArtifactView> StageArtifactAsync(string staging, string artifactId, string rid,
        string fileName, string format, Stream input, long maxBytes, CancellationToken token)
    {
        long length = 0;
        string hash;
        await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
        using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[65536];
            int read;
            while ((read = await input.ReadAsync(buffer, token)) != 0)
            {
                length += read;
                if (length > maxBytes) throw Error(413, "upload_limit", "归档超过服务上传上限。");
                digest.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (length < 4) throw Error(400, "archive_empty", "归档为空或格式不完整。");
            await output.FlushAsync(token);
            output.Flush(true);
            hash = Convert.ToHexString(digest.GetHashAndReset());
        }
        await using (var content = File.OpenRead(staging))
        {
            // 服务这里只核对归档头与声明格式；完整解压、路径和展开量检查在客户端 helper 完成。
            var header = new byte[4];
            await content.ReadExactlyAsync(header, token);
            var valid = format == "zip"
                ? header[0] == 0x50 && header[1] == 0x4b && ((header[2], header[3]) is (3, 4) or (5, 6) or (7, 8))
                : header[0] == 0x1f && header[1] == 0x8b;
            if (!valid) throw Error(400, "archive_format", "归档内容与所选格式不一致。");
        }
        return new ArtifactView(artifactId, rid, Path.GetFileName(fileName), format, length, hash);
    }

    /// <summary>
    /// 草稿复核成功后落盘，返回最终路径供事务未提交时回收。
    /// </summary>
    private string MoveArtifact(string staging, string appId, ArtifactView artifact)
    {
        var destination = ArtifactPath(appId, artifact.Id, artifact.Format);
        File.Move(staging, destination);
        return destination;
    }

    /// <summary>
    /// 取得已验证应用标识对应的数据子目录。
    /// </summary>
    private string AppRoot(string appId) => Path.Combine(Root, "apps", "app-" + appId);
    /// <summary>
    /// 取得应用签名私钥的固定存储位置，不向客户端暴露私钥内容。
    /// </summary>
    private string KeyPath(string appId) => Path.Combine(Root, "security", "app-" + appId + ".pem");
    /// <summary>
    /// 按服务生成的归档标识和格式定位文件，不以用户上传文件名作为存储路径。
    /// </summary>
    private string ArtifactPath(string appId, string artifactId, string format) =>
        Path.Combine(AppRoot(appId), "artifacts", artifactId + "." + format);

    /// <summary>
    /// 提交后回收本次已失去引用的不可变文件；失败留待下次启动，不改变已提交结果。
    /// </summary>
    private void CleanupArtifacts(string appId, IEnumerable<ArtifactView> artifacts)
    {
        foreach (var artifact in artifacts) CleanupArtifactFile(Path.Combine(AppRoot(appId), "artifacts"), artifact.Id + "." + artifact.Format);
    }

    /// <summary>
    /// 持有实例锁且尚未监听时，以数据库引用核对自有归档；不扫描未知目录或删除发布引用。
    /// </summary>
    private void CleanupOrphans(SqliteConnection connection)
    {
        var staging = Path.Combine(Root, "staging");
        if (!IsLink(staging))
            foreach (var path in System.IO.Directory.EnumerateFiles(staging, "*.upload"))
                File.Delete(path);

        if (IsLink(Path.Combine(Root, "apps"))) return;
        foreach (var (appId, retained) in ReadRetainedFiles(connection))
        {
            var appDirectory = AppRoot(appId);
            if (!System.IO.Directory.Exists(appDirectory) || IsLink(appDirectory)) continue;
            var directory = Path.Combine(appDirectory, "artifacts");
            if (!System.IO.Directory.Exists(directory) || IsLink(directory)) continue;
            foreach (var path in System.IO.Directory.EnumerateFiles(directory))
                if (!retained.Contains(Path.GetFileName(path))) CleanupArtifactFile(directory, Path.GetFileName(path));
        }
    }

    /// <summary>
    /// 仅删除服务生成的归档文件名，核对父目录未变成链接；保留未知文件并记录清理失败。
    /// </summary>
    private void CleanupArtifactFile(string directory, string name)
    {
        var suffix = name.EndsWith(".tar.gz", StringComparison.Ordinal) ? ".tar.gz" : ".zip";
        if (!name.EndsWith(suffix, StringComparison.Ordinal) || name.Length != 32 + suffix.Length ||
            !Guid.TryParseExact(name[..32], "N", out _) || name[..32] != name[..32].ToLowerInvariant()) return;
        try
        {
            if (IsLink(Path.Combine(Root, "apps")) || IsLink(Path.GetDirectoryName(directory)!) || IsLink(directory))
                throw new IOException("Archive cleanup parent changed to a link.");
            File.Delete(Path.Combine(directory, name));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine($"Cannot clean unreferenced archive {name}: {error.Message}"); }
    }

    /// <summary>
    /// 判断已有目录是否为链接或重解析点，避免清理穿过外部目录。
    /// </summary>
    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// 读取应用的持久签名私钥；返回密钥由调用方释放，导入失败立即释放。
    /// </summary>
    private ECDsa ReadKey(string appId)
    {
        var key = ECDsa.Create();
        try { key.ImportFromPem(File.ReadAllText(KeyPath(appId))); return key; }
        catch { key.Dispose(); throw; }
    }

    /// <summary>
    /// 将私钥写入独立临时文件并刷盘、限制权限，再移动到最终路径。
    /// </summary>
    private static void WriteKey(string path, string pem)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(Encoding.UTF8.GetBytes(pem));
                output.Flush(true);
            }
            Restrict(temporary);
            File.Move(temporary, path);
        }
        finally { TryDelete(temporary); }
    }

    /// <summary>
    /// 尽力删除单个未提交文件；清理失败不覆盖上传或密钥保存的原始错误。
    /// </summary>
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 在 Unix 将敏感文件限制为当前用户可读写；Windows 使用目录继承的权限。
    /// </summary>
    private static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
