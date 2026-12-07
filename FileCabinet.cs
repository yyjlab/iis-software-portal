using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Net.Http.Headers;

internal static class FileCabinet
{
    private const string ClientName = "SftpGoFileCabinet";
    private const int WriteOnly = 2;
    private const int PageSize = 100;
    private const uint DirectoryMode = 0x80000000;
    private const uint NonRegularMode = 0x8f280000; // Go io/fs ModeType bits in the SFTPGo API.
    private const string Shares = "api/v2/user/shares";
    private const string Directories = "api/v2/user/dirs";
    private const string Files = "api/v2/user/files";
    private const string PublicShares = "web/client/pubshares/";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static void AddFileCabinet(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("FileCabinet");
        services.AddSingleton(new Settings(
            BaseAddress(section["ApiBaseUrl"]),
            BaseAddress(section["PublicBaseUrl"]),
            section["ApiKey"]?.Trim(),
            section.GetValue("AllowHttpUpload", false)));
        services.AddHttpClient(ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        })
        // Internal API calls can contain access links. Do not log their request URLs.
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        });
    }

    public static void MapFileCabinet(this WebApplication app, Func<HttpRequest, bool> isAdmin)
    {
        var api = app.MapGroup("/api/admin/file-cabinet");
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!isAdmin(http.Request)) return Results.Unauthorized();
            if (HttpMethods.IsPost(http.Request.Method) && http.Request.Headers["X-WFQ-File-Cabinet"] != "1")
                return Fail("请求来源无效。", 403);

            var settings = http.RequestServices.GetRequiredService<Settings>();
            if (!settings.IsReady)
                return Fail("文件柜未配置，请按部署说明设置 SFTPGo 地址和用户 API 密钥。", 503);

            try
            {
                return await next(context);
            }
            catch (UpstreamError error)
            {
                app.Logger.LogWarning("SFTPGo FileCabinet request returned HTTP {StatusCode}", (int)error.Status);
                return error.Status switch
                {
                    HttpStatusCode.NotFound => Fail("文件、目录或链接不存在。", 404),
                    HttpStatusCode.Conflict => Fail("同名文件或目录已存在。", 409),
                    HttpStatusCode.TooManyRequests => Fail("操作过于频繁，请稍后重试。", 429),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        Fail("SFTPGo 拒绝了操作，请检查文件柜账号的密钥和权限。", 502),
                    HttpStatusCode.BadRequest => Fail("SFTPGo 拒绝了参数，请检查目录和链接有效期。", 400),
                    _ => Fail("SFTPGo 暂时不可用。", 502)
                };
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                if (http.Response.HasStarted)
                {
                    http.Abort();
                    return Results.Empty;
                }
                if (http.RequestAborted.IsCancellationRequested) return Results.Empty;
                app.Logger.LogWarning("SFTPGo FileCabinet transfer failed ({ErrorType})", error.GetType().Name);
                return Fail("无法连接 SFTPGo 或读取响应，请检查服务状态。", 502);
            }
        });

        api.MapGet("/items", ListItems);
        api.MapPost("/items/delete", DeleteFile);
        api.MapPost("/folders", MakeFolder);
        api.MapGet("/links", ListLinks);
        api.MapPost("/links", CreateLink);
        api.MapPost("/links/revoke", RevokeLink);
        api.MapGet("/download", Download);
    }

    private static async Task<IResult> ListItems(IHttpClientFactory factory, Settings settings, string? path, CancellationToken ct)
    {
        path ??= "/";
        if (!ValidPath(path)) return Fail("目录无效。");
        using var client = factory.CreateClient(ClientName);
        using var response = await Send(client, settings, HttpMethod.Get, WithPath(Directories, path), ct);
        var entries = await Read<DirEntry[]>(response, ct);
        var items = entries
            .Where(e => ValidName(e.Name) && (e.Mode & NonRegularMode) is 0 or DirectoryMode)
            .Select(e => new
            {
                e.Name, path = JoinPath(path, e.Name), isDirectory = (e.Mode & DirectoryMode) != 0,
                e.Size, modifiedAt = e.LastModified
            })
            .OrderByDescending(e => e.isDirectory)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase);
        return Results.Ok(new { path, items });
    }

    private static async Task<IResult> MakeFolder(IHttpClientFactory factory, Settings settings, NewFolder data, CancellationToken ct)
    {
        if (!ValidPath(data.Path) || !ValidName(data.Name)) return Fail("目录或文件夹名称无效。");
        var path = JoinPath(data.Path, data.Name);
        if (!ValidPath(path)) return Fail("目录路径过长。");
        using var client = factory.CreateClient(ClientName);
        using var response = await Send(client, settings, HttpMethod.Post, WithPath(Directories, path), ct);
        return Results.Ok(new { path });
    }

    private static async Task<IResult> DeleteFile(IHttpClientFactory factory, Settings settings, DeleteRequest data, CancellationToken ct)
    {
        var path = data.Path;
        if (!ValidPath(path) || path == "/" || data.ModifiedAt is null || data.Size < 0)
            return Fail("删除的文件无效。");

        var separator = path.LastIndexOf('/');
        var parent = separator == 0 ? "/" : path[..separator];
        var name = path[(separator + 1)..];
        using var client = factory.CreateClient(ClientName);
        using var listing = await Send(client, settings, HttpMethod.Get, WithPath(Directories, parent), ct);
        var entries = await Read<DirEntry[]>(listing, ct);
        var file = entries.FirstOrDefault(e => e.Name == name);
        if (file is null || (file.Mode & NonRegularMode) != 0)
            return Fail("文件不存在，或不是可删除的普通文件。", 404);
        if (file.Size != data.Size || file.LastModified != data.ModifiedAt)
            return Fail("文件已变化，请刷新列表后再确认删除。", 409);

        // The directory API is recursive. Only use SFTPGo's single-file endpoint.
        try
        {
            using var response = await Send(client, settings, HttpMethod.Delete, WithPath(Files, path), ct);
        }
        catch (UpstreamError error) when (error.Status == HttpStatusCode.Forbidden)
        {
            return Fail("SFTPGo 拒绝删除，请检查专用收件账号的 delete_files 和目录权限。", 403);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ListLinks(IHttpClientFactory factory, Settings settings, int? offset, CancellationToken ct)
    {
        var start = offset ?? 0;
        if (start < 0 || start > int.MaxValue - PageSize) return Fail("分页参数无效。");
        using var client = factory.CreateClient(ClientName);
        using var response = await Send(client, settings, HttpMethod.Get,
            $"{Shares}?order=DESC&limit={PageSize}&offset={start}", ct);
        var shares = await Read<Share[]>(response, ct);
        return Results.Ok(new
        {
            items = shares.Where(IsUploadLink).Select(s => ToLink(s, settings)),
            nextOffset = shares.Length == PageSize ? (int?)(start + PageSize) : null
        });
    }

    private static async Task<IResult> CreateLink(IHttpClientFactory factory, Settings settings, NewLink data, CancellationToken ct)
    {
        var name = data.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 80 || name.Any(char.IsControl))
            return Fail("请输入不超过 80 字的收件名称。");
        if (!ValidPath(data.Path)) return Fail("保存目录无效。");
        if (data.ValidHours is < 1 or > 720 || data.MaxFiles is < 1 or > 10000)
            return Fail("有效期须为 1–720 小时，投递次数须为 1–10000。");

        using var client = factory.CreateClient(ClientName);
        using var check = await Send(client, settings, HttpMethod.Get, WithPath(Directories, data.Path), ct);
        var share = new Share("", name, WriteOnly, [data.Path],
            DateTimeOffset.UtcNow.AddHours(data.ValidHours).ToUnixTimeMilliseconds(), data.MaxFiles, 0);
        using var response = await Send(client, settings, HttpMethod.Post, Shares, ct, share);
        if (!response.Headers.TryGetValues("X-Object-ID", out var ids) || !ValidId(ids.FirstOrDefault()))
            return Fail("SFTPGo 未返回链接编号，请刷新链接列表后确认。", 502);
        return Results.Ok(ToLink(share with { Id = ids.First() }, settings));
    }

    private static async Task<IResult> RevokeLink(IHttpClientFactory factory, Settings settings, RevokeRequest data, CancellationToken ct)
    {
        if (!ValidId(data.Id)) return Fail("链接编号无效。");
        var path = Shares + "/" + data.Id;
        using var client = factory.CreateClient(ClientName);
        using var current = await Send(client, settings, HttpMethod.Get, path, ct);
        if (!IsUploadLink(await Read<Share>(current, ct))) return Fail("不是文件柜收件链接。", 404);
        using var response = await Send(client, settings, HttpMethod.Delete, path, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Download(HttpContext http, IHttpClientFactory factory, Settings settings,
        string? path, CancellationToken ct)
    {
        if (!ValidPath(path) || path == "/") return Fail("文件路径无效。");
        using var client = factory.CreateClient(ClientName);
        using var response = await Send(client, settings, HttpMethod.Get, WithPath(Files, path), ct,
            stream: true);
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(path[(path.LastIndexOf('/') + 1)..]);
        http.Response.Headers.ContentDisposition = disposition.ToString();
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.ContentType = "application/octet-stream";
        http.Response.ContentLength = response.Content.Headers.ContentLength;
        await response.Content.CopyToAsync(http.Response.Body, ct);
        return Results.Empty;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, Settings settings,
        HttpMethod method, string relative, CancellationToken ct, object? data = null, bool stream = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(settings.ApiBaseUrl!, relative));
        request.Headers.Add("X-SFTPGO-API-KEY", settings.ApiKey!);
        if (data is not null) request.Content = JsonContent.Create(data, options: WireJson);
        var response = await client.SendAsync(request,
            stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new UpstreamError(status);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<T>(WireJson, ct) ?? throw new JsonException("Missing SFTPGo response.");

    private static IResult Fail(string message, int status = 400) => Results.Json(new { message }, statusCode: status);
    private static string WithPath(string endpoint, string path) => endpoint + "?path=" + Uri.EscapeDataString(path);
    private static string JoinPath(string path, string name) => path.TrimEnd('/') + "/" + name;
    private static bool ValidId(string? id) =>
        id is { Length: >= 16 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool ValidPath([NotNullWhen(true)] string? path) =>
        path == "/" || (path is { Length: > 1 and <= 2048 } && path[0] == '/' && path[1..].Split('/').All(ValidName));
    private static bool ValidName(string? name)
    {
        if (name is not { Length: > 0 and <= 255 } || name.EndsWith('.') || name.EndsWith(' ') ||
            name.StartsWith(".sftpgo-upload.", StringComparison.OrdinalIgnoreCase) ||
            name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c))) return false;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
              "123456789¹²³".Contains(stem[3]));
    }

    private static Uri? BaseAddress(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 ||
            uri.Fragment.Length > 0) return null;
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    private static bool IsUploadLink(Share s) =>
        s.Scope == WriteOnly && ValidId(s.Id) && s.Paths is { Length: 1 } && ValidPath(s.Paths[0]);
    private static Uri UploadUrl(Settings settings, string id) =>
        new(settings.PublicBaseUrl!, $"{PublicShares}{id}/upload");
    private static string LinkState(Share s)
    {
        if (s.ExpiresAt > 0 && s.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return "expired";
        return s.MaxTokens > 0 && s.UsedTokens >= s.MaxTokens ? "full" : "active";
    }
    private static object ToLink(Share s, Settings settings)
    {
        var state = LinkState(s);
        return new
        {
            s.Id, s.Name, path = s.Paths[0], s.ExpiresAt, s.MaxTokens, s.UsedTokens,
            state,
            url = state == "active" ? UploadUrl(settings, s.Id).AbsoluteUri : null
        };
    }

    private sealed record Settings(Uri? ApiBaseUrl, Uri? PublicBaseUrl, string? ApiKey, bool AllowHttpUpload)
    {
        public bool IsReady => ApiBaseUrl is not null && (ApiBaseUrl.Scheme == "https" || ApiBaseUrl.IsLoopback) &&
            (PublicBaseUrl?.Scheme == "https" || (AllowHttpUpload && PublicBaseUrl?.Scheme == "http")) &&
            !string.IsNullOrWhiteSpace(ApiKey) && !ApiKey.Any(char.IsControl);
    }
    private sealed class UpstreamError(HttpStatusCode status) : Exception
    {
        public HttpStatusCode Status { get; } = status;
    }
    private sealed record DirEntry(string Name, uint Mode, long? Size, DateTimeOffset LastModified);
    private sealed record DeleteRequest(string? Path, long? Size, DateTimeOffset? ModifiedAt);
    private sealed record Share(string Id, string Name, int Scope, string[] Paths, long ExpiresAt, int MaxTokens, int UsedTokens);
    private sealed record NewFolder(string Path, string Name);
    private sealed record NewLink(string? Name, string Path, int ValidHours, int MaxFiles);
    private sealed record RevokeRequest(string Id);
}
