using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Globalization;

internal sealed class QuickShareReceiver(
    NearbyDevices nearby, string inbox, ILogger<QuickShareReceiver> logger)
    : BackgroundService
{
    private volatile string status = "Aus";
    public string Status => status;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "quickshare", "OpenDrop.QuickShare.exe");
        if (!File.Exists(helper))
        {
            status = "Quick-Share-Empfänger fehlt in diesem Build.";
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        Process? receiver = null;
        var retryAt = DateTime.UtcNow;
        IPAddress? previousAddress = null;
        try
        {
            do
            {
                var visible = nearby.IsVisible;
                var wirelessAddress = visible ? PeerCertificate.FindWifiAddress() : null;
                if (!Equals(previousAddress, wirelessAddress))
                {
                    if (receiver is not null) await StopAsync(receiver);
                    receiver = null;
                    retryAt = DateTime.UtcNow;
                    previousAddress = wirelessAddress;
                }

                if (wirelessAddress is null)
                {
                    status = visible ? "Keine WLAN-Adresse verfügbar." : "Aus";
                }
                else
                {
                    if (receiver is { HasExited: true })
                    {
                        receiver.Dispose();
                        receiver = null;
                        status = "Quick Share konnte nicht gestartet werden.";
                        retryAt = DateTime.UtcNow.AddSeconds(5);
                    }
                    if (receiver is null && DateTime.UtcNow >= retryAt)
                    {
                        status = "Quick Share startet …";
                        try { receiver = Start(helper, wirelessAddress); }
                        catch (Exception error) when (error is System.ComponentModel.Win32Exception
                            or InvalidOperationException or NetworkInformationException)
                        {
                            logger.LogWarning(error, "Quick Share could not start");
                            status = "Quick Share konnte nicht gestartet werden.";
                            retryAt = DateTime.UtcNow.AddSeconds(5);
                        }
                    }
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            if (receiver is not null) await StopAsync(receiver);
        }
    }

    private Process Start(string helper, IPAddress wirelessAddress)
    {
        var info = new ProcessStartInfo(helper)
        {
            WorkingDirectory = Path.GetDirectoryName(helper)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var network = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(candidate => candidate.GetIPProperties().UnicastAddresses
                .Any(address => address.Address.Equals(wirelessAddress)));
        var interfaceIndex = network?.GetIPProperties().GetIPv4Properties()?.Index;
        if (interfaceIndex is null or 0) throw new InvalidOperationException("WLAN interface unavailable.");
        info.ArgumentList.Add(wirelessAddress.ToString());
        info.ArgumentList.Add(interfaceIndex.Value.ToString(CultureInfo.InvariantCulture));
        info.ArgumentList.Add(inbox);
        info.ArgumentList.Add("OpenDrop " + Environment.MachineName);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Quick Share did not start.");
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data == "READY") status = "Im WLAN angekündigt";
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } text) logger.LogInformation("Quick Share: {Message}", text);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task StopAsync(Process receiver)
    {
        using (receiver)
        {
            if (receiver.HasExited) return;
            receiver.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await receiver.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { receiver.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (receiver.HasExited) { }
            }
        }
    }
}
