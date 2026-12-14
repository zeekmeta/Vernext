# Server / Publisher 0.4.0

本版按预发布版交付。Server 以 `net11.0` 为目标，使用 .NET `11.0.1` Native AOT，并内嵌 Web 管理台。Windows Publisher 以 `net11.0-windows` 为目标，使用 .NET `11.0.1` 的 WPF 自包含单文件，启动时将依赖完整解包到本机缓存。

Docker 使用 `node:24-alpine` 构建 Web。Server 的构建镜像 `mcr.microsoft.com/dotnet/sdk:11.0-resolute` 和最终镜像 `mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute` 均基于 Ubuntu 26.04 Resolute。最终镜像以 UID `10001` 运行，数据保存在 `/data`。

## 更新内容

- Server 拆分目录查询与归档存储。首次封存前复核归档文件的大小和 SHA-256，发布时核对草稿修订号及目标平台的归档摘要，应用编辑使用并发令牌。发布回归覆盖渠道实际指向的版本和平台，以及发布操作后的应用编辑令牌。
- Server 新增轻量应用选项接口 `GET /api/app-options`、按版本定位草稿的 `GET /api/apps/{appId}/release-by-version`，并为管理端 `GET /api/apps/{appId}/releases` 提供分页。列表摘要取更新说明首行，最多 160 个 Unicode 码点，支持空说明。请求参数或正文绑定失败时返回结构化的 `400 request_invalid`。
- Server 新增可重建的 `release_keys` 和 `live_publications` 保序派生表，以及按应用有界复用签名私钥实例的 `SigningKeyPool`，降低大型目录的更新检查和管理查询开销。
- Web 管理台使用分页版本列表和轻量应用切换器，在 URL 中保留 `offset`，刷新或从详情返回时延续当前页。草稿发生冲突时保留本地输入，发布确认时展示渠道、平台和归档供核对。
- Publisher 将发布会话绑定到归档的平台、大小和 SHA-256，按版本精确查找草稿。上传结果不明确时可只读复核，发布请求因网络中断或响应不完整而结果不明确时自动读取版本详情，核对渠道状态和归档。界面展示服务端返回的错误详情。

## 下载与运行

预发布版提供 Windows x64、Linux x64、macOS arm64 和 macOS x64 的 Server 归档，以及 Windows x64 的 Publisher 归档。两者均自带运行时。x64 主机的 CPU 至少需支持 `x86-64-v2`。[0.4.0 预发布下载](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.4.0)

下载后用 `SHA256SUMS` 核对归档摘要。各归档内的 `build.json` 记录构建提交、平台、流水线地址及可执行文件的 SHA-256。Server 归档还包含构建时的 HTTP 验证报告 `verification.json`。

解压后运行 `./Vernext.Server --urls http://127.0.0.1:8765 --data ./data`。Windows 使用 `./Vernext.Server.exe --urls http://127.0.0.1:8765 --data ./data`。使用新数据目录时，按终端提示在 Web 管理台初始化管理员。Linux 原生程序需要系统 `libsqlite3.so.0`。macOS 产物尚未完成 Developer ID 签名、公证和 Gatekeeper 验收。

在 Windows 上运行 `Vernext.Publisher.exe`，使用管理台提供的服务地址和应用发布令牌连接。编译待发布应用仍需安装该应用使用的 SDK 和原生工具链。

## 配套升级

Server 沿用 `0.3.1` 的 SQLite schema 4。启动时按需创建派生表，并从既有数据重建和回填，业务表继续使用原有结构。

升级前停止旧服务并备份整个数据目录，包括 SQLite 数据库及其附属文件、归档、签名私钥和会话密钥。回退时先停止新版，将升级前的完整备份恢复到空目录，再用 `0.3.1` 启动。回退后的数据以备份时间点为准。

## 构建与验收

`Build and release applications` 由手动触发，在四个目标平台上构建 Native AOT Server 并运行 HTTP 验证。各平台还会解压最终归档，核对程序 SHA-256 并再次运行 HTTP 验证。Windows 作业同时构建 Publisher、运行回归探针、从最终归档核对摘要并实测窗口启停，同时比对托管与 Native AOT 的 OpenAPI 导出、检查生成的管理客户端并运行 Web 测试。Docker `linux/amd64` 单独构建镜像，运行 HTTP 与持久卷验证。

在 `main` 上启用 `publish` 后，四个平台和 Docker 验证全部通过才会生成 `SHA256SUMS`，直接将同一次运行的五个归档上传到 GitHub 预发布页。Docker 镜像用于验收，预发布页交付原生程序归档与校验清单。
