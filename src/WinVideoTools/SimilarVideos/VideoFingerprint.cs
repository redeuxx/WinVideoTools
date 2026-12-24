using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using WinVideoTools.VideoVerifier;

namespace WinVideoTools.SimilarVideos;

/// <summary>How a scan decides two videos are the same. The order matches the items of the page's Match box.</summary>
public enum MatchMode
{
    /// <summary>Bursts at fixed points: same edit, re-encoded, resized, letterboxed or slightly trimmed.</summary>
    Quick,
    /// <summary>Keyframes through the whole video: also different edits, cut intros, and clips of a longer video.</summary>
    Thorough,
    /// <summary>Either of the above.</summary>
    Both,
}

/// <summary>
/// A perceptual fingerprint built from 64-bit difference hashes of frames, with black bars cropped first.
/// Quick: short bursts sampled evenly through the video, so it survives re-encoding, resizing, container changes,
/// letterboxing and small trims. Thorough: a keyframe timeline, matched by runs of frames at a steady time offset,
/// which also survives cut or rearranged scenes and mild crops. Neither detects mirrored or heavily cropped copies.
/// </summary>
public sealed partial record VideoFingerprint(double Duration, int Width, int Height, string Codec, ulong[][] Samples)
{
    public const int SampleCount = 10;
    // Each sample is a burst of frames spanning twice the allowed drift, so copies whose sample times drift
    // apart (durations differ slightly, or a few seconds were cut from the start) still compare the same moment.
    public const double DefaultMaxDrift = 1, MaxMaxDrift = 10;
    private const int BurstFps = 10;

    /// <summary>The drift, in seconds, the bursts were sized for. Fingerprints only compare well with the same setting.</summary>
    public double MaxDrift { get; init; }

    /// <summary>Video stream bit rate in kb/s as the container reports it; 0 when it does not (MKV, WebM).</summary>
    public int VideoBitrate { get; init; }

    /// <summary>Nothing decodes near the end the header claims, so this copy is probably cut off.</summary>
    public bool Incomplete { get; init; }

    /// <summary>Where the picture stops, in seconds. Before <see cref="Duration"/> when only the sound runs to the end.</summary>
    public double PictureEnd { get; init; } = Duration;

    /// <summary>Keyframe hashes by time in seconds, for Thorough matching; null when not computed.</summary>
    public (double Time, ulong Hash)[]? Timeline { get; init; }

    // Keyframes closer together than this are skipped, so videos with frequent keyframes stay cheap to compare.
    private const int TimelineSpacing = 4;
    // Two matched keyframes agree when their times in both videos moved apart by the same amount, give or take this.
    // Loose, because keyframes of different encodes rarely land on the same moment.
    private const double OffsetTolerance = 15;
    // Share of the sparser timeline's keyframes that must sit in such agreeing runs. Unrelated videos, even from
    // the same studio and sets, measured below 0.07; re-releases with cut intros and mild crops 0.25 to 0.7.
    private const double MinTimelineFraction = 0.2;
    private const int MinTimelineMatches = 8;

    /// <summary>True when this fingerprint holds what <paramref name="mode"/> compares, so a scan can reuse it.</summary>
    public bool Covers(MatchMode mode, double maxDrift) =>
        (mode == MatchMode.Thorough || Samples.Length == SampleCount && MaxDrift == maxDrift)
        && (mode == MatchMode.Quick || Timeline is not null);

    // Bits (of 64) two frame hashes may differ by and still count as the same picture.
    private const int MaxFrameDistance = 10;
    // Share of the sparser video's frames that must find a match in the other video.
    private const double MinMatchFraction = 0.6;
    private const int MinMatches = 3;
    // Durations must be within this, so a short clip never matches the full video it came from.
    private const double DurationToleranceFraction = 0.1;
    private const double MinDurationToleranceSeconds = 2;
    // Frames flatter than this (black, fades, solid titles) carry no information and would match everything.
    private const int MinContrast = 24;

    private const int HashWidth = 9, HashHeight = 8;
    // Frames are grabbed at this square size so black bars can be cropped before hashing.
    internal const int GrabSize = 64;
    // An edge row or column counts as a letterbox or pillarbox bar when this share of it is darker than BorderLuma.
    // Below 1 so a watermark sitting inside a bar does not stop the crop.
    private const int BorderLuma = 32;
    private const double BorderDarkFraction = 0.75;

    [GeneratedRegex(@"^\s*Stream #\d+:\d+.*?: Video: (\w+).*?, (\d{2,5})x(\d{2,5})")]
    private static partial Regex VideoStreamLine();

    [GeneratedRegex(@", (\d+) kb/s")]
    private static partial Regex StreamBitrate();

    [GeneratedRegex(@"Parsed_showinfo.*? n:\s*(\d+) .*?pts_time:(-?[\d.]+)")]
    private static partial Regex ShowinfoLine();

    /// <param name="reuse">An earlier fingerprint of the same unchanged file. Its bursts (when taken at this drift) and its
    /// timeline are kept, so switching mode or drift computes only what is missing rather than reading the whole file again.</param>
    public static async Task<VideoFingerprint> ComputeAsync(string ffmpegPath, string file, double maxDrift, MatchMode mode, CancellationToken ct,
        VideoFingerprint? reuse = null)
    {
        maxDrift = Math.Clamp(maxDrift, 0.1, MaxMaxDrift);
        // With no output ffmpeg just prints the input info and exits non-zero; that is expected.
        var (_, info) = await RunFfmpegAsync(ffmpegPath, ["-i", "file:" + file], ct).ConfigureAwait(false);
        double duration = 0;
        int width = 0, height = 0, bitrate = 0;
        var codec = "";
        foreach (var line in info.Split('\n'))
        {
            if (duration == 0 && VideoChecker.TryParseDuration(line, out var d)) duration = d;
            else if (width == 0 && VideoStreamLine().Match(line) is { Success: true } m)
            {
                codec = m.Groups[1].Value;
                width = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                height = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                if (StreamBitrate().Match(line) is { Success: true } b) int.TryParse(b.Groups[1].Value, CultureInfo.InvariantCulture, out bitrate);
            }
        }
        if (duration <= 0 || width == 0) throw new InvalidDataException("Could not read video duration or resolution.");

        const int frameSize = GrabSize * GrabSize;
        var (incomplete, pictureEnd) = reuse is not null ? (reuse.Incomplete, reuse.PictureEnd)
            : await FindEndAsync(ffmpegPath, file, duration, ct).ConfigureAwait(false);
        var samples = new List<ulong[]>(SampleCount);
        // Thorough needs no bursts, but keeps any earlier ones, with the drift they were taken at, for a later Quick scan.
        var keepBursts = mode == MatchMode.Thorough || reuse?.Covers(MatchMode.Quick, maxDrift) == true;
        if (keepBursts)
        {
            samples.AddRange(reuse?.Samples ?? []);
            maxDrift = reuse?.MaxDrift ?? maxDrift;
        }
        var decoded = keepBursts;
        var lastError = "";
        for (var i = 0; i < (keepBursts ? 0 : SampleCount); i++)
        {
            var start = Math.Max(0, duration * (i + 0.5) / SampleCount - maxDrift);
            // -ss before -i seeks by keyframe then decodes forward, so only a few seconds are read.
            var (frames, err) = await RunFfmpegAsync(ffmpegPath,
            [
                "-loglevel", "error", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture), "-i", "file:" + file,
                "-map", "0:v:0", "-frames:v", ((int)Math.Ceiling(2 * maxDrift * BurstFps)).ToString(CultureInfo.InvariantCulture),
                "-vf", $"fps={BurstFps},scale={GrabSize}:{GrabSize}:flags=area,format=gray",
                "-f", "rawvideo", "pipe:1",
            ], ct).ConfigureAwait(false);
            var burst = Enumerable.Range(0, frames.Length / frameSize)
                .Select(f => DHash(CropAndShrink(frames.AsSpan(f * frameSize, frameSize))))
                .OfType<ulong>()
                .ToArray();
            // Kept even when empty (all flat frames), so sample i is the same moment in every fingerprint.
            samples.Add(burst);
            decoded |= frames.Length >= frameSize;
            if (err.Trim() is { Length: > 0 } e) lastError = e.Split('\n')[^1].Trim();
        }
        if (!decoded)
        {
            // Not one frame, not even a flat one: the file could not be read. Thrown, or left out in Both so the timeline
            // can still match, rather than cached as a fingerprint that never matches anything.
            if (mode == MatchMode.Quick) throw new InvalidDataException(lastError.Length > 0 ? lastError : "No frames decoded.");
            samples.Clear();
        }
        var timeline = reuse?.Timeline;
        if (timeline is null && mode != MatchMode.Quick)
        {
            // In Both, a file with no readable keyframes still matches on bursts; Covers stays false, so a refresh retries the timeline.
            // Thorough has nothing else to match on, so there the file counts as unreadable.
            try { timeline = await TimelineAsync(ffmpegPath, file, ct).ConfigureAwait(false); }
            catch (InvalidDataException) when (mode == MatchMode.Both && samples.Count == SampleCount) { }
        }
        return new VideoFingerprint(duration, width, height, codec, [.. samples]) { MaxDrift = maxDrift, VideoBitrate = bitrate, Timeline = timeline, Incomplete = incomplete, PictureEnd = pictureEnd };
    }

    /// <summary>
    /// Incomplete when the file holds nothing near the end its header claims. A cut off copy still claims its full length
    /// and matches on what is left of it. So does a copy that lost part of its picture but kept the sound, which is why
    /// the end of the picture is returned too.
    /// </summary>
    private static async Task<(bool Incomplete, double PictureEnd)> FindEndAsync(string ffmpegPath, string file, double duration, CancellationToken ct)
    {
        // A picture near the end settles it quickly for nearly every file.
        var nearEnd = Math.Max(0, duration - Math.Max(2, duration * 0.02));
        var (frame, _) = await RunFfmpegAsync(ffmpegPath,
        [
            "-loglevel", "error", "-ss", nearEnd.ToString("0.###", CultureInfo.InvariantCulture), "-i", "file:" + file,
            "-map", "0:v:0", "-frames:v", "1", "-vf", $"scale={GrabSize}:{GrabSize},format=gray", "-f", "rawvideo", "pipe:1",
        ], ct).ConfigureAwait(false);
        if (frame.Length >= GrabSize * GrabSize) return (false, duration);

        // A whole file can have none there: another track that outlasts the picture, keyframes too far apart to seek that
        // close (transport streams), or a slideshow. So decode from further back, and if that also stops short, read
        // through the picture and then the sound to see how far each really goes.
        var enough = duration - Math.Max(5, duration * 0.02);
        var start = Math.Max(0, duration - Math.Max(30, duration * 0.1));
        var (progress, _) = await RunFfmpegAsync(ffmpegPath,
        [
            "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture), "-i", "file:" + file,
            "-map", "0:v:0", "-f", "null", "-",
        ], ct).ConfigureAwait(false);
        double picture = 0;
        foreach (var line in Encoding.ASCII.GetString(progress).Split('\n'))
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan("out_time_us=".Length).Trim(), out var us) && us > 0)
                picture = Math.Max(picture, start + us / 1_000_000.0);
        if (picture >= enough) return (false, Math.Min(picture, duration));
        picture = Math.Max(picture, await VideoChecker.DataEndAsync(ffmpegPath, file, "0:v:0", ct).ConfigureAwait(false));
        if (picture >= enough) return (false, Math.Min(picture, duration));
        return (await VideoChecker.DataEndAsync(ffmpegPath, file, "0:a?", ct).ConfigureAwait(false) < enough, picture);
    }

    /// <summary>
    /// Hashes keyframes through the whole video, at most one per <see cref="TimelineSpacing"/> seconds. Every other
    /// frame is skipped undecoded, so this costs about one read of the file rather than a full decode.
    /// </summary>
    private static async Task<(double Time, ulong Hash)[]> TimelineAsync(string ffmpegPath, string file, CancellationToken ct)
    {
        const int frameSize = GrabSize * GrabSize;
        var (frames, info) = await RunFfmpegAsync(ffmpegPath,
        [
            "-skip_frame", "nokey", "-i", "file:" + file, "-map", "0:v:0",
            // rawvideo carries no timestamps; showinfo logs each kept frame's number and time at the default log level.
            "-vf", $@"select=isnan(prev_selected_t)+gte(t-prev_selected_t\,{TimelineSpacing}),showinfo,scale={GrabSize}:{GrabSize}:flags=area,format=gray",
            // Without passthrough, rawvideo output would repeat frames to fill a constant frame rate.
            "-fps_mode", "passthrough", "-f", "rawvideo", "pipe:1",
        ], ct).ConfigureAwait(false);
        // Even an all-black video yields frames (which hash to nothing), so none at all means ffmpeg failed. Thrown, so the
        // scan counts the file as unreadable and a refresh retries it, rather than caching a timeline that never matches.
        if (frames.Length < frameSize)
            throw new InvalidDataException(info.Trim() is { Length: > 0 } e ? e.Split('\n')[^1].Trim() : "No keyframes decoded.");
        var times = new Dictionary<int, double>();
        foreach (Match m in ShowinfoLine().Matches(info))
            times[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var timeline = new List<(double, ulong)>();
        for (var f = 0; f < frames.Length / frameSize; f++)
            if (times.TryGetValue(f, out var t) && DHash(CropAndShrink(frames.AsSpan(f * frameSize, frameSize))) is { } hash)
                timeline.Add((t, hash));
        return [.. timeline];
    }

    /// <summary>A JPEG of the frame at <paramref name="at"/> seconds, scaled down to at most 960 pixels wide.</summary>
    public static async Task<byte[]> ScreenshotAsync(string ffmpegPath, string file, double at, CancellationToken ct)
    {
        var (jpeg, err) = await RunFfmpegAsync(ffmpegPath,
        [
            "-loglevel", "error", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture), "-i", "file:" + file,
            "-map", "0:v:0", "-frames:v", "1", "-vf", @"scale=w=min(iw\,960):h=-2",
            "-c:v", "mjpeg", "-q:v", "3", "-f", "image2pipe", "pipe:1",
        ], ct).ConfigureAwait(false);
        return jpeg.Length > 0 ? jpeg : throw new InvalidDataException(err.Trim() is { Length: > 0 } e ? e : "No frame decoded.");
    }

    /// <summary>
    /// Crops dark bars off a <see cref="GrabSize"/> square grayscale frame and area-averages the rest to 9x8,
    /// so copies with different letterboxing, or with bars cropped off, hash the same picture.
    /// </summary>
    internal static byte[] CropAndShrink(ReadOnlySpan<byte> gray)
    {
        const int n = GrabSize;
        int top = 0, bottom = n, left = 0, right = n;
        while (top < bottom && IsDark(gray, top * n + left, 1, right - left)) top++;
        while (bottom > top && IsDark(gray, (bottom - 1) * n + left, 1, right - left)) bottom--;
        while (left < right && IsDark(gray, top * n + left, n, bottom - top)) left++;
        while (right > left && IsDark(gray, top * n + right - 1, n, bottom - top)) right--;

        var result = new byte[HashWidth * HashHeight];
        // Nothing left but darkness: an all-black result, which DHash rejects as flat.
        int w = right - left, h = bottom - top;
        if (w < HashWidth || h < HashHeight) return result;
        for (var y = 0; y < HashHeight; y++)
        {
            for (var x = 0; x < HashWidth; x++)
            {
                int y0 = top + y * h / HashHeight, y1 = top + (y + 1) * h / HashHeight;
                int x0 = left + x * w / HashWidth, x1 = left + (x + 1) * w / HashWidth;
                var sum = 0;
                for (var yy = y0; yy < y1; yy++)
                    for (var xx = x0; xx < x1; xx++)
                        sum += gray[yy * n + xx];
                result[y * HashWidth + x] = (byte)(sum / ((y1 - y0) * (x1 - x0)));
            }
        }
        return result;
    }

    private static bool IsDark(ReadOnlySpan<byte> gray, int start, int step, int count)
    {
        var dark = 0;
        for (var i = 0; i < count; i++)
            if (gray[start + i * step] < BorderLuma) dark++;
        return dark >= count * BorderDarkFraction;
    }

    /// <summary>Difference hash of a 9x8 grayscale frame: one bit per horizontally adjacent pixel pair. Null for flat frames.</summary>
    internal static ulong? DHash(ReadOnlySpan<byte> gray)
    {
        byte min = 255, max = 0;
        foreach (var p in gray)
        {
            min = Math.Min(min, p);
            max = Math.Max(max, p);
        }
        if (max - min < MinContrast) return null;

        ulong hash = 0;
        for (var y = 0; y < HashHeight; y++)
            for (var x = 0; x < HashWidth - 1; x++)
                hash = hash << 1 | (gray[y * HashWidth + x] < gray[y * HashWidth + x + 1] ? 1UL : 0);
        return hash;
    }

    private static double DurationTolerance(double longer) => Math.Max(MinDurationToleranceSeconds, longer * DurationToleranceFraction);

    /// <summary>
    /// Orders copies of one video best first: whole ones before cut off ones, full length before clips and shorter edits,
    /// then the highest resolution, then the smallest file. The first is the copy "Select all but best copy" keeps.
    /// </summary>
    public static List<T> BestFirst<T>(IReadOnlyList<T> copies, Func<T, VideoFingerprint> print, Func<T, long> size)
    {
        var longest = copies.Where(c => !print(c).Incomplete).Select(c => print(c).PictureEnd).DefaultIfEmpty(0).Max();
        return copies
            .OrderBy(c => print(c).Incomplete)
            // Tighter than for matching: a transport stream or AVI that was cut off reports its shortened length as if it were whole.
            .ThenBy(c => longest - print(c).PictureEnd > Math.Max(2, longest * 0.02))
            .ThenByDescending(c => (long)print(c).Width * print(c).Height)
            .ThenBy(size)
            .ToList();
    }

    public bool IsSimilarTo(VideoFingerprint other, MatchMode mode) => mode switch
    {
        MatchMode.Quick => BurstsMatch(other),
        MatchMode.Thorough => TimelinesMatch(other),
        _ => BurstsMatch(other) || TimelinesMatch(other),
    };

    private bool BurstsMatch(VideoFingerprint other)
    {
        if (Math.Abs(Duration - other.Duration) > DurationTolerance(Math.Max(Duration, other.Duration))) return false;

        // Only samples where both bursts hold usable frames count.
        var usable = Enumerable.Range(0, Math.Min(Samples.Length, other.Samples.Length))
            .Where(i => Samples[i].Length > 0 && other.Samples[i].Length > 0)
            .ToList();
        if (usable.Count < MinMatches) return false;
        // A sample matches when any frame of its burst matches any frame of the other video's burst at the same
        // position; the bursts already span the drift. Matching against any burst, in any order, made unrelated
        // videos from the same studio (same sets, lighting, framing) match almost always.
        var matches = usable.Count(i => Samples[i].Any(h => other.Samples[i].Any(o => BitOperations.PopCount(h ^ o) <= MaxFrameDistance)));
        return matches >= MinMatches && matches >= usable.Count * MinMatchFraction;
    }

    /// <summary>
    /// Finds, for each keyframe of the sparser timeline, the closest keyframe anywhere in the other. A match counts
    /// only when a neighboring keyframe matched at nearly the same time offset, so it is part of a shared run of
    /// footage; unrelated videos from the same sets match single frames, but at scattered offsets.
    /// </summary>
    private bool TimelinesMatch(VideoFingerprint other)
    {
        if (Timeline is not { } mine || other.Timeline is not { } theirs) return false;
        var (q, o) = mine.Length <= theirs.Length ? (mine, theirs) : (theirs, mine);
        if (q.Length < MinTimelineMatches) return false;

        // Time in o of each query keyframe's best match; NaN when none is close enough.
        var at = new double[q.Length];
        for (var i = 0; i < q.Length; i++)
        {
            var (best, time) = (MaxFrameDistance + 1, double.NaN);
            foreach (var f in o)
            {
                var d = BitOperations.PopCount(q[i].Hash ^ f.Hash);
                if (d < best) (best, time) = (d, f.Time);
            }
            at[i] = time;
        }

        var supported = 0;
        for (var i = 0; i < q.Length; i++)
        {
            if (double.IsNaN(at[i])) continue;
            for (var k = Math.Max(0, i - 2); k <= Math.Min(q.Length - 1, i + 2); k++)
            {
                if (k == i || double.IsNaN(at[k])) continue;
                double dq = q[k].Time - q[i].Time, dOther = at[k] - at[i];
                // The other video must move forward too: a static shot matching one frame over and over is not a run.
                if (Math.Abs(dOther - dq) <= OffsetTolerance && dOther * dq > 0)
                {
                    supported++;
                    break;
                }
            }
        }
        return supported >= MinTimelineMatches && supported >= q.Length * MinTimelineFraction;
    }

    /// <summary>Indexes of similar fingerprints grouped transitively; files with no match are left out.</summary>
    public static List<List<int>> Group(IReadOnlyList<VideoFingerprint> prints, MatchMode mode, CancellationToken ct)
    {
        var parent = Enumerable.Range(0, prints.Count).ToArray();
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }

        // Sorted by duration, Quick only needs to compare each file with the few after it within tolerance.
        // Thorough compares every pair.
        // All pairs times keyframes squared: about 1 s per 200 files of 30 minutes. Index the hashes if libraries get huge.
        var order = Enumerable.Range(0, prints.Count).OrderBy(i => prints[i].Duration).ToArray();
        var similar = new System.Collections.Concurrent.ConcurrentBag<(int, int)>();
        Parallel.For(0, order.Length, new ParallelOptions { CancellationToken = ct }, a =>
        {
            for (var b = a + 1; b < order.Length; b++)
            {
                var (pa, pb) = (prints[order[a]], prints[order[b]]);
                if (mode == MatchMode.Quick && pb.Duration - pa.Duration > DurationTolerance(pb.Duration)) break;
                if (pa.IsSimilarTo(pb, mode)) similar.Add((order[a], order[b]));
            }
        });
        foreach (var (a, b) in similar) parent[Root(a)] = Root(b);

        return Enumerable.Range(0, prints.Count)
            .GroupBy(Root)
            .Where(g => g.Count() > 1)
            .Select(g => g.ToList())
            .ToList();
    }

    private static async Task<(byte[] Stdout, string Stderr)> RunFfmpegAsync(string ffmpegPath, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ArgumentList quotes each argument, and callers prefix the path with file:, so names cannot inject options.
        foreach (var arg in (string[])["-hide_banner", "-nostdin", .. args]) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        // Redirected pipes are synchronous handles that ignore tokens; killing ffmpeg is what unblocks the reads.
        using var killOnCancel = ct.Register(() =>
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            var stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            using var stdout = new MemoryStream();
            await proc.StandardOutput.BaseStream.CopyToAsync(stdout, CancellationToken.None).ConfigureAwait(false);
            var err = await stderr.ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            // A cancel kills ffmpeg, which ends the output early without an exception; never return that as a result.
            ct.ThrowIfCancellationRequested();
            return (stdout.ToArray(), err);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }
}
