using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinVideoTools;

/// <summary>Asks before downloading ffmpeg when it is missing or broken, at startup and again when a tool needs it.</summary>
public static class FfmpegPrompt
{
    private static bool _downloading;
    private static Task<bool>? _ensuring;

    static FfmpegPrompt() => MainWindow.TrackActivity(() => _downloading ? "ffmpeg is downloading." : null);

    /// <summary>
    /// At startup and before a tool runs: true when ffmpeg is proven to run, possibly after the user agreed to download it.
    /// A copy that exists but fails would make every file look broken. This can wait on the check, so callers must
    /// make sure afterwards that nothing else started meanwhile.
    /// </summary>
    public static async Task<bool> EnsureAsync(XamlRoot root)
    {
        if (Ffmpeg.Works && Ffmpeg.IsInstalled) return true;
        // The startup check can still be running or asking when a tool is started; both then share its answer,
        // as two sets of dialogs would collide.
        if (_ensuring is { } running) return await running;
        _ensuring = CheckAndOfferAsync(root);
        try { return await _ensuring; }
        finally { _ensuring = null; }
    }

    private static async Task<bool> CheckAndOfferAsync(XamlRoot root)
    {
        if (await Ffmpeg.VerifyAsync() is not { } problem) return true;
        var reason = problem == Ffmpeg.NotInstalled ? "WinVideoTools uses ffmpeg to read and convert videos, and it is not installed."
            : $"ffmpeg is installed but does not work:{Environment.NewLine}{problem}";
        if (!await AskAndDownloadAsync(root, reason)) return false;
        if (await Ffmpeg.VerifyAsync() is not { } still) return true;
        await ShowErrorAsync(root, still);
        return false;
    }

    private static async Task<bool> AskAndDownloadAsync(XamlRoot root, string reason)
    {
        // The startup check gets here without a click, so the exit question may be open.
        await MainWindow.ExitPromptClosed;
        // It can also follow a slow check, by when another dialog may be open.
        MainWindow.CloseOpenDialog(root);
        var ask = new ContentDialog
        {
            XamlRoot = root,
            Title = "Download ffmpeg?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"{reason}{Environment.NewLine}{Environment.NewLine}"
                     + $"Download ffmpeg {Ffmpeg.Version} ({Ffmpeg.DownloadBytes / (1 << 20)} MB) from github.com/GyanD/codexffmpeg? "
                     + $"It is checked against a known SHA-256 hash and saved to {Path.GetDirectoryName(Ffmpeg.UserCopyPath)}.",
            },
            PrimaryButtonText = "Download",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await ask.ShowAsync() != ContentDialogResult.Primary) return false;

        using var cts = new CancellationTokenSource();
        var bar = new ProgressBar { Maximum = 1 };
        var status = new TextBlock { Text = "Starting..." };
        var progress = new ContentDialog
        {
            XamlRoot = root,
            Title = "Downloading ffmpeg",
            Content = new StackPanel { Spacing = 8, Children = { bar, status } },
            CloseButtonText = "Cancel",
        };
        progress.CloseButtonClick += (_, _) => cts.Cancel();
        _downloading = true;
        var shown = ShowProgressAsync();

        // Closing the app hides this dialog to ask first; keeping the app running brings it back.
        async Task ShowProgressAsync()
        {
            while (_downloading && !cts.IsCancellationRequested)
            {
                await progress.ShowAsync();
                await MainWindow.ExitPromptClosed;
            }
        }

        string? error = null;
        try
        {
            await Ffmpeg.DownloadAsync(new Progress<double>(p =>
            {
                bar.Value = p;
                status.Text = $"{p * Ffmpeg.DownloadBytes / (1 << 20):0} of {Ffmpeg.DownloadBytes / (1 << 20)} MB";
            }), cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled from the dialog; nothing to report.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        finally
        {
            _downloading = false;
            progress.Hide();
            await shown;
        }

        if (error is not null)
        {
            await ShowErrorAsync(root, error);
            return false;
        }
        // Cancel can come too late to stop the download, but the tool that asked for it must not start.
        return !cts.IsCancellationRequested && Ffmpeg.IsInstalled;
    }

    // Shown when a download or check ends, which can be while the exit question is open.
    private static async Task ShowErrorAsync(XamlRoot root, string message)
    {
        await MainWindow.ExitPromptClosed;
        MainWindow.CloseOpenDialog(root);
        await new ContentDialog
        {
            XamlRoot = root,
            Title = "ffmpeg is not available",
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
        }.ShowAsync();
    }
}
