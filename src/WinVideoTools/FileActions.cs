using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage.Pickers;

namespace WinVideoTools;

public enum FileAction { Recycle, Move, Delete }

/// <summary>Recycle, move or permanently delete files picked from a tool's results.</summary>
public static class FileActions
{
    public static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker(App.MainWindow!.AppWindow.Id);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    /// <summary>Asks before acting. Cancel is the default button, so a stray Enter does nothing. Counts as cancelled while another dialog is open.</summary>
    public static async Task<bool> ConfirmAsync(XamlRoot root, FileAction action, int count, string? target, params string?[] warnings)
    {
        if (MainWindow.IsDialogOpen(root)) return false;
        var files = count == 1 ? "1 file" : $"{count} files";
        string?[] lines = [action == FileAction.Delete ? "This cannot be undone." : null, .. warnings];
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = action switch
            {
                FileAction.Recycle => $"Move {files} to the Recycle Bin?",
                FileAction.Move => $"Move {files} to {target}?",
                _ => $"Permanently delete {files}?",
            },
            Content = new TextBlock
            {
                Text = string.Join(Environment.NewLine + Environment.NewLine, lines.OfType<string>()),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = action switch
            {
                FileAction.Recycle => "Move to Recycle Bin",
                FileAction.Move => "Move",
                _ => "Delete permanently",
            },
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>Applies the action to each file off the UI thread. One failure does not stop the rest.</summary>
    /// <param name="refuse">Asked off the UI thread just before each file; a reason it returns leaves that file alone and is reported.</param>
    public static Task<(HashSet<string> Done, List<string> Errors)> ApplyAsync(FileAction action, IReadOnlyList<string> paths, string? target,
        Func<string, string?>? refuse = null) =>
        Task.Run(() =>
        {
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>();
            foreach (var path in paths)
            {
                try
                {
                    if (refuse?.Invoke(path) is { } reason) throw new InvalidOperationException(reason);
                    switch (action)
                    {
                        case FileAction.Recycle: Recycle(path); break;
                        case FileAction.Move: MoveInto(path, target!); break;
                        default: File.Delete(path); break;
                    }
                    done.Add(path);
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
            return (done, errors);
        });

    public static (InfoBarSeverity Severity, string Message) Describe(FileAction action, int done, IReadOnlyList<string> errors)
    {
        var verb = action switch { FileAction.Recycle => "Recycled", FileAction.Move => "Moved", _ => "Deleted" };
        if (errors.Count == 0) return (InfoBarSeverity.Success, $"{verb} {done} file{(done == 1 ? "" : "s")}.");

        var nl = Environment.NewLine;
        var shown = string.Join(nl, errors.Take(5)) + (errors.Count > 5 ? $"{nl}(+{errors.Count - 5} more)" : "");
        return (InfoBarSeverity.Error, $"{verb} {done}, failed {errors.Count}:{nl}{shown}");
    }

    private static void Recycle(string path)
    {
        // Network and most removable drives have no Recycle Bin; the shell would delete permanently instead.
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new NotSupportedException("This drive has no Recycle Bin. Use Move to folder or Delete permanently instead.");
        if (!File.Exists(path)) throw new FileNotFoundException("File not found.", path);
        // The shell silently does nothing for paths .NET tolerates, such as doubled separators, so
        // normalize first and confirm the file is really gone rather than trusting the call.
        path = Path.GetFullPath(path);
        var op = new ShFileOpStruct
        {
            Func = 3, // FO_DELETE
            From = path + "\0", // A list of paths, so it ends with a second NUL; marshalling adds the first.
            // FOF_SILENT, NOCONFIRMATION, ALLOWUNDO, NO_CONNECTED_ELEMENTS and WANTNUKEWARNING. The last makes Windows ask
            // before permanently deleting a file the Recycle Bin cannot take, such as one over its size limit.
            Flags = 0x0004 | 0x0010 | 0x0040 | 0x2000 | 0x4000,
        };
        var error = SHFileOperation(ref op);
        if (error != 0 || op.Aborted || File.Exists(path)) throw new IOException("Windows did not move the file to the Recycle Bin.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public nint Window;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHFileOperation(ref ShFileOpStruct op);

    // Never overwrites: a name clash in the target gets a " (2)", " (3)"... suffix.
    private static void MoveInto(string path, string folder)
    {
        // Its own name would count as a clash and rename it.
        if (string.Equals(Path.GetFullPath(Path.GetDirectoryName(path)!).TrimEnd('\\'), Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The file is already in that folder.");
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var dest = Path.Combine(folder, name + ext);
        for (var n = 2; File.Exists(dest) || Directory.Exists(dest); n++)
            dest = Path.Combine(folder, $"{name} ({n}){ext}");
        File.Move(path, dest, overwrite: false);
    }
}
