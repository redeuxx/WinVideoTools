// Self-check for VideoChecker: builds valid and truncated videos with ffmpeg, asserts the verdicts.
// Usage: dotnet run --project tests/VideoCheckerCheck [absolute-path-to-ffmpeg.exe]  (default: ffmpeg on PATH)
using System.Diagnostics;
using WinVideoTools.VideoVerifier;

var ffmpeg = args.Length > 0 ? args[0] : "ffmpeg";
var dir = Directory.CreateTempSubdirectory("videocheck-").FullName;

void Ffmpeg(params string[] a)
{
    var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
    foreach (var x in (string[])["-hide_banner", "-v", "error", "-y", .. a]) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    p.WaitForExit();
    if (p.ExitCode != 0) throw new Exception("ffmpeg failed: " + string.Join(' ', a));
}

void Truncate(string src, string dst)
{
    var bytes = File.ReadAllBytes(Path.Combine(dir, src));
    File.WriteAllBytes(Path.Combine(dir, dst), bytes[..(int)(bytes.Length * 0.6)]);
}

string P(string name) => Path.Combine(dir, name);

Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=10:size=320x240:rate=30", "-f", "lavfi", "-i", "sine=duration=10",
       "-c:v", "libx264", "-c:a", "aac", "-shortest", P("ok.mp4"));
Ffmpeg("-i", P("ok.mp4"), "-c", "copy", "-movflags", "+faststart", P("fast.mp4"));
Ffmpeg("-i", P("ok.mp4"), "-c", "copy", P("ok.mkv"));
Truncate("ok.mp4", "trunc.mp4");
Truncate("fast.mp4", "truncfast.mp4");
Truncate("ok.mkv", "trunc.mkv");
File.Copy(P("ok.mp4"), P("-weird name ü.mp4"));
// Text in names and tags that looks like ffmpeg log output must not be read as such.
Ffmpeg("-i", P("ok.mp4"), "-c", "copy", "-metadata", "title=[error] x", "-metadata", "comment=Duration: 01:00:00.00", P("odd [error] name.mp4"));
// Repeated timestamps play fine but make the null muxer log errors; that must not fail the file.
Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=6:size=320x240:rate=30", "-vf", "setpts='if(between(N,60,90),60,N)/30/TB'",
       "-fps_mode", "passthrough", "-c:v", "libx264", P("dupts.mkv"));
// Damaged bytes mid-file are real decode errors and must still fail.
var clean = File.ReadAllBytes(P("ok.mkv"));
for (var i = clean.Length / 3; i < clean.Length / 3 + 4096; i += 128) clean[i] ^= 0xFF;
File.WriteAllBytes(P("damaged.mkv"), clean);
// A zeroed stretch inside MP4 sample data (incomplete download) loses a few packets: small damage, still valid.
// Zeroing a third of the file is not small.
Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=60:size=320x240:rate=30", "-f", "lavfi", "-i", "sine=duration=60",
       "-c:v", "libx264", "-c:a", "aac", "-shortest", P("long.mp4"));
void Zero(string dst, double from, double to)
{
    var bytes = File.ReadAllBytes(P("long.mp4"));
    Array.Clear(bytes, (int)(bytes.Length * from), (int)(bytes.Length * (to - from)));
    File.WriteAllBytes(P(dst), bytes);
}
Zero("holed.mp4", 0.5, 0.502);
Zero("bighole.mp4", 0.3, 0.6);

// The picture ends halfway while the sound goes on; with only the still last seconds under sound it is fine.
Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=15:size=320x240:rate=30", "-f", "lavfi", "-i", "sine=duration=30", "-c:v", "libx264", "-c:a", "aac", P("halfpicture.mkv"));
Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=27:size=320x240:rate=30", "-f", "lavfi", "-i", "sine=duration=30", "-c:v", "libx264", "-c:a", "aac", P("tail.mkv"));
// A second sound track that runs longer sets the header's length, but is not decoded: flagged, not cut off.
Ffmpeg("-f", "lavfi", "-i", "testsrc=duration=10:size=320x240:rate=30", "-f", "lavfi", "-i", "sine=duration=10", "-f", "lavfi", "-i", "sine=duration=20",
       "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-c:a", "aac", P("long second track.mkv"));
// Lost transport stream packets are only logged as warnings.
Ffmpeg("-f", "lavfi", "-i", "testsrc2=duration=20:size=320x240:rate=25", "-c:v", "mpeg2video", P("full.ts"));
void DropPackets(string dst, int every)
{
    var bytes = File.ReadAllBytes(P("full.ts"));
    File.WriteAllBytes(P(dst), bytes.Chunk(188).Where((_, i) => i <= 50 || i % every != 0).SelectMany(x => x).ToArray());
}
DropPackets("lossy.ts", 1000);
DropPackets("very lossy.ts", 20);

var expected = new Dictionary<string, bool>
{
    ["ok.mp4"] = true, ["fast.mp4"] = true, ["ok.mkv"] = true, ["-weird name ü.mp4"] = true,
    ["odd [error] name.mp4"] = true,
    ["dupts.mkv"] = true, ["damaged.mkv"] = false, ["holed.mp4"] = true, ["bighole.mp4"] = false,
    ["trunc.mp4"] = false, ["truncfast.mp4"] = false, ["trunc.mkv"] = false,
    ["long second track.mkv"] = true, ["halfpicture.mkv"] = true, ["tail.mkv"] = true, ["lossy.ts"] = true, ["very lossy.ts"] = false,
};
// Of the valid ones above, those that must be flagged rather than plain green.
HashSet<string> flagged = ["holed.mp4", "long second track.mkv", "halfpicture.mkv", "lossy.ts"];

var failed = 0;

// Tiny ASF/WMV glitches seen in files that play fine are minor; big overruns and other errors are not.
foreach (var (msg, minor) in new (string, bool)[]
{
    ("packet_obj_size -1779179237 invalid", true),
    ("Error or Bits overconsumption: 140840 > 140832 at 30x40", true),
    ("Error or Bits overconsumption: 150000 > 140832 at 30x40", false),
    ("Invalid NAL unit size (1234 > 567).", false),
})
{
    var ok = VideoChecker.IsMinorError(msg) == minor;
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  minor={minor}  {msg}");
}
foreach (var (name, valid) in expected)
{
    var r = await VideoChecker.CheckAsync(ffmpeg, P(name), 0.01, null, CancellationToken.None);
    var ok = r.IsValid == valid && r.HasMinorErrors == flagged.Contains(name);
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name,-20} valid={r.IsValid} flagged={r.HasMinorErrors}  {r.Summary}");
}

// A file that cannot be read gets no verdict.
using (File.Open(P("ok.mkv"), FileMode.Open, FileAccess.Read, FileShare.None))
    foreach (var name in (string[])["gone.mkv", "ok.mkv"])
    {
        var thrown = false;
        try { await VideoChecker.CheckAsync(ffmpeg, P(name), 0.01, null, CancellationToken.None); }
        catch (IOException) { thrown = true; }
        if (!thrown) failed++;
        Console.WriteLine($"{(thrown ? "PASS" : "FAIL")}  unreadable {name} is an error, not a verdict");
    }

Directory.Delete(dir, recursive: true);
return failed;
