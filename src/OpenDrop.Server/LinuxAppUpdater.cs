using System.Diagnostics;
using System.Text.Json;

internal sealed class LinuxAppUpdater
{
    private readonly object gate = new();
    private readonly string root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "opendrop");
    private readonly bool managed;
    private UpdatePackage? package;
    private bool checking, installing;
    private string message;

    public LinuxAppUpdater()
    {
        var baseDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        managed = OperatingSystem.IsLinux() && Environment.UserName != "root" &&
            UpdateTarget.Current is not null &&
            baseDir == Path.Combine(root, "dev-server") &&
            File.Exists(Path.Combine(baseDir, "update-linux.py")) &&
            File.Exists(Path.Combine(baseDir, "OpenDrop.Server.deps.json")) &&
            PythonAvailable();
        message = managed
            ? "Prüfe auf Updates, um die neueste Linux-Version herunterzuladen."
            : "Diese Installation unterstützt keine App-Updates. Verwende den Konsolen-Updater.";
        if (managed)
        {
            TryRefreshDesktop();
            try
            {
                var last = Path.Combine(root, "last-update.json");
                if (File.Exists(last))
                {
                    using var data = JsonDocument.Parse(File.ReadAllText(last));
                    if (data.RootElement.TryGetProperty("message", out var value) && value.GetString() is { Length: > 0 and <= 1000 } saved)
                        message = saved;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        }
    }

    private static void TryRefreshDesktop()
    {
        try
        {
            var start = new ProcessStartInfo("python3") { UseShellExecute = false };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "update-linux.py"));
            start.ArgumentList.Add("--refresh-desktop");
            using var process = Process.Start(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
    }

    private static bool PythonAvailable()
    {
        try
        {
            var start = new ProcessStartInfo("python3") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("import sys; sys.exit(0 if sys.version_info >= (3, 12) else 1)");
            using var process = Process.Start(start);
            if (process is null) return false;
            if (!process.WaitForExit(3000)) { process.Kill(); return false; }
            return process.ExitCode == 0;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    public object Snapshot()
    {
        lock (gate) return new { message, checking, installing, canInstall = managed && package is not null && !checking && !installing, managed };
    }

    public async Task CheckAsync(CancellationToken cancellation)
    {
        lock (gate)
        {
            if (checking || installing) return;
            checking = true;
            package = null;
            message = "Suche nach Linux-Updates und lade das passende Paket herunter …";
        }
        try
        {
            var result = await ReleaseUpdater.CheckAsync(cancellation, downloadLinux: managed);
            lock (gate)
            {
                package = result.Package;
                message = package is null ? result.Message : $"Version {package.Version.ToString(3)} bereit. SHA-256 geprüft.";
            }
        }
        finally { lock (gate) checking = false; }
    }

    // Only the locally verified package can be selected. The HTTP request
    // provides no filename, URL, command, digest or destination.
    public async Task<string?> PrepareAsync(CancellationToken cancellation)
    {
        UpdatePackage ready;
        lock (gate)
        {
            if (!managed || checking || installing || package is null) return null;
            ready = package;
            installing = true;
            message = "Entpacke und prüfe das Update. OpenDrop bleibt bis dahin geöffnet …";
        }
        string? job = null;
        Process? process = null;
        try
        {
            var jobs = Path.Combine(root, "update-jobs");
            Directory.CreateDirectory(jobs, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            job = Path.Combine(jobs, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(job, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var spec = new { archive = ready.Path, version = ready.Version.ToString(3), digest = ready.Digest, pid = Environment.ProcessId };
            await File.WriteAllTextAsync(Path.Combine(job, "job.json"), JsonSerializer.Serialize(spec), cancellation);
            var start = new ProcessStartInfo("python3") { UseShellExecute = false, WorkingDirectory = root };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "update-linux.py"));
            start.ArgumentList.Add("--app-job");
            start.ArgumentList.Add(job);
            // The helper creates its own session and detaches the launcher's
            // output pipes before unpacking. It never uses sudo or kills the server.
            process = Process.Start(start) ?? throw new IOException("Update-Helfer konnte nicht gestartet werden.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            while (!File.Exists(Path.Combine(job, "ready")))
            {
                if (process.HasExited)
                {
                    var failure = Path.Combine(job, "error");
                    throw new IOException(File.Exists(failure) ? File.ReadAllText(failure) : "Update-Helfer wurde beendet.");
                }
                await Task.Delay(150, deadline.Token);
            }
            lock (gate) message = "Update geprüft. OpenDrop wird beendet und neu gestartet …";
            return job;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (job is not null) Abort(job);
            lock (gate)
            {
                installing = false;
                message = "Installation nicht gestartet: " + error.Message;
            }
            return null;
        }
        finally { process?.Dispose(); }
    }

    public void Abort(string job)
    {
        try { File.WriteAllText(Path.Combine(job, "abort"), ""); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        lock (gate) { installing = false; message = "Installation abgebrochen. OpenDrop bleibt unverändert."; }
    }

    public bool Commit(string job)
    {
        try
        {
            File.WriteAllText(Path.Combine(job, "commit"), "");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Abort(job);
            return false;
        }
    }
}

