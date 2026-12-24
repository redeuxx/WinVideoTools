using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WinVideoTools.VideoVerifier;

public sealed record CheckResult(bool IsValid, string Summary, string Details, bool HasMinorErrors = false);

/// <summary>
/// Validates a video by decoding every frame with ffmpeg. A file is invalid when ffmpeg fails,
/// logs errors beyond the minor and allowed ones, or decodes noticeably less than the duration the
/// container header claims (a truncated file often plays fine but ends early).
/// </summary>
public static partial class VideoChecker
{
    // Decoded length can trail the header duration slightly (stream padding, audio/video skew).
    private const double MinToleranceSeconds = 1.0;
    private const double ToleranceFraction = 0.02;
    private const int MaxLogLines = 200;
    // How far the picture may stop before the sound. Wider than the tolerance above, since a last frame held
    // under the closing sound is common.
    private const double MinPictureGapSeconds = 5;
    private const double PictureGapFraction = 0.05;
    private const string PictureEndPrefix = "picture_time=";

    // Only bracketed tags may come before the level, so a file name or title containing "[error]" is not an error.
    [GeneratedRegex(@"^(?:\[[^\]]*\] )*\[(error|fatal|panic)\]\s*(.*)$")]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\[warning\]")]
    private static partial Regex WarningLine();

    // Anchored, so a title or comment tag containing "Duration: ..." is not read as the file's length.
    [GeneratedRegex(@"^(?:\[info\])?\s*Duration: (\d+):(\d\d):(\d\d(?:\.\d+)?)")]
    private static partial Regex DurationLine();

    [GeneratedRegex(@"^packet_obj_size -?\d+ invalid$")]
    private static partial Regex AsfBadPacket();

    [GeneratedRegex(@"^Error or Bits overconsumption: (\d+) > (\d+)")]
    private static partial Regex BitsOverconsumption();

    // A frame that overran its data by at most this many bits decoded almost entirely correctly.
    private const int MaxMinorOverrunBits = 64;

    private const string MinorNote =
        "NOTE: This file has minor glitches that do not affect playback. A few ASF packet headers are "
        + "damaged (\"packet_obj_size ... invalid\"), so those packets are skipped, and the frames next to "
        + "them overrun their data by a few bits (\"Bits overconsumption\"), which can leave one frame "
        + "very slightly off. Players hide this. Converting the file produces a copy without these errors.";

    private static string DamageNote(int damaged, long frames) =>
        $"NOTE: A small part of this file is damaged: {damaged} packet{(damaged == 1 ? "" : "s")} could not be "
        + $"decoded cleanly, out of {frames} video frames. Players skip over the damage, so it shows as a brief "
        + "freeze, smear or audio dropout, and the rest of the file is intact. Converting the file produces a copy "
        + "that decodes without errors, but the glitch stays in the picture because the lost data cannot be "
        + "recovered. Get a fresh copy from the source if it has to be perfect.";

    /// <summary>
    /// True for ffmpeg errors that mark tiny, invisible damage: a skipped ASF packet, or a frame that
    /// overran its data by only a few bits. Such files play normally.
    /// </summary>
    internal static bool IsMinorError(string message)
    {
        if (AsfBadPacket().IsMatch(message)) return true;
        return BitsOverconsumption().Match(message) is { Success: true } m
               && long.TryParse(m.Groups[1].Value, out var used)
               && long.TryParse(m.Groups[2].Value, out var available)
               && used - available <= MaxMinorOverrunBits;
    }

    // The null muxer is our own throwaway output. Its complaints (such as repeated timestamps, common in VFR and
    // screen recordings) say nothing about whether the file decodes. Same for a dangling chapter reference in the
    // MP4 header: only chapter markers are lost, the streams still decode.
    private static bool IsHarmless(string line) =>
        line.StartsWith("[null @", StringComparison.Ordinal)
        || line.EndsWith("[error] Referenced QT chapter track not found", StringComparison.Ordinal);

    private static bool IsCorruptFrame(string line) =>
        WarningLine().IsMatch(line) && line.EndsWith("corrupt decoded frame", StringComparison.Ordinal);

    [GeneratedRegex(@"\[warning\] .*corrupt input packet in stream (\d+)")]
    private static partial Regex CorruptPacket();

    [GeneratedRegex(@"^\[info\]\s*Stream #0:(\d+).*?: Audio: ")]
    private static partial Regex AudioStreamLine();

    // The file could not be reached, which says nothing about whether it is a good video.
    [GeneratedRegex(@"^Error (?:opening input|during demuxing): (No such file or directory|Permission denied|Input/output error|No such device.*|Device or resource busy)$")]
    private static partial Regex Unreachable();

    private static string PictureGapNote(double picture, double length) =>
        $"NOTE: The picture stops at {picture:0}s while the file runs to {length:0}s. If it is not meant to end on a "
        + "still or blank picture, the rest of the video is missing, and converting cannot bring it back.";

    /// <summary>True for a log line (with levels shown) that means part of the input was lost, beyond the minor errors.</summary>
    internal static bool IsDamage(string line) =>
        ErrorLine().Match(line) is { Success: true } e ? !IsHarmless(line) && !IsMinorError(e.Groups[2].Value)
            : IsCorruptFrame(line) || CorruptPacket().IsMatch(line);

    /// <summary>Parses the "Duration: hh:mm:ss.ff" line ffmpeg prints for an input.</summary>
    internal static bool TryParseDuration(string line, out double seconds)
    {
        seconds = 0;
        if (DurationLine().Match(line) is not { Success: true } d) return false;
        seconds = int.Parse(d.Groups[1].Value) * 3600
                + int.Parse(d.Groups[2].Value) * 60
                + double.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// How far the file's data reaches, in seconds. Reads the whole file but decodes nothing. 0 when ffmpeg cannot read it.
    /// </summary>
    /// <param name="tracks">What to read, as an ffmpeg -map value. "0" counts subtitles, chapters, and the like too. One such
    /// packet near the start can last to the end, so that can be the full length even when the file is cut off; ffmpeg's
    /// errors have to tell.</param>
    internal static async Task<double> DataEndAsync(string ffmpegPath, string file, string tracks, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in (string[])
        [
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", "quiet", "-progress", "pipe:1",
            "-i", "file:" + file, "-map", tracks, "-ignore_unknown", "-c", "copy", "-f", "null", "-",
        ])
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        using var killOnCancel = ct.Register(() =>
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        double end = 0;
        while (await proc.StandardOutput.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan("out_time_us=".Length), out var us))
                end = Math.Max(end, us / 1_000_000.0);
        await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return end;
    }

    /// <param name="maxDamagedFraction">
    /// A file that decodes to full length with at most this share of damaged video frames
    /// is mostly intact, since players skip the bad spot as a brief glitch, so it passes with errors.
    /// </param>
    /// <exception cref="IOException">The file could not be read, so there is no verdict.</exception>
    public static async Task<CheckResult> CheckAsync(string ffmpegPath, string file, double maxDamagedFraction,
        IProgress<double>? progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // ArgumentList quotes each argument, so file names cannot inject options.
        // The file: prefix stops ffmpeg treating parts of the name as a protocol or device.
        foreach (var arg in new[]
        {
            "-hide_banner", "-nostdin", "-nostats",
            // repeat: log every repeated line instead of "Last message repeated", so damage is counted fully.
            "-loglevel", "repeat+level+info",
            "-progress", "pipe:1",
            "-i", "file:" + file,
            // One line per video frame with its time; -progress only follows the longest stream, so sound would hide a missing picture.
            "-stats_enc_pre:v:0", "pipe:1", "-stats_enc_pre_fmt:v:0", PictureEndPrefix + "{t}",
            "-f", "null", "-",
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        // Redirected pipes are synchronous handles, so a pending read ignores the token.
        // Killing ffmpeg closes the pipes, which unblocks the reads.
        using var killOnCancel = ct.Register(() =>
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        try
        {
            double duration = 0;
            var log = new List<string>();
            // Only the first error is shown, and a badly damaged file can log millions, so the rest are just counted.
            string? firstError = null;
            int errors = 0, minor = 0;
            // Packets a decoder rejected or decoded into a corrupt frame, split by stream: ffmpeg tags
            // audio decoder lines "[aist#".
            int videoDamaged = 0, audioDamaged = 0;
            // Packets the demuxer already knew were damaged. The decoder often reports the same ones, so these are not added up.
            int videoCorrupt = 0, audioCorrupt = 0;
            var audioStreams = new HashSet<string>();
            // The output's streams are listed after the input's in the same form, but numbered differently.
            var inputListed = false;
            string? unreachable = null;
            void CountDamage(string line)
            {
                if (line.StartsWith("[aist#", StringComparison.Ordinal)) audioDamaged++;
                else videoDamaged++;
            }

            // Stream info and errors arrive on stderr; the Duration line is printed before any progress.
            var stderrTask = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    if (IsHarmless(line))
                    {
                        if (log.Count < MaxLogLines) log.Add(line);
                    }
                    else if (ErrorLine().Match(line) is { Success: true } err)
                    {
                        if (Unreachable().IsMatch(err.Groups[2].Value)) unreachable ??= err.Groups[2].Value;
                        // ponytail: no cap on minor errors; a file with hundreds of them would pass. Add a count limit if that shows up.
                        if (IsMinorError(err.Groups[2].Value)) minor++;
                        else
                        {
                            firstError ??= err.Groups[2].Value;
                            errors++;
                        }
                        if (err.Groups[2].Value.StartsWith("Error submitting packet to decoder", StringComparison.Ordinal)) CountDamage(line);
                        if (log.Count < MaxLogLines) log.Add(line);
                    }
                    else if (WarningLine().IsMatch(line))
                    {
                        if (IsCorruptFrame(line)) CountDamage(line);
                        else if (CorruptPacket().Match(line) is { Success: true } p)
                        {
                            if (audioStreams.Contains(p.Groups[1].Value)) audioCorrupt++;
                            else videoCorrupt++;
                        }
                        if (log.Count < MaxLogLines) log.Add(line);
                    }
                    else if (line.StartsWith("[info] Stream mapping:", StringComparison.Ordinal) || line.StartsWith("[info] Output #", StringComparison.Ordinal))
                    {
                        inputListed = true;
                    }
                    else if (!inputListed && AudioStreamLine().Match(line) is { Success: true } a) audioStreams.Add(a.Groups[1].Value);
                    else if (duration == 0 && TryParseDuration(line, out var d))
                    {
                        duration = d;
                    }
                }
            }, ct);

            double decoded = 0, picture = 0;
            long frames = 0;
            while (await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("frame=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan("frame=".Length), out var f))
                {
                    frames = f;
                }
                else if (line.StartsWith(PictureEndPrefix, StringComparison.Ordinal))
                {
                    if (double.TryParse(line.AsSpan(PictureEndPrefix.Length), CultureInfo.InvariantCulture, out var t)) picture = Math.Max(picture, t);
                }
                else if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan("out_time_us=".Length), out var us) && us > 0)
                {
                    decoded = us / 1_000_000.0;
                    if (duration > 0) progress?.Report(Math.Min(1, decoded / duration));
                }
            }

            await stderrTask.ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            // A cancel kills ffmpeg, which ends the output early without an exception; never judge that output.
            ct.ThrowIfCancellationRequested();
            // A drive or share that dropped out fails every file left on it; none of them may be called damaged for that.
            if (unreachable is not null) throw new IOException(unreachable);
            if ((errors > 0 || proc.ExitCode != 0) && !File.Exists(file)) throw new FileNotFoundException("The file is no longer there.", file);

            bool Short(double end) => duration > 0 && end < duration - Math.Max(MinToleranceSeconds, duration * ToleranceFraction);
            // Only one picture and one sound track are decoded, and the header's length can come from another track,
            // such as subtitles. With no errors, check that before calling the file cut off.
            var truncated = Short(decoded);
            var length = decoded;
            if (truncated && errors == 0 && proc.ExitCode == 0)
            {
                length = Math.Max(decoded, await DataEndAsync(ffmpegPath, file, "0", ct).ConfigureAwait(false));
                truncated = Short(length);
            }
            // ponytail: a demuxer that resyncs past a large hole drops packets without counting them as damaged.
            // Compare frames against duration x fps if such a file ever passes as minor.
            videoDamaged = Math.Max(videoDamaged, videoCorrupt);
            audioDamaged = Math.Max(audioDamaged, audioCorrupt);
            var damaged = videoDamaged + audioDamaged;
            // A hole in the file hits both streams, and audio has more packets per second than video has frames,
            // so the share is measured on video alone. Only when the video is untouched does audio damage count.
            var share = frames == 0 ? 0 : (double)(videoDamaged > 0 ? videoDamaged : audioDamaged) / frames;
            var smallDamage = damaged > 0 && frames > 0 && !truncated && proc.ExitCode == 0
                              && share <= maxDamagedFraction;
            // One frame at most is cover art or a slide, not a picture that stopped.
            var pictureGap = !truncated && frames > 1 && length - picture > Math.Max(MinPictureGapSeconds, length * PictureGapFraction);

            var problems = new List<string>();
            if (errors > 0 && !smallDamage)
                problems.Add(errors == 1 ? firstError! : $"{firstError} (+{errors - 1} more errors)");
            // Say why damage that decoded to full length still failed, so the allowed damage option can be tuned.
            if (!smallDamage && damaged > 0 && !truncated)
                problems.Add(proc.ExitCode != 0 ? $"ffmpeg exited with code {proc.ExitCode}"
                    : frames == 0 ? $"{damaged} damaged packets, no video frames to compare against"
                    : $"damaged {100 * share:0.##}% of video frames ({100 * maxDamagedFraction:0.##}% allowed)");
            if (truncated)
                problems.Add($"Decoded {decoded:0.0}s of {duration:0.0}s");
            if (proc.ExitCode != 0 && problems.Count == 0)
                problems.Add($"ffmpeg exited with code {proc.ExitCode}");

            if (minor > 0) log.InsertRange(0, [MinorNote, ""]);
            if (smallDamage) log.InsertRange(0, [DamageNote(damaged, frames), ""]);
            if (pictureGap) log.InsertRange(0, [PictureGapNote(picture, length), ""]);
            var details = string.Join(Environment.NewLine, log);
            var ok = $"OK, {TimeSpan.FromSeconds(Math.Round(decoded)):g}";
            if (smallDamage) ok += $", slightly damaged ({damaged} bad packet{(damaged == 1 ? "" : "s")}), convert to fix";
            if (minor > 0) ok += $", {minor} minor error{(minor == 1 ? "" : "s")}";
            if (pictureGap) ok += $", picture stops at {TimeSpan.FromSeconds(Math.Round(picture)):g}";
            return problems.Count == 0
                ? new CheckResult(true, ok, details, minor > 0 || smallDamage || pictureGap)
                : new CheckResult(false, string.Join("; ", problems), details);
        }
        finally
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
    }
}
