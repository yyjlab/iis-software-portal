# WFQ 内网软件中心

在内网浏览和下载软件，支持中文、拼音和拼音首字母搜索。管理员可在后台上传文件和新建目录。

## 本地运行

初次运行且本机还没有 `appsettings.json` 时，从 `appsettings.example.json` 复制创建。将 `SoftwareLibrary:RootPath` 改为实际的软件目录。需要后台时，填写本机配置里的管理员账号和密码。

安装 .NET 8 SDK 后，在项目根目录启动应用。

```powershell
dotnet run
```

在浏览器打开终端显示的地址。首页为 `/`，管理后台为 `/admin.html`。本机 `appsettings.json` 由 Git 忽略。

部署到 Windows Server 请看 [IIS 部署说明](DEPLOYMENT.md)。
