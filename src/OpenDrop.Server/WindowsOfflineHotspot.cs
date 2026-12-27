using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

// The publisher must remain alive for the lifetime of the Wi-Fi Direct group.
// Run the WinRT API in Windows PowerShell, with a private stdin lifecycle pipe.
internal sealed class WindowsOfflineHotspot : IAsyncDisposable
{
    private Process? process;
    internal bool Running => process is { HasExited: false };

    private const string Command = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $publisher = $null
        function Get-DirectAddresses {
            foreach ($adapter in @(Get-NetAdapter -IncludeHidden -ErrorAction Stop |
                    Where-Object { $_.InterfaceDescription -like '*Wi-Fi Direct Virtual Adapter*' -and $_.Status -eq 'Up' })) {
                Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                    Where-Object { $_.AddressState -eq 'Preferred' -and $_.IPAddress -notlike '169.254.*' } |
                    ForEach-Object { $_.IPAddress }
            }
        }
        try {
            $config = [Console]::ReadLine() | ConvertFrom-Json
            if ($config.ssid -notmatch '^DIRECT-OD-[0-9a-f]{6}$' -or
                $config.password -notmatch '^[0-9a-f]{24}$') { throw 'Invalid configuration' }
            $before = @(Get-DirectAddresses)
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $type = [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher, Windows.Devices.WiFiDirect, ContentType=WindowsRuntime]
            $publisher = $type::new()
            $publisher.Advertisement.IsAutonomousGroupOwnerEnabled = $true
            $legacy = $publisher.Advertisement.LegacySettings
            $legacy.IsEnabled = $true
            $legacy.Ssid = $config.ssid
            $credentialType = [Windows.Security.Credentials.PasswordCredential, Windows.Security.Credentials, ContentType=WindowsRuntime]
            $credential = $credentialType::new()
            $credential.Password = $config.password
            $legacy.Passphrase = $credential
            $addresses = @()
            $publisher.Start()
            for ($i = 0; $i -lt 30; $i++) {
                Start-Sleep -Seconds 1
                if ($publisher.Status -eq 'Aborted') { throw 'Publisher aborted' }
                if ($publisher.Status -ne 'Started') { continue }
                $addresses = @(Get-DirectAddresses | Where-Object { $_ -notin $before } | Select-Object -Unique)
                if ($addresses.Count -eq 1) { break }
            }
            if ($publisher.Status -ne 'Started' -or $addresses.Count -ne 1) { throw 'No unique virtual adapter address' }
            [Console]::WriteLine((@{ip=$addresses[0]} | ConvertTo-Json -Compress))
            # EOF also arrives if OpenDrop unexpectedly exits.
            [void][Console]::ReadLine()
        } catch {
            [Console]::WriteLine('{"error":"Wi-Fi Direct konnte nicht gestartet werden. Prüfe, ob WLAN eingeschaltet und der mobile Windows-Hotspot ausgeschaltet ist."}')
            exit 1
        } finally {
            if ($null -ne $publisher) { $publisher.Stop() }
        }
        """;

    internal async Task<IPAddress> Start(string ssid, string password)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (process is not null) throw new InvalidOperationException("Eine Windows-Hotspot-Sitzung ist bereits aktiv.");
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(Command)) }) info.ArgumentList.Add(arg);
        var p = Process.Start(info) ?? throw new InvalidOperationException("Windows PowerShell konnte nicht gestartet werden.");
        process = p;
        _ = p.StandardError.ReadToEndAsync(); // Never log credentials.
        await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { ssid, password }));
        await p.StandardInput.FlushAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var line = await p.StandardOutput.ReadLineAsync(timeout.Token);
            if (line is null) throw new InvalidOperationException("Windows-WLAN-Hotspot konnte nicht gestartet werden.");
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException(error.GetString());
            if (!json.RootElement.TryGetProperty("ip", out var value) ||
                !IPAddress.TryParse(value.GetString(), out var address))
                throw new InvalidOperationException("Keine Adresse des Windows-Hotspots gefunden.");
            return address;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Windows-WLAN-Hotspot hat nicht rechtzeitig geantwortet.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (process is not { } p) return;
        try
        {
            if (!p.HasExited) p.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            if (p.HasExited) { p.Dispose(); process = null; }
        }
    }
}
