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
