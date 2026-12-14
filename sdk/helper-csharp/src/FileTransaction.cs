using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using static Vernext.Directory.Internal.HelperProtocol;
using IO = System.IO.Directory;

namespace Vernext.Directory.Internal;

/// <summary>
/// 记录普通目录中真正涉及更新的条目，以文件身份判断移动和恢复进度。
/// </summary>
/// <param name="BackupId">备份根目录的文件系统身份，清理前据此确认归属。</param>
/// <param name="Changes">按执行顺序记录的新增和替换条目。</param>
/// <param name="Links">暂存树中的符号链接相对路径，合并后用于复核目标树中的链接安全性。</param>
/// <remarks>
/// OldId 为空表示新增，否则表示替换。备份按变更索引保存。
/// 只规划包内内容，包外文件不参与；完整清单由 Transaction 在应用前持久化。
/// </remarks>
internal sealed record FileTransaction(string BackupId, FileChange[] Changes, string[] Links)
{
    /// <summary>
    /// 按平台大小写规则比较路径是否相同或为子路径，使用斜杠边界避免前缀误匹配。
    /// </summary>
    private static bool Contains(string parent, string child)
        => InstallPaths.Comparer.Equals(parent.TrimEnd('/'), child.TrimEnd('/')) || child.StartsWith(parent.TrimEnd('/') + "/",
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// 读取暂存与目标条目的身份，不修改安装目录；已有目录递归合并，新增目录整体移动。
    /// </summary>
    internal static FileTransaction Plan(string target, string staging, string backup, string[] preserve)
    {
        var changes = new List<FileChange>();
        var links = new List<string>();
        void Collect(string relative, bool linksOnly = false)
        {
            foreach (var source in IO.EnumerateFileSystemEntries(Path.Combine(staging, relative)).Order(StringComparer.Ordinal))
            {
                var (directory, link, mode) = HelperPlatform.StagedEntry(source);
                if (linksOnly && !directory && !link) continue;
                var path = Path.GetRelativePath(staging, source).Replace('\\', '/');
                // 保留规则可能让本地条目改变链接解析结果，保留项也要在安装后复核。
                if (link) links.Add(path);
                if (linksOnly)
                {
                    if (directory) Collect(path, linksOnly: true);
                    continue;
                }
                var targetPath = InstallPaths.Destination(target, path);
                var old = InstallPaths.Attributes(targetPath);
                if (old is { } attributes)
                {
                    Require(InstallPaths.IsDirectory(attributes) == directory, $"File/directory conflict at '{path}'.");
                    if (directory) { Collect(path); continue; }
                    if (preserve.Any(p => Contains(p, path))) continue;
                }
                // 已有目录在上面递归合并。新增目录只移动一次，子树仅登记链接。
                changes.Add(new(path, old is null ? null : HelperPlatform.EntryId(targetPath), HelperPlatform.EntryId(source),
                    NewDirectoryMode: directory ? mode & 0x1ff : null));
                if (directory) Collect(path, linksOnly: true);
            }
        }
        Collect("");
        return new(InstallPaths.DirectoryId(backup), changes.ToArray(), links.ToArray());
    }

    /// <summary>
    /// 先移走旧条目作为备份，再移入新版；中途失败交由持久化清单恢复。
    /// </summary>
    internal void Apply(string target, string staging, string backup)
    {
        Validate();
        Require(InstallPaths.DirectoryId(backup) == BackupId, "Backup directory changed.");
        var writable = OperatingSystem.IsWindows() ? null : new HashSet<string>(InstallPaths.Comparer);
        for (var index = 0; index < Changes.Length; index++)
        {
            var change = Changes[index];
            var path = InstallPaths.Destination(target, change.Path);
            var saved = Path.Combine(backup, index.ToString(CultureInfo.InvariantCulture));
            Require(!InstallPaths.Exists(saved), "Unexpected file in transaction backup.");
            if (change.OldId is { } oldId)
            {
                Require(HelperPlatform.EntryId(path) == oldId, "Installation entry changed.");
                try { MoveEntry(path, saved, change.OldDirectoryMode); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { throw new IOException("Cannot back up installed file", error); }
            }
            else Require(!InstallPaths.Exists(path), "New installation path is occupied.");
            var source = InstallPaths.Destination(staging, change.Path);
            Require(HelperPlatform.EntryId(source) == change.NewId, "Prepared entry changed.");
            WritableParents(staging, source, writable);
            MoveEntry(source, path, change.NewDirectoryMode);
        }
        foreach (var link in Links)
        {
            var resolved = DirectoryFiles.Canonical(InstallPaths.Destination(target, link));
            Require(InstallPaths.Exists(resolved) && InstallPaths.Contains(target, resolved) && !InstallPaths.Contains(Path.Combine(target, ".vernext"), resolved), "Installed archive link escapes the target.");
        }
    }

    /// <summary>
    /// 逆序把新版移回暂存区、旧版移回目标；未知条目保持不动并报错，保留备份。
    /// </summary>
    /// <returns>本次是否移动了任何条目；已恢复的条目不会再次移动。</returns>
    internal bool Restore(string target, string staging, string backup)
    {
        Validate();
        Require(InstallPaths.DirectoryId(backup) == BackupId, "Backup directory changed.");
        var changed = false;
        for (var index = Changes.Length - 1; index >= 0; index--)
        {
            var change = Changes[index];
            var path = InstallPaths.Destination(target, change.Path);
            var saved = Path.Combine(backup, index.ToString(CultureInfo.InvariantCulture));
            var current = InstallPaths.Exists(path) ? HelperPlatform.EntryId(path) : null;
            if (current == change.NewId)
            {
                var source = InstallPaths.Destination(staging, change.Path);
                Require(!InstallPaths.Exists(source), "Both staged and installed entries exist.");
                WritableParents(staging, source);
                MoveEntry(path, source, change.NewDirectoryMode);
                changed = true;
            }
            else Require(current is null || current == change.OldId, "Unknown installation entry; backups retained.");
            if (InstallPaths.Exists(saved))
            {
                Require(HelperPlatform.EntryId(saved) == change.OldId, "Unknown backup entry; retaining it.");
                Require(!InstallPaths.Exists(path), "Both old installation and backup entries exist.");
                MoveEntry(saved, path, change.OldDirectoryMode);
                changed = true;
            }
            Require(change.OldId is null ? !InstallPaths.Exists(path) : InstallPaths.Exists(path) && HelperPlatform.EntryId(path) == change.OldId,
                "Original installation entry is missing.");
            if (change.OldId is not null) SetDirectoryMode(path, change.OldDirectoryMode);
        }
        return changed;
    }

    /// <summary>
    /// 复核持久化变更清单中的相对路径、身份与不重叠约束，再允许应用或恢复。
    /// </summary>
    private void Validate()
    {
        foreach (var change in Changes)
        {
            Require(InstallPaths.InstallRelative(change.Path) == change.Path, "Non-normalized file operation.");
            Require(!string.IsNullOrEmpty(change.NewId), "Empty file operation.");
        }
        Disjoint(Changes.Select(c => c.Path));
        foreach (var link in Links) InstallPaths.InstallRelative(link);
    }

    /// <summary>
    /// 拒绝重复路径及父子路径同时出现，保证每个条目只由一项变更负责。
    /// </summary>
    private static void Disjoint(IEnumerable<string> values)
    {
        var paths = values.ToArray();
        var set = new HashSet<string>(paths, InstallPaths.Comparer);
        Require(set.Count == paths.Length, "Duplicate file rules.");
        foreach (var path in paths)
            for (var index = path.IndexOf('/'); index >= 0; index = path.IndexOf('/', index + 1))
                Require(!set.Contains(path[..index]), "Overlapping file rules.");
    }

    /// <summary>
    /// 需要恢复目录权限时先拒绝链接，再设置记录的权限；null 表示无须处理。
    /// </summary>
    private static void SetDirectoryMode(string path, int? mode)
    {
        if (mode is null) return;
        DirectoryFiles.RejectLink(path);
        ArchivePackage.SetMode(path, mode.Value);
    }

    /// <summary>
    /// 为暂存区内待移动条目的父目录补充所有者访问权限。仅本次应用记录已处理的目录，恢复时逐次重查。
    /// </summary>
    private static void WritableParents(string staging, string source, HashSet<string>? writable = null)
    {
        if (OperatingSystem.IsWindows()) return;
        for (var parent = Path.GetDirectoryName(source)!; ; parent = Path.GetDirectoryName(parent)!)
        {
            Require(InstallPaths.Contains(staging, parent), "Staged parent escaped operation.");
            if (writable?.Contains(parent) == true) return;
            var entry = HelperPlatform.StagedEntry(parent);
            Require(entry.Directory, "Staged parent must be a directory.");
            SetDirectoryMode(parent, entry.UnixMode | 0x1c0);
            writable?.Add(parent);
            if (InstallPaths.Comparer.Equals(parent, staging)) return;
        }
    }

    /// <summary>
    /// 在保留文件身份的前提下移动条目，恢复记录权限并同步两侧父目录。
    /// </summary>
    /// <param name="source">需要移动的现有条目路径。</param>
    /// <param name="target">尚不存在的目标路径。</param>
    /// <param name="mode">目录原权限；移动时临时补充写权限，失败尝试还原。</param>
    private static void MoveEntry(string source, string target, int? mode)
    {
        Require(!InstallPaths.Exists(target), "Move destination already exists.");
        SetDirectoryMode(source, mode is null ? null : mode | 0x1c0);
        try { HelperPlatform.Move(source, target); }
        catch
        {
            try { SetDirectoryMode(source, mode); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
        SetDirectoryMode(target, mode);
        HelperPlatform.SyncDirectory(Path.GetDirectoryName(source)!);
        HelperPlatform.SyncDirectory(Path.GetDirectoryName(target)!);
    }

    /// <summary>
    /// 对名称、内容、权限和链接目标生成指纹，用于发现准备后到安装前的暂存变化。
    /// </summary>
    /// <remarks>文件身份只能确认条目归属，不能代替此处的内容校验；排序与长度前缀保证编码明确。</remarks>
    internal static string Fingerprint(string root)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // 指纹数字统一编码为固定宽度的小端字节，避免区域与字符串格式影响。
        void Number(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            hash.AppendData(bytes);
        }
        // 文本先记录 UTF-8 字节长度，避免不同字段组合产生相同字节串。
        void Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            Number(bytes.Length);
            hash.AppendData(bytes);
        }
        var count = 0;
        var buffer = new byte[64 * 1024];
        void Visit(string path)
        {
            Require(++count <= MaxEntries * 5 + 1, "Staged tree has too many entries.");
            Text(path == root ? "" : Path.GetRelativePath(root, path).Replace('\\', '/'));
            var (directory, link, mode) = HelperPlatform.StagedEntry(path);
            if (link)
            {
                hash.AppendData("l"u8);
                Text(new FileInfo(path).LinkTarget ?? throw new InvalidDataException("Invalid link."));
                return;
            }
            if (mode is { } unixMode) Number(unixMode);
            if (directory)
            {
                hash.AppendData("d"u8);
                foreach (var child in IO.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal)) Visit(child);
            }
            else
            {
                hash.AppendData("f"u8);
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var length = input.Length;
                Number(length);
                long readTotal = 0;
                int read;
                while ((read = input.Read(buffer)) > 0) { hash.AppendData(buffer.AsSpan(0, read)); readTotal += read; }
                Require(readTotal == length, "Staged file changed.");
            }
        }
        Visit(root);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
