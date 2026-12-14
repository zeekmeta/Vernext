# Server / Publisher 0.3.1

本版为预发布版。Server 使用 .NET `11.0.1` Native AOT，Windows Publisher 使用 `net11.0-windows` WPF 自包含单文件，运行时版本为 `11.0.1`。

## 更新内容

- Server 使用 `Microsoft.OpenApi 3.x` 继续提供 OpenAPI 3.0 管理契约，归档上传仍通过 `PUT` 接收二进制流。`Microsoft.Data.Sqlite.Core` 独立固定为 `10.0.14`。
- Publisher 从待发布项目所在目录运行 `dotnet`，由该目录及其父目录中的 `global.json` 选择 SDK。构建日志记录项目目录、实际 SDK、目标框架和 RID。需要的 SDK 及原生工具链应安装在发布机器上。
- Publisher 保持单 EXE 交付，启动时由 .NET 在本机缓存中完整解包依赖，支持 .NET 11 WPF 的混合模式程序集。
- Docker 使用基于 Ubuntu 26.04 Resolute 的 `sdk:11.0-resolute` 和 `runtime-deps:11.0.1-resolute`，以 UID `10001` 运行并将服务数据保存在 `/data`。

## 下载与运行

[下载 0.3.1 预发布版](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.3.1)。Server 提供 Windows x64、Linux x64、macOS arm64 和 macOS x64 归档，Publisher 提供 Windows x64 归档。两者均自带运行时。x64 主机的 CPU 至少需支持 `x86-64-v2`。

下载后先用 `SHA256SUMS` 核对归档摘要。每个归档内的 `build.json` 记录构建提交、平台、流水线地址及可执行文件的 SHA-256。Server 归档还包含构建时的 HTTP 验证报告 `verification.json`。

解压后运行 `./Vernext.Server --urls http://127.0.0.1:8765 --data ./data`。Windows 使用 `./Vernext.Server.exe`。新数据目录按终端输出初始化管理员。Web 管理台随 Server 交付。Linux 原生程序需要系统 `libsqlite3.so.0`。macOS 产物尚未完成 Developer ID 签名、公证和 Gatekeeper 验收。

在 Windows 上运行 `Vernext.Publisher.exe`，使用管理台提供的服务地址和应用发布令牌连接。

## 配套升级

Server 沿用 `0.3.0` 的 schema 4。升级前停止旧服务并备份整个数据目录，包括 SQLite 数据库及其附属文件、归档、签名私钥和会话密钥。回退时停止新版，将升级前的完整备份恢复到空目录，再用 `0.3.0` 启动。回退后的数据以备份时间点为准。

## 构建与验收

`Build and release applications` 在对应平台解压最终 Server 归档，核对程序摘要并执行 HTTP 验收。Windows 作业还会比较托管与 Native AOT 的 OpenAPI 导出，运行 Publisher 回归，并从最终归档启动和关闭 Publisher 窗口。Docker `linux/amd64` 镜像单独执行持久卷验收。
