using static Vernext.Directory.Internal.HelperProtocol;
using IO = System.IO.Directory;

namespace Vernext.Directory.Internal;

/// <summary>
/// 从安装目标派生同级事务目录并集中验证路径、条目身份和恢复操作边界。
/// </summary>
internal sealed class InstallPaths
{
    /// <summary>
    /// 父目录规范化后的安装目标，恢复期间该目录可能暂时不存在。
    /// </summary>
    internal string Install { get; }
    /// <summary>
    /// 安装目标的现存规范化父目录，用于放置可独立恢复的事务材料。
    /// </summary>
    internal string Parent { get; }
    /// <summary>
    /// 固定属于该安装目标的事务根目录，不随应用目录移动。
    /// </summary>
    internal string State { get; }
    /// <summary>
    /// 当前未完成安装的 journal 路径；所有操作共享此恢复入口。
    /// </summary>
    internal string JournalPath => Path.Combine(State, "current.json");
    /// <summary>
    /// 用于安装路径的比较规则，Windows 忽略大小写，其他平台按序号比较。
    /// </summary>
    internal static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// 验证安装路径并解析现存父目录，不要求恢复中的安装目录本身存在。
    /// </summary>
    internal InstallPaths(string install)
    {
        Require(Path.IsPathFullyQualified(install) && !install.Replace('\\', '/').Split('/').Contains(".."), "Invalid install directory.");
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(install));
        Relative(name);
        Parent = DirectoryFiles.Canonical(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(install))!);
        Require(IO.Exists(Parent), "Missing install parent.");
        Install = Path.Combine(Parent, name);
        State = DirectoryFiles.WorkingDirectory(Install);
        DirectoryFiles.RejectLink(Install);
        DirectoryFiles.RejectLink(State);
    }

    /// <summary>
    /// 为合法操作标识派生路径，不创建操作目录。
    /// </summary>
    internal OperationPaths Operation(string id) => new(DirectoryFiles.OperationPath(State, id));

    /// <summary>
    /// 验证操作目录存在及 helper 位于可替换目录之外，并核对 macOS bundle 条件。
    /// </summary>
    internal OperationPaths CheckedOperation(DirectoryPlan plan)
    {
        var operation = Operation(plan.OperationId);
        Require(IO.Exists(operation.Work), "The prepared operation directory is missing.");
        var helper = DirectoryFiles.Canonical(Environment.ProcessPath!);
        var name = OperatingSystem.IsWindows() ? "Vernext.Directory.Helper.exe" : "Vernext.Directory.Helper";
        if (!Comparer.Equals(helper, Path.Combine(operation.Work, name)))
            foreach (var root in new[] { Install, operation.Staging, operation.Backup })
                if (Exists(root))
                    Require(!Contains(DirectoryFiles.Canonical(root), helper), "The helper must execute outside all replaceable installation directories.");
        Require(!OperatingSystem.IsMacOS() || Install.EndsWith(".app", StringComparison.Ordinal), "macOS installations must be complete .app bundles.");
        return operation;
    }

    /// <summary>
    /// 尝试取得目标安装租约；终态清理使用共享锁，文件替换和回滚使用独占锁。
    /// </summary>
    /// <param name="exclusive">是否需要独占安装目录。</param>
    internal FileStream Lock(bool exclusive)
    {
        DirectoryFiles.CreatePrivateDirectory(State);
        return DirectoryNative.Lock(Path.Combine(State, "install.lock"), exclusive, "Installation is in use by another application or updater");
    }

    /// <summary>
    /// 判断路径是否等于目标根或位于其下，按目录边界比较而非裸字符串前缀。
    /// </summary>
    internal static bool Contains(string root, string path)
        => Comparer.Equals(root, path) || path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// 规范化使用斜杠分隔的相对路径，拒绝越界片段和 Windows 保留文件名。
    /// </summary>
    internal static string Relative(string path)
    {
        Require(!string.IsNullOrEmpty(path) && path.IndexOfAny(['\\', ':', '\0']) < 0 && !path.StartsWith('/'), "Invalid relative path.");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        Require(parts.Length > 0 && !parts.Contains(".."), "Relative path must stay inside its root.");
        if (OperatingSystem.IsWindows())
            foreach (var part in parts)
            {
                Require(!part.EndsWith('.') && !part.EndsWith(' ') && !part.Any(c => char.IsControl(c) || "<>\"|?*".Contains(c)), "Invalid Windows file name.");
                var stem = part.Split('.')[0].ToUpperInvariant();
                Require(stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
                    !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789¹²³".Contains(stem[3])), "Reserved Windows file name.");
            }
        return string.Join('/', parts);
    }

    /// <summary>
    /// 验证可安装的相对路径，并保护普通安装的事务根。
    /// </summary>
    internal static string InstallRelative(string path)
    {
        var relative = Relative(path);
        Require(OperatingSystem.IsMacOS() || !Comparer.Equals(relative.Split('/')[0], ".vernext"),
            "The update working directory is reserved.");
        return relative;
    }

    /// <summary>
    /// 读取文件系统属性；仅路径不存在时返回 null，权限等错误继续传播。
    /// </summary>
    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// 判断文件系统条目是否存在，保留属性读取遇到的权限与 I/O 错误。
    /// </summary>
    internal static bool Exists(string path) => Attributes(path) is not null;
    /// <summary>
    /// 识别真实目录，排除带目录标志的重解析点或链接。
    /// </summary>
    internal static bool IsDirectory(FileAttributes attributes)
        => (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    /// <summary>
    /// 要求路径指向常规文件，拒绝链接和特殊文件类型。
    /// </summary>
    internal static void RegularFile(string path)
    {
        DirectoryFiles.RejectLink(path);
        Require(HelperPlatform.IsRegularFile(path), $"'{path}' must be a regular file.");
    }

    /// <summary>
    /// 验证真实目录后读取其平台身份，供移动和恢复时比较。
    /// </summary>
    internal static string DirectoryId(string path)
    {
        DirectoryFiles.RejectLink(path);
        Require(IO.Exists(path), "Transaction directory is missing or is not a directory.");
        return HelperPlatform.EntryId(path);
    }

    /// <summary>
    /// 在指定根下解析相对目标，拒绝父级链接及文件/目录冲突；叶节点由具体操作检查。
    /// </summary>
    internal static string Destination(string root, string relative)
    {
        DirectoryFiles.RejectLink(root);
        var parts = InstallRelative(relative).Split('/');
        if (!OperatingSystem.IsMacOS())
        {
            var state = Path.Combine(root, ".vernext");
            var first = Path.Combine(root, parts[0]);
            if (IO.Exists(state) && IO.Exists(first))
                Require(HelperPlatform.EntryId(state) != HelperPlatform.EntryId(first), "The update working directory is reserved.");
        }
        var current = root;
        foreach (var part in parts[..^1])
        {
            current = Path.Combine(current, part);
            DirectoryFiles.RejectLink(current);
            if (Exists(current)) Require(IO.Exists(current), "File/directory conflict.");
        }
        return Path.Combine(current, parts[^1]);
    }

    /// <summary>
    /// 准备和应用均验证暂存入口，完整 bundle 即使未配置重启也必须包含主程序。
    /// </summary>
    internal static void VerifyStaged(string root, string? entry)
    {
        if (entry is not null) VerifyEntry(root, entry);
        else if (IsBundle(root)) VerifyBundle(root, null);
    }

    /// <summary>
    /// 验证重启入口为可执行常规文件，并在 macOS 核对 CFBundleExecutable。
    /// </summary>
    /// <returns>已验证的入口绝对路径。</returns>
    internal static string VerifyEntry(string root, string relative)
        => IsBundle(root) ? VerifyBundle(root, relative) : RequireExecutable(root, relative);

    /// <summary>
    /// 仅 macOS 的完整应用目录按 bundle 规则校验。
    /// </summary>
    private static bool IsBundle(string root)
        => OperatingSystem.IsMacOS() && root.EndsWith(".app", StringComparison.Ordinal);

    /// <summary>
    /// 逐段检查元数据路径后读取系统识别的主程序名。
    /// </summary>
    private static string VerifyBundle(string root, string? entry)
    {
        var plist = Destination(root, "Contents/Info.plist");
        RegularFile(plist);
        return VerifyBundleExecutable(root, HelperPlatform.BundleExecutable(plist), entry);
    }

    /// <summary>
    /// 将主程序限制在 Contents/MacOS 下，配置重启时还要核对两个入口一致。
    /// </summary>
    internal static string VerifyBundleExecutable(string root, string executable, string? entry)
    {
        Require(!string.IsNullOrWhiteSpace(executable) && !executable.Contains('/') && Relative(executable) == executable,
            "Invalid CFBundleExecutable.");
        var main = "Contents/MacOS/" + executable;
        Require(entry is null || Relative(entry) == main, "Entry point does not match CFBundleExecutable.");
        return RequireExecutable(root, main);
    }

    /// <summary>
    /// 入口路径不得经过链接，Unix 上还必须有执行权限。
    /// </summary>
    private static string RequireExecutable(string root, string relative)
    {
        var entry = Destination(root, relative);
        RegularFile(entry);
        if (!OperatingSystem.IsWindows())
            Require(((int)File.GetUnixFileMode(entry) & 0x49) != 0, "Application entry point is not executable.");
        return entry;
    }

    /// <summary>
    /// 删除由调用方确认归属的事务文件树并同步父目录，不沿链接更改权限。
    /// </summary>
    /// <remarks>调用方必须先核对事务与目录身份；本方法不负责决定目标是否可删除。</remarks>
    internal static void RemoveTree(string path)
    {
        DirectoryFiles.RejectLink(path);
        if (!Exists(path)) return;
        MakeRemovable(path);
        IO.Delete(path, recursive: true);
        HelperPlatform.SyncDirectory(Path.GetDirectoryName(path)!);
    }

    /// <summary>
    /// 给待删除的自有文件树补充访问权限，链接条目不递归处理。
    /// </summary>
    private static void MakeRemovable(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return;
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        else if (IsDirectory(attributes)) File.SetUnixFileMode(path, File.GetUnixFileMode(path) | (UnixFileMode)0x1c0);
        if (IsDirectory(attributes))
            foreach (var child in IO.EnumerateFileSystemEntries(path)) MakeRemovable(child);
    }
}

/// <summary>
/// 持有单次事务的工作、暂存和备份位置，并提供操作锁及诊断日志入口。
/// </summary>
/// <param name="work">已验证归属于本次操作的工作目录。</param>
internal sealed class OperationPaths(string work)
{
    /// <summary>
    /// 本操作的外部工作目录，保存计划、helper 副本与持久结果。
    /// </summary>
    internal string Work { get; } = work;
    /// <summary>
    /// 解压后等待应用的暂存目录，macOS 使用 .app 后缀保持 bundle 布局。
    /// </summary>
    internal string Staging => Path.Combine(Work, OperatingSystem.IsMacOS() ? "staged.app" : "staged");
    /// <summary>
    /// 本操作的旧文件或旧 bundle 备份目录。
    /// </summary>
    internal string Backup => Path.Combine(Work, "backup");
    /// <summary>
    /// 组合本操作内部固定文件名，不用于解析外部输入路径。
    /// </summary>
    internal string File(string name) => Path.Combine(Work, name);
    /// <summary>
    /// 取得本操作的独占租约，防止并发应用、恢复和清理覆盖彼此结果。
    /// </summary>
    internal FileStream Lock() => DirectoryNative.Lock(File("operation.lock"), true, "Installation operation is in use by another helper");

    /// <summary>
    /// 向本次 helper 日志追加诊断；日志失败输出到标准错误，不替代事务结果。
    /// </summary>
    internal void Log(string message)
    {
        try
        {
            var path = File("helper.log");
            DirectoryFiles.RejectLink(path);
            System.IO.File.AppendAllText(path, $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {message}\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { Console.Error.WriteLine($"Cannot write helper diagnostic: {error.Message}"); }
    }
}
