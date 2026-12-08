using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class TaskbarShortcut
{
    private const string ExecutableName = "OpenDrop.Windows.exe";

    public static void Refresh(string currentPath)
    {
        var versions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenDropWindows", "Versions");
        if (!IsManagedVersion(currentPath, versions, out _)) return;
        var pins = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
        try { Retarget(pins, versions, currentPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException) { }
    }

    internal static int Retarget(string directory, string versions, string currentPath)
    {
        if (!Directory.Exists(directory) || !IsManagedVersion(currentPath, versions, out var currentVersion))
            return 0;
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null || Activator.CreateInstance(shellType) is not { } shell) return 0;
        var changed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.lnk"))
            {
                object? shortcut = null;
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                    shortcut = ((dynamic)shell).CreateShortcut(path);
                    dynamic link = shortcut;
                    string target = link.TargetPath;
                    if (!IsOlderOpenDrop(target, versions, currentVersion)) continue;
                    string icon = link.IconLocation;
                    string workingDirectory = link.WorkingDirectory;
                    link.TargetPath = currentPath;
                    if (string.IsNullOrEmpty(workingDirectory) ||
                        workingDirectory.Equals(Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase))
                        link.WorkingDirectory = Path.GetDirectoryName(currentPath);
                    if (icon.StartsWith(target + ",", StringComparison.OrdinalIgnoreCase))
                        link.IconLocation = currentPath + icon[target.Length..];
                    link.Save();
                    SHChangeNotify(0x00002000, 0x0005, path, IntPtr.Zero);
                    changed++;
                }
                catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException
                    or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                finally
                {
                    if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                }
            }
        }
        finally { Marshal.ReleaseComObject(shell); }
        return changed;
    }

    private static bool IsOlderOpenDrop(string target, string versions, Version current)
    {
        if (!Path.IsPathFullyQualified(target) ||
            !string.Equals(Path.GetFileName(target), ExecutableName, StringComparison.OrdinalIgnoreCase)) return false;
        if (IsManagedVersion(target, versions, out var managed)) return managed < current;
        if (!File.Exists(target) || !File.Exists(Path.ChangeExtension(target, ".dll"))) return false;
        var metadata = FileVersionInfo.GetVersionInfo(target);
        return (metadata.ProductName is "OpenDrop Windows" or "OpenDrop.Windows") &&
            new Version(metadata.FileMajorPart, metadata.FileMinorPart, metadata.FileBuildPart) < current;
    }

    private static bool IsManagedVersion(string path, string versions, out Version version)
    {
        version = new Version(0, 0);
        if (!string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase)) return false;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is null || !string.Equals(Path.GetDirectoryName(folder), Path.GetFullPath(versions),
                StringComparison.OrdinalIgnoreCase)) return false;
        var match = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(folder),
            @"\AOpenDrop-(\d+\.\d+\.\d+)-[0-9a-f]{8}\z");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var parsed)) return false;
        version = parsed;
        return true;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item, IntPtr otherItem);
}
