using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

internal static class OwlyProcess
{
    internal static string? Find()
    {
        if (!OperatingSystem.IsLinux()) return null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Prefer the user's already-tested iOS 10 build, never a path from an HTTP request.
        return new[] { Path.Combine(home, ".local/bin/owly-ios10"), "/usr/bin/owly", "/usr/local/bin/owly",
            Path.Combine(home, ".local/bin/owly") }.FirstOrDefault(File.Exists);
    }

    internal static Process Start(string executable, string[] arguments, LinuxAirDrop.LegacyOptions? legacy = null)
    {
        var info = new ProcessStartInfo(executable) {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // The small compatibility exception is opt-in and limited to the exact certificate.
        info.Environment.Remove("OWLY_IOS10_BLE");
        info.Environment.Remove("OWLY_IOS10_CERT_SHA256");
        if (legacy is { Enabled: true } && Path.GetFileName(executable) == "owly-ios10")
        {
            info.Environment["OWLY_IOS10_BLE"] = "1";
            if (!string.IsNullOrEmpty(legacy.Pin)) info.Environment["OWLY_IOS10_CERT_SHA256"] = legacy.Pin;
        }
        return Process.Start(info) ?? throw new InvalidOperationException("Owly konnte nicht gestartet werden.");
    }

    // Owly's confirmation prompt has no newline; progress uses carriage returns.
    internal static async Task ReadAsync(StreamReader reader, Action<string> line)
    {
        var buffer = new char[1024];
        var pending = new StringBuilder();
        int length;
        while ((length = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            for (var i = 0; i < length; i++)
            {
                var value = buffer[i];
                if (value is '\r' or '\n')
                {
                    if (pending.Length > 0) line(pending.ToString());
                    pending.Clear();
                }
                else if (pending.Length < 8192)
                {
                    pending.Append(value);
                    if (pending.Length == "accept? [y/N] ".Length && pending.ToString() == "accept? [y/N] ")
                    {
                        line(pending.ToString());
                        pending.Clear();
                    }
                }
            }
        }
        if (pending.Length > 0) line(pending.ToString());
    }

    internal static async Task<int> ObserveAsync(Process process, Action<string> stdout, Action<string> stderr, CancellationToken token)
    {
        var output = ReadAsync(process.StandardOutput, stdout);
        var errors = ReadAsync(process.StandardError, stderr);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited) kill(process.Id, 2); // SIGINT: let Owly restore the radio.
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException or Win32Exception)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception stop) when (stop is InvalidOperationException or Win32Exception) { }
                await process.WaitForExitAsync();
            }
        }
        await Task.WhenAll(output, errors);
        return process.ExitCode;
    }

    internal sealed record CommandResult(int Code, string[] Output, string[] Errors);
    internal static async Task<CommandResult> RunAsync(string executable, string[] args, TimeSpan timeout,
        CancellationToken token, LinuxAirDrop.LegacyOptions? legacy = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        using var process = Start(executable, args, legacy);
        var output = new List<string>();
        var errors = new List<string>();
        var code = await ObserveAsync(process, line => { if (output.Count < 256) output.Add(line); },
            line => { if (errors.Count < 256) errors.Add(line); }, limit.Token);
        if (limit.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Owly hat nicht rechtzeitig geantwortet.");
        }
        return new(code, output.ToArray(), errors.ToArray());
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
