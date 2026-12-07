using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

internal static class CabinetZip
{
    public const int MaxEntries = 20;
    private static readonly SemaphoreSlim Slots = new(2);

    public static IResult Download(HttpContext http, string archiveName, ILogger logger,
        Func<List<Source>, IResult?> prepare)
    {
        if (!Slots.Wait(0))
            return Results.Json(new { message = "正在打包的下载过多，请稍后重试。" }, statusCode: 429);

        var lease = new ArchiveLease();
        var registered = false;
        try
        {
            if (prepare(lease.Sources) is { } error) return error;
            http.Response.RegisterForDispose(lease);
            registered = true;
            http.Response.Headers["X-Accel-Buffering"] = "no";
            return Results.Stream(async body =>
            {
                // .NET 8 ZIP metadata is written synchronously. Enable this only on this bounded download.
                if (http.Features.Get<IHttpBodyControlFeature>() is { } control)
                    control.AllowSynchronousIO = true;
                http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                try
                {
                    using var zip = new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var source in lease.Sources)
                    {
                        http.RequestAborted.ThrowIfCancellationRequested();
                        var item = zip.CreateEntry(UniqueName(source.Name, names), CompressionLevel.NoCompression);
                        await using var destination = item.Open();
                        if (source.Copy is { } copy)
                            await copy(destination, http.RequestAborted);
                        else
                            await source.Input.CopyToAsync(destination, http.RequestAborted);
                    }
                }
                catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { }
                catch (Exception error) when (error is IOException or CryptographicException)
                {
                    logger.LogWarning("Cabinet archive download stopped: {ErrorType}", error.GetType().Name);
                    http.Abort();
                }
            }, "application/zip", archiveName);
        }
        finally
        {
            if (!registered) lease.Dispose();
        }
    }

    private static string UniqueName(string value, HashSet<string> names)
    {
        var name = new string(value.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c)
            .ToArray()).Trim(' ', '.');
        if (name.Length == 0) name = "共享内容";
        var device = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) &&
            "123456789¹²³".Contains(device[3]))
            name = "_" + name;
        if (names.Add(name)) return name;
        var extension = Path.GetExtension(name);
        var stem = name[..(name.Length - extension.Length)];
        for (var number = 2; ; number++)
        {
            var candidate = $"{stem} ({number}){extension}";
            if (names.Add(candidate)) return candidate;
        }
    }

    internal sealed record Source(string Name, Stream Input, Func<Stream, CancellationToken, Task>? Copy = null);

    private sealed class ArchiveLease : IDisposable
    {
        public List<Source> Sources { get; } = [];

        public void Dispose()
        {
            try { foreach (var source in Sources) source.Input.Dispose(); }
            finally { Slots.Release(); }
        }
    }
}
