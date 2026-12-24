using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;

namespace WinVideoTools.Converter;

public sealed partial class ConverterPage : Page
{
    private readonly ObservableCollection<ConvertItem> _items = [];
    // What the list shows: _items in the same order, narrowed by the status filter.
    private readonly ObservableCollection<ConvertItem> _view = [];
    private readonly PresetStore _store = PresetStore.Default;

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinVideoTools", "converter.json");

    // Checking the box while loading fires Checked; do not write settings back before they are read.
    private bool _settingsLoaded;

    // SameFolder is null in files saved before the checkbox existed, when an empty folder meant "next to source".
    // "Shut down when finished" is deliberately not remembered. "Delete original" and "Replace original" are, but Convert confirms them every run.
    private sealed record Settings(string OutputFolder, bool? SameFolder, bool DeleteLarger = false, bool SkipHevc = false, bool SkipHevcUpTo1080p = false, bool AutoScroll = true,
        bool Autosave = false, string? SessionPath = null, string? Preset = null, bool DeleteOriginal = false, bool ReplaceOriginal = false);
    private CancellationTokenSource? _cts;
    // Folders files were added from, for Rescan; saved with the session.
    private readonly List<string> _folders = [];

    // Rewritten shortly after every change and deleted on a clean close, so finding it at startup means the app did not exit cleanly.
    private static readonly string RecoveryPath = Path.Combine(Path.GetDirectoryName(SettingsPath)!, "converter-recovery.json");
    // The session file last saved or loaded; Autosave keeps it current.
    private string? _sessionPath;
    // Changes come in bursts (a status flip, then its result fields), so saving waits a moment to batch them,
    // counted from the first change so a steady stream of changes cannot put it off.
    private readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(2) };
    // Writes run one after another so two never share the temporary file.
    private Task _saving = Task.CompletedTask;
    // Saving waits until startup has looked for a list to restore, so an empty startup list never replaces the recovery file first.
    private bool _restored;
    // True once the list or options changed since the session file was written or loaded; Autosave only rewrites it then.
    private bool _sessionFileDirty;
    // Whether the last write failed; a clean close then keeps the recovery file. Set on the save task's thread.
    private volatile bool _lastSaveFailed;
    // True while a folder is being listed; the queue is locked until its files are in.
    private bool _adding;
    // True while many rows change at once, so the list syncs once at the end rather than once per file.
    private bool _bulkChanging;
    // Every file processed and folder added, across all lists and sessions.
    private static readonly string HistoryPath = Path.Combine(Path.GetDirectoryName(SettingsPath)!, "converter-history.json");
    private ConvertHistory _history = new();
    // False when an unreadable history could not be set aside; saving would then overwrite it.
    private bool _historyWritable = true;
    // History and stats writes run one after another so two never share a temporary file.
    private Task _historySaving = Task.CompletedTask;
    // Totals for every file finished, across all lists and sessions; clearing the history keeps them.
    private static readonly string StatsPath = Path.Combine(Path.GetDirectoryName(SettingsPath)!, "converter-stats.json");
    private ConvertStats _stats = new();
    // False when unreadable stats could not be set aside; saving would then overwrite them.
    private bool _statsWritable = true;
    // Problems found while starting up, shown together once the previous session has loaded; its messages would replace them.
    private readonly List<string> _startupWarnings = [];
    // True from pressing Convert until its checks and questions are done, so a second press cannot start another run.
    private bool _starting;
    // Non-null while paused; completing it lets the queue continue.
    private TaskCompletionSource? _resume;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };

    public ConverterPage()
    {
        InitializeComponent();
        // Declared in the page for its layout, but shown on its own: IsDialogOpen and CloseOpenDialog cannot see a dialog inside a page.
        ((Panel)Content).Children.Remove(OptionsDialog);
        Queue.ItemsSource = _view;
        FilterBox.ItemsSource = (string[])["All", .. Enum.GetNames<ConvertStatus>()];
        FilterBox.SelectedIndex = 0;
        _clock.Tick += (_, _) =>
        {
            foreach (var item in _items.Where(i => i.IsConverting)) item.Tick();
        };
        _items.CollectionChanged += (_, e) =>
        {
            foreach (var item in e.NewItems?.OfType<ConvertItem>() ?? [])
                item.PropertyChanged += (_, p) =>
                {
                    if (_bulkChanging || p.PropertyName != nameof(ConvertItem.Status)) return;
                    SyncView();
                    SessionChanged();
                };
            if (_bulkChanging) return;
            SyncView();
            SetBusy(_cts is not null);
            SessionChanged();
        };
        _autosave.Tick += async (_, _) =>
        {
            _autosave.Stop();
            await SaveSessionNowAsync();
        };
        _historyTimer.Tick += (_, _) => FlushHistory();
        MainWindow.Exiting += OnAppClosing;
        // Session and history writes are not listed: closing already waits for them.
        MainWindow.TrackActivity(() => _cts is not null ? (_resume is null ? "Convert is converting videos." : "Convert has a paused queue.")
            : _adding ? "Convert is finding videos to add." : null);
        var settings = LoadSettings();
        LoadPresets(settings.Preset);
        ApplyOptions(new ConvertOptions(null, settings.OutputFolder, settings.SameFolder ?? settings.OutputFolder.Length == 0,
            settings.SkipHevc, settings.SkipHevcUpTo1080p, settings.DeleteLarger, settings.DeleteOriginal, settings.AutoScroll, settings.ReplaceOriginal));
        AutosaveItem.IsChecked = settings.Autosave;
        _settingsLoaded = true;
        LoadHistory();
        LoadStats();
        // Rescan opens up once the history has folders.
        SetBusy(false);
        FileDrop.Attach(this, "Add to queue", () => _restored && _cts is null && !_adding, OnDropAsync);
        RestoreOnStartup(settings);
    }

    /// <summary>Changes many rows, then syncs the list once.</summary>
    private void ChangeItems(Action change)
    {
        _bulkChanging = true;
        try { change(); }
        finally { _bulkChanging = false; }
        SyncView();
        SetBusy(_cts is not null);
        SessionChanged();
    }

    private void GoToCurrent_Click(object sender, RoutedEventArgs e)
    {
        // Between files, or while paused, nothing is converting.
        if (_items.FirstOrDefault(i => i.IsConverting) is not { } item) return;
        if (_view.Contains(item)) Queue.ScrollIntoView(item);
        else ShowInfo(InfoBarSeverity.Informational, "The file being converted is hidden by the status filter. Set it to All to see it.");
    }

    // Dropped folders are searched like Add folder, including subfolders.
    private async Task OnDropAsync(IReadOnlyList<string> folders, IReadOnlyList<string> files)
    {
        AddPaths(files.Select(f => new FileInfo(f)));
        List<string> failed = [];
        foreach (var folder in folders)
            if (await AddFolderAsync(folder) is null) failed.Add(folder);
        // Each folder's message replaces the last, so failures are named again at the end.
        if (folders.Count > 1 && failed.Count > 0) ShowInfo(InfoBarSeverity.Error, $"Could not scan: {Names(failed)}.");
    }

    // OUTPUT FOLDER

    // A remembered folder that no longer exists is dropped.
    private static Settings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { } s)
                return s with { OutputFolder = s.OutputFolder is { Length: > 0 } f && (IsNetworkPath(f) || Directory.Exists(f)) ? f : "" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable settings just mean nothing remembered.
        }
        return new Settings("", true);
    }

    // UNC and device paths are kept unchecked at startup: a loaded session can set the output folder, and probing a
    // network path contacts that server and sends it Windows credentials before the user does anything.
    private static bool IsNetworkPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal);

    private void SaveSettings()
    {
        if (!_settingsLoaded) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            var o = CurrentOptions();
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(o.OutputFolder ?? "", o.SameFolder, o.DeleteLarger, o.SkipHevc, o.SkipHevcUpTo1080p, o.AutoScroll,
                AutosaveItem.IsChecked, _sessionPath, o.Preset, o.DeleteOriginal, o.ReplaceOriginal)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Forgetting the folder is not worth interrupting a conversion.
        }
    }

    private async void Options_Click(object sender, RoutedEventArgs e)
    {
        if (MainWindow.IsDialogOpen(XamlRoot)) return;
        OptionsDialog.XamlRoot = XamlRoot;
        await OptionsDialog.ShowAsync();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (SameFolderBox.IsChecked == true) OutputBox.Text = "";
        SetBusy(_cts is not null);
        SaveSettings();
        SessionChanged();
    }

    // The folder last set or seen in the box. TextChanged arrives after the code that set the text has finished,
    // so this tells a typed change from one ApplyOptions made.
    private string _outputText = "";

    // A typed folder reaches settings when Convert is pressed; the session picks it up on its next save.
    private void OutputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (OutputBox.Text == _outputText) return;
        _outputText = OutputBox.Text;
        SessionChanged();
    }

    private ConvertOptions CurrentOptions() => new(Preset?.Name, OutputBox.Text.Trim(), SameFolderBox.IsChecked == true,
        SkipHevcBox.IsChecked == true, SkipHevc1080Box.IsChecked == true, DeleteLargerBox.IsChecked == true,
        DeleteOriginalBox.IsChecked == true, AutoScrollBox.IsChecked == true, ReplaceOriginalBox.IsChecked == true);

    /// <summary>Sets every option, and the preset when one is named.</summary>
    /// <returns>A warning when the named preset is not saved here; the current preset then stays.</returns>
    private string? ApplyOptions(ConvertOptions o)
    {
        // Same-folder first: checking it clears the folder box, so the folder is filled in after.
        SameFolderBox.IsChecked = o.SameFolder;
        OutputBox.Text = _outputText = o.SameFolder ? "" : o.OutputFolder ?? "";
        SkipHevcBox.IsChecked = o.SkipHevc;
        SkipHevc1080Box.IsChecked = o.SkipHevcUpTo1080p;
        DeleteLargerBox.IsChecked = o.DeleteLarger;
        DeleteOriginalBox.IsChecked = o.DeleteOriginal;
        ReplaceOriginalBox.IsChecked = o.ReplaceOriginal;
        AutoScrollBox.IsChecked = o.AutoScroll;
        string? warning = null;
        if (o.Preset is { } name)
        {
            if ((PresetBox.ItemsSource as IEnumerable<HandBrakePreset>)?.FirstOrDefault(p => p.Name == name) is { } preset)
                PresetBox.SelectedItem = preset;
            else
                warning = $"The preset \"{name}\" is not saved here, so \"{Preset?.Name ?? "none"}\" stays selected.";
        }
        SetBusy(_cts is not null);
        SaveSettings();
        return warning;
    }

    // PRESETS

    private void LoadPresets(string? select)
    {
        var (presets, errors) = _store.Load();
        PresetBox.ItemsSource = presets;
        PresetBox.SelectedItem = presets.FirstOrDefault(p => p.Name == select) ?? presets.FirstOrDefault();
        if (errors.Count > 0) ShowInfo(InfoBarSeverity.Warning, "Some saved presets could not be read:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
    }

    private HandBrakePreset? Preset => PresetBox.SelectedItem as HandBrakePreset;

    private void PresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var notes = Preset is { } p ? PresetConverter.Unsupported(p) : [];
        PresetNotes.Text = notes.Count == 0 ? "" : "Not applied from this preset:" + Environment.NewLine + string.Join(Environment.NewLine, notes.Select(n => "  • " + n));
        PresetNotes.Visibility = notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetBusy(_cts is not null);
        SaveSettings();
        SessionChanged();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id);
        picker.FileTypeFilter.Add(".json");
        if (await picker.PickSingleFileAsync() is not { } file) return;

        List<HandBrakePreset> presets;
        try
        {
            presets = await Task.Run(() => HandBrakePreset.ReadFile(file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not import {Path.GetFileName(file.Path)}: {ex.Message}");
            return;
        }

        var clashes = presets.Where(p => _store.Exists(p.Name)).Select(p => p.Name).Distinct().ToList();
        if (clashes.Count > 0 && !await ConfirmAsync(
                clashes.Count == 1 ? $"Replace the saved preset \"{clashes[0]}\"?" : $"Replace {clashes.Count} saved presets?",
                string.Join(Environment.NewLine, clashes), "Replace"))
            return;

        try
        {
            foreach (var p in presets) _store.Save(p);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not save presets: {ex.Message}");
            return;
        }
        LoadPresets(presets[0].Name);
        ShowInfo(InfoBarSeverity.Success, presets.Count == 1 ? $"Imported \"{presets[0].Name}\"." : $"Imported {presets.Count} presets.");
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Preset is not { } preset) return;
        var picker = new FileSavePicker(App.MainWindow!.AppWindow.Id) { SuggestedFileName = preset.Name };
        picker.FileTypeChoices.Add("HandBrake preset", [".json"]);
        if (await picker.PickSaveFileAsync() is not { } result) return;
        try
        {
            await MainWindow.Track("Convert is saving a preset.", File.WriteAllTextAsync(result.Path, preset.ToFileJson()));
            ShowInfo(InfoBarSeverity.Success, $"Saved {result.Path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not save: {ex.Message}");
        }
    }

    private async void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (Preset is not { } preset) return;
        if (!await ConfirmAsync($"Delete the preset \"{preset.Name}\"?", "Converted files are not affected.", "Delete")) return;
        try
        {
            _store.Delete(preset.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not delete: {ex.Message}");
            return;
        }
        LoadPresets(null);
    }

    // FILES

    private async void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (await FileActions.PickFolderAsync() is not { } folder) return;
        OutputBox.Text = folder;
        SaveSettings();
    }

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id);
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        AddPaths(files.Select(f => new FileInfo(f.Path)));
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileActions.PickFolderAsync() is { } folder) await AddFolderAsync(folder);
    }

    /// <returns>How many videos were queued, new or changed; null when the folder could not be listed, which is shown.</returns>
    private async Task<int?> AddFolderAsync(string folder, bool remember = true)
    {
        if (remember)
        {
            if (!_folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) _folders.Add(folder);
            _history.AddFolder(folder);
            SaveHistory();
        }
        // Listing a large tree can take a while; show it moving. Reports can land after Find returns, so they stop at _adding.
        _adding = true;
        SetBusy(_cts is not null);
        SummaryText.Text = $"Finding videos in {folder}...";
        var found = new Progress<int>(n => { if (_adding) SummaryText.Text = $"Finding videos in {folder}... {n:N0} found"; });
        try
        {
            var files = await Task.Run(() => VideoFiles.Find(folder, recurse: true, CancellationToken.None, found));
            return AddPaths(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowInfo(InfoBarSeverity.Error, ex.Message);
            return null;
        }
        finally
        {
            _adding = false;
            SetBusy(_cts is not null);
            UpdateSummary();
        }
    }

    /// <summary>
    /// Queues new videos, leaving out ones the history says were processed and have not changed since.
    /// A listed file that finished but has changed since is queued again.
    /// Sizes and times come from the FileInfo; ones from a folder listing are already filled in, so no disk access per file.
    /// </summary>
    /// <returns>How many videos were queued, new or changed.</returns>
    private int AddPaths(IEnumerable<FileInfo> files)
    {
        var listed = _items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        bool skipHevc = SkipHevcBox.IsChecked == true, skipHevcUpTo1080p = SkipHevc1080Box.IsChecked == true;
        int skipped = 0, added = 0, leftOut = 0;
        _bulkChanging = true;
        try
        {
            foreach (var file in files)
            {
                if (!VideoFiles.IsVideo(file.FullName))
                {
                    skipped++;
                    continue;
                }
                var now = ConvertHistory.Stat(file);
                if (listed.TryGetValue(file.FullName, out var item))
                {
                    if (item.Status is ConvertStatus.Done or ConvertStatus.Skipped && _history.Changed(item.Path, now))
                    {
                        // The last run's result no longer describes this file.
                        item.InputSize = now!.Value.Size;
                        item.OutputSize = null;
                        item.SizeRatio = null;
                        item.OriginalDeleted = false; // The file is there again, or the output took its name.
                        item.Summary = "";
                        item.Decision = "Changed since it was processed";
                        item.Status = ConvertStatus.Queued;
                        added++;
                    }
                }
                else if (_history.IsProcessed(file.FullName, now, skipHevc, skipHevcUpTo1080p)) leftOut++;
                else
                {
                    item = new ConvertItem(file.FullName, now?.Size ?? 0);
                    _items.Add(item);
                    listed.Add(item.Path, item);
                    added++;
                }
            }
        }
        finally
        {
            _bulkChanging = false;
        }
        SyncView();
        SetBusy(_cts is not null);
        if (added > 0) SessionChanged();
        var notes = new List<string>();
        if (leftOut > 0) notes.Add($"Left out {leftOut} video{(leftOut == 1 ? "" : "s")} already processed; Files > Rescan queues them if they change.");
        if (skipped > 0) notes.Add($"Skipped {skipped} file{(skipped == 1 ? "" : "s")} that are not videos.");
        if (notes.Count > 0) ShowInfo(InfoBarSeverity.Informational, string.Join(" ", notes));
        UpdateSummary();
        return added;
    }

    // This list's folders plus every folder in the history; a loaded session's folders may not be in the history.
    private List<string> AllFolders() => _folders.Concat(_history.Folders).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private async void RescanList_Click(object sender, RoutedEventArgs e) => await RescanAsync([.. _folders]);

    private async void RescanAll_Click(object sender, RoutedEventArgs e) => await RescanAsync(AllFolders());

    // Files already listed keep their status unless they changed since they finished, and ones gone from disk stay listed with their results.
    // Missing folders are skipped but kept, since a drive or share may only be offline.
    private async Task RescanAsync(List<string> folders)
    {
        int added = 0;
        List<string> scanned = [], failed = [];
        // Off the UI thread, as an offline share can take many seconds to answer.
        _adding = true;
        SetBusy(_cts is not null);
        SummaryText.Text = "Checking folders...";
        var missing = await Task.Run(() => folders.Where(f => !Directory.Exists(f)).ToList());
        _adding = false;
        SetBusy(_cts is not null);
        UpdateSummary();
        foreach (var folder in folders.Except(missing))
        {
            // Already remembered, and adding history folders to this list would blur the two rescan scopes.
            if (await AddFolderAsync(folder, remember: false) is { } n)
            {
                added += n;
                scanned.Add(folder);
            }
            else failed.Add(folder);
        }

        var message = added == 0 ? "No new or changed videos found." : $"Queued {added} new or changed video{(added == 1 ? "" : "s")}.";
        if (scanned.Count > 0) message += $" Scanned {scanned.Count} folder{(scanned.Count == 1 ? "" : "s")}: {Names(scanned)}.";
        if (missing.Count > 0) message += $" Not found: {Names(missing)}.";
        if (failed.Count > 0) message += $" Could not scan: {Names(failed)}.";
        ShowInfo(missing.Count + failed.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational, message);
    }

    // Names the first few; a list of hundreds would not fit the info bar.
    private static string Names(List<string> f) => string.Join(", ", f.Take(5)) + (f.Count > 5 ? $", and {f.Count - 5} more" : "");

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        // A running queue skips rows no longer in the list, but the one converting now stays until it finishes or is cancelled.
        var selected = Queue.SelectedItems.OfType<ConvertItem>().ToList();
        ChangeItems(() => { foreach (var item in selected.Where(i => !i.IsConverting)) _items.Remove(item); });
        UpdateSummary();
        if (selected.Any(i => i.IsConverting))
            ShowInfo(InfoBarSeverity.Informational, "The file being converted stays in the list. Cancel the conversion to stop it.");
    }

    private async void DeleteItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ConvertItem item) await DeleteFilesAsync([item]);
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e) =>
        await DeleteFilesAsync(Queue.SelectedItems.OfType<ConvertItem>().ToList());

    // Deletes every file a row has on disk, original and output, then drops the rows whose files are all gone.
    // Works while a queue runs, which skips rows no longer in the list; the file ffmpeg is converting is never touched.
    private async Task DeleteFilesAsync(List<ConvertItem> items)
    {
        if (items.Count == 0) return;
        if (_adding)
        {
            ShowInfo(InfoBarSeverity.Warning, "Files cannot be deleted while files are being added.");
            return;
        }
        var converting = items.RemoveAll(i => i.IsConverting);
        if (items.Count == 0)
        {
            ShowInfo(InfoBarSeverity.Warning, "The file being converted cannot be deleted. Cancel the conversion first.");
            return;
        }

        static List<string> FilesOf(ConvertItem i) =>
            new[] { i.HasOriginal ? i.Path : null, i.OutputPath }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var asked = items.Select(i => (Item: i, i.Status, Files: FilesOf(i))).ToList();
        var outputs = items.Count(i => i.OutputPath is { } o && !string.Equals(o, i.Path, StringComparison.OrdinalIgnoreCase));
        if (!await FileActions.ConfirmAsync(XamlRoot, FileAction.Delete, asked.Sum(a => a.Files.Count), null,
                outputs == 0 ? null : $"Includes {outputs} converted output{(outputs == 1 ? "" : "s")}.",
                converting == 0 ? null : "The file being converted is left alone."))
            return;

        // The queue may have started or even finished one of these while the dialog was open. Its files are no longer
        // the ones agreed to: the output it just wrote can be the only copy left.
        // ponytail: a file the queue starts during the delete itself just fails to convert or to delete; nothing is lost.
        var overtaken = asked.RemoveAll(a => a.Item.Status != a.Status || !FilesOf(a.Item).SequenceEqual(a.Files));
        var paths = asked.SelectMany(a => a.Files).ToList();
        var (done, errors) = await MainWindow.Track("Convert is deleting files.", FileActions.ApplyAsync(FileAction.Delete, paths, null));
        ChangeItems(() => { foreach (var (item, _, files) in asked) if (files.All(done.Contains)) _items.Remove(item); });
        UpdateSummary();

        var (severity, message) = FileActions.Describe(FileAction.Delete, done.Count, errors);
        if (overtaken > 0)
        {
            message += $" Left {overtaken} alone that the queue reached meanwhile.";
            if (severity == InfoBarSeverity.Success) severity = InfoBarSeverity.Warning;
        }
        ShowInfo(severity, message);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _items.Clear();
        _folders.Clear();
        // Detach before the debounced save runs, so Autosave never overwrites a saved session with an empty list.
        _sessionPath = null;
        // Autosave needs a file; saving the new list as a session turns it back on.
        var autosaveWasOn = AutosaveItem.IsChecked;
        AutosaveItem.IsChecked = false;
        SaveSettings();
        DetailsBox.Text = "";
        SetBusy(_cts is not null);
        UpdateSummary();
        if (autosaveWasOn) ShowInfo(InfoBarSeverity.Informational, "Autosave is off, as the list is no longer tied to a session file. Save a session to turn it back on.");
    }

    // SESSION

    // Filled in on open, so it always names the file the next save goes to.
    private void SessionMenu_Opening(object sender, object e) =>
        SessionPathItem.Text = _sessionPath is not { } path ? "No session file"
            : AutosaveItem.IsChecked ? $"Autosaving to: {ShortPath(path)}"
            : $"Session file: {ShortPath(path)} (not autosaving)";

    // ponytail: keeps the drive and the end of the path; a long folder name can be cut mid-word.
    private static string ShortPath(string path, int max = 80)
    {
        if (path.Length <= max) return path;
        var root = Path.GetPathRoot(path) ?? "";
        return root + "..." + path[^Math.Max(0, max - root.Length - 3)..];
    }

    private void SaveSession_Click(object sender, RoutedEventArgs e) => _ = SaveSessionAsAsync();

    /// <summary>Asks where to save, writes the session there and makes it the file Autosave keeps current.</summary>
    /// <returns>False when the picker was cancelled or the write failed.</returns>
    private async Task<bool> SaveSessionAsAsync()
    {
        var picker = new FileSavePicker(App.MainWindow!.AppWindow.Id) { SuggestedFileName = "Convert session" };
        picker.FileTypeChoices.Add("Convert session", [".json"]);
        if (await picker.PickSaveFileAsync() is not { } result) return false;
        _sessionPath = result.Path;
        SaveSettings();
        if (!await SaveSessionNowAsync(always: true)) return false;
        ShowInfo(InfoBarSeverity.Success, $"Saved {result.Path}");
        return true;
    }

    private async void LoadSession_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count > 0 && !await ConfirmAsync("Replace the current list?",
                "The files in the list now are removed and replaced with the saved session. Converted files are not affected.", "Load"))
            return;
        var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id);
        picker.FileTypeFilter.Add(".json");
        if (await picker.PickSingleFileAsync() is not { } file) return;
        if (await ReadSessionAsync(file.Path) is not { } session) return;
        // A run may have started while the picker was open.
        if (_cts is not null || _adding) return;
        var warning = ApplySession(session, file.Path);
        // A session can come from elsewhere; say where conversions will now be written.
        var output = session.Options is { SameFolder: false, OutputFolder: { Length: > 0 } f } ? $" Output folder: {f}." : "";
        ShowInfo(warning is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
            $"Loaded {session.Items.Count} files.{output} Files > Rescan this list's folders queues videos added since.{(warning is null ? "" : " " + warning)}");
    }

    private async void Autosave_Click(object sender, RoutedEventArgs e)
    {
        // Autosave needs a file to write to; without one, ask for it now.
        if (AutosaveItem.IsChecked && _sessionPath is null && !await SaveSessionAsAsync()) AutosaveItem.IsChecked = false;
        SaveSettings();
        if (AutosaveItem.IsChecked) SessionChanged();
    }

    /// <summary>
    /// A recovery file left behind means the app did not close cleanly, so its list comes back. Otherwise,
    /// with Autosave on, the session file it was keeping current reopens.
    /// </summary>
    private async void RestoreOnStartup(Settings settings)
    {
        bool applied = false, recovering = File.Exists(RecoveryPath);
        // A big list or a slow drive can take a while to read, so say so; the progress bar runs until _restored is set.
        object? loading = null;
        if (recovering || settings.Autosave && settings.SessionPath is not null)
        {
            ShowInfo(InfoBarSeverity.Informational, "Loading the previous session...");
            loading = Info.Tag;
        }
        try
        {
            var session = recovering ? await ReadSessionAsync(RecoveryPath) : null;
            var badRecovery = recovering && session is null;
            if (badRecovery)
            {
                // Set aside rather than left for the next save to delete, then fall back to the session file below.
                KeepUnreadableRecoveryFile();
                recovering = false;
            }
            if (session is null && settings.Autosave && settings.SessionPath is { } reopen) session = await ReadSessionAsync(reopen);
            if (session is null) return;
            // Something may have been added while the file was read; never replace it.
            if (_items.Count > 0 || _cts is not null || _adding) return;
            // Settings hold the session file the list belonged to: every change to it is saved, and the finally below clears a stale one.
            var warning = ApplySession(session, settings.SessionPath);
            applied = true;
            ShowInfo(warning is null && !badRecovery ? InfoBarSeverity.Informational : InfoBarSeverity.Warning, (recovering
                ? $"Recovered {session.Items.Count} files from when the app last closed unexpectedly."
                : $"Reopened {settings.SessionPath}")
                + (badRecovery ? $" The list from the last unexpected close could not be read and was kept as {RecoveryPath}.bad." : "")
                + (warning is null ? "" : " " + warning));
        }
        finally
        {
            // Still showing when nothing was applied, for example when files were added while it read.
            if (loading is not null && Info.Tag == loading) Info.IsOpen = false;
            // Autosave never stays on without a file to write to.
            if (AutosaveItem.IsChecked && _sessionPath is null)
            {
                AutosaveItem.IsChecked = false;
                ShowInfo(InfoBarSeverity.Warning, $"Autosave is off: could not reopen {settings.SessionPath ?? "the session file"}. Load or save a session to turn it back on.");
            }
            // Brings the remembered session file in line with _sessionPath, so a later crash recovery attaches the right one.
            SaveSettings();
            // Anything changed while the file was read is saved now.
            _restored = true;
            if (_startupWarnings.Count > 0)
            {
                if (Info.IsOpen && !_startupWarnings.Contains(Info.Message)) _startupWarnings.Add(Info.Message);
                ShowInfo(Info.IsOpen && Info.Severity == InfoBarSeverity.Error ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
                    string.Join(Environment.NewLine, _startupWarnings));
            }
            SetBusy(_cts is not null);
            SessionChanged();
            // A reopened session matches its file, so only real changes rewrite it. A recovered list can be newer than
            // the file (its last save may have failed), so it stays marked changed and Autosave writes it out.
            if (applied && !recovering) _sessionFileDirty = false;
        }
    }

    private static void KeepUnreadableRecoveryFile()
    {
        try
        {
            File.Move(RecoveryPath, RecoveryPath + ".bad", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then the next save replaces it.
        }
    }

    private async Task<ConvertSession?> ReadSessionAsync(string path)
    {
        try
        {
            return await Task.Run(() => ConvertSession.Read(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not load {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    /// <returns>A warning when the session's preset is not saved here.</returns>
    private string? ApplySession(ConvertSession session, string? sessionPath)
    {
        _bulkChanging = true;
        try
        {
            _items.Clear();
            foreach (var i in session.Items)
                _items.Add(new ConvertItem(i.Path, i.InputSize)
                {
                    Status = i.Status,
                    Summary = i.Summary ?? "",
                    Decision = i.Decision ?? "",
                    Details = i.Details ?? "",
                    OutputPath = i.OutputPath,
                    OutputSize = i.OutputSize,
                    SizeRatio = i.SizeRatio,
                    OriginalDeleted = i.OriginalDeleted,
                    SkippedUpTo1080p = i.SkippedUpTo1080p,
                });
        }
        finally
        {
            _bulkChanging = false;
        }
        _folders.Clear();
        _folders.AddRange(session.Folders);
        _sessionPath = sessionPath;
        // Older sessions have no options; the current ones then stay.
        var warning = session.Options is { } o ? ApplyOptions(o) : null;
        SaveSettings();
        DetailsBox.Text = "";
        SyncView();
        SetBusy(false);
        UpdateSummary();
        // The recovery file follows the new list, but the session file it came from is only rewritten once something changes.
        SessionChanged();
        _sessionFileDirty = false;
        return warning;
    }

    private void SessionChanged()
    {
        if (!_restored) return;
        _sessionFileDirty = true;
        if (!_autosave.IsEnabled) _autosave.Start();
    }

    /// <summary>
    /// Writes the recovery file, and the session file too when Autosave is on or <paramref name="always"/> is set.
    /// An empty list deletes the recovery file instead, as there is nothing to recover.
    /// </summary>
    /// <returns>False when a write failed; the error is shown.</returns>
    private async Task<bool> SaveSessionNowAsync(bool always = false)
    {
        var session = new ConvertSession([.. _folders], _items.Select(i => new SessionItem(i.Path, i.InputSize, i.Status, i.Summary,
            i.Decision, i.Details, i.OutputPath, i.OutputSize, i.SizeRatio, i.OriginalDeleted, i.SkippedUpTo1080p)).ToList(), CurrentOptions());
        var target = always || (AutosaveItem.IsChecked && _sessionFileDirty) ? _sessionPath : null;
        if (target is not null) _sessionFileDirty = false;
        var previous = _saving;
        var saving = Task.Run(async () =>
        {
            await previous;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecoveryPath)!);
                if (session.Items.Count == 0) File.Delete(RecoveryPath);
                else session.Write(RecoveryPath);
                if (target is not null) session.Write(target);
                _lastSaveFailed = false;
            }
            catch
            {
                _lastSaveFailed = true;
                throw;
            }
        });
        // Later writes wait for this one but must not fail because it did.
        _saving = saving.ContinueWith(_ => { }, TaskScheduler.Default);
        try
        {
            await saving;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (target is not null) _sessionFileDirty = true;
            ShowInfo(InfoBarSeverity.Error, $"Could not save the session: {ex.Message}");
            return false;
        }
    }

    // A clean close needs no recovery. Any pending autosave runs first, and the window waits for it, so the session file is current.
    // If that save failed or is still running, the recovery file stays and the list comes back next start.
    private void OnAppClosing()
    {
        // Kills ffmpeg, which would otherwise outlive the app and keep writing its output.
        _cts?.Cancel();
        _autosave.Stop();
        // Waits on _saving, not the async method: its continuation needs this (blocked) UI thread. It sets _saving before yielding.
        if (AutosaveItem.IsChecked && _sessionFileDirty && _sessionPath is not null) _ = SaveSessionNowAsync();
        FlushHistory();
        _historySaving.Wait(TimeSpan.FromSeconds(5));
        try
        {
            // Before startup has restored the list, the recovery file is the only copy of it.
            if (_saving.Wait(TimeSpan.FromSeconds(5)) && _restored && !_lastSaveFailed) File.Delete(RecoveryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
        {
            // Left behind, the list just comes back next start.
        }
    }

    // HISTORY

    // An unreadable history is set aside rather than overwritten by the next save.
    private void LoadHistory()
    {
        if (!File.Exists(HistoryPath)) return;
        try
        {
            _history = ConvertHistory.Read(HistoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try
            {
                File.Move(HistoryPath, HistoryPath + ".bad", overwrite: true);
                ShowInfo(InfoBarSeverity.Warning, $"The convert history could not be read and was kept as {HistoryPath}.bad, so it starts empty: {ex.Message}");
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _historyWritable = false;
                ShowInfo(InfoBarSeverity.Warning, $"The convert history could not be read, so nothing is remembered until the app restarts: {ex.Message}");
            }
        }
    }

    // Rewrites the whole file, so changes wait a moment to share one write; a run of skipped files can finish many per second.
    private readonly DispatcherTimer _historyTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private void SaveHistory()
    {
        if (!_historyTimer.IsEnabled) _historyTimer.Start();
    }

    /// <summary>Queues the write SaveHistory is waiting to make, if any.</summary>
    private void FlushHistory()
    {
        if (!_historyTimer.IsEnabled) return;
        _historyTimer.Stop();
        if (_historyWritable) QueueWrite(HistoryPath, _history.ToJson(), "convert history");
    }

    // Runs after any earlier history or stats write, off the UI thread.
    private void QueueWrite(string path, string json, string what)
    {
        _historySaving = _historySaving.ContinueWith(_ =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                ConvertHistory.WriteJson(path, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DispatcherQueue.TryEnqueue(() => ShowInfo(InfoBarSeverity.Warning, $"Could not save the {what}: {ex.Message}"));
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Remembers a finished file, and an output it wrote under another name, so neither is queued again until it changes.
    /// Failed and cancelled files are not remembered, so they are tried again.
    /// </summary>
    private async Task RecordAsync(ConvertItem item)
    {
        HistoryOutcome? outcome = item.Status switch
        {
            ConvertStatus.Skipped => HistoryOutcome.Skipped,
            ConvertStatus.Done when item.OutputPath is null && !item.OriginalDeleted => HistoryOutcome.Discarded,
            ConvertStatus.Done => HistoryOutcome.Converted,
            _ => null,
        };
        if (outcome is null) return;
        var output = item.OutputPath is { } o && !string.Equals(o, item.Path, StringComparison.OrdinalIgnoreCase) ? o : null;
        // Off the UI thread, as either file may be on a network share.
        var (source, written) = await Task.Run(() =>
            (ConvertHistory.Stat(new FileInfo(item.Path)), output is null ? null : ConvertHistory.Stat(new FileInfo(output))));
        if (source is { } s) _history.Record(item.Path, outcome.Value, s.Size, s.Modified, item.SkippedUpTo1080p);
        if (written is { } w) _history.Record(output!, HistoryOutcome.Output, w.Size, w.Modified);
        SaveHistory();
    }

    private async void ImportHistory_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(App.MainWindow!.AppWindow.Id);
        picker.FileTypeFilter.Add(".json");
        if (await picker.PickSingleFileAsync() is not { } file) return;
        ConvertHistory imported;
        try
        {
            imported = await Task.Run(() => ConvertHistory.Read(file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not import {Path.GetFileName(file.Path)}: {ex.Message}");
            return;
        }
        var shared = _history.CountShared(imported);
        if (!await ConfirmAsync("Import into the convert history?",
                $"Merges {imported.Count:N0} files and {imported.Folders.Count:N0} folders from {Path.GetFileName(file.Path)} into your history. "
                + "Nothing already in your history is removed; to replace it instead, clear it first and then import.\n\n"
                + (shared == 0 ? "None of these files are in your history yet."
                    : $"{shared:N0} of these files are already in your history, and the imported entries replace yours, even where yours are newer. "
                      + "That can only queue a file again, never skip one that changed: a file counts as processed only while its size and modified time match its entry.")
                + "\n\nEntries only match files at the same full paths, such as the same drive letters or network share.",
                "Import"))
            return;
        _history.Merge(imported);
        SaveHistory();
        SetBusy(_cts is not null);
        ShowInfo(InfoBarSeverity.Success, $"Merged {imported.Count:N0} files and {imported.Folders.Count:N0} folders into the convert history.");
    }

    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileSavePicker(App.MainWindow!.AppWindow.Id) { SuggestedFileName = "Convert history" };
        picker.FileTypeChoices.Add("Convert history", [".json"]);
        if (await picker.PickSaveFileAsync() is not { } result) return;
        var json = _history.ToJson();
        try
        {
            await MainWindow.Track("Convert is saving the history.", Task.Run(() => ConvertHistory.WriteJson(result.Path, json)));
            ShowInfo(InfoBarSeverity.Success, $"Saved {_history.Count:N0} files and {_history.Folders.Count:N0} folders to {result.Path}. "
                + "Importing it merges it into that history rather than replacing it, and its entries only match files at the same full paths.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not save: {ex.Message}");
        }
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("Clear the convert history?",
                $"Forgets {_history.Count} processed files and {_history.Folders.Count} folders, so adding those folders queues every video again. "
                + "Converted files are not affected. Export the history first to keep a copy.\n\n"
                + "To replace your history with another one, clear it and then import that one; importing alone merges.", "Clear"))
            return;
        _history.Clear();
        SaveHistory();
        SetBusy(_cts is not null);
    }

    // STATS

    // Missing stats start counting now, and are saved at once so that start date sticks. Unreadable ones are set aside like the history.
    private void LoadStats()
    {
        try
        {
            if (File.Exists(StatsPath))
            {
                _stats = ConvertStats.Read(StatsPath);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            try
            {
                File.Move(StatsPath, StatsPath + ".bad", overwrite: true);
                ShowInfo(InfoBarSeverity.Warning, $"The convert stats could not be read and were kept as {StatsPath}.bad, so they start again from now: {ex.Message}");
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _statsWritable = false;
                ShowInfo(InfoBarSeverity.Warning, $"The convert stats could not be read, so nothing is counted until the app restarts: {ex.Message}");
                return;
            }
        }
        SaveStats();
    }

    private void SaveStats()
    {
        if (_statsWritable) QueueWrite(StatsPath, _stats.ToJson(), "convert stats");
    }

    private void RecordStats(ConvertItem item)
    {
        _stats.Add(item.Status, item.Name, item.InputSize, item.OutputSize, item.OutputPath is not null, item.OriginalDeleted, DateTime.UtcNow - item.StartedUtc);
        SaveStats();
    }

    private async void Stats_Click(object sender, RoutedEventArgs e)
    {
        var s = _stats;
        var since = s.SinceUtc.ToLocalTime();
        var days = (int)(DateTime.Now - since).TotalDays;
        string Size(long bytes) => PresetConverter.FormatSize(bytes);
        string Files(int n) => $"{n:N0} file{(n == 1 ? "" : "s")}";
        static string Time(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours:N0}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";

        var rows = new List<(string Label, string Value)>
        {
            ("Counting since", $"{since:D} ({(days == 0 ? "today" : $"{days:N0} day{(days == 1 ? "" : "s")} ago")})"),
            ("Files converted", s.Converted.ToString("N0")),
            ("Space saved", s.InputBytes == 0 ? "None yet"
                : s.SavedBytes >= 0 ? $"{Size(s.SavedBytes)} ({100.0 * s.SavedBytes / s.InputBytes:0.#}% smaller)"
                : $"None: outputs are {Size(-s.SavedBytes)} larger"),
            ("Originals, then outputs", $"{Size(s.InputBytes)} → {Size(s.OutputBytes)}"),
            ("Average saved per file", s.Converted == 0 ? "None yet" : Size(Math.Max(0, s.SavedBytes / s.Converted))),
            ("Biggest saving", s.BiggestSavingName is { } name ? $"{Size(s.BiggestSavingBytes)}, {name}" : "None yet"),
            ("Freed by deleting originals", $"{Size(s.FreedBytes)} from {Files(s.OriginalsDeleted)}"),
            ("Outputs discarded as larger", Files(s.Discarded)),
            ("Skipped as HEVC", Files(s.Skipped)),
            ("Failed attempts", Files(s.Failed)),
            ("Time encoding", s.Converted + s.Discarded + s.Failed == 0 ? "None yet"
                : $"{Time(s.EncodeTime)} ({Time(s.EncodeTime / (s.Converted + s.Discarded + s.Failed))} per file)"),
            ("Last conversion", s.LastConvertedUtc is { } last ? last.ToLocalTime().ToString("f") : "None yet"),
            ("Files in history", $"{_history.Count:N0}: {_history.CountOf(HistoryOutcome.Converted):N0} converted, "
                + $"{_history.CountOf(HistoryOutcome.Discarded):N0} discarded, {_history.CountOf(HistoryOutcome.Skipped):N0} skipped, "
                + $"{_history.CountOf(HistoryOutcome.Output):N0} outputs"),
            ("Folders in history", _history.Folders.Count.ToString("N0")),
        };

        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var (label, value) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] };
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(l, grid.RowDefinitions.Count - 1);
            Grid.SetRow(v, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(v, 1);
            grid.Children.Add(l);
            grid.Children.Add(v);
        }
        var note = new TextBlock
        {
            Text = "Space saved compares each kept output with its original, whether or not the original was deleted. "
                + "Cancelled files are not counted. Clearing the history does not reset these totals, only the history counts.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Convert stats",
            Content = new ScrollViewer { Content = new StackPanel { Spacing = 16, Children = { grid, note } } },
            PrimaryButtonText = "Reset...",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!await ConfirmAsync("Reset the convert stats?",
                "Sets every total to zero and starts counting again from now. Converted files and the history are not affected.", "Reset"))
            return;
        _stats = new ConvertStats();
        SaveStats();
        ShowInfo(InfoBarSeverity.Success, "Convert stats reset.");
    }

    // FILTER

    private void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncView();

    /// <summary>
    /// Brings the shown list in line with the filter by removing and inserting in place, rather than
    /// rebuilding it, so a status change mid-run does not reset scrolling or selection.
    /// </summary>
    private void SyncView()
    {
        var all = !Enum.TryParse<ConvertStatus>(FilterBox.SelectedItem as string, out var status);
        var want = _items.Where(i => all || i.Status == status).ToList();
        var keep = want.ToHashSet();
        for (var i = _view.Count - 1; i >= 0; i--)
            if (!keep.Contains(_view[i])) _view.RemoveAt(i);
        // _view is now an in-order subset of want, so anything out of step at i is missing there.
        for (var i = 0; i < want.Count; i++)
            if (i >= _view.Count || _view[i] != want[i]) _view.Insert(i, want[i]);
    }

    private void Queue_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Ticking a row adds to the selection, so show the file just ticked; otherwise show the selected file, if only one is.
        DetailsBox.Text = e.AddedItems is [ConvertItem added] ? added.Details
            : Queue.SelectedItems.Count == 1 && Queue.SelectedItems[0] is ConvertItem item ? item.Details : "";
        SetBusy(_cts is not null);
    }

    // Arrow keys move focus without ticking rows, so the log follows the focused row too.
    private void Queue_GotFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is ListViewItem { Content: ConvertItem item }) DetailsBox.Text = item.Details;
    }

    // Only the checkbox ticks a row. Clicking the row focuses it instead, so a double-click to open does not flicker the tick.
    private void Row_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        (Queue.ContainerFromItem((sender as FrameworkElement)?.DataContext) as ListViewItem)?.Focus(FocusState.Pointer);
    }

    // OPEN

    // Double-click opens the result when there is one, otherwise the source.
    private void Queue_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ConvertItem item)
            OpenVideo(item.OutputPath ?? item.Path);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string path) OpenVideo(path);
    }

    private void OpenVideo(string path)
    {
        try
        {
            VideoFiles.Open(path);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not open {path}: {ex.Message}");
        }
    }

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        try
        {
            VideoFiles.ShowInFolder(path);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not open the folder for {path}: {ex.Message}");
        }
    }

    // Copies the full path even if the original has since been moved or deleted; it is just text.
    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(Path.GetFullPath(path));
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Toast.Show(XamlRoot, "Path copied");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not copy the path for {path}: {ex.Message}");
        }
    }

    private void CopyDetails_Click(object sender, RoutedEventArgs e)
    {
        if (DetailsBox.Text == "") return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(DetailsBox.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Toast.Show(XamlRoot, "Details copied");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not copy the details: {ex.Message}");
        }
    }

    // CONVERT

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null || _starting) return;
        _starting = true;
        try { await ConvertAsync(); }
        finally { _starting = false; }
    }

    private async Task ConvertAsync()
    {
        if (!await FfmpegPrompt.EnsureAsync(XamlRoot)) return;
        var ffmpeg = Ffmpeg.ExePath;
        // Empty means next to each source.
        var outFolder = SameFolderBox.IsChecked == true ? "" : OutputBox.Text.Trim();
        // Off the UI thread, as the folder may be on a share that is slow to answer.
        var folderFound = SameFolderBox.IsChecked == true || await Task.Run(() => Directory.Exists(outFolder));
        // Adding files or changing the preset stays possible during the waits above.
        if (_adding || Preset is not { } preset) return;
        if (!folderFound)
        {
            ShowInfo(InfoBarSeverity.Error, outFolder.Length == 0
                ? "Choose an output folder, or tick \"Save next to the source file\"."
                : "Output folder not found.");
            return;
        }
        SaveSettings();

        var deleteLarger = DeleteLargerBox.IsChecked == true;
        var deleteOriginal = DeleteOriginalBox.IsChecked == true;
        var replaceOriginal = ReplaceOriginalBox.IsChecked == true;
        var skipHevc = SkipHevcBox.IsChecked == true;
        var skipHevcUpTo1080p = SkipHevc1080Box.IsChecked == true;

        // Finished files stay done, and skipped ones stay skipped while the options would skip them again;
        // everything else (queued, failed, cancelled, or a skip the options no longer allow) runs again.
        var pending = _items.Where(i => i.Status switch
        {
            ConvertStatus.Done => false,
            ConvertStatus.Skipped => !PresetConverter.StillSkipped(i.SkippedUpTo1080p, skipHevc, skipHevcUpTo1080p),
            _ => true,
        }).ToList();
        if (pending.Count == 0)
        {
            ShowInfo(InfoBarSeverity.Informational, "Every file in the list is already converted or skipped.");
            return;
        }
        if (replaceOriginal
                ? !await ConfirmAsync("Replace every original?",
                    "Each source file is permanently deleted once its conversion finishes at full length, even when the output is larger. This cannot be undone.",
                    "Convert")
                : deleteOriginal && !await ConfirmAsync("Delete originals that shrink?",
                    "When a converted file is smaller than its source and the full length, the source file is permanently deleted. This cannot be undone.",
                    "Convert"))
            return;

        // Failed, cancelled and re-run skipped files are waiting again, so the summary and filter count them that way now,
        // not only once the queue reaches them. ConvertOneAsync clears the rest of the old result when each one starts.
        ChangeItems(() =>
        {
            foreach (var item in pending.Where(i => i.Status != ConvertStatus.Queued))
            {
                item.Summary = "";
                item.Decision = "";
                item.Status = ConvertStatus.Queued;
            }
        });
        UpdateSummary();

        Info.IsOpen = false;
        _cts = new CancellationTokenSource();
        _clock.Start();
        var ct = _cts.Token;
        // Reset here, not in SetBusy, which also runs on every selection change and pause mid-run.
        OverallProgress.Value = 0;
        SetBusy(true);
        var done = 0;
        var finished = false;
        try
        {
            // One file at a time: ffmpeg already uses every core, and consumer GPUs limit encoder sessions.
            foreach (var item in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (_resume is { } resume)
                {
                    ShowInfo(InfoBarSeverity.Informational, "Paused. Press Resume to continue with the queued files.");
                    await resume.Task.WaitAsync(ct);
                    Info.IsOpen = false;
                }
                if (!_items.Contains(item))
                {
                    // Removed or deleted mid-run; counted so the bar still reaches the end.
                    OverallProgress.Value = (double)++done / pending.Count;
                    continue;
                }
                // Another list or session may have processed this file since it was queued.
                var now = await Task.Run(() => ConvertHistory.Stat(new FileInfo(item.Path)));
                if (_history.IsProcessed(item.Path, now, skipHevc, skipHevcUpTo1080p) && _history.Find(item.Path) is { } known)
                {
                    item.SkippedUpTo1080p = known.SkippedUpTo1080p;
                    item.Summary = "Already processed";
                    item.Decision = $"Unchanged since the convert history recorded it as {known.Outcome.ToString().ToLowerInvariant()}";
                    item.Status = known.Outcome == HistoryOutcome.Skipped ? ConvertStatus.Skipped : ConvertStatus.Done;
                    OverallProgress.Value = (double)++done / pending.Count;
                    continue;
                }
                if (AutoScrollBox.IsChecked == true && _view.Contains(item)) Queue.ScrollIntoView(item);
                var converting = ConvertOneAsync(item, preset, ffmpeg, outFolder, deleteLarger, deleteOriginal, replaceOriginal, skipHevc, skipHevcUpTo1080p, ct);
                UpdateSummary();
                try { await converting; }
                // The status flips before the result fields are filled in, so save again once the file is fully done.
                finally { UpdateSummary(); SessionChanged(); }
                RecordStats(item);
                await RecordAsync(item);
                OverallProgress.Value = (double)++done / pending.Count;
            }
            // Cancel can come while the last file's originals and history are being dealt with.
            ct.ThrowIfCancellationRequested();
            finished = true;
        }
        catch (OperationCanceledException)
        {
            ShowInfo(InfoBarSeverity.Warning, "Conversion cancelled.");
        }
        finally
        {
            _clock.Stop();
            _cts.Dispose();
            _cts = null;
            _resume = null;
            SetBusy(false);
            UpdateSummary();
        }

        // Only a queue that ran to the end shuts down; Cancel never does. The box is read now, so it can be changed mid-run.
        if (finished && ShutdownBox.IsChecked == true) await ShutdownAfterCountdownAsync();
    }

    // SHUTDOWN

    private const int ShutdownCountdownSeconds = 60;

    /// <summary>Gives anyone at the machine a minute to stop the shutdown, then asks Windows to shut down.</summary>
    private async Task ShutdownAfterCountdownAsync()
    {
        // The queue can finish while the exit question is open; exiting then means no shutdown.
        await MainWindow.ExitPromptClosed;
        // Only one dialog can be open at a time, so one left open during the run (Stats, Options) would make ShowAsync throw.
        MainWindow.CloseOpenDialog(XamlRoot);
        var remaining = ShutdownCountdownSeconds;
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void Update() => text.Text = $"The conversion queue has finished. Windows will shut down in {remaining} seconds.";
        Update();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Shutting down",
            Content = text,
            PrimaryButtonText = "Shut down now",
            CloseButtonText = "Cancel shutdown",
            DefaultButton = ContentDialogButton.Close,
        };
        var timedOut = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--remaining > 0) { Update(); return; }
            timedOut = true;
            dialog.Hide();
        };
        timer.Start();
        var result = await dialog.ShowAsync();
        // Closing the app while another tool is busy hides this to ask first; keeping the app running brings it back, still counting.
        while (result == ContentDialogResult.None && !timedOut && !MainWindow.ExitPromptClosed.IsCompleted)
        {
            await MainWindow.ExitPromptClosed;
            if (!timedOut) result = await dialog.ShowAsync();
        }
        timer.Stop();

        if (!timedOut && result != ContentDialogResult.Primary)
        {
            ShutdownBox.IsChecked = false;
            ShowInfo(InfoBarSeverity.Informational, "Shutdown cancelled.");
            return;
        }
        FlushHistory();
        await _historySaving;
        try
        {
            // Fixed system path and fixed arguments; nothing from the user or the files reaches this command.
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe")) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in (string[])["/s", "/t", "0"]) psi.ArgumentList.Add(arg);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowInfo(InfoBarSeverity.Error, $"Could not shut down: {ex.Message}");
        }
    }

    private void Pause_Click(SplitButton sender, SplitButtonClickEventArgs e)
    {
        if (_resume is null)
        {
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ShowInfo(InfoBarSeverity.Informational, "Pausing: the current file will finish, then the queue waits.");
        }
        else
        {
            var resume = _resume;
            _resume = null;
            resume.SetResult();
        }
        SetBusy(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    // Runs on the UI thread; only the ffmpeg work inside PresetConverter leaves it.
    private static async Task ConvertOneAsync(ConvertItem item, HandBrakePreset preset, string ffmpeg, string outFolder,
        bool deleteLarger, bool deleteOriginal, bool replaceOriginal, bool skipHevc, bool skipHevcUpTo1080p, CancellationToken ct)
    {
        item.StartedUtc = DateTime.UtcNow;
        item.Status = ConvertStatus.Converting;
        item.Progress = 0;
        item.Summary = "";
        item.Decision = "";
        item.SizeRatio = null;
        item.OutputSize = null;
        item.OutputPath = null;
        item.SkippedUpTo1080p = false;
        var command = "";
        try
        {
            if (skipHevc && await PresetConverter.ProbeAsync(ffmpeg, item.Path, ct) is var src
                && PresetConverter.ShouldSkipHevc(src, skipHevcUpTo1080p))
            {
                var v = src.Streams.First(s => s.Kind == "Video" && !s.AttachedPic);
                item.SkippedUpTo1080p = PresetConverter.ShouldSkipHevc(src, onlyUpTo1080p: true);
                item.Summary = "Skipped";
                item.Decision = v.Width > 0 ? $"Original kept: already HEVC at {v.Width}x{v.Height}" : "Original kept: video is already HEVC";
                item.Status = ConvertStatus.Skipped;
                return;
            }

            // File checks run off the UI thread, as either folder may be on a share that is slow to answer.
            var (output, before) = await Task.Run(() =>
                (PresetConverter.OutputPathFor(item.Path, outFolder, preset), ConvertHistory.Stat(new FileInfo(item.Path))));
            var result = await PresetConverter.ConvertAsync(ffmpeg, preset, item.Path, output,
                new Progress<double>(p => item.Progress = p), c => command = c, ct);
            item.Summary = result.Success ? $"{Path.GetFileName(output)}: {result.Summary}" : result.Summary;
            item.Details = $"{command}{Environment.NewLine}{Environment.NewLine}{result.Log}";
            item.Status = result.Success ? ConvertStatus.Done : ConvertStatus.Failed;
            var fileDecision = "Original kept; no output written";
            if (result.Success)
            {
                item.OutputPath = output;
                var original = output;
                var (inSize, outSize, sourceGone, outputLeft) = (0L, 0L, false, false);
                (fileDecision, output) = await Task.Run(() =>
                {
                    var after = new FileInfo(item.Path);
                    (inSize, outSize) = (after.Length, new FileInfo(original).Length);
                    // A source still being written, such as a running download, was only converted in part.
                    var unchanged = before is { } b && ConvertHistory.Stat(after) == b;
                    var ruled = PresetConverter.ApplySizeRules(item.Path, original, inSize, outSize,
                        deleteLarger, deleteOriginal, replaceOriginal, result.Verified && unchanged);
                    // A renamed output now sits at the source path, so the source existing no longer means it was kept.
                    sourceGone = ruled.Output != original || !File.Exists(item.Path);
                    outputLeft = File.Exists(ruled.Output);
                    return ruled;
                });
                item.InputSize = inSize;
                item.OutputSize = outSize;
                if (inSize > 0) item.SizeRatio = (double)outSize / inSize;
                item.OriginalDeleted = sourceGone;
                item.OutputPath = outputLeft ? output : null;
                item.Summary = $"{Path.GetFileName(output)}: {result.Summary}";
            }
            item.Decision = string.Join("; ", [fileDecision, .. result.Notes]);
        }
        catch (OperationCanceledException)
        {
            item.Summary = "Cancelled";
            item.Decision = "Original kept; partial output removed";
            item.Status = ConvertStatus.Cancelled;
            throw;
        }
        catch (Exception ex)
        {
            item.Summary = ex.Message;
            // With an output path set, the conversion worked and only comparing the two files afterwards failed.
            item.Decision = item.OutputPath is null ? "Original kept; no output written" : "Output written, but it could not be compared with the original";
            if (item.OutputPath is null) item.Details = command;
            item.Status = ConvertStatus.Failed;
        }
    }

    // STATE

    private void SetBusy(bool busy)
    {
        var hasPreset = Preset is not null;
        // Keyboard focus follows the swap, so it is not dropped when the focused button collapses.
        var moveFocus = (busy ? ConvertButton.FocusState : RunButton.FocusState) != FocusState.Unfocused;
        ConvertButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        ConvertButton.IsEnabled = !_adding && hasPreset && _items.Count > 0;
        RunButton.Visibility = GoToCurrentButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RunButton.Content = _resume is null ? "Pause" : "Resume";
        if (moveFocus) (busy ? (Control)RunButton : ConvertButton).Focus(FocusState.Programmatic);
        PresetBox.IsEnabled = ImportButton.IsEnabled = !busy;
        ExportButton.IsEnabled = DeletePresetButton.IsEnabled = !busy && hasPreset;
        // Options are read when Convert is pressed, so the dialog stays viewable but read-only while a queue runs.
        // An option that depends on another is greyed out while that one is off.
        // Replace original keeps every output and deletes every source, so the two size rules do not apply under it.
        SkipHevcBox.IsEnabled = ReplaceOriginalBox.IsEnabled = !busy;
        DeleteLargerBox.IsEnabled = DeleteOriginalBox.IsEnabled = !busy && ReplaceOriginalBox.IsChecked != true;
        SkipHevc1080Box.IsEnabled = !busy && SkipHevcBox.IsChecked == true;
        SameFolderBox.IsEnabled = !busy;
        // Adding waits for the previous session, which is only restored into an empty list.
        FilesButton.IsEnabled = !busy && !_adding && _restored;
        OutputBox.IsEnabled = BrowseOutputButton.IsEnabled = !busy && SameFolderBox.IsChecked != true;
        // Hidden by opacity, not collapsed, so it keeps its place in the toolbar; disabled, it takes no clicks or focus.
        RemoveButton.Opacity = DeleteSelectedButton.Opacity = Queue.SelectedItems.Count > 0 ? 1 : 0;
        RemoveButton.IsEnabled = DeleteSelectedButton.IsEnabled = !_adding && Queue.SelectedItems.Count > 0;
        // The Files dropdown is off while busy or adding, so these only track whether there is anything to act on.
        ClearItem.IsEnabled = _items.Count > 0;
        var allFolders = AllFolders().Count;
        RescanListItem.Text = $"Rescan this list's folders ({_folders.Count})";
        RescanListItem.IsEnabled = _folders.Count > 0;
        RescanAllItem.Text = $"Rescan all history folders ({allFolders})";
        RescanAllItem.IsEnabled = allFolders > 0;
        SaveSessionItem.IsEnabled = !_adding && _items.Count > 0;
        LoadSessionItem.IsEnabled = !busy && !_adding && _restored;
        // Also runs while startup reads the previous session.
        OverallProgress.Visibility = busy || _adding || !_restored ? Visibility.Visible : Visibility.Collapsed;
        OverallProgress.IsIndeterminate = (_adding || !_restored) && !busy;
    }

    private void UpdateSummary()
    {
        int Count(ConvertStatus s) => _items.Count(i => i.Status == s);
        int done = Count(ConvertStatus.Done), failed = Count(ConvertStatus.Failed), converting = Count(ConvertStatus.Converting),
            skipped = Count(ConvertStatus.Skipped);
        SummaryText.Text = _items.Count == 0 ? "" :
            $"{_items.Count} files: {done} done, {skipped} skipped, {failed} failed, {converting} converting, {_items.Count - done - skipped - failed - converting} waiting{SavedText()}";
    }

    // Only finished files whose output still exists count; an output deleted for being larger saved nothing.
    private string SavedText()
    {
        long before = 0, after = 0;
        foreach (var i in _items.Where(i => i.Status == ConvertStatus.Done && i.OutputPath is not null && i.OutputSize is not null))
        {
            before += i.InputSize;
            after += i.OutputSize!.Value;
        }
        if (before == 0) return "";
        var saved = before - after;
        return saved >= 0
            ? $" · {PresetConverter.FormatSize(saved)} saved ({100.0 * saved / before:0}%)"
            : $" · {PresetConverter.FormatSize(-saved)} larger";
    }

    private async Task<bool> ConfirmAsync(string title, string body, string primary)
    {
        // Only one dialog can be open; the shutdown countdown can appear while a file picker is up.
        if (MainWindow.IsDialogOpen(XamlRoot)) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // Closes itself after 10 seconds unless a newer message has replaced it; errors stay until dismissed.
    private async void ShowInfo(InfoBarSeverity severity, string message)
    {
        if (!_restored && severity == InfoBarSeverity.Warning) _startupWarnings.Add(message);
        Info.Severity = severity;
        Info.Message = message;
        Info.IsOpen = true;
        var shown = Info.Tag = new object();
        if (severity == InfoBarSeverity.Error) return;
        await Task.Delay(TimeSpan.FromSeconds(10));
        if (Info.Tag == shown) Info.IsOpen = false;
    }
}
