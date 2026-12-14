# C# Native AOT helper

完整保留的源码备选，默认 SDK 交付 [Rust helper](../helper-rust/README.md)。源码维护者可固定选择本实现并自行签名组包；一个 `Vernext` NuGet 只包含一种实现的 RID 资产。消费机器不需要安装 helper 的 .NET Runtime，应用 API 和接线不变。

## 职责与实现

- `prepare`：复核包大小与 SHA-256，解压 ZIP/tar.gz，校验 CRC、路径、链接、展开限制、事务保留路径与重启入口，保存暂存摘要。
- `apply`：确认交接、等待匹配父进程退出、取得安装锁，复核暂存内容后执行事务。普通目录保留包外内容及 `PreservePaths`，只备份本次涉及的文件；macOS 完整替换 `.app`。成功后释放安装锁，再按计划入口重启；`--no-restart` 只抑制本次重启，不改写准备计划。
- `recover`：依靠持久记录与文件身份恢复或清理，不依赖原包及原计划，不重复重启；状态无法确定时保留备份。已完成安装或回滚的残留在共享安装锁与独占操作锁下清理，未完成替换仍需独占安装锁。

一个 `net11.0` 控制台工程，使用 .NET `11.0.1` Native AOT。x64 产物要求 CPU 支持 `x86-64-v2`，托管 SDK 的最低消费框架仍为 `net8.0`。归档解压使用 .NET 11 内建校验，`ZipArchive` 在条目读完时校验 CRC32，`TarReader` 校验 TAR 条目头的校验和。已移除 `System.IO.Hashing` 依赖。JSON 使用源生成，平台差异集中在 `HelperPlatform.cs`。

SDK 的协议、锁原语及路径规则按源码复用，不增加共享程序集。Unix 直接以所需共享或独占模式打开锁文件，再显式 `flock` 确认；Windows 使用 `LockFileEx`。实际加锁冲突归类为 Busy，其他 I/O 错误保留原因。事务阶段使用枚举和源生成 JSON。

文件事务由具体实现承担，不引入工厂、平台插件或语言适配层。下载、验签、取消、清理和交接由 SDK 编排，应用只提供业务差异。未完成事务使用自己的匹配 helper，不在两种实现间交换恢复程序。安装规则见[默认目录执行器](../../docs/默认目录执行器.md)。

## 构建与验证

将 `eng/Build-DirectoryHelper.ps1` 末尾的 `Build-RustHelper` 改为 `Build-CSharpHelper`。只改这一处调用，原生安装检查、许可和后续签名组包随之切换。仓库根目录运行，要求 PowerShell 7、.NET 11 SDK 与本平台 Native AOT 工具链。默认包消费验证另需 .NET 8 Runtime。

```powershell
# 本机原生构建、安装检查、测试签名组包、.NET 8 JIT/AOT 消费。
./eng/Verify-Helper.ps1

# 已有最终包：不重新构建或签名，直接验收同一个文件。
./eng/Verify-Packages.ps1 -PackagePath '<候选 nupkg>'

# 单独发布二进制；其他平台在对应主机选择 RID。
dotnet publish sdk/helper-csharp/src/Vernext.Directory.Helper.csproj -c Release -r osx-arm64 `
    -o artifacts/helper/publish -warnaserror
```

`Vernext.HelperProbe` 使用 C# 规划器和序列化类型构造中断状态，不复制 Rust 事务夹具、不向产品加入故障开关。包含 25 轮并发提交、共享/独占互斥、进程异常退出释放、归档边界、恢复与真实重启。包消费探针仅引用公开 SDK，覆盖签名、保留副本、取消和实际交接。

手动 SDK 工作流在四个平台构建和检查，集中签名并组包一次，再在四个平台消费同一个包。默认只验收，详见[构建与交付](../../docs/helper构建与交付.md)。`CopyHelperNotices` 从 MSBuild 解析的目标 RID Native AOT 运行时包 `PackageDirectory` 提取 `LICENSE.TXT` 和 `THIRD-PARTY-NOTICES.TXT`，核对包版本并确认文件非空后写到 `publish/licenses/`。文件名含 RID，原件收入 NuGet，完整许可正文编入 SDK。

[.NET 11 C# 候选](https://github.com/zeekmeta/Vernext/actions/runs/48924238866)已在 Windows x64、Linux x64、macOS arm64 和 macOS x64 通过原生探针、共享归档夹具、同包 JIT/AOT 消费和升级验收。自建私有 NuGet 源发布的 `8.0.1` 交付 Rust helper。两种实现的包摘要和验收结果见[验证记录](../../docs/验证记录.md)。
