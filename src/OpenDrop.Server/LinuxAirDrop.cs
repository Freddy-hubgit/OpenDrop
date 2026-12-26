using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class LinuxAirDrop(string inbox, Inbox store, string configuration, ILogger<LinuxAirDrop> logger) : IHostedService
{
    private readonly object gate = new();
    private CancellationTokenSource? session;
    private Task? sessionTask, scanTask, sendTask;
    private Process? receiver;
    private string status = "Ausgeschaltet";
    private bool ready, pausedForUpdate, channelSwitchSuggested;
    internal bool IsActive { get { lock (gate) return session is not null; } }
    internal bool TryPauseForUpdate()
    {
        lock (gate)
        {
            if (session is not null) return false;
            pausedForUpdate = true;
            return true;
        }
    }
    internal void ResumeAfterUpdateAbort() { lock (gate) pausedForUpdate = false; }
    private Peer[] peers = [];
    private Request? request;
    private string[] offer = [];
    private string? sender;
    private string sendStatus = "";
    private string scanStatus = "";
    private long? sentBytes, totalBytes;
    private static readonly Regex Mac = new(@"^[0-9a-f]{2}(?::[0-9a-f]{2}){5}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record Peer(string Id, string Name, bool Confirmed);
    internal sealed record Request(string Id, string Sender, string[] Files, DateTimeOffset ExpiresAt);
    internal sealed record LegacyOptions(bool Enabled, string Pin);
    internal sealed record EnabledInput(bool Enabled, bool AutoChannel = false);
    internal sealed record Decision(string Id, bool Accept);

    internal LegacyOptions Legacy()
    {
        try
        {
            return JsonSerializer.Deserialize<LegacyOptions>(File.ReadAllText(configuration)) is { } data &&
                ValidPin(data.Pin) ? data : new(false, "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return new(false, ""); }
    }

    private static bool ValidPin(string? pin) => pin is not null &&
        (pin.Length == 0 || Regex.IsMatch(pin, @"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant));

    internal bool SaveLegacy(LegacyOptions data)
    {
        if (!ValidPin(data.Pin)) return false;
        lock (gate)
        {
            if (session is not null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
            var temp = configuration + $".{Guid.NewGuid():N}.part";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(data with { Pin = data.Pin.ToLowerInvariant() }));
                File.Move(temp, configuration, overwrite: true);
            }
            finally { File.Delete(temp); }
            return true;
        }
    }

    internal object Snapshot()
    {
        lock (gate)
        {
            var executable = OwlyProcess.Find();
            return new
            {
                available = executable is not null,
                legacyAvailable = executable is not null && Path.GetFileName(executable) == "owly-ios10",
                enabled = session is not null && !session.IsCancellationRequested,
                stopping = session?.IsCancellationRequested == true,
                ready, channelSwitchSuggested, status = executable is null ? "Owly ist nicht installiert." : status,
                scanning = scanTask is { IsCompleted: false }, sending = sendTask is { IsCompleted: false },
                scanStatus, sendStatus, sentBytes, totalBytes, peers,
                request = request is { } current && current.ExpiresAt > DateTimeOffset.UtcNow ? current : null
            };
        }
    }

    internal bool SetEnabled(bool enabled, bool autoChannel = false)
    {
        lock (gate)
        {
            if (!enabled)
            {
                if (session is not null)
                {
                    ready = false;
                    status = "AirDrop wird beendet …";
                    session.Cancel();
                }
                return true;
            }
            if (pausedForUpdate) return false;
            if (session is not null) return !session.IsCancellationRequested;
            var executable = OwlyProcess.Find();
            if (executable is null) return false;
            // Do not interfere with a radio session started in another terminal.
            if (Directory.Exists("/sys/class/net/awdl0"))
            {
                status = "AWDL ist bereits aktiv. Beende die andere Owly-Sitzung und versuche es erneut.";
                return false;
            }
            var owner = new CancellationTokenSource();
            session = owner;
            status = autoChannel ? "Suche nach einem geeigneten WLAN-Zugangspunkt …" : "Funkverbindung wird gestartet …";
            peers = [];
            scanStatus = sendStatus = "";
            sentBytes = totalBytes = null;
            sessionTask = Task.Run(() => RunSessionAsync(executable, owner, autoChannel));
            return true;
        }
    }

    private async Task RunSessionAsync(string executable, CancellationTokenSource owner, bool autoChannel)
    {
        Process? radio = null, receive = null;
        AirDropWifi? wifi = null;
        int? wifiChannel = null;
        var switchAttempted = autoChannel;
        using var radioStop = new CancellationTokenSource();
        Task<int>? radioTask = null, receiveTask = null;
        var radioReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? failure = null;
        string? radioError = null, receiveError = null;
        try
        {
            var options = Legacy();
            Directory.CreateDirectory(inbox);
            if (autoChannel)
            {
                var choice = await AirDropWifi.PrepareAsync(executable, owner.Token);
                wifi = choice.lease; wifiChannel = choice.channel;
                lock (gate) status = $"WLAN auf Kanal {wifiChannel}; AirDrop wird gestartet …";
            }
            while (true)
            {
                owner.Token.ThrowIfCancellationRequested();
                radioError = null;
                radio = OwlyProcess.Start(executable, ["radio", "up"], options);
                radioTask = OwlyProcess.ObserveAsync(radio, _ => { }, line =>
                {
                    if (line.StartsWith("awdl0 is up:", StringComparison.Ordinal)) radioReady.TrySetResult();
                    else if (line.StartsWith("owly:", StringComparison.Ordinal)) radioError = line;
                }, radioStop.Token);
                var first = await Task.WhenAny(radioReady.Task, radioTask).WaitAsync(TimeSpan.FromSeconds(25), owner.Token);
                if (first != radioTask) break;
                if (switchAttempted || !AirDropWifi.IsChannelConflict(radioError))
                    throw new InvalidOperationException(radioError ?? "Owly konnte die Funkverbindung nicht öffnen.");

                // Only retry a reported channel conflict, and only once per explicit activation.
                // The failed radio process has already exited before touching NetworkManager.
                radio.Dispose(); radio = null; radioTask = null;
                radioReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                switchAttempted = true;
                owner.Token.ThrowIfCancellationRequested();
                lock (gate) status = "WLAN-Kanal nicht geeignet · suche automatisch einen passenden Zugangspunkt …";
                var choice = await AirDropWifi.PrepareAsync(executable, owner.Token);
                wifi = choice.lease; wifiChannel = choice.channel;
                lock (gate) status = $"WLAN auf Kanal {wifiChannel}; AirDrop wird gestartet …";
            }
            owner.Token.ThrowIfCancellationRequested();

            receive = OwlyProcess.Start(executable, ["receive", "--name", Environment.MachineName, "--dir", inbox], options);
            lock (gate) receiver = receive;
            receiveTask = OwlyProcess.ObserveAsync(receive, RecordReceived, line =>
            {
                if (line.StartsWith("receiving as ", StringComparison.Ordinal)) receiveReady.TrySetResult();
                else if (line.StartsWith("owly:", StringComparison.Ordinal)) receiveError = line;
                OnReceiveLine(line);
            }, owner.Token);
            var started = await Task.WhenAny(receiveReady.Task, receiveTask, radioTask).WaitAsync(TimeSpan.FromSeconds(15), owner.Token);
            if (started != receiveReady.Task) throw new InvalidOperationException(receiveError ?? radioError ?? "AirDrop-Empfang konnte nicht gestartet werden.");
            lock (gate)
            {
                if (!owner.IsCancellationRequested)
                {
                    ready = true;
                    channelSwitchSuggested = false;
                    status = wifiChannel is null ? "Sichtbar · Empfang bereit" : $"Sichtbar · Empfang bereit · WLAN-Kanal {wifiChannel}";
                    // Start exactly one search once the radio and receiver are both ready.
                    scanStatus = "Suche nach AirDrop-Geräten …";
                    peers = [];
                    scanTask = Task.Run(() => ScanAsync(executable, owner.Token));
                }
            }
            await Task.WhenAny(radioTask, receiveTask);
            if (!owner.IsCancellationRequested) failure = receiveError ?? radioError ?? "AirDrop-Verbindung wurde beendet.";
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or TimeoutException)
        {
            failure = error.Message;
            logger.LogWarning("Owly session: {Message}", failure);
        }
        finally
        {
            // Stop the receiver and any send/scan work before returning the radio.
            Task? scan, send;
            lock (gate)
            {
                ready = false;
                request = null;
                owner.Cancel();
                scan = scanTask; send = sendTask;
            }
            foreach (var task in new Task?[] { scan, send, receiveTask })
            {
                if (task is null) continue;
                try { await task; }
                catch (Exception error) { logger.LogDebug(error, "Owly cleanup"); }
            }
            radioStop.Cancel();
            if (radioTask is not null)
                try { await radioTask; }
                catch (Exception error) { logger.LogDebug(error, "Owly radio cleanup"); }
            radio?.Dispose(); receive?.Dispose();
            if (wifi is not null)
            {
                lock (gate) status = "Ursprüngliche WLAN-Verbindung wird wiederhergestellt …";
                if (!await wifi.RestoreAsync()) failure = (failure is null ? "" : failure + " ") +
                    "WLAN konnte nicht automatisch zurückgewechselt werden. Bitte wähle dein ursprüngliches WLAN.";
            }
            lock (gate)
            {
                channelSwitchSuggested = AirDropWifi.IsChannelConflict(failure) || (switchAttempted && failure is not null);
                receiver = null; session = null; peers = []; sender = null; offer = [];
                scanTask = sendTask = null;
                status = failure ?? "Ausgeschaltet";
                owner.Dispose();
            }
        }
    }

    private void OnReceiveLine(string line)
    {
        lock (gate)
        {
            if (line.EndsWith(" wants to send:", StringComparison.Ordinal))
            {
                sender = line[..^" wants to send:".Length].Trim();
                offer = [];
                request = null;
            }
            else if (sender is not null && line.StartsWith("  ", StringComparison.Ordinal) && offer.Length < 100)
                offer = [.. offer, line.Trim()];
            else if (line == "accept? [y/N] " && sender is not null)
            {
                request = new(Guid.NewGuid().ToString("N"), sender, offer,
                    DateTimeOffset.UtcNow.AddSeconds(12)); // Owly itself gives a maximum of 15 s.
            }
            else if (line == "timed out" || line.StartsWith("the request was withdrawn", StringComparison.Ordinal))
            { request = null; sender = null; offer = []; }
            else if (line.StartsWith("transfer failed:", StringComparison.Ordinal))
            { request = null; status = line; }
        }
    }

    internal bool Respond(Decision decision)
    {
        lock (gate)
        {
            if (!ready || receiver is null || request is not { } current ||
                current.Id != decision.Id || current.ExpiresAt <= DateTimeOffset.UtcNow) return false;
            try
            {
                receiver.StandardInput.WriteLine(decision.Accept ? "y" : "n");
                receiver.StandardInput.Flush();
                request = null;
                status = decision.Accept ? "Übertragung angenommen" : "Übertragung abgelehnt";
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException)
            { request = null; return false; }
        }
    }

    private void RecordReceived(string line)
    {
        // URLs printed by Owly are never opened; only recorded files in the chosen inbox.
        try
        {
            if (!Path.IsPathFullyQualified(line)) return;
            var path = Path.GetFullPath(line);
            if (Path.GetDirectoryName(path) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(inbox))) return;
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null) return;
            string? claimedSender;
            lock (gate) { claimedSender = sender; status = "Datei empfangen · weiter sichtbar"; request = null; }
            store.RecordAirDrop(file.Name, file.Length, claimedSender);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { logger.LogDebug(error, "Owly received path not recorded"); }
    }

    internal Task<AirDropCertificate.Candidate>? InspectCertificate(string id)
    {
        lock (gate)
        {
            if (!ready || session is null || scanTask is { IsCompleted: false } ||
                sendTask is { IsCompleted: false } || !Mac.IsMatch(id) ||
                !peers.Any(p => p.Id == id) || Path.GetFileName(OwlyProcess.Find()) != "owly-ios10")
                return null;
            var token = session.Token;
            var task = Task.Run(() => AirDropCertificate.ProbeAsync(id, token));
            scanTask = task;
            return task;
        }
    }

    internal bool Refresh()
    {
        lock (gate)
        {
            if (!ready || session is null || scanTask is { IsCompleted: false } || sendTask is { IsCompleted: false }) return false;
            var executable = OwlyProcess.Find();
            if (executable is null) return false;
            var token = session.Token;
            scanStatus = "Suche nach AirDrop-Geräten …";
            peers = [];
            scanTask = Task.Run(() => ScanAsync(executable, token));
            return true;
        }
    }

    private async Task ScanAsync(string executable, CancellationToken token)
    {
        try
        {
            var found = new Dictionary<string, Peer>(StringComparer.OrdinalIgnoreCase);
            var browse = await OwlyProcess.RunAsync(executable, ["browse", "--seconds", "12"], TimeSpan.FromSeconds(22), token, Legacy());
            foreach (var line in browse.Output)
            {
                // Owly prints: <service-id> "<name>" ([IPv6%interface]:port)
                var match = Regex.Match(line, @"^([a-zA-Z0-9:-]{1,80})\s+""(.+)""\s+\(\[?[^()]+\)$");
                if (!match.Success) continue;
                var id = match.Groups[1].Value;
                var name = match.Groups[2].Value;
                found[id] = new(id, name.Length > 120 ? name[..120] : name, true);
            }
            var raw = await OwlyProcess.RunAsync(executable, ["radio", "peers"], TimeSpan.FromSeconds(5), token);
            if (browse.Code != 0 && raw.Code != 0)
                throw new InvalidOperationException("Owly konnte keine Geräteliste abrufen.");
            foreach (var line in raw.Output)
            {
                var id = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (id is not null && Mac.IsMatch(id)) found.TryAdd(id, new(id, id, false));
            }
            lock (gate)
            {
                peers = found.Values.OrderByDescending(p => p.Confirmed).ThenBy(p => p.Name).ToArray();
                scanStatus = peers.Length == 0 ? "Keine Geräte gefunden. Öffne AirDrop auf dem entsperrten Apple-Gerät."
                    : $"{peers.Length} Geräte gefunden.";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or TimeoutException)
        { lock (gate) scanStatus = "Suche fehlgeschlagen: " + error.Message; }
    }

    internal bool CanSend(string id)
    {
        lock (gate) return ready && session is not null && scanTask is not { IsCompleted: false } &&
            sendTask is not { IsCompleted: false } && peers.Any(p => p.Id == id);
    }

    internal bool SendStaged(string id, string path, string staging)
    {
        lock (gate)
        {
            if (!CanSend(id)) return false;
            var executable = OwlyProcess.Find();
            if (executable is null) return false;
            var peer = peers.Single(p => p.Id == id);
            var token = session!.Token;
            sendStatus = "Verbindung zum Gerät wird hergestellt …";
            sentBytes = totalBytes = null;
            sendTask = Task.Run(() => SendAsync(executable, peer, path, staging, token));
            return true;
        }
    }

    private async Task SendAsync(string executable, Peer peer, string path, string staging, CancellationToken token)
    {
        try
        {
            var length = new FileInfo(path).Length;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var process = OwlyProcess.Start(executable, ["send", Mac.IsMatch(peer.Id) ? "--mac" : "--to",
                peer.Id, "--seconds", "90", "--", path], Legacy());
            var delivered = false;
            var code = await OwlyProcess.ObserveAsync(process, line =>
            {
                if (line == "delivered") delivered = true;
                else if (line == "declined") { lock (gate) sendStatus = "Übertragung abgelehnt."; }
            }, line =>
            {
                lock (gate)
                {
                    if (line == "accepted") sendStatus = "Übertragung angenommen …";
                    else if (line.StartsWith("sending to ", StringComparison.Ordinal)) sendStatus = "Warte auf Bestätigung am Apple-Gerät …";
                    else if (line.StartsWith("waiting for", StringComparison.Ordinal)) sendStatus = line;
                    else if (line.StartsWith("owly:", StringComparison.Ordinal)) sendStatus = line;
                    else
                    {
                        var progress = Regex.Match(line, @"^(\d+) / (\d+) bytes$");
                        if (progress.Success && long.TryParse(progress.Groups[1].Value, out var sent) &&
                            long.TryParse(progress.Groups[2].Value, out var total))
                        { sentBytes = sent; totalBytes = total; sendStatus = "Datei wird übertragen …"; }
                    }
                }
            }, timeout.Token);
            if (code == 0 && delivered && !timeout.IsCancellationRequested)
            {
                store.RecordOutgoing(Path.GetFileName(path), length, TransferMethod.AirDrop, peer.Name);
                lock (gate) sendStatus = "Datei gesendet.";
            }
            else lock (gate)
            {
                if (timeout.IsCancellationRequested) sendStatus = "Übertragung abgebrochen.";
                else if (code == 1) sendStatus = "Übertragung abgelehnt.";
                else sendStatus = "Übertragung fehlgeschlagen. " + sendStatus;
            }
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        { lock (gate) sendStatus = "Übertragung fehlgeschlagen: " + error.Message; }
        finally { QuickShareReceiver.DeleteStaging(staging); }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? task;
        lock (gate) { session?.Cancel(); task = sessionTask; }
        if (task is not null) await task;
    }
}
