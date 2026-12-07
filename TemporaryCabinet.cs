using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

internal sealed class TemporaryCabinet
{
    private const int ChunkBytes = 16 * 1024 * 1024;
    private const long DirectRequestBytes = 2L * 1024 * 1024 * 1024;
    private const int TextLimit = 1024 * 1024;
    private const int TextTitleLimit = 80;
    private const int ItemLimit = 200;
    private const int DefaultMinutes = 30;
    private const int MaxMinutes = 10080;
    private const string IndexName = "entry.json";
    private const string DataName = "payload";
    private const string IncomingName = "upload.json";
    private const string SettingsName = "settings.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly ILogger<TemporaryCabinet> logger;
    private readonly string? bucket;
    private readonly bool followSite;
    private readonly IPNetwork[] networks;
    private readonly long diskReserve;
    private readonly object quotaLock = new();
    private readonly object settingsLock = new();
    private readonly SemaphoreSlim[] chunkLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private long reservedBytes;
    private int activeWrites;

    public TemporaryCabinet(IConfiguration config, string siteRoot, string libraryRoot, ILogger<TemporaryCabinet> logger)
    {
        this.logger = logger;
        bucket = ConfigureRoot(config["TemporaryCabinet:RootPath"], siteRoot, libraryRoot);
        diskReserve = Math.Clamp(config.GetValue("TemporaryCabinet:DiskReserveMB", 1024L), 0, int.MaxValue) * 1024 * 1024;
        var accessMode = config["TemporaryCabinet:AccessMode"];
        var rangeSection = config.GetSection("TemporaryCabinet:AllowedNetworks");
        var ranges = rangeSection.GetChildren().ToArray();
        followSite = string.Equals(accessMode, "Site", StringComparison.OrdinalIgnoreCase) &&
            rangeSection.Value is null && ranges.Length == 0;
        var configured = new List<IPNetwork>();
        // Old installations without AccessMode keep their allowlist. Ambiguous modes stay closed.
        if (accessMode is null || string.Equals(accessMode, "AllowedNetworks", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var child in ranges)
            {
                if (!IPNetwork.TryParse(child.Value, out var net) || net.PrefixLength == 0)
                {
                    configured.Clear();
                    break;
                }
                configured.Add(net);
            }
        }
        networks = [.. configured];
    }

    public bool Enabled => bucket is not null && (followSite || networks.Length > 0);

    public static void Map(WebApplication app, Func<HttpRequest, bool> isAdmin)
    {
        var api = app.MapGroup("/api/temporary-cabinet");
        var admin = app.MapGroup("/api/admin/temporary-cabinet");
        async ValueTask<object?> Filter(EndpointFilterInvocationContext context, EndpointFilterDelegate next, bool requireAdmin)
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (requireAdmin && !isAdmin(http.Request)) return Results.Unauthorized();
            var cabinet = http.RequestServices.GetRequiredService<TemporaryCabinet>();
            if (!cabinet.Enabled) return Error("文件柜尚未启用，请联系网站管理员检查临时存储目录和访问模式。", 503);
            if (!cabinet.HasNetworkAccess(http.Connection.RemoteIpAddress))
                return Error("临时共享仅限指定内网。", 403);
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-WFQ-Cabinet"] != "1")
                return Error("无效的投递请求。", 403);
            try
            {
                cabinet.EnsureStorage();
                return await next(context);
            }
            catch (BadHttpRequestException e)
            {
                return Error(e.StatusCode == 413 ? "文件超过大小限制。" : "上传中断，请重试。", e.StatusCode);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                cabinet.logger.LogWarning("Temporary cabinet storage error: {ErrorType}", e.GetType().Name);
                return Error("暂时无法读写共享目录，请联系管理员。", 503);
            }
        }
        api.AddEndpointFilter((context, next) => Filter(context, next, false));
        admin.AddEndpointFilter((context, next) => Filter(context, next, true));
        api.MapGet("/items", (TemporaryCabinet cabinet) => cabinet.List());
        admin.MapGet("/items", (TemporaryCabinet cabinet) => cabinet.List());
        admin.MapPut("/settings", (CabinetSettings settings, TemporaryCabinet cabinet) => cabinet.SaveSettings(settings));
        admin.MapDelete("/items/{id}", (string id, TemporaryCabinet cabinet) => cabinet.DeleteItem(id));
        api.MapPost("/files", (TemporaryCabinet cabinet, HttpRequest request, CancellationToken ct) =>
            cabinet.Receive(request, false, ct));
        api.MapPost("/texts", (TemporaryCabinet cabinet, HttpRequest request, CancellationToken ct) =>
            cabinet.Receive(request, true, ct));
        api.MapPost("/uploads", (IncomingRequest data, TemporaryCabinet cabinet) => cabinet.BeginUpload(data));
        api.MapPost("/uploads/{id}/chunks", (string id, long offset, TemporaryCabinet cabinet, HttpRequest request, CancellationToken ct) =>
            cabinet.AppendChunk(id, offset, request, ct));
        api.MapPost("/uploads/{id}/cancel", (string id, TemporaryCabinet cabinet) => cabinet.CancelUpload(id));
        api.MapGet("/items/{id}/file", (TemporaryCabinet cabinet, string id) => cabinet.Download(id));
        api.MapGet("/batch", (TemporaryCabinet cabinet, HttpContext http) => cabinet.DownloadBatch(http));
        api.MapGet("/items/{id}/text", (TemporaryCabinet cabinet, string id, CancellationToken ct) => cabinet.ReadText(id, ct));
    }

    private IResult List()
    {
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(new
        {
            items = Entries().Where(x => x.ExpiresAt > now).OrderByDescending(x => x.CreatedAt).ToArray(),
            serverTime = now,
            retentionMinutes = RetentionMinutes(),
            chunkBytes = ChunkBytes,
            maxBatchEntries = CabinetZip.MaxEntries,
            maxFileBytes = DirectRequestBytes,
            maxTextBytes = TextLimit
        });
    }

    private int RetentionMinutes()
    {
        var path = Path.Combine(bucket!, SettingsName);
        if (!RegularFile(path)) return DefaultMinutes;
        // Share delete so a concurrent settings save can atomically replace the file on Windows.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var settings = JsonSerializer.Deserialize<CabinetSettings>(stream);
        return settings?.RetentionMinutes is >= 1 and <= MaxMinutes
            ? settings.RetentionMinutes : throw new IOException("Invalid cabinet settings.");
    }

    private IResult SaveSettings(CabinetSettings settings)
    {
        if (settings.RetentionMinutes is < 1 or > MaxMinutes) return Error("保留时间必须为 1–10080 分钟。");
        lock (settingsLock)
        {
            var path = Path.Combine(bucket!, SettingsName);
            var staged = path + ".new";
            if (HasReparsePoint(path) || HasReparsePoint(staged)) throw new IOException("Invalid cabinet settings path.");
            File.WriteAllText(staged, JsonSerializer.Serialize(settings));
            File.Move(staged, path, overwrite: true);
        }
        return Results.Ok(settings);
    }

    private IResult DeleteItem(string id)
    {
        if (!IsId(id)) return Error("共享内容已移除。", 404);
        var path = Path.Combine(bucket!, id);
        if (ReadEntry(path) is null) return Error("共享内容已移除。", 404);
        RemoveOwnedFiles(path);
        return Results.NoContent();
    }

    private int CountSlots() => Directory.EnumerateDirectories(bucket!).Count(directory =>
    {
        var name = Path.GetFileName(directory);
        return IsId(name) || name.StartsWith("pending-", StringComparison.Ordinal) && IsId(name[8..]);
    });

    // Called under quotaLock, with only request bytes reserved; never preallocate the whole file.
    private IResult? ReserveWrite(long bytes)
    {
        if (activeWrites >= 4) return Error("同时投递太多，请稍后重试。", 429);
        var free = new DriveInfo(Path.GetPathRoot(bucket!)!).AvailableFreeSpace;
        if (bytes > free - diskReserve - reservedBytes)
            return Error("文件柜磁盘空间不足，请等旧内容清理后重试。", 507);
        activeWrites++;
        reservedBytes += bytes;
        return null;
    }

    private void ReleaseWrite(long bytes)
    {
        lock (quotaLock)
        {
            activeWrites--;
            reservedBytes -= bytes;
        }
    }

    private IResult BeginUpload(IncomingRequest data)
    {
        if (data.Name is null || !ValidName(data.Name) || data.Size <= 0 ||
            data.Size > 9_007_199_254_740_991L) return Error("文件名或大小无效。");
        lock (quotaLock)
        {
            if (CountSlots() + activeWrites >= ItemLimit)
                return Error("共享项目过多，请等旧内容过期后再发送。", 507);
            var free = new DriveInfo(Path.GetPathRoot(bucket!)!).AvailableFreeSpace;
            if (data.Size > free - diskReserve - reservedBytes) return Error("文件柜磁盘空间不足。", 507);

            var id = Guid.NewGuid().ToString("N");
            var pending = Path.Combine(bucket!, "pending-" + id);
            Directory.CreateDirectory(pending);
            try
            {
                using (File.Create(Path.Combine(pending, DataName))) { }
                File.WriteAllText(Path.Combine(pending, IncomingName), JsonSerializer.Serialize(data));
                return Results.Ok(new { id });
            }
            catch
            {
                RemoveOwnedFiles(pending);
                throw;
            }
        }
    }

    private async Task<IResult> AppendChunk(string id, long offset, HttpRequest request, CancellationToken ct)
    {
        if (!IsId(id)) return Error("上传已失效，请重新选择文件。", 404);
        if (request.ContentLength is not (> 0 and <= ChunkBytes) || offset < 0)
            return Error("上传分块大小或位置无效。", 400);
        var bytes = request.ContentLength.Value;
        var guard = chunkLocks[(int)(Convert.ToUInt32(id[..8], 16) % (uint)chunkLocks.Length)];
        await guard.WaitAsync(ct);
        try
        {
            var pending = Path.Combine(bucket!, "pending-" + id);
            var manifest = Path.Combine(pending, IncomingName);
            var payload = Path.Combine(pending, DataName);
            if (!SafeDirectory(pending) || !RegularFile(manifest) || !RegularFile(payload))
                return Error("上传已失效，请重新选择文件。", 404);
            var data = JsonSerializer.Deserialize<IncomingRequest>(File.ReadAllText(manifest))!;
            if (offset > data.Size - bytes || new FileInfo(payload).Length != offset)
                return Error("上传进度不同步，请重新选择文件。", 409);
            lock (quotaLock)
                if (ReserveWrite(bytes) is { } failure) return failure;
            try
            {
                Directory.SetLastWriteTimeUtc(pending, DateTime.UtcNow);
                await using (var stream = new FileStream(payload, FileMode.Open, FileAccess.Write, FileShare.None, 65536, true))
                {
                    if (stream.Length != offset) return Error("上传进度不同步。", 409);
                    stream.Position = offset;
                    var written = 0L;
                    var buffer = new byte[65536];
                    try
                    {
                        for (int read; (read = await request.Body.ReadAsync(buffer, ct)) > 0;)
                        {
                            written += read;
                            if (written > bytes) break;
                            await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                        }
                        if (written != bytes)
                        {
                            stream.SetLength(offset);
                            return Error("上传分块不完整，请重试。");
                        }
                    }
                    catch
                    {
                        stream.SetLength(offset);
                        throw;
                    }
                }
                var nextOffset = offset + bytes;
                if (nextOffset != data.Size) return Results.Ok(new { offset = nextOffset, complete = false });
                var entry = new Entry(id, data.Name, false, data.Size, DateTimeOffset.UtcNow, RetentionMinutes());
                await File.WriteAllTextAsync(Path.Combine(pending, IndexName), JsonSerializer.Serialize(entry), ct);
                // Publish once, on the same volume. An unfinished upload is never listed.
                Directory.Move(pending, Path.Combine(bucket!, id));
                return Results.Ok(new { offset = nextOffset, complete = true });
            }
            finally { ReleaseWrite(bytes); }
        }
        finally { guard.Release(); }
    }

    private async Task<IResult> CancelUpload(string id)
    {
        if (!IsId(id)) return Results.NotFound();
        var guard = chunkLocks[(int)(Convert.ToUInt32(id[..8], 16) % (uint)chunkLocks.Length)];
        await guard.WaitAsync();
        try
        {
            var path = Path.Combine(bucket!, "pending-" + id);
            if (!SafeDirectory(path) || !RegularFile(Path.Combine(path, IncomingName))) return Results.NotFound();
            RemoveOwnedFiles(path);
            return Results.NoContent();
        }
        finally { guard.Release(); }
    }

    private async Task<IResult> Receive(HttpRequest request, bool text, CancellationToken ct)
    {
        var limit = text ? TextLimit : DirectRequestBytes;
        if (request.ContentLength is not { } length) return Error("无法确定大小，请用浏览器重新发送。", 411);
        if (length > limit) return Error(text ? "文字超过 1 MiB，请作为文件上传。" : "请刷新文件柜页面后重新上传大文件。", 413);
        if (text && length == 0) return Error("请输入要发送的文字。");
        var name = text ? "纯文字" : Uri.UnescapeDataString(request.Headers["X-WFQ-File-Name"].ToString());
        if (!ValidName(name)) return Error("文件名无效。");
        string? format = null;
        string? title = null;
        if (text)
        {
            var requested = request.Headers["X-WFQ-Text-Format"].ToString();
            if (requested is not ("" or "text" or "yaml" or "markdown" or "json")) return Error("文字格式无效。");
            format = requested.Length == 0 ? null : requested;
            var suppliedTitle = Uri.UnescapeDataString(request.Headers["X-WFQ-Text-Title"].ToString());
            if (!ValidTextTitle(suppliedTitle)) return Error("标题最多 80 字，不能包含控制字符。");
            title = string.IsNullOrWhiteSpace(suppliedTitle) ? null : suppliedTitle.Trim();
        }
        var sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = limit;

        lock (quotaLock)
        {
            if (CountSlots() + activeWrites >= ItemLimit) return Error("共享项目过多，请等旧内容过期后再发送。", 507);
            if (ReserveWrite(length) is { } failure) return failure;
        }

        var id = Guid.NewGuid().ToString("N");
        var pending = Path.Combine(bucket!, "pending-" + id);
        var committed = false;
        try
        {
            Directory.CreateDirectory(pending);
            var data = Path.Combine(pending, DataName);
            await using (var stream = new FileStream(data, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                var written = 0L;
                int read;
                while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
                {
                    written += read;
                    if (written > length) return Error("上传大小不符。", 413);
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                if (written != length) return Error("上传不完整，请重新发送。");
            }
            if (text)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(Utf8.GetString(await File.ReadAllBytesAsync(data, ct))))
                        return Error("请输入要发送的文字。");
                }
                catch (DecoderFallbackException) { return Error("文字必须使用 UTF-8。"); }
            }
            var entry = new Entry(id, name, text, length, DateTimeOffset.UtcNow, RetentionMinutes(), format, title);
            await File.WriteAllTextAsync(Path.Combine(pending, IndexName), JsonSerializer.Serialize(entry), ct);
            lock (quotaLock)
            {
                Directory.Move(pending, Path.Combine(bucket!, id));
                committed = true;
                activeWrites--;
                reservedBytes -= length;
            }
            return Results.Ok(entry);
        }
        finally
        {
            if (!committed)
            {
                try { RemoveOwnedFiles(pending); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Temporary cabinet could not remove an interrupted upload: {ErrorType}", e.GetType().Name);
                }
                finally
                {
                    lock (quotaLock)
                    {
                        activeWrites--;
                        reservedBytes -= length;
                    }
                }
            }
        }
    }

    private IResult Download(string id)
    {
        var entry = ActiveEntry(id);
        if (entry is null || entry.IsText) return Error("文件不存在或已到期。", 404);
        try
        {
            var stream = OpenPayload(id);
            return Results.File(stream, "application/octet-stream", entry.Name, enableRangeProcessing: true);
        }
        catch (FileNotFoundException) { return Error("文件已到期。", 404); }
        catch (DirectoryNotFoundException) { return Error("文件已到期。", 404); }
    }

    private FileStream OpenPayload(string id) => new(DataPath(id), FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 65536, true);

    private IResult DownloadBatch(HttpContext http)
    {
        var ids = http.Request.Query["id"];
        if (ids.Count is < 2 or > CabinetZip.MaxEntries ||
            ids.Any(id => id is null || !IsId(id)) ||
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
            return Error($"请勾选 2–{CabinetZip.MaxEntries} 项不同的共享内容。");

        return CabinetZip.Download(http, "文件柜-批量下载.zip", logger, sources =>
        {
            foreach (var id in ids)
            {
                if (ActiveEntry(id!) is not { } entry) return Error("部分共享内容已到期或被删除，请刷新后重试。", 404);
                try
                {
                    var name = entry.IsText ? TextArchiveName(entry) : entry.Name;
                    sources.Add(new CabinetZip.Source(name, OpenPayload(entry.Id)));
                }
                catch (FileNotFoundException) { return Error("部分共享内容已到期或被删除，请刷新后重试。", 404); }
                catch (DirectoryNotFoundException) { return Error("部分共享内容已到期或被删除，请刷新后重试。", 404); }
            }
            return null;
        });
    }

    private static string TextArchiveName(Entry entry)
    {
        var stem = entry.TextTitle ?? "共享文本";
        var extension = entry.TextFormat switch
        {
            "yaml" => ".yaml", "markdown" => ".md", "json" => ".json", _ => ".txt"
        };
        var existing = Path.GetExtension(stem).ToLowerInvariant();
        if (existing is ".txt" or ".yaml" or ".yml" or ".md" or ".markdown" or ".json") stem = stem[..^existing.Length];
        return stem + extension;
    }

    private async Task<IResult> ReadText(string id, CancellationToken ct)
    {
        var entry = ActiveEntry(id);
        if (entry is null || !entry.IsText) return Error("文字不存在或已到期。", 404);
        try
        {
            var bytes = await File.ReadAllBytesAsync(DataPath(id), ct);
            return Results.Ok(new { text = Utf8.GetString(bytes) });
        }
        catch (FileNotFoundException) { return Error("文字已到期。", 404); }
        catch (DirectoryNotFoundException) { return Error("文字已到期。", 404); }
        catch (DecoderFallbackException) { return Error("文字无法读取。", 503); }
    }

    private Entry? ActiveEntry(string id)
    {
        if (!IsId(id)) return null;
        var entry = ReadEntry(Path.Combine(bucket!, id));
        return entry?.ExpiresAt > DateTimeOffset.UtcNow ? entry : null;
    }

    private IEnumerable<Entry> Entries() =>
        Directory.EnumerateDirectories(bucket!).Select(ReadEntry).OfType<Entry>();

    private static Entry? ReadEntry(string directory)
    {
        var id = Path.GetFileName(directory);
        if (!IsId(id) || !SafeDirectory(directory)) return null;
        var payload = Path.Combine(directory, DataName);
        var manifest = Path.Combine(directory, IndexName);
        if (!RegularFile(manifest) || !RegularFile(payload)) return null;
        try
        {
            if (new FileInfo(manifest).Length > 4096) return null;
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(manifest));
            return entry is not null && entry.Id == id && ValidName(entry.Name) &&
                (entry.TextTitle is null || entry.IsText && ValidTextTitle(entry.TextTitle)) &&
                entry.Size >= 0 && (!entry.IsText || entry.Size <= TextLimit) &&
                entry.RetentionMinutes is >= 1 and <= MaxMinutes &&
                entry.CreatedAt > DateTimeOffset.UnixEpoch &&
                entry.CreatedAt <= DateTimeOffset.UtcNow.AddMinutes(DefaultMinutes) &&
                new FileInfo(payload).Length == entry.Size ? entry : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException) { return null; }
    }

    public bool Sweep()
    {
        if (!Enabled) return false;
        try
        {
            EnsureStorage();
            var ok = true;
            foreach (var directory in Directory.EnumerateDirectories(bucket!))
            {
                var id = Path.GetFileName(directory);
                var entry = ReadEntry(directory);
                // An interrupted process may leave a private staging directory, never listed by the API.
                var abandoned = id.StartsWith("pending-", StringComparison.Ordinal) && IsId(id[8..]) &&
                    SafeDirectory(directory) && Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-1);
                var retired = id.StartsWith("retired-", StringComparison.Ordinal) && IsId(id[8..]) && SafeDirectory(directory);
                if (entry?.ExpiresAt > DateTimeOffset.UtcNow || entry is null && !abandoned && !retired) continue;
                try { RemoveOwnedFiles(directory); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    ok = false;
                    logger.LogWarning("Temporary cabinet cleanup will retry: {ErrorType}", e.GetType().Name);
                }
            }
            return ok;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Temporary cabinet cleanup could not open its storage: {ErrorType}", e.GetType().Name);
            return false;
        }
    }

    private static void RemoveOwnedFiles(string directory)
    {
        if (!SafeDirectory(directory)) return;
        // Move a completed item out of the public namespace before deleting either file.
        var id = Path.GetFileName(directory);
        if (IsId(id))
        {
            var retired = Path.Combine(Path.GetDirectoryName(directory)!, "retired-" + id);
            try { Directory.Move(directory, retired); }
            catch (DirectoryNotFoundException) { return; }
            directory = retired;
        }
        foreach (var name in new[] { DataName, IndexName, IncomingName })
        {
            var file = Path.Combine(directory, name);
            if (RegularFile(file)) File.Delete(file);
        }
        // Non-recursive: a file or folder not created by this feature must never be removed.
        try { Directory.Delete(directory); }
        catch (DirectoryNotFoundException) { }
    }

    private void EnsureStorage()
    {
        for (var current = new DirectoryInfo(bucket!); current is not null; current = current.Parent)
            if (HasReparsePoint(current.FullName)) throw new IOException("Shared storage cannot contain a reparse point.");
        Directory.CreateDirectory(bucket!);
    }

    private bool HasNetworkAccess(IPAddress? address)
    {
        if (followSite) return true;
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || networks.Any(net => net.Contains(address));
    }

    private static string? ConfigureRoot(string? value, string siteRoot, string libraryRoot)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) ||
            value.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (root == Path.GetPathRoot(root) || Overlaps(root, siteRoot) || Overlaps(root, libraryRoot)) return null;
            return Path.Combine(root, "wfq-temporary-v1");
        }
        catch (ArgumentException) { return null; }
    }

    private static bool Overlaps(string a, string b)
    {
        static bool Within(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return Within(a, b) || Within(b, a);
    }

    private string DataPath(string id) => Path.Combine(bucket!, id, DataName);
    private static bool IsId(string id) => id.Length == 32 && Guid.TryParseExact(id, "N", out _);
    private static bool ValidName(string name) => name is { Length: > 0 and <= 180 } && name is not ("." or "..") &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c));
    private static bool ValidTextTitle(string title) => title.Length <= TextTitleLimit && !title.Any(char.IsControl);
    private static bool SafeDirectory(string path) => Directory.Exists(path) && !HasReparsePoint(path);
    private static bool RegularFile(string path) => File.Exists(path) && !HasReparsePoint(path);
    private static bool HasReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static IResult Error(string message, int status = 400) => Results.Json(new { message }, statusCode: status);

    private sealed record Entry(string Id, string Name, bool IsText, long Size, DateTimeOffset CreatedAt,
        int RetentionMinutes = DefaultMinutes, string? TextFormat = null, string? TextTitle = null)
    {
        public DateTimeOffset ExpiresAt => CreatedAt.AddMinutes(RetentionMinutes);
    }
    private sealed record CabinetSettings(int RetentionMinutes);
    private sealed record IncomingRequest(string Name, long Size);

    internal sealed class Cleaner(TemporaryCabinet cabinet) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!cabinet.Enabled) return;
            cabinet.Sweep();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(stoppingToken)) cabinet.Sweep();
        }
    }
}
