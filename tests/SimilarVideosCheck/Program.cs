// Self-check for VideoFingerprint: builds re-encoded, resized and trimmed copies plus unrelated videos
// with ffmpeg, then asserts which ones get grouped together.
// Usage: dotnet run --project tests/SimilarVideosCheck [absolute-path-to-ffmpeg.exe]  (default: ffmpeg on PATH)
using System.Diagnostics;
using WinVideoTools;
using WinVideoTools.SimilarVideos;
using WinVideoTools.VideoVerifier;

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

// BEST COPY
// A cut off copy is smaller, claims its full length and still matches; it must never be the one kept.
Ffmpeg("-i", P("a.mp4"), "-c", "copy", "-movflags", "+faststart", P("a fast.mp4"));
var whole = File.ReadAllBytes(P("a fast.mp4"));
File.WriteAllBytes(P("a cut.mp4"), whole[..(int)(whole.Length * 0.7)]);
foreach (var mode in (MatchMode[])[MatchMode.Quick, MatchMode.Thorough])
    Check((await VideoFingerprint.ComputeAsync(ffmpeg, P("a cut.mp4"), VideoFingerprint.DefaultMaxDrift, mode, CancellationToken.None)).Incomplete, $"{mode}: cut off copy noticed");
var cut = await VideoFingerprint.ComputeAsync(ffmpeg, P("a cut.mp4"), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None);
Check(cut.IsSimilarTo(prints[0], MatchMode.Quick), "cut off copy still matches the whole one");
Check(prints.All(p => !p.Incomplete), "whole files are not taken for cut off");
Ffmpeg("-f", "lavfi", "-i", "testsrc2=duration=60:size=320x180:rate=25", "-f", "lavfi", "-i", "sine=duration=66", "-c:v", "libx264", "-c:a", "aac", P("sound tail.mp4"));
Ffmpeg("-i", P("sound tail.mp4"), "-map", "0:v", "-c", "copy", P("far keyframes.ts"));
Ffmpeg("-f", "lavfi", "-i", "testsrc2=duration=60:size=320x180:rate=1/4", "-c:v", "libx264", P("slides.mp4"));
Ffmpeg("-i", P("sound tail.mp4"), "-f", "lavfi", "-i", "sine=duration=90", "-map", "0:v", "-map", "0:a", "-map", "1", "-c:v", "copy", "-c:a", "aac", P("second sound.mkv"));
foreach (var n in (string[])["sound tail.mp4", "far keyframes.ts", "slides.mp4", "second sound.mkv"])
    Check(!(await VideoFingerprint.ComputeAsync(ffmpeg, P(n), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None)).Incomplete, $"{n} is not taken for cut off");
var mkv = File.ReadAllBytes(P("a small.mkv"));
File.WriteAllBytes(P("cut.mkv"), mkv[..(int)(mkv.Length * 0.7)]);
Check((await VideoFingerprint.ComputeAsync(ffmpeg, P("cut.mkv"), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None)).Incomplete, "cut off MKV noticed");
// Chapters are a track of their own, stored early, whose last entry lasts to the end and so survives the cut.
File.WriteAllText(P("chapters.txt"), ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1\nSTART=0\nEND=10\ntitle=one\n[CHAPTER]\nTIMEBASE=1/1\nSTART=10\nEND=60\ntitle=two\n");
Ffmpeg("-i", P("sound tail.mp4"), "-i", P("chapters.txt"), "-map_metadata", "1", "-t", "60", "-c", "copy", "-movflags", "+faststart", P("chaptered.mp4"));
var chaptered = File.ReadAllBytes(P("chaptered.mp4"));
File.WriteAllBytes(P("chaptered cut.mp4"), chaptered[..(chaptered.Length / 2)]);
var pair = new List<(string Name, VideoFingerprint Print, long Size)>();
foreach (var n in (string[])["chaptered cut.mp4", "chaptered.mp4"])
    pair.Add((n, await VideoFingerprint.ComputeAsync(ffmpeg, P(n), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None), new FileInfo(P(n)).Length));
Check(pair[0].Print.Incomplete && VideoFingerprint.BestFirst(pair, c => c.Print, c => c.Size)[0].Name == "chaptered.mp4", "cut off copy with chapters ranks below the whole one");
Check(await VideoChecker.DataEndAsync(ffmpeg, P("chaptered cut.mp4"), "0", CancellationToken.None) > 55, "its chapters do reach the end");
// Half the picture is gone but the sound runs to the end, so the file is not cut off, only worse.
Ffmpeg("-t", "30", "-i", P("sound tail.mp4"), "-i", P("sound tail.mp4"), "-map", "0:v", "-map", "1:a", "-c", "copy", P("half picture.mp4"));
var halves = new List<(string Name, VideoFingerprint Print, long Size)>();
foreach (var n in (string[])["half picture.mp4", "sound tail.mp4", "slides.mp4"])
    halves.Add((n, await VideoFingerprint.ComputeAsync(ffmpeg, P(n), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None), new FileInfo(P(n)).Length));
Check(!halves[0].Print.Incomplete && Math.Abs(halves[0].Print.PictureEnd - 30) < 2, "picture that stops halfway noticed");
Check(Math.Abs(halves[1].Print.PictureEnd - 60) < 2 && halves[2].Print.PictureEnd == halves[2].Print.Duration, "whole picture measured to its end");
Check(halves[0].Size < halves[1].Size && VideoFingerprint.BestFirst(halves[..2], c => c.Print, c => c.Size)[0].Name == "sound tail.mp4", "copy missing half its picture ranks below the whole one");
// The same whole picture under sound tails of different lengths, on either side of what counts as reaching the end.
Ffmpeg("-i", P("sound tail.mp4"), "-t", "64.5", "-vf", "scale=160:90", "-c:v", "libx264", "-c:a", "aac", P("shorter tail.mp4"));
var tails = new List<(string Name, VideoFingerprint Print, long Size)>();
foreach (var n in (string[])["shorter tail.mp4", "sound tail.mp4"])
    tails.Add((n, await VideoFingerprint.ComputeAsync(ffmpeg, P(n), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None), new FileInfo(P(n)).Length));
Check(tails[0].Print.Duration > 64 && VideoFingerprint.BestFirst(tails, c => c.Print, c => c.Size)[0].Name == "sound tail.mp4", "sound tails do not outrank a sharper picture");
VideoFingerprint Copy(double duration, int width, bool incomplete = false) => new(duration, width, width, "h264", []) { Incomplete = incomplete };
string Best(params (string Name, VideoFingerprint Print, long Size)[] copies) =>
    string.Join(" ", VideoFingerprint.BestFirst(copies, c => c.Print, c => c.Size).Select(c => c.Name));
Check(Best(("cut", Copy(100, 900, true), 1), ("clip", Copy(20, 800), 2), ("big", Copy(100, 700), 9), ("small", Copy(99, 700), 5), ("cut ts", Copy(93, 700), 4), ("low", Copy(100, 300), 1))
      == "small big low clip cut ts cut", "best copy: whole, full length, sharpest, then smallest");
// Readable header, no video data at all.
var header = whole[..(whole.AsSpan().IndexOf("mdat"u8) + 8)];
File.WriteAllBytes(P("a header.mp4"), header);
try
{
    await VideoFingerprint.ComputeAsync(ffmpeg, P("a header.mp4"), VideoFingerprint.DefaultMaxDrift, MatchMode.Quick, CancellationToken.None);
    Check(false, "a file with no readable frames is an error");
}
catch (InvalidDataException) { Check(true, "a file with no readable frames is an error"); }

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
