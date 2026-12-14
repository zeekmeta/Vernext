using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vernext.Directory.Internal;
using IO = System.IO.Directory;

namespace Vernext.HelperProbe;

/// <summary>
/// 为单个 helper 验收场景建立隔离安装、归档和事务记录。
/// </summary>
/// <remarks>直接使用 C# 实现的协议类型；所有文件变更限于本场景根目录。</remarks>
internal sealed class Installation
{
    /// <summary>
    /// 本场景唯一的磁盘根目录，位于当前验收证据目录之下。
    /// </summary>
    internal string Root { get; } = Path.Combine(Program.Evidence, "scenarios", Guid.NewGuid().ToString("N"));
    /// <summary>
    /// 隔离安装目标对应的状态和事务路径。
    /// </summary>
    internal InstallPaths Paths { get; }
    /// <summary>
    /// 本场景更新操作的工作、暂存与备份路径。
    /// </summary>
    internal OperationPaths Operation { get; }
    /// <summary>
    /// 传给 helper 的 plan.json 路径。
    /// </summary>
    internal string PlanPath => Operation.File("plan.json");
    /// <summary>
    /// 场景当前计划；修改后通过 Save 或 Rehash 同步到磁盘。
    /// </summary>
    internal DirectoryPlan Plan { get; set; }
    /// <summary>
    /// 测试应用在当前平台的包内入口路径。
    /// </summary>
    internal static string EntryPoint => OperatingSystem.IsMacOS() ? "Contents/MacOS/TestApp" :
        OperatingSystem.IsWindows() ? "app.exe" : "app";
    /// <summary>
    /// macOS 测试 bundle 的最小 Info.plist，入口名称与 EntryPoint 对应。
    /// </summary>
    internal const string Plist = "<?xml version=\"1.0\"?><!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\"><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>TestApp</string><key>CFBundleIdentifier</key><string>dev.vernext.helper-probe</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>";

    /// <summary>
    /// 创建带旧版本和包外数据的隔离安装，并生成指定格式的新版本归档。
    /// </summary>
    internal Installation(string format = "zip")
    {
        IO.CreateDirectory(Root);
        var install = Path.Combine(Root, OperatingSystem.IsMacOS() ? "Probe 中文.app" : "Probe 中文");
        IO.CreateDirectory(install);
        Paths = new InstallPaths(install);
        var id = Guid.NewGuid().ToString("N");
        Operation = Paths.Operation(id);
        IO.CreateDirectory(Operation.Work);
        Put(EntryPoint, "old executable");
        Put("version.txt", "old");
        Put("obsolete.txt", "old data");
        File.WriteAllText(Path.Combine(Root, "user-data"), "external data");
        Plan = new(DirectoryProtocol.SchemaVersion, id, install, "2.0.0",
            new(Operation.File("payload"), 1, new string('0', 64), format, 128 * 1024 * 1024, 100_000), null, 5, null, []);
        Package();
    }

    /// <summary>
    /// 在隔离安装中写入文本，自动建立所需父目录。
    /// </summary>
    internal void Put(string relative, string text)
    {
        var path = Path.Combine(Paths.Install, relative);
        IO.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>
    /// 读取隔离安装内指定相对路径的文本，供结果断言使用。
    /// </summary>
    internal string Text(string relative) => File.ReadAllText(Path.Combine(Paths.Install, relative));

    /// <summary>
    /// 用真实协议序列化器保存当前更新计划。
    /// </summary>
    internal void Save() => HelperProtocol.Write(PlanPath, Plan, HelperJsonContext.Default.DirectoryPlan);

    /// <summary>
    /// 按归档当前字节重新计算长度和摘要，再保存计划。
    /// </summary>
    internal void Rehash()
    {
        var bytes = File.ReadAllBytes(Plan.Package.Path);
        Plan = Plan with { Package = Plan.Package with { Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) } };
        Save();
    }

    /// <summary>
    /// 生成包含新入口、版本和平台必需元数据的归档，并附加场景指定条目。
    /// </summary>
    internal void Package(params Entry[] extra)
    {
        var entries = new List<Entry> { Entry.File(EntryPoint, "new executable", 0x1ed), Entry.File("version.txt", "new") };
        if (OperatingSystem.IsMacOS()) entries.Add(Entry.File("Contents/Info.plist", Plist));
        entries.AddRange(extra);
        WritePackage(entries);
    }

    /// <summary>
    /// 按计划格式写入完整归档，保留测试条目的权限及 tar 类型，再同步摘要。
    /// </summary>
    internal void WritePackage(IEnumerable<Entry> entries)
    {
        using (var file = File.Create(Plan.Package.Path))
        {
            if (Plan.Package.Format == "zip")
            {
                using var archive = new ZipArchive(file, ZipArchiveMode.Create);
                foreach (var entry in entries)
                {
                    var item = archive.CreateEntry(entry.Name, CompressionLevel.Fastest);
                    item.ExternalAttributes = (entry.Mode | (entry.Kind == TarEntryType.Directory ? 0x4000 : 0x8000)) << 16;
                    using var content = item.Open();
                    content.Write(entry.Data);
                }
            }
            else
            {
                using var gzip = new GZipStream(file, CompressionLevel.Fastest);
                using var archive = new TarWriter(gzip, TarEntryFormat.Pax);
                foreach (var entry in entries)
                {
                    var item = new PaxTarEntry(entry.Kind, entry.Name) { Mode = (UnixFileMode)entry.Mode };
                    using var content = new MemoryStream(entry.Data);
                    if (entry.Kind == TarEntryType.RegularFile) item.DataStream = content;
                    if (entry.Link is { } link) item.LinkName = link;
                    archive.WriteEntry(item);
                }
            }
        }
        Rehash();
    }

    /// <summary>
    /// 运行 helper prepare，并返回其退出码和输出。
    /// </summary>
    internal Task<Program.Result> Prepare() => Program.RunAsync(Program.Helper, "prepare", "--plan", PlanPath);
    /// <summary>
    /// 运行 helper apply，等待安装或失败路径结束。
    /// </summary>
    internal Task<Program.Result> Apply() => Program.RunAsync(Program.Helper, "apply", "--plan", PlanPath);
    /// <summary>
    /// 以安装目标启动独立恢复，验证不依赖调用进程内存的恢复行为。
    /// </summary>
    internal Task<Program.Result> Recover() => Program.RunAsync(Program.Helper, "recover", "--install", Paths.Install);
    /// <summary>
    /// 启动但不等待 apply，供并发、父进程等待和锁检查使用。
    /// </summary>
    internal Program.Child StartApply() => new(Program.Helper, "apply", "--plan", PlanPath);
    /// <summary>
    /// 读取本次事务的结果记录，用于区分安装、恢复与重启状态。
    /// </summary>
    internal DirectoryOutcome Outcome() => HelperProtocol.Read(Operation.File("result.json"), HelperJsonContext.Default.DirectoryOutcome);

    /// <summary>
    /// 确认旧入口、版本和旧数据保持原样，且目标外的测试数据未改变。
    /// </summary>
    internal void AssertOld()
    {
        Program.Check(Text("version.txt") == "old" && Text("obsolete.txt") == "old data" && Text(EntryPoint) == "old executable",
            "The original installation changed.");
        Program.Check(File.ReadAllText(Path.Combine(Root, "user-data")) == "external data", "External data changed.");
    }

    /// <summary>
    /// 按实际目录身份构造指定阶段的事务记录，用于模拟进程中断后的磁盘状态。
    /// </summary>
    internal Journal Journal(TransactionPhase phase = TransactionPhase.Prepared, bool files = false)
    {
        var record = new Journal(DirectoryProtocol.SchemaVersion, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PlanPath))),
            phase, InstallPaths.DirectoryId(Paths.Install), IO.Exists(Operation.Staging) ? InstallPaths.DirectoryId(Operation.Staging) : null,
            files, Plan);
        SaveJournal(record);
        return record;
    }

    /// <summary>
    /// 将给定事务记录保存到该安装目标的 current.json。
    /// </summary>
    internal void SaveJournal(Journal journal) => HelperProtocol.Write(Paths.JournalPath, journal, HelperJsonContext.Default.Journal);

    /// <summary>
    /// 测试归档中的条目数据，允许构造普通文件、目录及受检链接。
    /// </summary>
    /// <param name="Name">包内路径，恶意输入场景可故意使用无效值。</param>
    /// <param name="Data">普通文件内容，目录及链接通常为空。</param>
    /// <param name="Mode">Unix 权限位，默认 0644。</param>
    /// <param name="Kind">tar 条目类型，用于正常或拒绝场景。</param>
    /// <param name="Link">链接目标；非链接条目为空。</param>
    internal sealed record Entry(string Name, byte[] Data, int Mode = 0x1a4, TarEntryType Kind = TarEntryType.RegularFile, string? Link = null)
    {
        /// <summary>
        /// 用 UTF-8 文本构造普通文件条目，可指定 Unix 权限。
        /// </summary>
        internal static Entry File(string name, string data, int mode = 0x1a4) => new(name, Encoding.UTF8.GetBytes(data), mode);
        /// <summary>
        /// 构造无内容的目录条目，默认权限为 0755。
        /// </summary>
        internal static Entry Directory(string name, int mode = 0x1ed) => new(name, [], mode, TarEntryType.Directory);
        /// <summary>
        /// 构造指向指定路径的符号链接条目，供 tar 链接规则检查。
        /// </summary>
        internal static Entry SymbolicLink(string name, string target) => new(name, [], 0x1ff, TarEntryType.SymbolicLink, target);
    }
}
