# WFQ 内网软件中心

给公司内网用的软件分发和临时共享站点。用浏览器就能搜索软件、下载安装包，或临时传文件、发文字。

## 怎么用

| 入口 | 用途 |
| --- | --- |
| 首页 `/` | 按名称、中文、拼音或拼音首字母搜索并下载软件。 |
| 文件柜 `/file.html` | 从首页右上角进入，内网免登录。可以拖放文件、粘贴文字、预览、复制或下载。 |
| 加密柜 `/vault.html` | 受信任内网内免登录。左侧发送文件或文字，右侧输入三位口令自动取件。发送记录只跟随当前浏览器的 Cookie。 |
| 管理后台 `/admin.html` | 登录后上传软件，管理临时共享、加密柜和外部专属收件。 |

普通文件柜可以按文件名或文本标题搜索；加密柜可以搜索自己的发送记录，以及本次解锁后收到的文件。勾选 2–20 项即可批量下载 ZIP。ZIP 边读取边发送，不在服务器生成临时压缩包；软件库和外部专属收件不提供此功能。

文件柜的内容默认保留 **30 分钟**。管理员可在「内网临时共享」中调整为 1–10080 分钟，修改只对新内容生效。内容到期后不再提供访问，后台会清理磁盘文件。

直接粘贴文字最多 1 MiB（UTF-8），标题选填。支持 TXT、YAML、Markdown 和 JSON 的预览、展开全文及原文下载。粘贴时可以自动识别或手选格式；格式只影响预览和下载后缀，不会转换正文。

内网文件柜和**外部专属收件**是两套功能。前者让能访问站点的同事共享内容；后者需要配置 SFTPGo，由管理员生成限时只写链接，对方无需登录，但不能浏览其他来件。

加密柜默认关闭，启用方法见下方的[加密柜部署与排障](#加密柜部署与排障)。保留时长在后台「加密柜」单独设置，默认 30 分钟，仅对新发送生效。三位码只是短时取件码，不是加密密钥，也不能作为公网或高敏感资料的唯一保护。

## 本地运行

项目使用原生 HTML、CSS、JavaScript 和 ASP.NET Core。安装 .NET 8 SDK 后，在项目根目录按下面步骤启动：

1. 首次运行时，从 [示例配置](appsettings.example.json) 复制一份 `appsettings.json`，把 `SoftwareLibrary:RootPath` 改为本机软件目录。需要管理后台时，填写本地管理员账号和密码。
2. 若要试用文件柜，设置 `TemporaryCabinet:RootPath` 为独立的本地目录，并使用示例里的 `AccessMode: Site`。不要指向程序目录或软件库。
3. 启动应用，再打开终端显示的地址。

```powershell
dotnet run
```

## 部署到 IIS

服务器先装 IIS 和 .NET 8 Hosting Bundle，再把网站物理路径指向发布目录。发布、文件权限、到期清理和 SFTPGo 配置见 [IIS 部署说明](DEPLOYMENT.md)。升级时保留服务器自己的 `appsettings.json`，不要用示例配置覆盖。

免登录的文件柜只用于内网或 VPN，**不要直接开放到公网**。生产配置、密码、API 密钥和发布产物不提交到 Git。

## 加密柜部署与排障

加密柜使用现有 IIS 站点的 **HTTPS**，访问地址为 `https://<软件中心域名>/vault.html`；不需要新建网站，也不需要 SFTPGo。`/file.html` 是普通文件柜，`FileCabinet` 配置对应后台的外部专属收件，两者都不是加密柜。先配置 HTTPS，再启用加密柜，最后从办公电脑测试。

### 发布和 HTTPS 绑定

1. 在 IIS 管理器中打开原站点的「基本设置」，确认**物理路径**指向新版发布目录。保留服务器原有的 `appsettings.json`，不要只复制源码，也不要用示例覆盖现网配置。新版的文件柜和加密柜顶部都有「WFQ 软件中心」「文件柜」「加密柜」三个切换入口；仍只看到「返回软件中心」时，先核对 IIS 实际提供的是哪份 `wwwroot/file.html`，再强制刷新。
2. 保留原来的 `http :80`。在站点右侧「绑定」点「添加」，新增 `https :443`，填写软件中心的域名，选择该域名对应的**网站证书**。现有绑定的类型不能在「编辑」里切换；把 `http` 的端口改为 `443` 不会启用 HTTPS。也不需要在整个站点上勾「要求 SSL」来阻断原有 HTTP 入口。[微软：在 IIS 上添加 HTTPS 绑定](https://learn.microsoft.com/en-us/iis/manage/configuring-security/how-to-set-up-ssl-on-iis)
3. 网站证书要有**服务器身份验证**用途，且客户端信任签发链。证书的备用名称（SAN）选 `DNS` 并填实际访问的域名，不填 IIS 的 IP。证书列表里显示的名称不一定等于 SAN；CA 自己的根证书、仅覆盖域控主机名的证书，都不能拿来给另一个网站域名使用。

### 用内网 CA 申请或换发证书

1. 在 IIS 主机的「证书（本地计算机）→ 个人 → 证书」右键「所有任务 → 申请新证书」，使用「Active Directory 注册策略」，选「Web 服务器」或专用模板。若提示需要更多信息，公用名和 SAN 的 DNS 值都填软件中心域名，分别点「添加」，再注册。
2. 模板不在列表或显示不可用时，先勾「显示所有模板」看具体提示。确认签发 CA 已**发布**该模板；「证书模板 → 管理」里看到模板，不等于已经在当前 CA 的发证列表里。如果提示无权限，模板「安全」中检查的是 **IIS 主机的计算机账号**（例如 `DC01$`），需要「读取」和「注册」；登录的管理员组有权限不代表计算机账号也有。添加账号时，把「位置」切到 AD 域，在「对象类型」勾选「计算机」，再输入主机名检查名称。不要给普通域用户开放注册，也不需要为手动申请勾「自动注册」。[微软：申请证书及权限要求](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/request-renew-certificates-certificates-mmc)
3. 如果浏览器拒绝证书，先在证书「详细信息」查**证书签名算法**。`SHA‑256 指纹`用于识别证书，不能证明签名算法是 SHA‑256。实测 Windows 的 TLS 校验可以通过，但 Chrome 和 Edge 仍拒绝 `sha1RSA` 的网站证书。应先换成受信任的 SHA‑256 网站证书，不要绕过浏览器警告。[Chromium：SHA‑1 证书弃用](https://new.chromium.org/Home/chromium-security/education/tls/sha-1/)

如果只能用现有 AD CS 签发，先在**签发 CA 主机**只读确认提供程序和算法：

```powershell
certutil -getreg 'CA\CSP'
```

**仅当**提供程序为 `Microsoft Software Key Storage Provider`（`ProviderType = 0`）且 `CNGHashAlgorithm = SHA1` 时，按这一路径调整。变更会影响之后签发的所有证书和新发布的吊销列表（CRL），不是单站点改动；先备份 CA 并确认变更窗口，再在 CA 主机的管理员 PowerShell 执行。**先写入，再重启 `CertSvc`**，顺序反了，新申请的证书仍可能用旧算法。不需要重启域控，也不需要为了这张网站证书先续订根证书。[微软：修改 CA 的 CNG 签名算法](https://techcommunity.microsoft.com/blog/coreinfrastructureandsecurityblog/sha-1-deprecation-and-changing-the-root-ca8217s-hash-algorithm/257798)

```powershell
certutil -setreg 'CA\CSP\CNGHashAlgorithm' SHA256
if ($LASTEXITCODE -ne 0) { throw 'CA 签名算法写入失败，未重启证书服务。' }
Restart-Service -Name CertSvc -ErrorAction Stop -PassThru
```

证书服务恢复运行后，申请一张**新**证书。用签发时间或指纹区分同名的新旧证书，确认新证书签名是 `sha256RSA`，再替换 IIS 的 `https :443` 绑定。旧证书的算法和有效期不会自动改变。

需要半年有效期时，在「证书颁发机构 → 证书模板 → 管理」中复制「Web 服务器」模板。在副本的「常规」将**有效期设为 6 个月**，续订期可设为 4 周；保留服务器身份验证用途，限制到指定的服务器账号。然后回「证书颁发机构 → 证书模板 → 新建 → 要颁发的证书模板」发布副本。重开本地计算机的申请向导，用新模板签发并检查实际有效期，再替换绑定。不要为了这个站点改全域 CA 的默认有效期；以后续签也要确认 IIS 已绑定新证书。[微软：创建并发布证书模板](https://learn.microsoft.com/en-us/windows-server/identity/ad-cs/manage-certificate-templates)

### 启用和放行办公网

创建一个独立本地目录，例如 `F:\加密柜`，给当前 IIS 应用池身份授予该目录的「修改」权限。程序会创建 `wfq-encrypted-v1` 子目录；不需要开启 SMB 共享。不要指向站点发布目录或软件库，也不要删除加密柜的 `keys` 子目录。详见[数据目录与清理](DEPLOYMENT.md#内网加密柜)。

在 IIS **当前物理路径**下，修改和 `SoftwareShare.dll` 同级的 `appsettings.json`。把以下外层 `{}` 内的 `EncryptedCabinet` 节合并到现有配置中，其他节全部保留。不要追加到最后一个 `}` 外，不要重复 `AllowedHosts`；添加 `AllowedNetworks` 时，`DiskReserveMB` 后面要有逗号。示例网段 `192.0.2.0/24` 只是占位符，必须换成确认受控的办公网段。

```json
{
  "EncryptedCabinet": {
    "Enabled": true,
    "RootPath": "F:\\加密柜",
    "DiskReserveMB": 1024,
    "AllowedNetworks": ["192.0.2.0/24"]
  }
}
```

- `DiskReserveMB` 是磁盘预留空间，不是单文件大小上限。
- 不设 `AllowedNetworks` 或传空数组时，程序按实际连接来源允许标准私有网段和本机。**`172.168.x.x` 不是标准私有地址**；RFC 1918 的 `172` 段只有 `172.16.0.0/12`。办公网若使用非标准地址，核实实际掩码和访问边界后显式填写对应网段；只验一台电脑时可用该电脑的 `/32`。[RFC 1918 私有网段](https://www.rfc-editor.org/rfc/rfc1918.html#section-3)
- 自定义名单会**替代**默认网段，不是追加；不要填 IIS 自己的地址当客户端地址。`0.0.0.0/0` 和 `::/0` 不受支持，`AllowedHosts: "*"` 也不是客户端白名单。加密柜页面和接口只放在受控内网或 VPN，不经公网代理对外开放。
- 保存后，在合适时段只回收该站点的应用程序池，让应用重新读取配置。直接从办公电脑打开 **`https://<软件中心域名>/vault.html`**；从 HTTP 首页点相对链接仍会走 HTTP。`FileCabinet.AllowHttpUpload` 只管 SFTPGo 外部收件，不能给加密柜开启 HTTP。

### 验证与常见报错

确认客户端没有证书警告、左侧自动出现三位发送口令。用普通窗口发送一段测试文字和一个小文件，再用无痕窗口打开同一 HTTPS 地址输入口令。无痕窗口不应看到发件人的发送记录；输入正确口令后才应看到并下载内容。最后在「管理后台 → 加密柜」检查保留时间设置；默认 30 分钟，修改只影响之后发送的内容。

| 现象 | 先查什么 |
| --- | --- |
| Chrome 或 Edge 显示 `NET::ERR_CERT_INVALID` | 页面还没加载，先看浏览器收到的证书是否与 IIS 绑定一致，再看 SAN、签名算法、有效期和签发链。Windows TLS 检查通过也不代表浏览器会接受 SHA‑1 签名。 |
| 「加密柜仅限受信任的内网使用」或初始化返回 `403` | 刷新后在 IIS「日志」对应目录的 `W3SVC<站点ID>` 最新日志里，找 `POST /api/encrypted-cabinet/session`。按 `#Fields:` 找 `c-ip`（实际客户端地址），与 `AllowedNetworks` 比对。`GET /vault.html` 的 `304` 只是页面缓存，不代表接口放行。[微软：IIS 日志字段](https://learn.microsoft.com/en-us/iis/manage/provisioning-and-managing-iis/configure-logging-in-iis#select-w3c-fields-to-log) |
| 「加密柜需要通过 HTTPS 访问」 | 确认浏览器地址实际是 `https://`，以及 HTTPS 绑定类型不是 `http :443`。 |
| 「加密柜未启用」 | 核对实际发布目录的 `appsettings.json` 是否是合法 JSON、`Enabled` 是否为 `true`、`RootPath` 是否是有效本地路径，以及网段配置是否为合法 CIDR。 |
| 「暂时无法访问加密柜存储」 | 核对 IIS 应用池的目录权限、存储目录可用性，以及是否有另一个站点进程占用同一加密柜目录。 |

## 打不开时先查什么

- **服务器能开、办公电脑打不开：**先检查办公电脑是否能解析到 IIS 地址，以及是否走了代理。使用 Clash 等代理时，确认内网域名走公司 DNS 和直连。
- **首页能开，文件柜提示未启用：**检查发布目录里的 `TemporaryCabinet` 配置，以及 IIS 应用池能否访问临时存储目录。
- **后台外部专属收件提示未配置：**检查 `FileCabinet` 的 SFTPGo 地址和用户 API 密钥。SFTPGo 的 WebAdmin 管理员与 `Users` 下的收件用户是两类账号；API 密钥要绑定实际存在的收件用户。浏览器登录用密码，不要把密码填到 `Public keys`。[SFTPGo 配置步骤](DEPLOYMENT.md#sftpgo-私有收件)

仓库内的 [appsettings.example.json](appsettings.example.json) 可复制成 `appsettings.json` 用于首次部署，生产实例的实际配置不提交。截图和日志中也要遮住密码、API 密钥和有效收件链接；已经泄露且仍有效的凭据应及时更换，旧收件链接应撤回。
