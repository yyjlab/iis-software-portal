# IIS 部署说明

## 发布

在装有 .NET 8 SDK 的机器上，从项目根目录发布应用。发布目录可按实际环境调整。

```powershell
dotnet publish -c Release -o E:\SoftwareShare-Publish
```

在服务器的发布目录中，保留已有的 `appsettings.json`，或在首次部署时从示例创建它。设置 `SoftwareLibrary:RootPath` 为实际的软件目录，默认是 `D:\share\soft`。使用管理后台时，填写 `Admin:Username` 和 `Admin:Password`。

## 配置 IIS

1. 在 Windows Server 上先安装 IIS，再安装 .NET 8 Hosting Bundle。
2. 将网站物理路径指向发布目录，例如 `E:\SoftwareShare-Publish`。按内网环境设置主机名，应用程序池设为「无托管代码」。
3. 给应用程序池身份授予发布目录的「读取和执行」权限和软件目录的「读取」权限。如需后台上传和新建文件夹，再为软件目录配置相应写入权限。

## 验证

在内网浏览器打开网站首页，确认能搜索并下载一个文件。使用后台时，打开 `/admin.html` 验证登录和上传。应用程序池回收后需要重新登录。

默认上传上限为 2 GB。调整上限时，同时核对 `SoftwareLibrary:MaxUploadSizeMB` 和 IIS 请求筛选的 `maxAllowedContentLength`。

## 内网临时文件柜

软件中心首页的 `/file.html` 是免登录的临时共享页：同一页传文件、粘贴文字、查看、下载和复制。只显示发到临时共享区的内容，不读取原软件库或 SFTPGo 来件。使用现有 IIS 网站地址，不需要新增端口，也不需要 `FileCabinet.HomepageUploadUrl`。

### 启用

发布到原 IIS 站点，保留原有 `appsettings.json`。在配置的最外层加入下面这一节。`Site` 表示跟随现有站点：只要能访问软件中心，就能免密使用文件柜。换办公网段无需修改文件柜配置；换服务器时按实际磁盘设置存储目录。

```json
"TemporaryCabinet": {
  "RootPath": "F:\\文件柜临时共享",
  "AccessMode": "Site"
}
```

将新目录放在网站、软件库和 SFTPGo 私有收件目录之外，不开放 SMB。所有能访问站点的访客都能下载未过期的共享内容；请只部署在内网或 VPN，不要把临时页面与 API 映射到公网。旧部署若保留 `AllowedNetworks` 白名单，仍按名单限制；切换到 `Site` 时移除名单，两种模式不要混用。未设置存储目录时不会开放。

在 IIS 服务器的管理员 PowerShell 中，用下面的命令创建**新目录**并授权给应用程序池和本地服务清理账号。请将 `SoftwareShare` 和目录路径替换为实际值。不会改动原有收件目录或软件库。

```powershell
$temporaryRoot = 'F:\文件柜临时共享'
New-Item -ItemType Directory -Path $temporaryRoot -Force -ErrorAction Stop | Out-Null
icacls.exe $temporaryRoot /grant 'IIS AppPool\SoftwareShare:(OI)(CI)M' '*S-1-5-19:(OI)(CI)M'
if ($LASTEXITCODE -ne 0) { throw '临时文件柜目录授权失败。' }
```

文件柜不设置固定的单文件或总容量上限。浏览器将大文件按 16 MiB 分块直写磁盘，不需要提高现有 IIS 的单请求上限；上传途中磁盘空间不足会停止。默认给磁盘留 1 GiB 空间，可通过 `TemporaryCabinet:DiskReserveMB` 修改。同时最多保留 200 个共享项或暂存上传。失败上传会尝试取消，遗留暂存数据在一天无活动后清理。关闭页面后不能恢复上传。

直接粘贴发送的文字最多 1 MiB（UTF-8），可填写选填标题。点击预览可展开全文、复制或下载原文；下载粘贴文本时按标题和识别到的格式命名。原样下载已上传的文本文件，并保留其原文件名。同等大小的 TXT、YAML、Markdown 和 JSON 文件支持同页预览，更大的文件仍可上传下载。格式可自动识别或手动指定，不转换正文，也不运行 Markdown 中的 HTML。

后台 `/admin.html` 的「内网临时共享」区可直接删除文件或文字，也可设置新内容保留时间（1–10080 分钟，默认 30）。设置保存在临时存储子目录中的 `settings.json`，不需要重启；修改不影响已发布内容。每项从成功发送起计时，到期或删除后旧地址失效；已经下载的副本不受影响。

### 到期清理

网站运行时会自动定期清理。为防止 IIS 空闲停掉进程后无人清理，建议在 Windows 任务计划程序里另建一个每分钟执行的清理任务。它只清理临时共享目录里程序创建的到期文件，不会操作正式软件库或私有来件。

在服务器管理员 PowerShell 中，先将 `$release` 改成此版本的实际 IIS 物理路径，再运行下方命令注册任务。本地服务账号须可读取发布目录；任务无需管理员权限。仅首次注册，已有同名任务时不要重复创建。

```powershell
$release = 'E:\SoftwareShare-Publish-TemporaryCabinet'
$dll = Join-Path $release 'SoftwareShare.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw '请先确认实际的 IIS 发布目录。' }
$action = New-ScheduledTaskAction -Execute 'C:\Program Files\dotnet\dotnet.exe' -Argument ('"' + $dll + '" --cleanup-temporary-cabinet') -WorkingDirectory $release
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-19' -LogonType ServiceAccount -RunLevel Limited
Register-ScheduledTask -TaskName 'WFQ-TemporaryCabinet-Cleanup' -Action $action -Trigger $trigger -Principal $principal
```

从内网电脑用无痕窗口打开 `/file.html`，发送一个文件和一段文字，确认能在同页下载或复制。到期后验证列表移除、原下载地址返回 404、文件从临时存储清除。服务器停止运行时不能删除磁盘文件，恢复运行后的下一次清理会补删。

## 内网加密柜

加密柜入口为 `/vault.html`。只有 HTTPS 下的内网客户端可使用，不要将该入口或加密柜 API 经公网代理转发到 IIS。外部专属收件继续用原 SFTPGo 入口。

1. 在现有发布目录的配置中设置 `EncryptedCabinet:Enabled` 为 `true`。如果已有 `TemporaryCabinet:RootPath`，留空 `EncryptedCabinet:RootPath` 即可；否则填 IIS 服务器上的独立本地目录。程序创建 `wfq-encrypted-v1` 子目录，不使用软件库或普通文件柜的数据目录。
2. 只给该站点的应用池账号和受信任的管理员访问加密柜存储目录。文件和索引使用 ASP.NET Core Data Protection 加密落盘，密钥在加密柜存储的 `keys` 子目录，Windows 下由本机 DPAPI 保护。不要移动或清空密钥目录；此版本只支持单站点工作进程共享此存储。
3. 打开现有站点的 HTTPS 地址，在「管理后台 → 加密柜」设置保留时间。默认 30 分钟，从发送完成算起，修改只影响新发送。到期后立即拒绝取件和新下载，站点运行期间每 30 秒清理一次。若要求无人访问时也按时清理，需使该 IIS 应用常驻（应用池不因空闲停止，站点启用应用预加载）；否则应用停止期间不会删除磁盘文件，恢复运行后补清理。

默认按直连客户端地址接受私有网段和本机，不信任请求自行提供的转发地址。有更严格的范围时，设置 `EncryptedCabinet:AllowedNetworks` 为允许的 CIDR 数组。仅本机测试可以临时设置 `EncryptedCabinet:AllowLoopbackHttp`，生产保持关闭。文件按 4 MiB 分块，不设固定单文件上限；每次最多 32 个文件，文字最多 1 MiB。

验证时用普通窗口发送一个文件和一段文字，再用无痕窗口打开同一页面。无痕窗口左边不应看到普通窗口的发送记录；右边填对三位码后才显示文件名和下载。把下载地址直接复制到另一无痕会话时，应拒绝下载。三位码只有 1000 种，限速不能让它成为高强度认证；本功能不是端到端加密，也不适用于公网或高敏感资料。

## SFTPGo 私有收件

文件柜只通过现有软件管理后台管理；投递使用 SFTPGo 入口。默认只接受 HTTPS 投递链接，可为隔离的公司内网显式启用 HTTP。直连 SFTPGo 时，上传流量不经过 IIS，不使用原软件库的目录、上传接口或大小限制。

### 准备 SFTPGo

1. 在接收电脑或专用 Windows 文件服务器（非域控）上，按 [SFTPGo Windows 安装说明](https://github.com/sftpgo/docs/blob/main/docs/installation.md#windows) 部署带安全更新的 [正式版](https://github.com/drakkan/sftpgo/releases)。不需要安装 Go SDK。本项目对接 2.7 系列。
2. 创建专用收件用户，例如 `cabinet`。本地文件系统的主目录设为 `D:\文件柜`，授予 `list`、`download`、`upload`、`create_dirs`。若要从 IIS 后台删除已收文件，在该收件目录权限里额外勾选 `delete_files`，不授予 `delete_dirs`、通用 `delete` 或覆盖权限。启用该用户的 API 密钥登录和无密码分享，并创建一把 **User** 范围、明确绑定到 `cabinet` 的 API 密钥，不要用管理员密钥。
3. 给 SFTPGo 服务账号仅授予收件目录及必要服务目录的权限，不在收件根目录下创建指向外部的目录联接或符号链接。把 `common.upload_mode` 设为 `1`，成功后再以正式文件名落盘；另外按剩余磁盘和业务需要设置该用户的总容量、文件数与 HTTP 单文件上限（`httpd.max_upload_file_size`）。
4. 公网只放行收件所需路径：`GET /web/client/pubshares/{id}/upload`、`POST /web/client/pubshares/{id}/{name}` 和 `GET /static/…`；如需要，用代理配置中的实际前缀替换示例。公网入口启用有效的 HTTPS 证书，不暴露 IIS 管理后台、SFTPGo WebAdmin、REST API、登录页或其他协议。SFTPGo WebClient 必须在收件入口所在的绑定上启用。内网 API 用独立监听或网关访问控制，只允许 IIS 所在主机连接。

两个目录是独立的：文件柜里的 `/` 是专用用户的 SFTPGo 主目录，不是 IIS 服务器的磁盘根。如果 SFTPGo 就运行在收件电脑上，文件直接写入这台电脑的 `D:\文件柜`，机器需保持在线。如果 SFTPGo 在另一台服务器，文件默认落在那台服务器；要落到收件电脑，请从管理页下载到 D 盘，或由运维另行配置只在内网可访问的 SMB 收件目录及服务账号权限。不要对公网开放 SMB。

### 配置 IIS 应用

将 [示例配置](appsettings.example.json) 的 `FileCabinet` 节复制到 IIS 发布目录原有的 `appsettings.json`，或通过对应的 `FileCabinet__ApiBaseUrl`、`FileCabinet__PublicBaseUrl`、`FileCabinet__ApiKey` 环境变量配置。不要把密钥提交到 Git。

| 配置项 | 值 |
| --- | --- |
| `ApiBaseUrl` | IIS 可访问的 SFTPGo API 主机，例如 `https://file-api.example.com`。填服务基地址，不加 `/api/v2`。仅回环地址允许 HTTP。 |
| `PublicBaseUrl` | 投递人实际可访问的 SFTPGo 服务基地址，不加分享路径。若 SFTPGo 配置了 `httpd.web_root`，这里包含同样的前缀。 |
| `AllowHttpUpload` | 默认 `false`。只有隔离内网投递使用 HTTP 时设为 `true`；此项不会允许非回环的 HTTP API 地址。 |
| `ApiKey` | 专用收件用户的密钥，不是该用户密码，也不会发送到浏览器。 |

登录 `/admin.html` 后，可在同页的「外部专属收件」查看或删除单个已收文件、新建和撤回链接。删除文件需要确认，不会删除目录，也不会撤回链接；合作方的链接仍只允许投递。旧的管理页书签 `/file-cabinet.html` 会跳到该区域。公网代理日志避免记录完整链接地址。

### 同机内网 HTTP

如果 IIS 和 SFTPGo 装在同一台 Windows 主机，保留原软件中心域名和 80 端口。将 SFTPGo 原有 8080 绑定限定在 `127.0.0.1`，供 IIS 调用 API 和本机 WebAdmin 使用；另外配置一个只在内网监听的 8081 绑定，启用 WebClient，关闭 WebAdmin、REST API 和 OpenAPI 页面。只允许办公网访问 8081，不做公网端口映射；检查安装器创建的放行规则，不要保留不必要的全网放行。

在 `C:\ProgramData\SFTPGo\env.d` 中新建 `10-intranet-upload.env`。把下面的 `192.0.2.10` 换成 SFTPGo 主机的内网 IP。此配置适用于默认只有一个 8080 绑定的安装；保存后只重启 SFTPGo 服务，不重启 IIS。

```dotenv
SFTPGO_HTTPD__BINDINGS__0__ADDRESS=127.0.0.1
SFTPGO_HTTPD__BINDINGS__1__ADDRESS=192.0.2.10
SFTPGO_HTTPD__BINDINGS__1__PORT=8081
SFTPGO_HTTPD__BINDINGS__1__ENABLE_WEB_ADMIN=false
SFTPGO_HTTPD__BINDINGS__1__ENABLE_WEB_CLIENT=true
SFTPGO_HTTPD__BINDINGS__1__ENABLE_REST_API=false
SFTPGO_HTTPD__BINDINGS__1__ENABLE_HTTPS=false
SFTPGO_HTTPD__BINDINGS__1__RENDER_OPENAPI=false
```

先确认本机 8080 的 WebAdmin 能打开，再从办公网确认 8081 可达且不能打开 `/web/admin` 或 REST API。启用前核对防火墙范围。

在 IIS 应用的 `FileCabinet` 配置中，`ApiBaseUrl` 填 `http://127.0.0.1:8080`，`PublicBaseUrl` 填原域名加 8081，例如 `http://share.example.com:8081`，`AllowHttpUpload` 设为 `true`。生效后在管理后台的「外部专属收件」生成链接。HTTP 不加密，不用于公网或传输敏感文件。

### 验证收件

1. 登录软件管理后台，在「外部专属收件」新建或打开一个子目录，选为保存目录；填写收件名称、有效期和投递上限，再生成链接。
2. 从投递人的网络，用浏览器无痕窗口打开链接。公网应确认 HTTPS 有效；不论是否采用内网 HTTP，均需验证无需登录、可以拖入文件、可看到进度和结果，且不能浏览或下载已有文件。
3. 刷新后台文件列表，核对文件名、大小和实际落盘目录；如需核对内容，从后台下载并与原文件比对。再尝试投递同名文件，确认不能覆盖。
4. 撤回链接后在无痕窗口重开，确认不能再发起投递，且之前已收的文件还在。到期或撤回不等于清理文件，也不保证中断已经开始的传输。

公网接入和大文件上限需在实际网络验收。测试大文件时，同时检查代理和 SFTPGo 的单文件大小限制、超时、限速、磁盘余量，并确保代理不把整个上传请求缓冲到另一块磁盘。
