using System.ComponentModel;

internal sealed record LinuxAirDropDiagnosis(string Platform, string State, string Message,
    bool Installed, bool LegacyAvailable, bool AwdlActive, string[] Adapters,
    string[] Capabilities, string[] Notes)
{
    internal static async Task<LinuxAirDropDiagnosis> ReadAsync(CancellationToken token)
    {
        var adapters = new List<string>();
        var capabilities = new List<string>();
        var notes = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateDirectories("/sys/class/net"))
            {
                if (!Directory.Exists(Path.Combine(path, "wireless")) && !Directory.Exists(Path.Combine(path, "phy80211"))) continue;
                string? driver = null;
                try { driver = new DirectoryInfo(Path.Combine(path, "device/driver")).ResolveLinkTarget(true)?.Name; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                adapters.Add(Path.GetFileName(path) + (driver is null ? "" : " · " + driver));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { notes.Add("WLAN-Schnittstellen konnten nicht gelesen werden."); }

        var executable = OwlyProcess.Find();
        var active = Directory.Exists("/sys/class/net/awdl0");
        var legacy = executable is not null && Path.GetFileName(executable) == "owly-ios10";
        if (executable is null)
            return new("Linux", "unavailable", "Owly ist nicht installiert.", false, false, active,
                adapters.ToArray(), [], ["Installiere Owly und dessen Funkdienst owlyd."]);
        try
        {
            // doctor queries the driver's reported capabilities; it does not acquire the radio.
            var result = await OwlyProcess.RunAsync(executable, ["doctor"], TimeSpan.FromSeconds(8), token);
            capabilities.AddRange(result.Output.Where(line => line.Length > 0));
            notes.AddRange(result.Errors);
            var ready = result.Code == 0 && result.Output.Any(line => line.Trim() == "ready");
            return new("Linux", ready ? "ready" : "unverified",
                ready ? "Owly meldet die WLAN-Karte als einsatzbereit. Eine Übertragung muss separat getestet werden."
                    : "Owly meldet Einschränkungen. Prüfe die Angaben zur WLAN-Karte und zu den Kanälen.",
                true, legacy, active, adapters.ToArray(), capabilities.ToArray(), notes.ToArray());
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or TimeoutException)
        {
            notes.Add(error.Message);
            return new("Linux", "unverified", "Die Owly-Diagnose konnte nicht abgeschlossen werden.",
                true, legacy, active, adapters.ToArray(), capabilities.ToArray(), notes.ToArray());
        }
    }
}
