using System.Diagnostics;
using System.Net;
using System.Text.Json;

internal sealed class QuickShareReceiver(
    string inbox, Inbox store, string enabledPath, ILogger<QuickShareReceiver> logger)
    : BackgroundService
{
    private volatile string status = "Aus";
    // Independent, explicitly opted-in Quick Share visibility. Old installs must not start broadcasting merely because OpenDrop is upgraded.
    private volatile bool enabled = File.Exists(enabledPath);
    private volatile bool updatePaused;
    private bool IsActive => enabled && !updatePaused;
    public string Status => enabled ? status : "Ausgeschaltet";

    public void SetEnabled(bool value)
    {
        lock (requestLock)
        {
            if (value)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(enabledPath))!);
                using var marker = File.Open(enabledPath, FileMode.OpenOrCreate);
            }
            else
            {
                File.Delete(enabledPath);
            }
            enabled = value;
        }
    }

    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    private readonly object requestLock = new();
    private Process? currentProcess;
    private PendingRequest? pending;
    private Func<bool>? showWindow;

    private Peer[] peers = [];
    private string fastInitiation = OperatingSystem.IsLinux() ? "idle" : "unsupported";
    private SendState sending = new("idle", null);
    private string? outgoingStaging;
    private bool receiving;
    public bool TransferInProgress
    {
        get { lock (requestLock) return receiving || pending is not null || sending.State is "connecting" or "pin"; }
    }
    public bool TryPauseForUpdate()
    {
        lock (requestLock)
        {
            if (TransferInProgress) return false;
            updatePaused = true;
            return true;
        }
    }

    public void ResumeAfterUpdateAbort() => updatePaused = false;

    public object Snapshot()
    {
        lock (requestLock) return new
        {
            enabled, status = Status, peers = IsActive ? peers : [], sending = IsActive ? sending : null,
            browserSend = OperatingSystem.IsLinux(),
            fastInitiation = IsActive ? fastInitiation : (OperatingSystem.IsLinux() ? "idle" : "unsupported")
        };
    }

    public bool Refresh()
    {
        lock (requestLock)
        {
            if (!IsActive || currentProcess is null || Status != "Im WLAN angekündigt")
                return false;
            try
            {
                currentProcess.StandardInput.WriteLine("REFRESH");
                currentProcess.StandardInput.Flush();
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    public void StopSearch()
    {
        lock (requestLock)
        {
            if (currentProcess is null || !OperatingSystem.IsLinux()) return;
            try
            {
                currentProcess.StandardInput.WriteLine("STOP_SEARCH");
                currentProcess.StandardInput.Flush();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException) { }
        }
    }

    public bool CanSend(string id)
    {
        lock (requestLock)
            return IsActive && currentProcess is not null &&
                sending.State is not ("connecting" or "pin") && peers.Any(peer => peer.Id == id);
    }

    public bool Send(string id, string path)
    {
        lock (requestLock)
        {
            if (!CanSend(id)) return false;
            try
            {
                currentProcess!.StandardInput.WriteLine("SEND " + JsonSerializer.Serialize(new { id, path }, Protocol));
                currentProcess.StandardInput.Flush();
                sending = new("connecting", null);
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                sending = new("failed", null);
                return false;
            }
        }
    }

    // Only the local HTTP endpoint creates these private staging directories.
    // The existing Windows file picker continues to use Send directly.
    public bool SendStaged(string id, string path, string directory)
    {
        lock (requestLock)
        {
            if (outgoingStaging is not null || !Send(id, path)) return false;
            outgoingStaging = directory;
            return true;
        }
    }

    private void ClearStaging()
    {
        var directory = outgoingStaging;
        outgoingStaging = null;
        if (directory is not null) DeleteStaging(directory);
    }

    internal static void DeleteStaging(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record Peer(string Id, string Name, bool HasPublicName, bool LearnedName = false);
    private sealed record SendState(string State, string? Pin);
    private sealed record SendEvent(string State, string? Pin, string? FileName, long? Bytes, string? Recipient);
    private sealed record ReceivedFile(string Name, long Bytes, string? Sender);

    public void RegisterWindow(Func<bool> show)
    {
        bool needsWindow;
        lock (requestLock)
        {
            showWindow = show;
            needsWindow = pending is not null;
        }
        if (needsWindow) show();
    }

    public PendingRequest? GetRequest()
    {
        lock (requestLock) return IsActive ? pending : null;
    }

    public bool Respond(Decision decision)
    {
        lock (requestLock)
        {
            if (!IsActive || currentProcess is null || pending?.Id != decision.Id) return false;
            try
            {
                currentProcess.StandardInput.WriteLine(decision.Id + (decision.Accept ? " accept" : " decline"));
                currentProcess.StandardInput.Flush();
                pending = null;
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            {
                pending = null;
                return false;
            }
        }
    }

    private void OnOutput(Process process, string? line)
    {
        if (line is null) return;
        Func<bool>? raise = null;
        lock (requestLock)
        {
            if (currentProcess != process) return;
            if (line == "READY") status = "Im WLAN angekündigt";
            else if (line == "RECEIVING 1") receiving = true;
            else if (line == "RECEIVING 0") receiving = false;
            else if (OperatingSystem.IsLinux() && line.StartsWith("FAST_INIT ", StringComparison.Ordinal))
            {
                var state = line[10..];
                if (state is "idle" or "starting" or "active" or "unavailable") fastInitiation = state;
            }
            else if (line.Length < 15000 && (line.StartsWith("PEERS ", StringComparison.Ordinal) ||
                line.StartsWith("SEND_STATE ", StringComparison.Ordinal) ||
                line.StartsWith("RECEIVED ", StringComparison.Ordinal)))
            {
                try
                {
                    if (line.StartsWith("PEERS ", StringComparison.Ordinal))
                        peers = JsonSerializer.Deserialize<Peer[]>(line[6..], Protocol) ?? [];
                    else if (line.StartsWith("SEND_STATE ", StringComparison.Ordinal))
                    {
                        if (JsonSerializer.Deserialize<SendEvent>(line[11..], Protocol) is { } update)
                        {
                            if (update is { State: "sent", FileName: { } name, Bytes: { } bytes } &&
                                sending.State is "connecting" or "pin")
                                store.RecordOutgoing(name, bytes, TransferMethod.QuickShare, update.Recipient);
                            sending = new(update.State, update.Pin);
                            if (update.State is "sent" or "declined" or "failed" or "unavailable")
                                ClearStaging();
                        }
                        else
                        {
                            sending = new("failed", null);
                            ClearStaging();
                        }
                    }
                    else if (JsonSerializer.Deserialize<ReceivedFile>(line[9..], Protocol) is { } file)
                        store.RecordQuickShare(file.Name, file.Bytes, file.Sender);
                }
                catch (JsonException error) { logger.LogDebug(error, "Invalid Quick Share event"); }
            }
            else if (line.StartsWith("CLOSED ", StringComparison.Ordinal) && pending?.Id == line[7..])
                pending = null;
            else if (line.StartsWith("REQUEST ", StringComparison.Ordinal) && line.Length < 4096)
            {
                try
                {
                    var request = JsonSerializer.Deserialize<PendingRequest>(line[8..], Protocol);
                    if (IsActive && request is not null && Guid.TryParseExact(request.Id, "N", out _) &&
                        request.Pin is { Length: 4 } && request.Pin.All(char.IsAsciiDigit))
                    {
                        pending = request;
                        raise = showWindow;
                    }
                }
                catch (JsonException error) { logger.LogDebug(error, "Invalid Quick Share request"); }
            }
        }
        raise?.Invoke();
    }

    private void Forget(Process process)
    {
        lock (requestLock)
        {
            if (currentProcess != process) return;
            currentProcess = null;
            pending = null;
            receiving = false;
            peers = [];
            fastInitiation = OperatingSystem.IsLinux() ? "idle" : "unsupported";
            sending = new("idle", null);
            ClearStaging();
        }
    }

    internal sealed record PendingRequest(string Id, string Sender, string Name, long Size, string Pin);
    internal sealed record Decision(string Id, bool Accept);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var executable = OperatingSystem.IsWindows() ? "OpenDrop.QuickShare.exe" :
            OperatingSystem.IsLinux() ? "OpenDrop.QuickShare" : null;
        if (executable is null)
        {
            status = "Quick Share wird auf diesem Betriebssystem nicht unterstützt.";
            return;
        }
        var helper = Path.Combine(AppContext.BaseDirectory, "quickshare", executable);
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
                var visible = IsActive;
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
                        Forget(receiver);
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
                            or InvalidOperationException)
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
        info.ArgumentList.Add(wirelessAddress.ToString());
        info.ArgumentList.Add(inbox);
        info.ArgumentList.Add("OpenDrop " + Environment.MachineName);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Quick Share did not start.");
        lock (requestLock) currentProcess = process;
        process.OutputDataReceived += (_, args) => OnOutput(process, args.Data);
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is { Length: > 0 } text) logger.LogInformation("Quick Share: {Message}", text);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private async Task StopAsync(Process receiver)
    {
        Forget(receiver);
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
