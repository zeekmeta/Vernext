using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using static Vernext.Directory.Internal.HelperProtocol;
using IO = System.IO.Directory;

namespace Vernext.Directory.Internal;

/// <summary>
/// 复验本地完整归档并解压到全新暂存目录，限制路径、链接、条目数与实际展开字节数。
/// </summary>
/// <param name="root">本次解压拥有的暂存根目录。</param>
/// <param name="package">归档位置、预期内容身份和资源限制。</param>
/// <remarks>实例只描述一次解压；失败由 Transaction 清理暂存目录，不触碰原安装文件。</remarks>
internal sealed class ArchivePackage(string root, DirectoryPackage package)
{
    /// <summary>
    /// 记录归档显式声明的相对条目，防止同一路径被重复写入。
    /// </summary>
    private readonly HashSet<string> _entries = new(InstallPaths.Comparer);
    /// <summary>
    /// 记录本次创建的父目录，按原始拼写识别文件系统别名冲突。
    /// </summary>
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal);
    /// <summary>
    /// 文件与链接完成后才恢复的目录权限，避免只读权限阻断解压。
    /// </summary>
    private readonly List<(string Path, int Mode)> _modes = [];
    /// <summary>
    /// 延迟创建的符号链接，写常规文件期间不允许沿归档链接写入。
    /// </summary>
    private readonly List<(string Path, string Target)> _links = [];
    /// <summary>
    /// 同一次解压顺序写入各文件，共用一个读取缓冲区。
    /// </summary>
    private readonly byte[] _buffer = new byte[64 * 1024];
    /// <summary>
    /// 累计实际展开字节数，用于执行整包展开上限。
    /// </summary>
    private long _bytes;
    /// <summary>
    /// 已处理的常规文件数量，用于拒绝不包含程序文件的空归档。
    /// </summary>
    private int _files;
    /// <summary>
    /// 暂存根目录最终使用的 Unix 权限，默认允许所有者写入及其他用户读取执行。
    /// </summary>
    private int _rootMode = 0x1ed;

    /// <summary>
    /// 核对归档长度与摘要，并用同一文件句柄解压到全新暂存目录。
    /// </summary>
    /// <param name="package">归档位置、预期内容身份及解压限制。</param>
    /// <param name="staging">本次操作拥有且尚不存在的暂存根目录。</param>
    /// <remarks>失败时由事务调用方清理暂存内容，此方法不修改安装目标。</remarks>
    internal static void Extract(DirectoryPackage package, string staging)
    {
        InstallPaths.RegularFile(package.Path);
        using var input = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(input.Length == package.Size, "Package size mismatch.");
        Require(Convert.ToHexString(SHA256.HashData(input)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase)
            && input.Position == package.Size, "Package SHA256 or size mismatch.");
        // 校验后复用同一个文件句柄解压，避免重新按路径打开时换成另一份文件。
        input.Position = 0;
        ArchiveLimits.Validate(input, package);
        Require(!InstallPaths.Exists(staging), "Unowned staging directory already exists.");
        IO.CreateDirectory(staging);
        var output = new ArchivePackage(staging, package);
        if (package.Format == "zip")
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            Require(archive.Entries.Count <= package.MaxEntries, "Archive contains too many entries.");
            foreach (var entry in archive.Entries)
            {
                Require(!entry.IsEncrypted, "Encrypted ZIP entries are not supported.");
                var mode = (int)((uint)entry.ExternalAttributes >> 16);
                var kind = mode & 0xf000;
                if (entry.FullName.EndsWith('/'))
                {
                    Require(kind is 0 or 0x4000 && entry.Length == 0 && entry.Crc32 == 0, "Invalid ZIP directory.");
                    output.Directory(entry.FullName, mode == 0 ? 0x1ed : mode);
                }
                else
                {
                    Require(kind is 0 or 0x8000, "ZIP links and special files are not supported.");
                    // .NET 11 的 ZIP 条目读取流在读完时校验 CRC32。
                    using var content = entry.Open();
                    output.File(entry.FullName, mode == 0 ? 0x1a4 : mode, content, entry.Length);
                }
            }
        }
        else
        {
            using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
            // .NET 11 的 TarReader 校验每个 TAR 条目头的校验和。
            using var archive = new TarReader(gzip, leaveOpen: true);
            while (archive.GetNextEntry(copyData: false) is { } entry)
            {
                switch (entry.EntryType)
                {
                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                        output.File(entry.Name, (int)entry.Mode, entry.DataStream ?? Stream.Null, entry.Length);
                        break;
                    case TarEntryType.Directory:
                        Require(entry.Length == 0, "Directory entry must not contain data.");
                        output.Directory(entry.Name, (int)entry.Mode);
                        break;
                    case TarEntryType.SymbolicLink:
                        Require(entry.Length == 0, "Symbolic link entry must not contain data.");
                        output.Link(entry.Name, entry.LinkName);
                        break;
                    default: throw new InvalidDataException("Hard links and special archive entries are not supported.");
                }
            }
            // 读到 gzip 尾部才会验证 CRC；tar 结束标记后仅允许有限的零填充。
            var trailing = new byte[64 * 1024 + 1];
            var count = gzip.ReadAtLeast(trailing, trailing.Length, throwOnEndOfStream: false);
            Require(count <= 64 * 1024 && trailing.AsSpan(0, count).IndexOfAnyExcept((byte)0) < 0, "Invalid tar padding.");
        }
        output.Finish();
    }

    /// <summary>
    /// 规范化归档相对路径并登记条目，拒绝重复、过长或超量的输入。
    /// </summary>
    private string Record(string path)
    {
        Require(Encoding.UTF8.GetByteCount(path) <= 4096, "Archive path is too long.");
        var relative = InstallPaths.InstallRelative(path);
        Require(_entries.Count < package.MaxEntries, "Archive contains too many entries.");
        Require(_entries.Add(relative), "Duplicate archive entry.");
        return relative;
    }

    /// <summary>
    /// 仅复用本次登记的目录并按层创建缺失父目录，拒绝与现存文件或别名冲突。
    /// </summary>
    private void Parents(string relative)
    {
        var current = "";
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : current + "/" + part;
            if (!_directories.Add(current)) continue;
            Require(_directories.Count <= MaxEntries * 4, "Archive creates too many directories.");
            var path = Path.Combine(root, current);
            Require(!InstallPaths.Exists(path), "Conflicting archive directory.");
            IO.CreateDirectory(path);
        }
    }

    /// <summary>
    /// 登记目录条目及其最终权限；根目录条目单独记录，权限延迟应用。
    /// </summary>
    private void Directory(string name, int mode)
    {
        if (name.TrimEnd('/') == ".")
        {
            Require(_entries.Count < package.MaxEntries && _entries.Add("."), "Duplicate archive root.");
            _rootMode = mode;
            return;
        }
        var path = Record(name);
        Parents(path);
        _modes.Add((path, mode));
    }

    /// <summary>
    /// 流式写入一个新文件，限制实际展开量并核对条目长度。
    /// </summary>
    /// <param name="name">归档中的条目名称，将验证为安全相对路径。</param>
    /// <param name="mode">归档记录的 Unix 权限位。</param>
    /// <param name="input">借用的条目读取流，不由本方法释放。</param>
    /// <param name="length">条目声明的展开字节数，写入后同时核对实际长度。</param>
    private void File(string name, int mode, Stream input, long length)
    {
        var relative = Record(name);
        _files++;
        Require(length >= 0 && length <= package.MaxExpandedBytes - _bytes, "Archive exceeds the expanded size limit.");
        var slash = relative.LastIndexOf('/');
        Parents(slash < 0 ? "" : relative[..slash]);
        var path = Path.Combine(root, relative);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long copied = 0;
        int read;
        while ((read = input.Read(_buffer)) != 0)
        {
            Require(read <= package.MaxExpandedBytes - _bytes && read <= length - copied, "Archive exceeds the expanded size limit.");
            output.Write(_buffer, 0, read);
            _bytes += read;
            copied += read;
        }
        Require(copied == length, "Incomplete archive file.");
        SetMode(path, mode);
        output.Flush(flushToDisk: true);
    }

    /// <summary>
    /// 验证 Unix 符号链接的相对目标并推迟创建，禁止指向暂存根以外的路径。
    /// </summary>
    private void Link(string name, string target)
    {
        Require(!OperatingSystem.IsWindows(), "Symbolic links are supported only in Unix tar.gz distributions.");
        var relative = Record(name);
        Require(!string.IsNullOrEmpty(target) && Encoding.UTF8.GetByteCount(target) <= 4096 &&
            target.IndexOfAny(['\\', ':', '\0']) < 0 && !Path.IsPathRooted(target), "Invalid symbolic link target.");
        var slash = relative.LastIndexOf('/');
        var parent = slash < 0 ? "" : relative[..slash];
        var normalized = Path.GetFullPath(Path.Combine(root, parent, target));
        Require(InstallPaths.Contains(root, normalized), "Symbolic link escapes the archive root.");
        Parents(parent);
        _links.Add((relative, target));
    }

    /// <summary>
    /// 建立并复核链接，恢复目录权限并同步目录元数据，完成本次解压。
    /// </summary>
    private void Finish()
    {
        Require(_files > 0, "Archive contains no regular files.");
        // 文件全部写完再建立链接，解压写入不经过包内链接；随后核对最终解析仍位于根目录内。
        foreach (var (path, target) in _links) System.IO.File.CreateSymbolicLink(Path.Combine(root, path), target);
        foreach (var (path, _) in _links)
        {
            var resolved = DirectoryFiles.Canonical(Path.Combine(root, path));
            Require(InstallPaths.Exists(resolved) && InstallPaths.Contains(root, resolved), "Broken or escaped archive symbolic link.");
        }
        // 只读权限最后从子目录向父目录设置，避免尚未完成的文件或链接无法写入。
        foreach (var (path, mode) in _modes.OrderByDescending(m => m.Path.Count(c => c == '/')))
            SetMode(Path.Combine(root, path), mode);
        foreach (var path in _directories) HelperPlatform.SyncDirectory(Path.Combine(root, path));
        SetMode(root, _rootMode);
        HelperPlatform.SyncDirectory(root);
    }

    /// <summary>
    /// 在 Unix 设置标准读写执行权限位；Windows 不应用 Unix 权限。
    /// </summary>
    internal static void SetMode(string path, int mode)
    {
        if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(path, (UnixFileMode)(mode & 0x1ff));
    }
}
