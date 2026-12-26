using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// Only used after an explicit user click. Never modifies the original profile,
// requests passwords, changes the regulatory domain, or runs as root.
internal sealed class AirDropWifi(string device, string original, string temporary)
{
    private bool activationAttempted, cloned;
    private static readonly Regex Mac = new(@"\A[0-9a-f]{2}(:[0-9a-f]{2}){5}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsChannelConflict(string? message) =>
        message?.Contains("AirDrop can only share channel", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<string[]> Nm(CancellationToken token, params string[] arguments)
    {
        var result = await OwlyProcess.RunAsync("nmcli", ["--wait", "20", "--terse", "--escape", "yes", .. arguments],
            TimeSpan.FromSeconds(25), token);
        if (result.Code != 0)
        {
            var detail = string.Join(" ", result.Errors).Trim();
            if (detail.Length > 600) detail = detail[..600] + " …";
            var step = string.Join(" ", arguments.Take(2));
            throw new InvalidOperationException($"NetworkManager ({step}, Exit-Code {result.Code}): " +
                (detail.Length == 0 ? "Keine weitere Fehlermeldung." : detail));
        }
        return result.Output;
    }

    // nmcli terse mode escapes ':' and '\'. Never split a BSSID or an SSID on escaped colons.
    internal static string[] Fields(string line)
    {
        var fields = new List<string>();
        var value = new StringBuilder();
        var escaped = false;
        foreach (var c in line)
        {
            if (escaped) { value.Append(c); escaped = false; }
            else if (c == '\\') escaped = true;
            else if (c == ':') { fields.Add(value.ToString()); value.Clear(); }
            else value.Append(c);
        }
        if (escaped) value.Append('\\');
        fields.Add(value.ToString());
        return fields.ToArray();
    }

    private sealed record AccessPoint(bool Active, string Ssid, string Bssid, int Channel, int Signal, string Security);
    private static async Task<AccessPoint[]> Scan(string device, bool rescan, CancellationToken token)
    {
        var result = await Nm(token, "--fields", "IN-USE,SSID,BSSID,CHAN,SIGNAL,SECURITY",
            "device", "wifi", "list", "ifname", device, "--rescan", rescan ? "yes" : "no");
        var points = new List<AccessPoint>();
        foreach (var line in result)
        {
            var f = Fields(line);
            if (f.Length == 6 && Mac.IsMatch(f[2]) &&
                int.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var channel) &&
                int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out var signal))
                points.Add(new(f[0] == "*", f[1], f[2], channel, signal, f[5]));
        }
        return points.ToArray();
    }

    private static async Task<string?> ActiveProfile(string device, CancellationToken token)
    {
        var rows = await Nm(token, "--fields", "UUID,DEVICE", "connection", "show", "--active");
        return rows.Select(Fields).Where(f => f.Length == 2 && f[1] == device && Guid.TryParse(f[0], out _))
            .Select(f => f[0]).FirstOrDefault();
    }

    internal static async Task<(AirDropWifi? lease, int channel)> PrepareAsync(string owly, CancellationToken token)
    {
        var doctor = await OwlyProcess.RunAsync(owly, ["doctor"], TimeSpan.FromSeconds(10), token);
        var station = doctor.Output.Select(line => Regex.Match(line, @"^station\s+([a-zA-Z0-9_.-]+)(?:\s|$)"))
            .FirstOrDefault(m => m.Success);
        var channels = doctor.Output.FirstOrDefault(l => l.StartsWith("channels ", StringComparison.Ordinal));
        var mode = doctor.Output.FirstOrDefault(l => l.StartsWith("mode ", StringComparison.Ordinal));
        if (station is null || channels is null || mode is null || !Regex.IsMatch(mode, @"^mode\s+shared\b"))
            throw new InvalidOperationException("Automatischer WLAN-Wechsel ist nur mit einem von Owly gemeldeten gemeinsam genutzten WLAN-Adapter möglich.");
        var allowed = Regex.Matches(channels, @"\b(6|44|149)\s+ok\b").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToHashSet();
        if (allowed.Count == 0) throw new InvalidOperationException("Owly meldet keinen geeigneten Funkkanal.");
        var device = station.Groups[1].Value;
        var points = await Scan(device, true, token);
        var current = points.SingleOrDefault(p => p.Active);
        if (current is null || string.IsNullOrEmpty(current.Ssid))
            throw new InvalidOperationException("Kein eindeutig verbundenes, sichtbares WLAN gefunden.");
        if (allowed.Contains(current.Channel)) return (null, current.Channel);
        if (string.IsNullOrWhiteSpace(current.Security) || current.Security == "--")
            throw new InvalidOperationException("Bei einem offenen WLAN ist ein automatischer Wechsel zu einem anderen Zugangspunkt nicht sicher möglich.");
        var candidate = points.Where(p => !p.Active && p.Ssid == current.Ssid && p.Security == current.Security &&
                allowed.Contains(p.Channel) && p.Signal >= 20)
            .OrderByDescending(p => p.Signal).ThenBy(p => p.Channel == 6).FirstOrDefault();
        if (candidate is null)
            throw new InvalidOperationException("Kein geeigneter Zugangspunkt deines aktuellen WLANs auf Kanal 6, 44 oder 149 gefunden. Der Router muss einen passenden Kanal anbieten.");
        var original = await ActiveProfile(device, token);
        if (original is null) throw new InvalidOperationException("Das ursprüngliche WLAN-Profil konnte nicht ermittelt werden.");
        token.ThrowIfCancellationRequested();
        var lease = new AirDropWifi(device, original, "OpenDrop-AirDrop-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Complete each modifying command even if the user pressed Stop:
            // interrupts must not leave an in-flight NetworkManager operation behind.
            await Nm(CancellationToken.None, "connection", "clone", "--temporary", "uuid", original, lease.temporaryName);
            lease.cloned = true;
            token.ThrowIfCancellationRequested();
            await Nm(CancellationToken.None, "connection", "modify", "--temporary", "id", lease.temporaryName,
                "connection.autoconnect", "no", "802-11-wireless.band", "", "802-11-wireless.channel", "", "802-11-wireless.bssid", candidate.Bssid);
            token.ThrowIfCancellationRequested();
            // The profile locks the BSSID, preventing immediate roaming back to the unsuitable channel.
            if (await ActiveProfile(device, token) != original)
                throw new InvalidOperationException("Die WLAN-Verbindung wurde zwischenzeitlich geändert. Kein automatischer Wechsel.");
            lease.activationAttempted = true;
            await Nm(CancellationToken.None, "connection", "up", "id", lease.temporaryName, "ifname", device, "ap", candidate.Bssid);
            token.ThrowIfCancellationRequested();
            var active = (await Scan(device, false, token)).SingleOrDefault(p => p.Active);
            if (active is null || !active.Bssid.Equals(candidate.Bssid, StringComparison.OrdinalIgnoreCase) || active.Channel != candidate.Channel)
                throw new InvalidOperationException("Der Zugangspunkt konnte nicht auf dem geeigneten Kanal gehalten werden.");
            return (lease, active.Channel);
        }
        catch (Exception error)
        {
            var restored = await lease.RestoreAsync();
            if (!restored) throw new InvalidOperationException("WLAN-Wechsel fehlgeschlagen; ursprüngliches WLAN konnte nicht automatisch wiederhergestellt werden. " + error.Message, error);
            throw;
        }
    }

    private string temporaryName => temporary;
    internal async Task<bool> RestoreAsync()
    {
        try
        {
            // Get the generated UUID via its unique name, not a user-provided identifier.
            var ids = await Nm(CancellationToken.None, "--get-values", "connection.uuid", "connection", "show", "id", temporary);
            var id = ids.SingleOrDefault();
            if (id is null || !Guid.TryParse(id, out _)) return false;
            var active = await ActiveProfile(device, CancellationToken.None);
            // Do not undo a manual switch to a different profile by the user.
            if (active == id || (active is null && activationAttempted))
            {
                await Nm(CancellationToken.None, "connection", "up", "uuid", original, "ifname", device);
                if (await ActiveProfile(device, CancellationToken.None) != original) return false;
            }
            await Nm(CancellationToken.None, "connection", "delete", "uuid", id);
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or System.ComponentModel.Win32Exception)
        { return !cloned && !activationAttempted; }
    }
}

