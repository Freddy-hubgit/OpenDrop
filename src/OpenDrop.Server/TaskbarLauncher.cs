using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

internal static class TaskbarLauncher
{
    private const string LauncherName = "OpenDrop.Launcher.exe";
    private const string AppId = "OpenDrop.Windows";

    public static string? Prepare(string currentExecutable)
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenDropWindows");
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var shortcut = Prepare(currentExecutable, data, programs);
        var sendTo = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
        var bundled = Path.Combine(Path.GetDirectoryName(currentExecutable)!, LauncherName);
        if (shortcut is not null && Directory.Exists(sendTo))
        {
            try
            {
                var launcher = Path.Combine(data, "OpenDrop.Send.exe");
                if (!File.Exists(launcher)) File.Copy(bundled, launcher);
                var sendShortcut = Path.Combine(sendTo, "Mit OpenDrop senden.lnk");
                if (!File.Exists(sendShortcut)) CreateShortcut(sendShortcut, launcher);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
                or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        }
        return shortcut;
    }

    internal static string? Prepare(string currentExecutable, string data, string programs)
    {
        var bundledLauncher = Path.Combine(Path.GetDirectoryName(currentExecutable)!, LauncherName);
        if (!File.Exists(bundledLauncher) || string.IsNullOrEmpty(programs)) return null;

        var installedLauncher = Path.Combine(data, LauncherName);
        var target = Path.Combine(data, "taskbar-launch-path.txt");
        var shortcut = Path.Combine(programs, "OpenDrop (Taskleisten-Starter).lnk");
        try
        {
            Directory.CreateDirectory(data);
            if (!File.Exists(installedLauncher)) File.Copy(bundledLauncher, installedLauncher);
            if (!File.Exists(target) || !IsNewer(File.ReadAllText(target).Trim(), currentExecutable))
                WriteTarget(target, currentExecutable);
            if (!File.Exists(shortcut))
            {
                Directory.CreateDirectory(programs);
                CreateShortcut(shortcut, installedLauncher);
            }
            return shortcut;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException
            or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    private static bool IsNewer(string existing, string current)
    {
        if (!File.Exists(existing)) return false;
        static Version VersionOf(string path)
        {
            var metadata = FileVersionInfo.GetVersionInfo(path);
            return new(metadata.FileMajorPart, metadata.FileMinorPart, metadata.FileBuildPart, metadata.FilePrivatePart);
        }
        return VersionOf(existing) > VersionOf(current);
    }

    private static void WriteTarget(string target, string executable)
    {
        var temporary = target + $".{Guid.NewGuid():N}.part";
        try
        {
            File.WriteAllText(temporary, executable);
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void CreateShortcut(string path, string launcher)
    {
        var temporary = path + $".{Guid.NewGuid():N}.lnk";
        object? shell = null;
        object? link = null;
        object? properties = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
            link = ((dynamic)shell).CreateShortcut(temporary);
            dynamic shortcut = link;
            shortcut.TargetPath = launcher;
            shortcut.WorkingDirectory = Path.GetDirectoryName(launcher);
            shortcut.IconLocation = launcher + ",0";
            shortcut.Description = "Öffnet die aktuelle Version von OpenDrop.";
            shortcut.Save();

            properties = Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046"))!)!;
            var persisted = (IPersistFile)properties;
            persisted.Load(temporary, 2);
            var store = (IPropertyStore)properties;
            var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            var value = new StringProperty { Type = 31, Text = Marshal.StringToCoTaskMemUni(AppId) };
            try { store.SetValue(ref key, ref value); }
            finally { Marshal.FreeCoTaskMem(value.Text); }
            store.Commit();
            persisted.Save(temporary, true);
            File.Move(temporary, path);
        }
        finally
        {
            if (properties is not null) Marshal.ReleaseComObject(properties);
            if (link is not null) Marshal.ReleaseComObject(link);
            if (shell is not null) Marshal.ReleaseComObject(shell);
            File.Delete(temporary);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct StringProperty
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Text;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out StringProperty value);
        void SetValue(ref PropertyKey key, ref StringProperty value);
        void Commit();
    }
}
