# Rust helper

默认交付的 Rust 实现，包含完整源码、锁定依赖、安装测试与第三方许可。按 RID 随一个 `Vernext` NuGet 分发，应用无需编译 Rust 或选择 helper 语言。[C# Native AOT 实现](../helper-csharp/)作为源码备选保留。

仓库根目录运行 `./eng/Verify-Helper.ps1`，完成本机原生测试、隔离签名组包与 .NET 8 JIT/AOT 消费验证。需要 PowerShell 7、rustup、.NET 8/10 SDK 与本机 Native AOT 消费测试工具链；rustup 按 `rust-toolchain.toml` 安装固定版本。日常消费 NuGet 不需要这些 helper 构建工具。

在此目录内使用 `rust-toolchain.toml` 固定的工具链：

```sh
cargo build --release --locked
cargo test --release --locked
```

安装测试使用隔离目录和真实进程，不依赖 C# 内部事务夹具；包消费测试共用 SDK 的公开契约。平台证据见[验证记录](../../docs/验证记录.md)，历史结果不等于当前产物重新完成跨平台验收。

`eng/Build-DirectoryHelper.ps1` 末尾固定调用 `Build-RustHelper`，产物为标准名称的 helper 和相邻 `licenses/`；其中 `Vernext.Rust.Notices.html` 与 `Vernext.ThirdPartyNotices.txt` 覆盖固定工具链和四目标依赖，原件进入 NuGet，完整正文内嵌供应用离线读取。更新工具链或依赖时同步声明。需要 C# 时只改为 `Build-CSharpHelper` 并重新验收、签名组包，不增加运行时选择；签名和完整流程见[构建与交付](../../docs/helper构建与交付.md)。
