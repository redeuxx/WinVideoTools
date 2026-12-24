// Self-check for VideoFingerprint: builds re-encoded, resized and trimmed copies plus unrelated videos
// with ffmpeg, then asserts which ones get grouped together.
// Usage: dotnet run --project tests/SimilarVideosCheck [absolute-path-to-ffmpeg.exe]  (default: ffmpeg on PATH)
using System.Diagnostics;
using WinVideoTools;
using WinVideoTools.SimilarVideos;

var ffmpeg = args.Length > 0 ? args[0] : "ffmpeg";
var dir = Directory.CreateTempSubdirectory("similarcheck-").FullName;
var failed = 0;

void Check(bool ok, string what)
{
    if (!ok) failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}");
}

void Ffmpeg(params string[] a)
{
    var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
    foreach (var x in (string[])["-hide_banner", "-v", "error", "-y", .. a]) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    p.WaitForExit();
    if (p.ExitCode != 0) throw new Exception("ffmpeg failed: " + string.Join(' ', a));
}

string P(string name) => Path.Combine(dir, name);

// DHASH
Check(VideoFingerprint.DHash(new byte[72]) is null, "flat frame has no hash");
var ramp = Enumerable.Range(0, 72).Select(i => (byte)(i % 9 * 30)).ToArray();
Check(VideoFingerprint.DHash(ramp) == ulong.MaxValue, "left-to-right ramp hashes to all ones");

// CROP
const int G = VideoFingerprint.GrabSize;
var picture = Enumerable.Range(0, G * G).Select(i => (byte)(64 + i % G * 2)).ToArray();
var boxed = new byte[G * G];
Array.Copy(picture, 0, boxed, 8 * G, 48 * G); // rows 0-47 of the picture moved down between 8-row bars
Check(VideoFingerprint.CropAndShrink(boxed).SequenceEqual(VideoFingerprint.CropAndShrink(picture[..(48 * G)].Concat(new byte[16 * G]).ToArray())),
      "letterboxed and bottom-barred frames shrink the same");
Check(VideoFingerprint.DHash(VideoFingerprint.CropAndShrink(new byte[G * G])) is null, "all-black frame has no hash");

// SAME FILE
Directory.CreateDirectory(P("real"));
File.WriteAllText(P(@"real\one.mkv"), "same");
File.WriteAllText(P(@"real\two.mkv"), "same");
using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P("junction")}\" \"{P("real")}\"") { RedirectStandardOutput = true })!) link.WaitForExit();
Check(VideoFiles.Identity(P(@"junction\one.mkv")) == VideoFiles.Identity(P(@"real\one.mkv")), "a file reached through a junction is the same file");
Check(VideoFiles.Identity(P(@"real\one.mkv")) != VideoFiles.Identity(P(@"real\two.mkv")), "equal files are still two files");
Check(VideoFiles.Identity(P("gone.mkv")) == P("gone.mkv"), "an unreadable file is identified by its path");
Directory.Delete(P("junction"));

// LISTING
Directory.CreateDirectory(P(@"tree\sub"));
Directory.CreateDirectory(P("outside"));
File.WriteAllText(P(@"tree\sub\one.mkv"), "x");
File.WriteAllText(P(@"outside\two.mkv"), "x");
foreach (var (link, to) in new[] { (@"tree\sub\back", "tree"), (@"tree\out", "outside"), (@"outside\self", "outside") })
{
    using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P(link)}\" \"{P(to)}\"") { RedirectStandardOutput = true })!;
    mk.WaitForExit();
}
var listed = VideoFiles.Find(P("tree"), recurse: true, CancellationToken.None).Select(f => Path.GetRelativePath(P("tree"), f.FullName)).ToList();
Check(listed is [@"out\two.mkv", @"sub\one.mkv"], "junctions are followed once, never in a loop: " + string.Join(", ", listed));
Check(VideoFiles.Find(P("tree"), recurse: false, CancellationToken.None).Count == 0, "subfolders are left out when not recursing");
VideoFiles.Find(Path.GetPathRoot(dir)!, recurse: false, CancellationToken.None); // Throws when a drive root cannot be listed.
Check(true, "a drive root can be listed");
Directory.CreateDirectory(P("nowhere"));
using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P(@"tree\dead")}\" \"{P("nowhere")}\"") { RedirectStandardOutput = true })!) mk.WaitForExit();
Directory.Delete(P("nowhere"));
Check(VideoFiles.Find(P("tree"), recurse: true, CancellationToken.None).Count == 2, "a link that leads nowhere is passed over");
Directory.Delete(P(@"tree\dead"));
using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{P(@"tree\itself")}\" \"{P(@"tree\itself")}\"") { RedirectStandardOutput = true })!) mk.WaitForExit();
Check(Directory.GetDirectories(P("tree")).Length == 3 && VideoFiles.Find(P("tree"), recurse: true, CancellationToken.None).Count == 2, "a link to itself is passed over");
Directory.Delete(P(@"tree\itself"));
foreach (var link in new[] { @"tree\sub\back", @"tree\out", @"outside\self" }) Directory.Delete(P(link));

// GROUPING
Ffmpeg("-f", "lavfi", "-i", "testsrc2=duration=30:size=640x360:rate=25", "-c:v", "libx264", P("a.mp4"));
Ffmpeg("-i", P("a.mp4"), "-vf", "scale=320:180", "-c:v", "libx264", "-crf", "35", P("a small.mkv"));
Ffmpeg("-ss", "1", "-i", P("a.mp4"), "-c:v", "libx264", P("a trimmed.mp4"));
Ffmpeg("-f", "lavfi", "-i", "mandelbrot=size=640x360:rate=25", "-t", "30", "-c:v", "libx264", P("b.mp4"));
Ffmpeg("-i", P("a.mp4"), "-vf", "pad=640:480:0:60:black", "-c:v", "libx264", P("a boxed.mp4"));
Ffmpeg("-i", P("a.mp4"), "-vf", "pad=640:400:0:0:black", "-c:v", "libx264", P("a bottom bar.mkv"));
Ffmpeg("-f", "lavfi", "-i", "testsrc2=duration=90:size=640x360:rate=25", "-c:v", "libx264", P("a longer.mp4"));
Ffmpeg("-f", "lavfi", "-i", "color=black:duration=30:size=640x360:rate=25", "-c:v", "libx264", P("black.mp4"));
Ffmpeg("-f", "lavfi", "-i", "color=black:duration=30:size=640x360:rate=25", "-c:v", "libx264", "-crf", "40", P("black2.mp4"));
// A re-edit for Thorough: intro and a middle scene cut, mildly cropped. Keyframes every second so the timelines are dense.
Ffmpeg("-f", "lavfi", "-i", "mandelbrot=size=320x180:rate=25", "-t", "120", "-c:v", "libx264", "-g", "25", P("c.mp4"));
Ffmpeg("-ss", "20", "-i", P("c.mp4"), "-vf", "select=not(between(t\\,60\\,75)),setpts=N/FRAME_RATE/TB,crop=iw*0.94:ih*0.94",
       "-c:v", "libx264", "-g", "25", P("c edit.mp4"));
Ffmpeg("-f", "lavfi", "-i", "life=size=320x180:rate=25:seed=1:mold=10:ratio=0.1", "-t", "120", "-c:v", "libx264", "-g", "25", P("d.mp4"));

string[] names = ["a.mp4", "a small.mkv", "a trimmed.mp4", "a boxed.mp4", "a bottom bar.mkv", "b.mp4", "a longer.mp4", "black.mp4", "black2.mp4",
                  "c.mp4", "c edit.mp4", "d.mp4"];
var prints = new List<VideoFingerprint>();
foreach (var n in names)
{
    var fp = await VideoFingerprint.ComputeAsync(ffmpeg, P(n), VideoFingerprint.DefaultMaxDrift, MatchMode.Both, CancellationToken.None);
    Console.WriteLine($"      {n,-15} {fp.Width}x{fp.Height} {fp.Duration:0.0}s {fp.Samples.Length} samples {fp.Timeline!.Length} keyframes");
    prints.Add(fp);
}

List<string> Groups(MatchMode mode)
{
    var groups = VideoFingerprint.Group(prints, mode, CancellationToken.None)
        .Select(g => string.Join(", ", g.Select(i => names[i]).Order()))
        .Order()
        .ToList();
    Console.WriteLine($"      {mode} groups: " + string.Join(" | ", groups));
    return groups;
}
const string aCopies = "a bottom bar.mkv, a boxed.mp4, a small.mkv, a trimmed.mp4, a.mp4";
Check(Groups(MatchMode.Quick) is [aCopies], "Quick: only re-encoded, resized, trimmed and letterboxed copies grouped");
Check(Groups(MatchMode.Thorough) is ["c edit.mp4, c.mp4"], "Thorough: re-edit grouped, sparse 30 s timelines too short to judge");
Check(Groups(MatchMode.Both) is [aCopies, "c edit.mp4, c.mp4"], "Both: either kind of match grouped");
Check(prints[0].Covers(MatchMode.Quick, VideoFingerprint.DefaultMaxDrift) && !prints[0].Covers(MatchMode.Quick, 2)
      && prints[0].Covers(MatchMode.Thorough, 2), "a Both fingerprint covers either mode; bursts only at their drift");
var redrift = await VideoFingerprint.ComputeAsync(ffmpeg, P(names[0]), 2, MatchMode.Quick, CancellationToken.None, prints[0]);
Check(redrift.Covers(MatchMode.Both, 2) && ReferenceEquals(redrift.Timeline, prints[0].Timeline),
      "new drift retakes bursts and keeps the timeline");
var thorough = await VideoFingerprint.ComputeAsync(ffmpeg, P(names[0]), 2, MatchMode.Thorough, CancellationToken.None, prints[0]);
Check(thorough.Covers(MatchMode.Both, VideoFingerprint.DefaultMaxDrift) && !thorough.Covers(MatchMode.Quick, 2),
      "Thorough keeps earlier bursts at their own drift");

// DETAILS
Check(prints[0].Codec == "h264", "codec read from stream info");
Check(prints[0].VideoBitrate > 0 && prints[1].VideoBitrate == 0, "video bit rate read from MP4, absent in MKV");
var jpeg = await VideoFingerprint.ScreenshotAsync(ffmpeg, P("a.mp4"), prints[0].Duration / 2, CancellationToken.None);
Check(jpeg is [0xFF, 0xD8, ..], "screenshot is a JPEG");

var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
try
{
    await VideoFingerprint.ComputeAsync(ffmpeg, P("a longer.mp4"), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, cts.Token);
    Check(false, "cancellation throws");
}
catch (OperationCanceledException)
{
    Check(true, "cancellation throws");
}

Directory.Delete(dir, recursive: true);
return failed;
