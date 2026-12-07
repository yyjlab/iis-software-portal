using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;

internal sealed class EncryptedCabinet : IDisposable
{
    private const string Api = "/api/encrypted-cabinet";
    private const string SenderCookie = "wfq_vault_sender";
    private const string PickupCookie = "wfq_vault_pickup";
    private const int ChunkBytes = 4 * 1024 * 1024;
    private const int TextBytes = 1024 * 1024;
    private const int MaxFiles = 32;
    private const int MaxSlots = 100;
    private const int MaxMinutes = 10080;
    private const int WindowMinutes = 5;
    private const string Manifest = "entry.dat";
    private static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(20);
    private readonly ILogger<EncryptedCabinet> logger;
    private readonly object gate = new();
    private readonly Dictionary<string, Draft> drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, AttemptWindow> attempts = new();
    private readonly SemaphoreSlim writes = new(4);
    private readonly SemaphoreSlim downloads = new(4);
    private readonly System.Net.IPNetwork[] allowedNetworks;
    private readonly string? bucket;
    private readonly bool allowLoopbackHttp;
    private readonly long diskReserve;
    private FileStream? writerLease;
    private IDataProtector protector = null!;
    private AttemptWindow globalAttempts = new(DateTimeOffset.MinValue, 0);
    private int retentionMinutes = 30;

    public EncryptedCabinet(IConfiguration config, string siteRoot, string libraryRoot, ILogger<EncryptedCabinet> logger)
    {
        this.logger = logger;
        var settings = config.GetSection("EncryptedCabinet");
        allowLoopbackHttp = settings.GetValue("AllowLoopbackHttp", false);
        diskReserve = Math.Clamp(settings.GetValue("DiskReserveMB", 1024L), 0, int.MaxValue) * 1024 * 1024;
        var networks = settings.GetSection("AllowedNetworks").GetChildren().Select(x => x.Value).ToArray();
        var parsed = new List<System.Net.IPNetwork>();
        foreach (var value in networks)
        {
            if (!System.Net.IPNetwork.TryParse(value, out var network) || network.PrefixLength == 0)
            {
                allowedNetworks = [];
                logger.LogWarning("Encrypted cabinet has an invalid AllowedNetworks entry.");
                return;
            }
            parsed.Add(network);
        }
        allowedNetworks = parsed.Count == 0
            ? new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7" }.Select(System.Net.IPNetwork.Parse).ToArray()
            : parsed.ToArray();

        if (!settings.GetValue("Enabled", false)) return;
        var root = settings["RootPath"];
        if (string.IsNullOrWhiteSpace(root)) root = config["TemporaryCabinet:RootPath"];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || root.StartsWith(@"\", StringComparison.Ordinal)) return;
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var location = Path.Combine(fullRoot, "wfq-encrypted-v1");
            if (fullRoot == Path.GetPathRoot(fullRoot) || Overlaps(location, siteRoot) || Overlaps(location, libraryRoot)) return;
            bucket = location;
        }
        catch (ArgumentException) { logger.LogWarning("Encrypted cabinet has an invalid storage path."); }
    }

    public static void Map(WebApplication app, Func<HttpRequest, bool> isAdmin)
    {
        var api = app.MapGroup(Api);
        var admin = app.MapGroup("/api/admin/encrypted-cabinet");
        async ValueTask<object?> Filter(EndpointFilterInvocationContext context, EndpointFilterDelegate next, bool requireAdmin)
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            var cabinet = http.RequestServices.GetRequiredService<EncryptedCabinet>();
            if (requireAdmin && !isAdmin(http.Request)) return Results.Unauthorized();
            if (cabinet.bucket is null) return Error("加密柜未启用，请联系管理员。", 503);
            var address = GetAddress(http);
            if (address is null || (!IPAddress.IsLoopback(address) && !cabinet.allowedNetworks.Any(net => net.Contains(address))))
                return Error("加密柜仅限受信任的内网使用。", 403);
            if (!http.Request.IsHttps && !(cabinet.allowLoopbackHttp && IPAddress.IsLoopback(address)))
                return Error("加密柜需要通过 HTTPS 访问。", 403);
            if (!HttpMethods.IsGet(http.Request.Method) && http.Request.Headers["X-WFQ-Cabinet"] != "1")
                return Error("无效的文件柜请求。", 403);
            try
            {
                cabinet.EnsureStorage();
                return await next(context);
            }
            catch (BadHttpRequestException e) { return Error("请求内容或大小无效。", e.StatusCode); }
            catch (JsonException) { return Error("请求格式无效。"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                cabinet.logger.LogWarning("Encrypted cabinet storage error: {ErrorType}", e.GetType().Name);
                return Error("暂时无法访问加密柜存储，请联系管理员。", 503);
            }
        }

        api.AddEndpointFilter((context, next) => Filter(context, next, false));
        admin.AddEndpointFilter((context, next) => Filter(context, next, true));
        api.MapPost("/session", (HttpContext http, EncryptedCabinet vault) => vault.OpenSession(http));
        api.MapPost("/drafts/{id}/begin", async (string id, HttpContext http, EncryptedCabinet vault) =>
            vault.Begin(http, id, await ReadJson<BeginRequest>(http.Request, 2 * TextBytes)));
        api.MapPost("/drafts/{id}/files/{index:int}", (string id, int index, long offset, HttpContext http, EncryptedCabinet vault) =>
            vault.Append(http, id, index, offset));
        api.MapPost("/drafts/{id}/finish", (string id, HttpContext http, EncryptedCabinet vault) => vault.Finish(http, id));
        api.MapPost("/drafts/{id}/cancel", (string id, HttpContext http, EncryptedCabinet vault) => vault.Cancel(http, id));
        api.MapDelete("/items/{id}", (string id, HttpContext http, EncryptedCabinet vault) => vault.Remove(id, Sender(http)));
        api.MapPost("/pickup", async (HttpContext http, EncryptedCabinet vault) =>
            vault.Pickup(http, await ReadJson<PickupRequest>(http.Request, 1024)));
        api.MapGet("/items/{id}/files/{index:int}", (string id, int index, HttpContext http, EncryptedCabinet vault) =>
            vault.Download(http, id, index));
        api.MapGet("/items/{id}/batch", (string id, HttpContext http, EncryptedCabinet vault) => vault.DownloadBatch(http, id));
        admin.MapGet("/items", (EncryptedCabinet vault) => vault.AdminItems());
        admin.MapPut("/settings", async (HttpRequest request, EncryptedCabinet vault) =>
            vault.SaveSettings(await ReadJson<Settings>(request, 1024)));
        admin.MapDelete("/items/{id}", (string id, EncryptedCabinet vault) => vault.Remove(id, null, admin: true));
    }

    private static async Task<T?> ReadJson<T>(HttpRequest request, int limit)
    {
        if (request.ContentLength is <= 0 or null || request.ContentLength > limit)
            throw new BadHttpRequestException("Invalid body length", request.ContentLength > limit ? 413 : 400);
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        if (!request.HasJsonContentType()) throw new BadHttpRequestException("Invalid content type", 415);
        return await request.ReadFromJsonAsync<T>(request.HttpContext.RequestAborted);
    }

    private IResult OpenSession(HttpContext http)
    {
        var owner = Sender(http);
        if (owner is null)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            http.Response.Cookies.Append(SenderCookie, token, Cookie(http, Api, TimeSpan.FromDays(30)));
            owner = OwnerHash(token);
        }
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (drafts.TryGetValue(owner, out var draft) && !draft.Busy && draft.ValidUntil <= now)
            {
                Discard(draft);
                drafts.Remove(owner);
                draft = null;
            }
            if (draft is null && drafts.Count + entries.Values.Count(x => x.ExpiresAt > now) < MaxSlots)
            {
                var used = drafts.Values.Select(x => x.Code).Concat(Active(now).Select(x => x.Code)).ToHashSet();
                string code;
                do { code = RandomNumberGenerator.GetInt32(1000).ToString("D3", CultureInfo.InvariantCulture); }
                while (used.Contains(code));
                drafts[owner] = draft = new Draft(NewId(), code, now + DraftLifetime);
            }
            return Results.Ok(new
            {
                draft = draft is null ? null : new { draft.Id, draft.Code, draft.ValidUntil, uploading = draft.Files is not null },
                items = Active(now).Where(x => x.Owner == owner).Select(OwnView).ToArray(),
                retentionMinutes, chunkBytes = ChunkBytes, maxTextBytes = TextBytes, maxFiles = MaxFiles
            });
        }
    }

    private IResult Begin(HttpContext http, string id, BeginRequest? request)
    {
        if (request?.Files is not { Length: <= MaxFiles } files || files.Any(x => x is null ||
            !ValidName(x.Name) || x.Size < 0 || x.Size > 9_007_199_254_740_991L))
            return Error("文件名、数量或大小无效。");
        var text = request.Text ?? "";
        if (Encoding.UTF8.GetByteCount(text) > TextBytes) return Error("文字超过 1 MiB，请作为文件发送。", 413);
        if (files.Length == 0 && string.IsNullOrWhiteSpace(text)) return Error("请选择文件或输入文字。");
        lock (gate)
        {
            if (GetDraft(http, id) is not { } draft) return Error("发送口令已过期，请重试。", 409);
            if (draft.Busy || draft.Files is not null) return Error("该草稿已在上传。", 409);
            var remaining = drafts.Values.Sum(x => x.Remaining);
            var required = files.Sum(x => x.Size) + 6L * Encoding.UTF8.GetByteCount(text) + 8 * 1024;
            if (required > FreeBytes() - diskReserve - remaining) return Error("加密柜磁盘空间不足。", 507);
            var path = Pending(id);
            CheckPath(path);
            Directory.CreateDirectory(path);
            try
            {
                for (var i = 0; i < files.Length; i++) File.WriteAllBytes(Payload(path, i), []);
                draft.Text = text;
                draft.Files = files;
                draft.Offsets = new long[files.Length];
                draft.ValidUntil = DateTimeOffset.UtcNow + DraftLifetime;
                return Results.NoContent();
            }
            catch
            {
                CleanDirectory(path);
                throw;
            }
        }
    }

    private async Task<IResult> Append(HttpContext http, string id, int index, long offset)
    {
        var length = http.Request.ContentLength;
        if (length is not (> 0 and <= ChunkBytes)) return Error("分块大小无效。", 413);
        Draft draft;
        lock (gate)
        {
            if (GetDraft(http, id) is not { Files: { } files } found || index < 0 || index >= files.Length)
                return Error("上传已失效，请重试。", 404);
            if (found.Busy || offset != found.Offsets[index] ||
                length != Math.Min(ChunkBytes, files[index].Size - offset))
                return Error("上传分块位置无效。", 409);
            if (length.Value + 4096 > FreeBytes() - diskReserve) return Error("加密柜磁盘空间不足。", 507);
            if (!writes.Wait(0)) return Error("当前上传较多，请稍后重试。", 429);
            draft = found;
            draft.Busy = true;
        }
        try
        {
            var ct = http.RequestAborted;
            var data = new byte[(int)length.Value];
            await http.Request.Body.ReadExactlyAsync(data.AsMemory(), ct);
            byte[] protectedData;
            try { protectedData = ChunkProtector(id, index, offset).Protect(data); }
            finally { CryptographicOperations.ZeroMemory(data); }
            var path = Payload(Pending(id), index);
            CheckPath(Path.GetDirectoryName(path)!);
            CheckPath(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 65536, true);
            var start = stream.Length;
            stream.Position = start;
            var header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, protectedData.Length);
            try
            {
                await stream.WriteAsync(header, ct);
                await stream.WriteAsync(protectedData, ct);
                await stream.FlushAsync(ct);
            }
            catch
            {
                stream.SetLength(start);
                throw;
            }
            lock (gate)
            {
                draft.Offsets[index] += length.Value;
                draft.ValidUntil = DateTimeOffset.UtcNow + DraftLifetime;
            }
            return Results.NoContent();
        }
        finally
        {
            lock (gate) draft.Busy = false;
            writes.Release();
        }
    }

    private IResult Finish(HttpContext http, string id)
    {
        var owner = Sender(http);
        lock (gate)
        {
            if (owner is not null && entries.TryGetValue(id, out var existing) && existing.Owner == owner &&
                existing.ExpiresAt > DateTimeOffset.UtcNow) return Results.Ok(OwnView(existing));
            if (GetDraft(http, id) is not { Files: { } files } draft || draft.Busy || draft.Remaining != 0)
                return Error("文件尚未上传完成。", 409);
            var now = DateTimeOffset.UtcNow;
            var item = new Entry(id, owner!, draft.Code, now, now.AddMinutes(retentionMinutes), draft.Text, files);
            var directory = Pending(id);
            CheckPath(directory);
            CheckPath(Path.Combine(directory, Manifest));
            File.WriteAllBytes(Path.Combine(directory, Manifest),
                protector.CreateProtector("entry", id).Protect(JsonSerializer.SerializeToUtf8Bytes(item)));
            Directory.Move(directory, ItemPath(id));
            entries.Add(id, item);
            drafts.Remove(owner!);
            return Results.Ok(OwnView(item));
        }
    }

    private IResult Cancel(HttpContext http, string id)
    {
        lock (gate)
        {
            if (GetDraft(http, id) is not { } draft) return Results.NotFound();
            if (draft.Busy) return Error("分块仍在上传，请稍后重试。", 409);
            Discard(draft);
            drafts.Remove(Sender(http)!);
            return Results.NoContent();
        }
    }

    private IResult Pickup(HttpContext http, PickupRequest? request)
    {
        if (request?.Code is not { Length: 3 } code || !code.All(char.IsAsciiDigit))
            return Error("请输入三位数字。");
        var address = GetAddress(http)!;
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var current = attempts.GetValueOrDefault(address) ?? new AttemptWindow(now.AddMinutes(WindowMinutes), 0);
            if (current.End <= now) current = new AttemptWindow(now.AddMinutes(WindowMinutes), 0);
            if (globalAttempts.End <= now) globalAttempts = new AttemptWindow(now.AddMinutes(WindowMinutes), 0);
            if (current.Count >= 5 || globalAttempts.Count >= 12)
            {
                http.Response.Headers.RetryAfter = Math.Ceiling(((current.Count >= 5 ? current.End : globalAttempts.End) - now).TotalSeconds)
                    .ToString(CultureInfo.InvariantCulture);
                return Error("取件尝试过多，请稍后再试。", 429);
            }
            attempts[address] = current with { Count = current.Count + 1 };
            var item = Active(now).FirstOrDefault(x => x.Code == code);
            if (item is null)
            {
                globalAttempts = globalAttempts with { Count = globalAttempts.Count + 1 };
                return Error("口令不正确或内容已到期。", 404);
            }
            // The short code is never used as a key or put in a download URL.
            var lifetime = item.ExpiresAt - now;
            if (lifetime > TimeSpan.FromMinutes(15)) lifetime = TimeSpan.FromMinutes(15);
            var cookie = protector.CreateProtector("pickup", item.Id).ToTimeLimitedDataProtector()
                .Protect(item.Id, lifetime);
            http.Response.Cookies.Append(PickupCookie, cookie, Cookie(http, $"{Api}/items/{item.Id}", lifetime));
            return Results.Ok(new { item.Id, item.Text, item.ExpiresAt, item.Files, maxBatchEntries = CabinetZip.MaxEntries });
        }
    }

    private IResult Download(HttpContext http, string id, int index)
    {
        FileStream stream;
        FileSpec file;
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var item) || item.ExpiresAt <= DateTimeOffset.UtcNow ||
                index < 0 || index >= item.Files.Length ||
                item.Owner != Sender(http) && !HasPickup(http, id))
                return Error("文件不存在或已到期。", 404);
            if (!downloads.Wait(0)) return Error("同时下载的文件过多，请稍后重试。", 429);
            try
            {
                file = item.Files[index];
                stream = OpenPayload(id, index);
            }
            catch
            {
                downloads.Release();
                throw;
            }
        }
        http.Response.ContentLength = file.Size;
        return Results.Stream(async output =>
        {
            try
            {
                await using (stream)
                    await CopyDecrypted(stream, output, id, index, file.Size, http.RequestAborted);
            }
            catch (Exception e) when (e is CryptographicException or IOException)
            {
                logger.LogWarning("Encrypted cabinet download interrupted: {ErrorType}", e.GetType().Name);
                http.Abort();
            }
            finally { downloads.Release(); }
        }, "application/octet-stream", file.Name);
    }

    private FileStream OpenPayload(string id, int index)
    {
        var directory = ItemPath(id);
        var path = Payload(directory, index);
        CheckPath(directory);
        CheckPath(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
    }

    private async Task CopyDecrypted(FileStream source, Stream destination, string id, int index, long size, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        for (long offset = 0; offset < size;)
        {
            var expected = (int)Math.Min(ChunkBytes, size - offset);
            await source.ReadExactlyAsync(header.AsMemory(), ct);
            var bytes = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (bytes <= expected || bytes > expected + 4096) throw new IOException("Invalid encrypted chunk size.");
            var encrypted = new byte[bytes];
            await source.ReadExactlyAsync(encrypted.AsMemory(), ct);
            var data = ChunkProtector(id, index, offset).Unprotect(encrypted);
            try
            {
                if (data.Length != expected) throw new IOException("Invalid encrypted chunk.");
                await destination.WriteAsync(data, ct);
            }
            finally { CryptographicOperations.ZeroMemory(data); }
            offset += expected;
        }
    }

    private IResult DownloadBatch(HttpContext http, string id)
    {
        var requested = http.Request.Query["index"];
        if (requested.Count is < 2 or > CabinetZip.MaxEntries)
            return Error($"请勾选 2–{CabinetZip.MaxEntries} 个不同的附件。");
        var indexes = new HashSet<int>();
        foreach (var value in requested)
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || !indexes.Add(index))
                return Error("下载的附件列表无效。");

        return CabinetZip.Download(http, "加密柜-批量下载.zip", logger, sources =>
        {
            lock (gate)
            {
                if (!entries.TryGetValue(id, out var item) || item.ExpiresAt <= DateTimeOffset.UtcNow ||
                    item.Owner != Sender(http) && !HasPickup(http, id))
                    return Error("文件不存在、尚未取件或已到期。", 404);
                if (indexes.Any(index => index >= item.Files.Length)) return Error("下载的附件不存在。", 404);
                foreach (var index in indexes)
                {
                    var file = item.Files[index];
                    try
                    {
                        var stream = OpenPayload(id, index);
                        sources.Add(new CabinetZip.Source(file.Name, stream,
                            (destination, ct) => CopyDecrypted(stream, destination, id, index, file.Size, ct)));
                    }
                    catch (FileNotFoundException) { return Error("部分附件已到期或被移除。", 404); }
                    catch (DirectoryNotFoundException) { return Error("部分附件已到期或被移除。", 404); }
                }
                return null;
            }
        });
    }

    private bool HasPickup(HttpContext http, string id)
    {
        if (!http.Request.Cookies.TryGetValue(PickupCookie, out var token) || token.Length > 1024) return false;
        try { return protector.CreateProtector("pickup", id).ToTimeLimitedDataProtector().Unprotect(token) == id; }
        catch (CryptographicException) { return false; }
    }

    private IResult AdminItems()
    {
        lock (gate) return Results.Ok(new { retentionMinutes, items = Active(DateTimeOffset.UtcNow)
            .Select(x => new { x.Id, x.Files, hasText = !string.IsNullOrWhiteSpace(x.Text), x.ExpiresAt }).ToArray() });
    }

    private IResult SaveSettings(Settings? settings)
    {
        if (settings?.RetentionMinutes is not (>= 1 and <= MaxMinutes))
            return Error("保留时长必须为 1–10080 分钟。");
        lock (gate)
        {
            var target = Path.Combine(bucket!, "settings.json");
            var staged = target + ".new";
            CheckPath(target);
            CheckPath(staged);
            File.WriteAllText(staged, JsonSerializer.Serialize(settings));
            File.Move(staged, target, overwrite: true);
            retentionMinutes = settings.RetentionMinutes;
            return Results.Ok(settings);
        }
    }

    private IResult Remove(string id, string? owner, bool admin = false)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var item) || !admin && item.Owner != owner)
                return Results.NotFound();
            Retire(item);
            return Results.NoContent();
        }
    }

    private void EnsureStorage()
    {
        lock (gate)
        {
            if (writerLease is not null) return;
            for (var path = new DirectoryInfo(bucket!); path is not null; path = path.Parent) CheckPath(path.FullName);
            Directory.CreateDirectory(bucket!);
            var leasePath = Path.Combine(bucket!, "writer.lock");
            CheckPath(leasePath);
            var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                var keys = Path.Combine(bucket!, "keys");
                CheckPath(keys);
                Directory.CreateDirectory(keys);
                protector = DataProtectionProvider.Create(new DirectoryInfo(keys), options =>
                {
                    options.SetApplicationName("WFQ.EncryptedCabinet.v1");
                    if (OperatingSystem.IsWindows()) options.ProtectKeysWithDpapi(protectToLocalMachine: true);
                }).CreateProtector("EncryptedCabinet.v1");
                var settingsPath = Path.Combine(bucket!, "settings.json");
                CheckPath(settingsPath);
                if (File.Exists(settingsPath))
                {
                    var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath));
                    if (settings?.RetentionMinutes is not (>= 1 and <= MaxMinutes)) throw new IOException("Invalid vault settings.");
                    retentionMinutes = settings.RetentionMinutes;
                }
                entries.Clear();
                foreach (var directory in Directory.EnumerateDirectories(bucket!))
                {
                    var id = Path.GetFileName(directory);
                    if (TryOwnedDirectory(id, "pending-") || TryOwnedDirectory(id, "retired-"))
                    {
                        TryClean(directory);
                        continue;
                    }
                    if (!ValidId(id)) continue;
                    try
                    {
                        CheckPath(directory);
                        var manifest = Path.Combine(directory, Manifest);
                        CheckPath(manifest);
                        if (!File.Exists(manifest) || new FileInfo(manifest).Length > 6L * TextBytes + MaxFiles * 4096)
                            throw new IOException("Invalid vault manifest.");
                        var entry = JsonSerializer.Deserialize<Entry>(
                            protector.CreateProtector("entry", id).Unprotect(File.ReadAllBytes(manifest)));
                        if (entry?.Id != id) throw new IOException("Invalid vault entry.");
                        entries.Add(id, entry);
                    }
                    catch (Exception e) when (e is IOException or CryptographicException or JsonException)
                    {
                        logger.LogWarning("An unreadable encrypted cabinet item was skipped: {ErrorType}", e.GetType().Name);
                    }
                }
                writerLease = lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    private void Sweep()
    {
        if (bucket is null) return;
        try
        {
            EnsureStorage();
            lock (gate)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var (owner, draft) in drafts.Where(x => x.Value.ValidUntil <= now && !x.Value.Busy).ToArray())
                {
                    TryClean(Pending(draft.Id));
                    drafts.Remove(owner);
                }
                foreach (var entry in entries.Values.Where(x => x.ExpiresAt <= now).ToArray())
                    try { Retire(entry); }
                    catch (IOException e) { logger.LogWarning("Encrypted cabinet cleanup will retry: {ErrorType}", e.GetType().Name); }
                foreach (var directory in Directory.EnumerateDirectories(bucket!))
                    if (TryOwnedDirectory(Path.GetFileName(directory), "retired-") ||
                        TryOwnedDirectory(Path.GetFileName(directory), "pending-") &&
                        !drafts.Values.Any(draft => directory.Equals(Pending(draft.Id), StringComparison.OrdinalIgnoreCase)))
                        TryClean(directory);
                foreach (var address in attempts.Where(x => x.Value.End <= now).Select(x => x.Key).ToArray())
                    attempts.Remove(address);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            logger.LogWarning("Encrypted cabinet maintenance will retry: {ErrorType}", e.GetType().Name);
        }
    }

    private void Retire(Entry item)
    {
        var path = ItemPath(item.Id);
        var retired = Path.Combine(bucket!, "retired-" + item.Id);
        CheckPath(path);
        CheckPath(retired);
        if (Directory.Exists(path)) Directory.Move(path, retired);
        entries.Remove(item.Id);
        TryClean(retired);
    }

    private void TryClean(string directory)
    {
        try { CleanDirectory(directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { logger.LogWarning("Encrypted cabinet cleanup will retry: {ErrorType}", e.GetType().Name); }
    }

    private static void CleanDirectory(string directory)
    {
        CheckPath(directory);
        if (!Directory.Exists(directory)) return;
        foreach (var name in Enumerable.Range(0, MaxFiles).Select(i => $"{i}.bin").Append(Manifest))
        {
            var path = Path.Combine(directory, name);
            CheckPath(path);
            File.Delete(path);
        }
        Directory.Delete(directory); // Only remove files owned by this feature.
    }

    private IEnumerable<Entry> Active(DateTimeOffset now) => entries.Values.Where(x => x.ExpiresAt > now).OrderByDescending(x => x.CreatedAt);
    private Draft? GetDraft(HttpContext http, string id) =>
        Sender(http) is { } owner && drafts.TryGetValue(owner, out var draft) && draft.Id == id && draft.ValidUntil > DateTimeOffset.UtcNow ? draft : null;
    private void Discard(Draft draft) => CleanDirectory(Pending(draft.Id));
    private long FreeBytes() => new DriveInfo(Path.GetPathRoot(bucket!)!).AvailableFreeSpace;
    private string Pending(string id) => Path.Combine(bucket!, "pending-" + id);
    private string ItemPath(string id) => Path.Combine(bucket!, id);
    private static string Payload(string directory, int index) => Path.Combine(directory, $"{index}.bin");
    private IDataProtector ChunkProtector(string id, int index, long offset) =>
        protector.CreateProtector("chunk", id, index.ToString(CultureInfo.InvariantCulture), offset.ToString(CultureInfo.InvariantCulture));
    private static object OwnView(Entry x) => new { x.Id, x.Code, x.Files, x.ExpiresAt, hasText = !string.IsNullOrWhiteSpace(x.Text) };
    private static IResult Error(string message, int status = 400) => Results.Json(new { message }, statusCode: status);
    private static string NewId() => Guid.NewGuid().ToString("N");
    private static bool ValidId(string id) => Guid.TryParseExact(id, "N", out _);
    private static bool TryOwnedDirectory(string name, string prefix) => name.StartsWith(prefix, StringComparison.Ordinal) && ValidId(name[prefix.Length..]);
    private static bool ValidName(string? name) => name is { Length: > 0 and <= 180 } && name is not ("." or "..") &&
        !string.IsNullOrWhiteSpace(name) && !name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c));
    private static CookieOptions Cookie(HttpContext http, string path, TimeSpan lifetime) => new()
    {
        Path = path, HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Strict, MaxAge = lifetime, IsEssential = true
    };
    private static string? Sender(HttpContext http) =>
        http.Request.Cookies.TryGetValue(SenderCookie, out var token) && token.Length == 64 && token.All(Uri.IsHexDigit)
            ? OwnerHash(token) : null;
    private static string OwnerHash(string token) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token)));
    private static IPAddress? GetAddress(HttpContext http) =>
        http.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } ip ? ip.MapToIPv4() : http.Connection.RemoteIpAddress;
    private static bool Overlaps(string a, string b)
    {
        b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        static bool InPath(string child, string parent) => child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return InPath(a, b) || InPath(b, a);
    }
    private static void CheckPath(string path)
    {
        try { if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Vault path is a reparse point."); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    public void Dispose()
    {
        writerLease?.Dispose();
        writes.Dispose();
        downloads.Dispose();
    }

    private sealed record FileSpec(string Name, long Size);
    private sealed record BeginRequest(string? Text, FileSpec[] Files);
    private sealed record PickupRequest(string Code);
    private sealed record Settings(int RetentionMinutes);
    private sealed record Entry(string Id, string Owner, string Code, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
        string Text, FileSpec[] Files);
    private sealed record AttemptWindow(DateTimeOffset End, int Count);
    private sealed class Draft(string id, string code, DateTimeOffset validUntil)
    {
        public string Id { get; } = id;
        public string Code { get; } = code;
        public DateTimeOffset ValidUntil { get; set; } = validUntil;
        public FileSpec[]? Files { get; set; }
        public long[] Offsets { get; set; } = [];
        public string Text { get; set; } = "";
        public bool Busy { get; set; }
        public long Remaining => Files?.Select((file, index) => file.Size - Offsets[index]).Sum() ?? 0;
    }

    internal sealed class Cleaner(EncryptedCabinet cabinet) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (cabinet.bucket is null) return;
            cabinet.Sweep();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(stoppingToken)) cabinet.Sweep();
        }
    }
}
