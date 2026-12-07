using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using TinyPinyin;

var cleanupOnly = args is ["--cleanup-temporary-cabinet"];
var builder = WebApplication.CreateBuilder(cleanupOnly ? [] : args);
var root = Path.GetFullPath(builder.Configuration["SoftwareLibrary:RootPath"] ?? @"D:\share\soft");
var resultLimit = builder.Configuration.GetValue("SoftwareLibrary:SearchResultLimit", 100);
var maxUploadMb = builder.Configuration.GetValue("SoftwareLibrary:MaxUploadSizeMB", 2048L);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = maxUploadMb * 1024 * 1024);
builder.Services.AddFileCabinet(builder.Configuration);
builder.Services.AddSingleton(sp => new TemporaryCabinet(builder.Configuration,
    builder.Environment.ContentRootPath, root, sp.GetRequiredService<ILogger<TemporaryCabinet>>()));
builder.Services.AddHostedService<TemporaryCabinet.Cleaner>();
builder.Services.AddSingleton(sp => new EncryptedCabinet(builder.Configuration,
    builder.Environment.ContentRootPath, root, sp.GetRequiredService<ILogger<EncryptedCabinet>>()));
builder.Services.AddHostedService<EncryptedCabinet.Cleaner>();

var app = builder.Build();
if (cleanupOnly)
{
    var cabinet = app.Services.GetRequiredService<TemporaryCabinet>();
    Environment.ExitCode = !cabinet.Enabled ? 2 : cabinet.Sweep() ? 0 : 1;
    return;
}
var mime = new FileExtensionContentTypeProvider();
var sessions = new ConcurrentDictionary<string, DateTimeOffset>();

app.UseDefaultFiles();
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/file-cabinet.html", StringComparison.OrdinalIgnoreCase))
        context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
    if (context.Request.Path.Equals("/vault.html", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }
    await next(context);
});
app.UseStaticFiles();

app.MapGet("/api/browse", (string? path) =>
{
    var directory = SafePath(path);
    if (directory is null || !Directory.Exists(directory)) return Results.NotFound(new { message = "目录不存在" });
    try
    {
        var items = Directory.EnumerateFileSystemEntries(directory)
            .Select(ToItem)
            .OrderByDescending(x => x.IsDirectory)
            .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase);
        return Results.Ok(new { path = Relative(directory), items });
    }
    catch (UnauthorizedAccessException) { return Results.Problem("没有权限读取该目录", statusCode: 403); }
});

app.MapGet("/api/search", (string? q) =>
{
    q = (q ?? "").Trim();
    if (q.Length == 0) return Results.Ok(Array.Empty<object>());
    if (!Directory.Exists(root)) return Results.Ok(Array.Empty<object>());
    var key = Normalize(q);
    var results = new List<object>();
    try
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(entry);
            var fullPinyin = Normalize(PinyinHelper.GetPinyin(name, ""));
            var initials = Normalize(GetPinyinInitials(name));
            if (!Normalize(name).Contains(key) && !fullPinyin.Contains(key) && !initials.Contains(key)) continue;
            results.Add(ToItem(entry));
            if (results.Count >= resultLimit) break;
        }
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    return Results.Ok(results);
});

app.MapGet("/api/download", (string? path) =>
{
    var file = SafePath(path);
    if (file is null || !File.Exists(file)) return Results.NotFound();
    mime.TryGetContentType(file, out var contentType);
    return Results.File(file, contentType ?? "application/octet-stream", Path.GetFileName(file), enableRangeProcessing: true);
});

app.MapPost("/api/admin/login", (LoginRequest login, HttpResponse response) =>
{
    var expectedUser = builder.Configuration["Admin:Username"] ?? "";
    var expectedPassword = builder.Configuration["Admin:Password"] ?? "";
    if (string.IsNullOrWhiteSpace(expectedUser) || string.IsNullOrWhiteSpace(expectedPassword) ||
        string.IsNullOrWhiteSpace(login.Username) || string.IsNullOrWhiteSpace(login.Password) ||
        !FixedEquals(login.Username, expectedUser) || !FixedEquals(login.Password, expectedPassword))
        return Results.Unauthorized();
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    sessions[token] = DateTimeOffset.UtcNow.AddHours(8);
    // Cookies are shared across ports on the same host; keep the session off SFTPGo upload requests.
    response.Cookies.Delete("soft_admin", new CookieOptions { Path = "/" });
    response.Cookies.Append("soft_admin", token, new CookieOptions
    {
        Path = "/api/admin", HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = TimeSpan.FromHours(8)
    });
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/admin/upload", async (HttpRequest request, string? path) =>
{
    if (!IsAdmin(request)) return Results.Unauthorized();
    var directory = SafePath(path);
    if (directory is null || !Directory.Exists(directory)) return Results.BadRequest(new { message = "目标目录不存在" });
    var form = await request.ReadFormAsync();
    foreach (var file in form.Files)
    {
        var name = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(name)) continue;
        var target = Path.Combine(directory, name);
        if (System.IO.File.Exists(target)) return Results.Conflict(new { message = $"文件已存在：{name}" });
        await using var stream = new FileStream(target, FileMode.CreateNew);
        await file.CopyToAsync(stream);
    }
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/admin/folder", (HttpRequest request, FolderRequest data) =>
{
    if (!IsAdmin(request)) return Results.Unauthorized();
    var parent = SafePath(data.Path);
    var name = Path.GetFileName(data.Name.Trim());
    if (parent is null || name.Length == 0 || name is "." or "..") return Results.BadRequest();
    Directory.CreateDirectory(Path.Combine(parent, name));
    return Results.Ok(new { ok = true });
});

app.MapFileCabinet(IsAdmin);
TemporaryCabinet.Map(app, IsAdmin);
EncryptedCabinet.Map(app, IsAdmin);
app.MapFallbackToFile("index.html");
app.Run();

string? SafePath(string? relative)
{
    relative = Uri.UnescapeDataString(relative ?? "").Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
    var candidate = Path.GetFullPath(Path.Combine(root, relative));
    return candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
           candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? candidate : null;
}

string Relative(string full) => Path.GetRelativePath(root, full).Replace('\\', '/') is "." ? "" : Path.GetRelativePath(root, full).Replace('\\', '/');
FileItem ToItem(string entry)
{
    var isDir = Directory.Exists(entry);
    var info = isDir ? (FileSystemInfo)new DirectoryInfo(entry) : new FileInfo(entry);
    return new FileItem(
        info.Name,
        Relative(entry),
        isDir,
        isDir ? null : ((FileInfo)info).Length,
        info.LastWriteTimeUtc);
}
string Normalize(string value) => value.ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
string GetPinyinInitials(string value) => string.Concat(value.Select(c =>
{
    var pinyin = PinyinHelper.GetPinyin(c);
    return pinyin.Length > 0 ? pinyin[0] : c;
}));
bool FixedEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
bool IsAdmin(HttpRequest request)
{
    if (!request.Cookies.TryGetValue("soft_admin", out var token)) return false;
    return sessions.TryGetValue(token, out var expires) && expires > DateTimeOffset.UtcNow;
}

record LoginRequest(string Username, string Password);
record FolderRequest(string Path, string Name);
record FileItem(string Name, string Path, bool IsDirectory, long? Size, DateTime Modified);
