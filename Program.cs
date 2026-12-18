using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

const int Port = 5055;

using var singleInstanceMutex = new Mutex(
    initiallyOwned: true,
    name: @"Local\DropTray_SingleInstance_5055",
    createdNew: out bool createdNew);

if (!createdNew)
{
    Console.WriteLine("DropTray is already running.");
    return;
}

// One random token per launch (128 bits, URL-safe), rotatable at runtime.
var tokenHolder = new TokenState(NewToken());
string uploadDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "DropTray");
Directory.CreateDirectory(uploadDir);
string outboxDir = Path.Combine(uploadDir, "Outbox");   // files staged for the phone
Directory.CreateDirectory(outboxDir);

var uploadLock = new SemaphoreSlim(1, 1);
var tracker = new TransferTracker();

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(o =>
{
    o.ListenAnyIP(Port);
    o.Limits.MaxRequestBodySize = null;            // allow multi-GB uploads
    o.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(1);
});
var app = builder.Build();

// Reject anything not under /{currentToken}/
app.Use(async (ctx, next) =>
{
    var currentToken = tokenHolder.Value;
    var path = ctx.Request.Path.Value ?? "/";
    var prefix = "/" + currentToken;
    if (path == prefix || path.StartsWith(prefix + "/"))
    {
        ctx.Request.Path = path.Length == prefix.Length ? "/" : path[prefix.Length..];
        await next();
    }
    else
    {
        ctx.Response.StatusCode = 404;
    }
});
app.UseRouting();   // must come AFTER the token middleware so routes see the stripped path

app.MapGet("/", async ctx =>
{
    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html");
    if (s is null)
    {
        ctx.Response.StatusCode = 500;
        return;
    }
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await s.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
});

app.MapGet("/fonts/DePixelKlein.ttf", async ctx =>
{
    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("DePixelKlein.ttf");
    if (s is null) { ctx.Response.StatusCode = 404; return; }
    ctx.Response.ContentType = "font/ttf";
    ctx.Response.Headers.CacheControl = "public, max-age=86400";
    await s.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
});

app.MapPost("/upload", async ctx =>
{
    ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;

    if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mt) ||
        !mt.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
        string.IsNullOrWhiteSpace(mt.Boundary.Value))
    {
        ctx.Response.StatusCode = 400;
        return;
    }

    var reader = new MultipartReader(mt.Boundary.Value!.Trim('"'), ctx.Request.Body);
    var saved = new List<string>();

    while (await reader.ReadNextSectionAsync(ctx.RequestAborted) is { } section)
    {
        var cd = section.GetContentDispositionHeader();
        if (cd == null || !cd.IsFileDisposition()) continue;

        string name = SafeFileName(cd.FileName.Value ?? cd.FileNameStar.Value ?? "file");

        string dest;
        FileStream fs;
        await uploadLock.WaitAsync(ctx.RequestAborted);
        try
        {
            dest = UniquePath(uploadDir, name);
            // Streamed straight to disk in 80 KB chunks: RAM stays flat.
            fs = new FileStream(dest, FileMode.CreateNew, FileAccess.Write,
                                FileShare.None, 81920, useAsync: true);
        }
        finally
        {
            uploadLock.Release();
        }

        long totalBytes = 0;
        var buf = new byte[81920];
        tracker.Start(name, null);

        await using (fs)
        {
            try
            {
                int read;
                while ((read = await section.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), ctx.RequestAborted);
                    totalBytes += read;
                    tracker.Report(name, totalBytes, null);
                }
                tracker.Finish(name, totalBytes, totalBytes);
            }
            catch (Exception ex)
            {
                fs.Close();
                File.Delete(dest);
                tracker.Finish(name, totalBytes, null, ex.Message);
                throw;   // don't keep partial files
            }
        }

        saved.Add(Path.GetFileName(dest));
        Console.WriteLine($"  received: {Path.GetFileName(dest)}");
    }
    await ctx.Response.WriteAsJsonAsync(new { saved }, ctx.RequestAborted);
});

app.MapGet("/ping", () => Results.Ok(new { ok = true }));

// PC -> phone: list staged files
app.MapGet("/files", () =>
    new DirectoryInfo(outboxDir).EnumerateFiles()
        .Where(f => !f.Attributes.HasFlag(FileAttributes.Hidden))
        .OrderByDescending(f => f.LastWriteTimeUtc)
        .Select(f => new { name = f.Name, size = f.Length }));

// PC -> phone: download. Only a bare file name is accepted, so no path traversal.
app.MapGet("/download", (string name) =>
{
    string safe = Path.GetFileName(name);
    string full = Path.Combine(outboxDir, safe);
    if (safe != name || !File.Exists(full)) return Results.NotFound();
    // fileDownloadName => Content-Disposition: attachment (iOS saves instead of previewing).
    return Results.File(full, "application/octet-stream", safe, enableRangeProcessing: true);
});

// Clipboard: phone -> PC (set) and PC -> phone (get). Text only, capped in size.
app.MapPost("/clip/set", async (HttpContext ctx) =>
{
    var body = await ctx.Request.ReadFromJsonAsync<ClipBody>(ctx.RequestAborted);
    string text = body?.Text ?? "";
    if (text.Length > ClipboardBridge.MaxChars) return Results.StatusCode(413);
    if (!ClipboardBridge.Supported) return Results.StatusCode(501);
    bool ok = await ClipboardBridge.SetAsync(text);
    return ok ? Results.Ok(new { chars = text.Length }) : Results.StatusCode(500);
});

app.MapGet("/clip/get", async () =>
{
    if (!ClipboardBridge.Supported) return Results.StatusCode(501);
    string? text = await ClipboardBridge.GetAsync();
    return text is null ? Results.StatusCode(500) : Results.Ok(new { text });
});

static async Task WriteEmbeddedAsset(HttpContext ctx, string resourceName, string contentType)
{
    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
    if (s is null) { ctx.Response.StatusCode = 404; return; }
    using var ms = new MemoryStream();
    await s.CopyToAsync(ms, ctx.RequestAborted);
    ctx.Response.ContentType = contentType;
    ctx.Response.ContentLength = ms.Length;
    ctx.Response.Headers.CacheControl = "public, max-age=86400";
    ms.Position = 0;
    await ms.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
}

app.MapGet("/assets/logo.png", (HttpContext ctx) => WriteEmbeddedAsset(ctx, "assets.logo.png", "image/png"));
app.MapGet("/assets/tablogo.png", (HttpContext ctx) => WriteEmbeddedAsset(ctx, "assets.tablogo.png", "image/png"));

string ip = GetLanIp();
string BuildUrl(string t) => $"http://{ip}:{Port}/{t}/";
string url = BuildUrl(tokenHolder.Value);

Console.WriteLine("\n  DropTray is running.");
Console.WriteLine($"  Open on your phone (same Wi-Fi):\n\n    {url}\n");
Console.WriteLine($"  Saving uploads to: {uploadDir}");
Console.WriteLine($"  Drop files to send to the phone in: {outboxDir}\n");
PrintQr(url);

using var cts = new CancellationTokenSource();
var serverTask = app.RunAsync(cts.Token);

var uiThread = new Thread(() =>
{
    TrayUi.Run(
        url,
        Port,
        uploadDir,
        outboxDir,
        stopServer: () =>
        {
            cts.Cancel();
            try { serverTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
        },
        resetConnection: () =>
        {
            var nextToken = NewToken();
            tokenHolder.Value = nextToken;
            return BuildUrl(nextToken);
        },
        getTransfer: tracker.Read);
});
uiThread.SetApartmentState(ApartmentState.STA);
uiThread.IsBackground = false;
uiThread.Start();
uiThread.Join();

try { await serverTask; }
catch (OperationCanceledException) { }

TrayUi.Run(
    url,
    Port,
    uploadDir,
    outboxDir,
    stopServer: () =>
    {
        cts.Cancel();
        try { serverTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
    },
    resetConnection: () =>
    {
        var nextToken = NewToken();
        tokenHolder.Value = nextToken;
        return BuildUrl(nextToken);
    });

try { await serverTask; }
catch (OperationCanceledException) { }

// ---------- helpers ----------

static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

static void PrintQr(string text)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var gen = new QRCoder.QRCodeGenerator();
    using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.L);
    // Polarity is swapped on purpose: terminals are dark, so the "paper" must be the light blocks.
    Console.WriteLine(new QRCoder.AsciiQRCode(data).GetGraphic(1, "  ", "██"));
}

static string SafeFileName(string raw)
{
    // Strip any path the client sent, then invalid chars.
    string n = Path.GetFileName(raw.Replace('\\', '/'));
    foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
    n = n.Trim().TrimEnd('.');
    return n.Length == 0 ? "file" : n;
}

static string UniquePath(string dir, string name)
{
    string p = Path.Combine(dir, name);
    string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
    for (int i = 1; File.Exists(p); i++) p = Path.Combine(dir, $"{stem} ({i}){ext}");
    return p;
}

static string GetLanIp()
{
    // UDP "connect" sends no packets; it just makes the OS pick the outbound interface.
    try
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect("8.8.8.8", 80);
        if (s.LocalEndPoint is IPEndPoint ep) return ep.Address.ToString();
    }
    catch { /* no default route: fall through */ }

    // Fallback: first private IPv4 on an interface that is up, skipping typical virtual ones.
    foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
    {
        if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
        var d = ni.Description + ni.Name;
        if (d.Contains("vEthernet") || d.Contains("WSL") || d.Contains("VirtualBox") ||
            d.Contains("VMware") || d.Contains("Hyper-V") || d.Contains("Loopback")) continue;
        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            if (ua.Address.AddressFamily == AddressFamily.InterNetwork) return ua.Address.ToString();
    }
    return "127.0.0.1";
}

sealed class TokenState(string initial)
{
    volatile string _value = initial;
    public string Value { get => _value; set => _value = value; }
}

record ClipBody(string? Text);

static class ClipboardBridge
{
    public const int MaxChars = 20000;   // keeps the PowerShell command line under Windows' limit
    public static bool Supported => OperatingSystem.IsWindows();

    public static async Task<bool> SetAsync(string text)
    {
        string b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        string script = "Set-Clipboard -Value ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + b64 + "')))";
        var (code, _) = await RunPs(script);
        return code == 0;
    }

    public static async Task<string?> GetAsync()
    {
        string script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $t = Get-Clipboard -Raw; if ($t) { [Console]::Out.Write($t) }";
        var (code, output) = await RunPs(script);
        if (code != 0) return null;
        return output.Length > MaxChars ? output[..MaxChars] : output;
    }

    static async Task<(int, string)> RunPs(string script)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, ""); }
        return (p.ExitCode, await outTask);
    }
}

sealed class TransferTracker
{
    readonly object _lock = new();
    public record Snapshot(string FileName, long Sent, long? Total, bool Done, string? Error, long UpdatedUtcMs);
    Snapshot? _current;

    public void Start(string fileName, long? total)
    {
        lock (_lock) _current = new Snapshot(fileName, 0, total, false, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public void Report(string fileName, long sent, long? total)
    {
        lock (_lock) _current = new Snapshot(fileName, sent, total, false, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public void Finish(string fileName, long sent, long? total, string? error = null)
    {
        lock (_lock) _current = new Snapshot(fileName, sent, total, true, error, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public Snapshot? Read()
    {
        lock (_lock) return _current;
    }
}