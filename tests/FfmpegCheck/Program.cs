// Self-check for the ffmpeg downloader and startup check: a wrong hash or an oversized response must
// be rejected and leave nothing behind, and an exe that does not run must be reported.
// With --full, also downloads the real pinned build (about 250 MB).
// Usage: dotnet run --project tests/FfmpegCheck [path-to-working-ffmpeg.exe] [--full]
using System.Security.Cryptography;
using WinVideoTools;

const string SmallUrl = "https://www.gyan.dev/ffmpeg/builds/release-version";
var dir = Directory.CreateTempSubdirectory("ffmpegcheck-").FullName;
var failed = 0;

void Check(string name, bool ok, string detail = "")
{
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok || detail == "" ? "" : "  " + detail)}");
}

async Task<Exception?> Try(Func<Task> run)
{
    try { await run(); return null; } catch (Exception ex) { return ex; }
}

var ex = await Try(() => Ffmpeg.DownloadAsync(SmallUrl, new string('0', 64), 1 << 20, dir, null, CancellationToken.None));
Check("wrong hash is rejected", ex is InvalidDataException && ex.Message.Contains("SHA-256"), ex?.Message ?? "no error");
Check("nothing left after rejection", Directory.GetFiles(dir).Length == 0, string.Join(", ", Directory.GetFiles(dir)));

ex = await Try(() => Ffmpeg.DownloadAsync(SmallUrl, new string('0', 64), 2, dir, null, CancellationToken.None));
Check("oversized download is cut off", ex is InvalidDataException && ex.Message.Contains("larger"), ex?.Message ?? "no error");

// A local server hands out a small archive, so a good download and a cancel during extraction can both be tried.
using (var zipped = new MemoryStream())
{
    using (var zip = new System.IO.Compression.ZipArchive(zipped, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("ffmpeg-x/bin/ffmpeg.exe").Open()) entry.Write("stub"u8);
    var bytes = zipped.ToArray();
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/";
    async Task ServeOnceAsync()
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var s = client.GetStream();
        _ = await s.ReadAsync(new byte[4096]);
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
        await s.WriteAsync(bytes);
    }
    var hash = Convert.ToHexString(SHA256.HashData(bytes));

    var good = Path.Combine(dir, "good");
    var serving = ServeOnceAsync();
    ex = await Try(() => Ffmpeg.DownloadAsync(url, hash, bytes.Length, good, null, CancellationToken.None));
    await serving;
    Check("good archive is extracted, nothing else left", ex is null && Directory.GetFiles(good).Select(Path.GetFileName).SequenceEqual(["ffmpeg.exe"]), ex?.Message ?? "");

    var late = Path.Combine(dir, "late");
    using var cts = new CancellationTokenSource();
    serving = ServeOnceAsync();
    // Cancelled by the last progress report, once every byte has arrived.
    ex = await Try(() => Ffmpeg.DownloadAsync(url, hash, bytes.Length, late, new CancelAtEnd(cts), cts.Token));
    await serving;
    Check("late cancel installs nothing", ex is OperationCanceledException && Directory.GetFiles(late).Length == 0, ex?.Message ?? "no error");
    listener.Stop();
}

var fake = Path.Combine(dir, "fake.exe");
File.WriteAllText(fake, "not a program");
var probe = await Ffmpeg.ProbeAsync(fake);
Check("non-working exe is reported", probe?.Contains("could not be started") == true, probe ?? "reported as working");
File.Delete(fake);

if (args.FirstOrDefault(a => a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) is { } given)
    Check("given ffmpeg passes the startup check", await Ffmpeg.ProbeAsync(given) is null, await Ffmpeg.ProbeAsync(given) ?? "");

if (args.Contains("--full"))
{
    // A scratch folder, so the real per-user copy is not touched.
    var real = Path.Combine(dir, "real");
    ex = await Try(() => Ffmpeg.DownloadAsync(Ffmpeg.Url, Ffmpeg.Sha256, Ffmpeg.DownloadBytes, real, null, CancellationToken.None));
    Check("real download succeeds", ex is null, ex?.Message ?? "");
    var exe = Path.Combine(real, "ffmpeg.exe");
    Check("ffmpeg.exe and LICENSE.txt extracted, zip removed",
        File.Exists(exe) && File.Exists(Path.Combine(real, "LICENSE.txt")) && !File.Exists(Path.Combine(real, "download.zip.part")),
        string.Join(", ", Directory.Exists(real) ? Directory.GetFiles(real).Select(Path.GetFileName) : []));
    if (File.Exists(exe))
        Console.WriteLine($"      ffmpeg.exe sha256 {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))).ToLowerInvariant()}");
}

Directory.Delete(dir, recursive: true);
return failed;

sealed class CancelAtEnd(CancellationTokenSource cts) : IProgress<double>
{
    public void Report(double value) { if (value >= 1) cts.Cancel(); }
}
