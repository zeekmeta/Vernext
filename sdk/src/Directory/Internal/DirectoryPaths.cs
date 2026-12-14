namespace Vernext.Directory.Internal;

/// <summary>
/// 提供 SDK 与 C# helper 共用的路径验证和操作目录规则。
/// </summary>
/// <remarks>两者按源码复用，不增加 helper 对 SDK 运行时程序集的依赖。</remarks>
internal static partial class DirectoryFiles
{
    /// <summary>
    /// 普通目录将事务保存在安装根内；macOS 整体替换 bundle，事务保存在同卷父目录。
    /// </summary>
    internal static string WorkingDirectory(string target)
        => OperatingSystem.IsMacOS() ? Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.vernext-update")
            : Path.Combine(target, ".vernext");

    /// <summary>
    /// 拒绝现存链接或重解析点；路径尚不存在时允许后续创建。
    /// </summary>
    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Installation roots and transaction records must not be links.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>
    /// 取得绝对路径并逐段解析现存链接，保留尚不存在的尾部路径。
    /// </summary>
    internal static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var component in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, component);
            FileSystemInfo info = System.IO.Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
                current = Canonical(info.ResolveLinkTarget(true)!.FullName);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    /// <summary>
    /// 拒绝链接并创建事务目录；Unix 创建时只授予当前用户读写与执行权限。
    /// </summary>
    internal static void CreatePrivateDirectory(string path)
    {
        RejectLink(path);
        if (OperatingSystem.IsWindows()) System.IO.Directory.CreateDirectory(path);
        else System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// 验证小写 GUID 操作标识并派生其工作目录，拒绝状态根及操作根为链接。
    /// </summary>
    internal static string OperationPath(string state, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant())
            throw new InvalidDataException("Invalid update operation identifier.");
        RejectLink(state);
        var path = Path.Combine(state, id);
        RejectLink(path);
        return path;
    }

}
