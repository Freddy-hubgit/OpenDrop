using System.Runtime.InteropServices;

internal static class WindowsDownloads
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");
    private const uint DontVerify = 0x00004000;
    private const int ChangedApartment = unchecked((int)0x80010106);

    public static string GetPath()
    {
        if (OperatingSystem.IsLinux()) return GetLinuxPath();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Gib außerhalb von Windows einen OpenDrop:Inbox-Pfad an.");

        var initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized != ChangedApartment)
            Marshal.ThrowExceptionForHR(initialized);

        IntPtr path = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in DownloadsId, DontVerify, IntPtr.Zero, out path));
            return Marshal.PtrToStringUni(path)
                ?? throw new InvalidOperationException("Der Windows-Downloadordner konnte nicht ermittelt werden.");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    private static string GetLinuxPath()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-user-dir", "DOWNLOAD")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true
            });
            if (process is not null)
            {
                if (process.WaitForExit(2000) && process.ExitCode == 0)
                {
                    var path = process.StandardOutput.ReadToEnd().Trim();
                    if (Path.IsPathFullyQualified(path)) folder = path;
                }
                else if (!process.HasExited) process.Kill();
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // The desktop XDG utility is optional.
        }
        return Path.Combine(folder, "OpenDrop");
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
