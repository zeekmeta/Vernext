# Vernext Server

[下载 Server 0.3.1 预发布版](https://github.com/zeekmeta/Vernext/releases/tag/apps-v0.3.1)。本版沿用 `0.3.0` 的 schema 4。升级前请先停服并备份完整数据目录。详见 [0.3.1 升级与回退说明](../docs/releases/apps-0.3.1.md)和 [0.3.0 发行说明](../docs/releases/apps-0.3.0.md)。

.NET 11 Minimal API + Native AOT，Web 管理台编译后内嵌。x64 产物要求 CPU 支持 `x86-64-v2`。源码位于 `src/`，前端位于 `web/`。以下命令均从仓库根目录执行。

`src/Api/` 放 HTTP 端点与契约，`src/Catalog/` 放 SQLite 存储、发布规则与内部读取模型；两者仍属于同一服务工程。Web 按应用列表、应用工作台、版本详情分为三个页面，`App.tsx` 只组织外壳、会话与路由。完整目录职责见[项目总纲](../docs/项目总纲.md#工程与维护)。

## 构建

源码构建需要 .NET 11 SDK、Node.js 24、PowerShell 7 和对应平台的 Native AOT 工具链。运行已发布程序无需 .NET SDK 或 Node.js。

```powershell
dotnet build server/Vernext.Server.slnx -c Release -warnaserror
./eng/Build-Products.ps1 -Product Server -RuntimeIdentifier win-x64
```

解决方案编译后端、存储探针和 SDK 消费探针。存储探针用隔离数据库验证索引、查询成本和并发签名，SDK 消费探针默认使用当前 SDK 源码验证签名检查和下载。产品发布入口安装锁定的 Web 依赖、构建 Web，再把静态资源嵌入原生程序。管理客户端使用已提交文件，仅在 API 改变时运行根目录的生成脚本。发布产物位于 `artifacts/products/server/<rid>/`。Linux 原生发布在对应 Linux 工具链执行；Docker 构建会在镜像中完成这些依赖的准备。

Server 固定 Native AOT 运行时与编译器版本为 `11.0.1`，导出 OpenAPI 3.0，`Microsoft.Data.Sqlite.Core` 独立固定为 `10.0.14`。macOS 在对应 Mac 上构建，RID 使用 `osx-arm64` 或 `osx-x64`。`.NET 11` 直接将原生程序写入发布目录，`StripMacOSServerSymbols` 在 `Publish` 后用 `xcrun strip -S -x` 剥离调试和局部符号，失败会中止发布。先构建 Web 后直接运行 `dotnet publish` 也采用相同规则，未指定 RID 时使用本机平台。macOS 发布不生成 dSYM。两种架构的归档已在 CI 完成原生构建与 HTTP 验收。 [验证记录](../docs/验证记录.md)

本地改页面时，在两个终端分别运行后端和 Vite：

```powershell
dotnet run --project server/src --no-launch-profile
# 另一个终端，Vite 将 /api 代理到后端的 8765 端口。
npm --prefix server/web ci
npm --prefix server/web run dev
```

安装前端依赖后，运行 `npm --prefix server/web test` 验证管理台的编辑冲突、会话恢复与离开保护。管理 API 改变时，运行 `./eng/Generate-ManagementClients.ps1` 更新 Web 和 Publisher 的客户端，使用 `-Check` 核对生成结果。

## 运行与数据

Server 是控制台程序，启动后会在终端输出管理台地址、数据目录、存储方式和管理员状态；它不会擅自打开浏览器：

```powershell
./artifacts/products/server/win-x64/Vernext.Server.exe
```

首次启动的摘要类似下面这样：

```text
Vernext Server
--------------
Management console: http://127.0.0.1:8765/
Listening on: http://127.0.0.1:8765
Data directory: ...\win-x64\data
Storage: SQLite metadata + archive files
Administrator: not initialized

First-run setup:
http://127.0.0.1:8765/?setup=<one-time-token>
Open the URL to choose the administrator username and password.
No default administrator password is generated.
Press Ctrl+C to stop.
```

首次启动时，打开摘要中的一次性 `?setup=...` 地址，在页面中设置管理员用户名和密码；服务不生成固定的默认密码，也不会把密码写入终端日志。初始化完成后访问管理台根地址，例如 `http://127.0.0.1:8765/`。重启只显示 `Administrator: initialized`，不会再次输出初始化地址。

### 启动参数

| 参数 | 默认值与作用 |
| --- | --- |
| `--urls <监听地址>` | 原生程序默认 `http://127.0.0.1:8765`，仅本机可访问；需要监听其他网卡时可设为 `http://0.0.0.0:8765` |
| `--data <目录>` | 使用下表的平台默认值；显式指定时优先，保存数据库、归档及签名材料 |
| `--public-url <外部基地址>` | 可选，例如 `https://updates.example.com`；用于启动摘要、初始化链接和管理台生成的 SDK/Publisher 接入地址，不改变监听地址 |
| `--max-upload-bytes <字节数>` | 默认 `4294967296`（4 GiB），必须大于零；限制上传请求和实际归档字节数 |

未指定 `--public-url` 时，启动摘要使用监听地址，管理台接入信息根据请求的协议、主机和路径前缀生成。反向代理对外提供 HTTPS 时，显式设置外部基地址，使复制的接入配置指向用户实际访问的地址。

SDK 的签名更新检查接受 HTTP 或 HTTPS。终端应用使用由可信配置提供的命名 P-256 `PUBLIC KEY` PEM 验证清单和目标身份。管理台登录及 Publisher 远程发布使用 HTTPS，保护会话和发布令牌。

例如，在同机反向代理后运行 Windows 原生服务，数据放在指定目录，上传上限为 2 GiB：

```powershell
./artifacts/products/server/win-x64/Vernext.Server.exe `
    --urls http://127.0.0.1:8765 `
    --public-url https://updates.example.com `
    --data "C:\ProgramData\Vernext" `
    --max-upload-bytes 2147483648
```

反向代理还需允许所需的上传大小。若监听 `0.0.0.0`，浏览器使用服务器的实际主机名或 IP，而不是 `0.0.0.0`。

### Docker 初始化

Docker 使用相同的服务和内嵌资源，基于 Ubuntu 26.04 Resolute 的 `sdk:11.0-resolute` 构建、`runtime-deps:11.0.1-resolute` 运行。后台启动后，通过服务日志取得一次性初始化地址。

```powershell
docker compose -f server/docker-compose.yml up -d --build
docker compose -f server/docker-compose.yml logs --tail 100 vernext
```

镜像入口已指定 `--urls http://0.0.0.0:8765 --data /data`，Compose 把容器端口映射到主机的 8765。日志若显示 `http://0.0.0.0:8765/?setup=...`，在浏览器中将主机部分替换为实际访问地址，保留完整的 `setup` 参数；本机部署可使用 `http://localhost:8765/?setup=...`。令牌只对当前服务进程有效，初始化前重启过容器时应从新日志取得地址。

需要传入 `--public-url` 等额外参数时，在现有 Compose 的 `services.vernext` 下设置 `entrypoint`，其他字段保留。下面是配置片段，保留了镜像原有的监听与数据目录参数：

```yaml
services:
  vernext:
    entrypoint: ["/app/Vernext.Server", "--urls", "http://0.0.0.0:8765", "--data", "/data", "--public-url", "https://updates.example.com"]
```

### 数据目录与备份

Server 的默认数据目录按平台选择，显式 `--data <目录>` 优先于默认值：

| 运行方式 | 数据根目录 |
| --- | --- |
| Windows 便携 EXE | EXE 所在目录下的 `data`，不受启动工作目录影响 |
| Linux 普通用户 | `$XDG_DATA_HOME/vernext`；未设置有效绝对路径时使用 `~/.local/share/vernext` |
| macOS 普通用户 | `~/Library/Application Support/Vernext`；arm64 原生服务已在显式隔离目录通过验证，默认目录未实测 |
| Docker | 镜像显式使用 `--data /data`，Compose 将命名卷 `vernext-data` 挂载到 `/data` |

系统服务或不可写的程序安装目录通过同一参数指定持久目录，例如 Windows 的 `--data "C:\ProgramData\Vernext"`、Linux 的 `--data /var/lib/vernext`。显式传入的相对路径按启动工作目录解析；服务不自动识别系统服务，也不在写入失败后改用其他目录。

Server 在所选数据目录中使用 SQLite 保存管理员、应用、版本、渠道、发布和令牌元数据；发布归档仍以不可变文件保存在文件系统中，会话保护材料和应用签名私钥仍在 `security/` 中。服务不需要外部数据库服务。备份或迁移部署位置时停止服务后复制整个数据目录，不能只复制数据库文件。Docker 更换容器时复用同一个数据卷，服务版本须支持卷内的数据格式。

Windows EXE 使用系统自带的 `winsqlite3.dll`，无需另带 SQLite 文件；Linux 原生程序依赖系统 `libsqlite3.so.0`（Debian/Ubuntu 安装 `libsqlite3-0`），Docker 镜像已包含该依赖。数据文件是 `vernext.db`，当前预发布版不读取旧 JSON 数据目录。

当前数据格式为 schema 4，渠道发布保存 `is_forced`，签名清单在检查时从一致快照计算，不再持久化副本。旧预发布数据库（包括 schema 3）在监听与清理前拒绝启动，原数据库、归档和私钥保留，不自动迁移。旧数据仍需使用匹配的服务版本；验证新开发版时指定新的隔离数据目录，不直接改写旧库的版本标记。

服务只会在无业务痕迹的空库中建表。即使应用目录和密钥均不存在，`user_version` 为 0 且已有用户表或视图的数据库也会被拒绝。请核对数据目录和完整备份，不要手动修改版本标记。

在 schema 4 版本间升级前，先停止旧服务并备份整个数据目录，包括 SQLite 附属文件、归档、签名私钥及会话密钥。需回退时停止新版，将升级前的完整备份恢复到空目录，再用原版本启动。

应用标识只接受小写 ASCII 字母、数字和横线，以字母或数字开头；名称仍可使用中文。应用文件放在 `apps/app-<appId>/`，私钥放在 `security/app-<appId>.pem`，固定前缀避免平台文件名别名。

替换草稿归档、移除平台和删除草稿在数据库提交后回收失去引用的文件。文件暂时被占用时记录清理失败，业务修改仍成功；下次启动在监听前核对自有归档并回收孤儿，未知文件保持不动。撤回已发布版本仍保留归档，已取得清单的客户端可以继续下载。

首次封存版本时，服务会逐个读取目标平台的归档，核对实际长度和 SHA-256。若发布返回 `409 artifact_changed`，请刷新草稿、确认各平台摘要，必要时重新上传受损归档。此次发布不会封存草稿。

构建后运行 `pwsh -NoProfile -File ./eng/Verify-Server.ps1`，可以在隔离数据目录中验证初始化、发布、重启、签名与下载。验证候选包时传入 `-PackageVersion` 与 `-PackageSource`。原生模式验证旧数据库拒绝启动及数据保留。传入 `-BaselineServerPath <旧版 Server 程序>` 可演练 schema 4 前滚与从备份回退，基线程序的版本必须低于候选版本，两个程序的 SHA-256 必须不同。Docker 使用 `-DockerImage <镜像标签>`，报告的 `rid` 记录脚本宿主，`imagePlatform` 记录镜像平台。完整实测范围见[验证记录](../docs/验证记录.md)。
