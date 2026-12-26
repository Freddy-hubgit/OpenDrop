using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

internal sealed record AirDropStatus(string State, string Message, string[] Adapters,
    WlanInterface[] Interfaces, string[] Capabilities, NpcapResult Npcap, string[] Notes)
{
    public static async Task<AirDropStatus> ReadAsync(CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows())
            return new("unavailable", "Die WLAN-Diagnose benötigt Windows.", [], [], [], new(null, [], "Nicht verfügbar."), []);

        var notes = new List<string>();
        WlanInterface[] interfaces = [];
        try { interfaces = NativeWifi.Read(); }
        catch (Win32Exception error) { notes.Add($"Native Wi-Fi: Windows-Fehler {error.NativeErrorCode}."); }

        var capabilitiesTask = ReadNetshAsync("wirelesscapabilities", cancellation);
        var driversTask = ReadNetshAsync("drivers", cancellation);
        await Task.WhenAll(capabilitiesTask, driversTask);
        var capabilities = (await capabilitiesTask).Where(line => Regex.IsMatch(line,
            @"^(?:Schnittstellenname|Interface name|WDI-Version|WDI Version|WiFiCx|Netzwerküberwachungsmodus|Network Monitor|Promiskuitiver Modus|Promiscuous Mode|Aktionsrahmen|Action Frames?|Wi-Fi Direct|.*gleichzeitig unterstützten Kanäle|.*simultan.*channels|.*concurrent.*channel)", RegexOptions.IgnoreCase)).ToArray();
        var drivers = (await driversTask).Where(line => Regex.IsMatch(line,
            @"^(?:Schnittstellenname|Interface name|Treiber|Driver|Version|INF-Datei|INF file)\s*:", RegexOptions.IgnoreCase));
        if (capabilities.Length == 0) notes.Add("netsh hat keine auswertbaren WLAN-Fähigkeiten gemeldet.");
        capabilities = [.. capabilities, .. drivers];
        var npcap = NpcapProbe.Read(interfaces);
        var monitorDenied = capabilities.Any(line => Regex.IsMatch(line,
            @"^(?:Netzwerküberwachungsmodus|Network Monitor)[^:]*:\s*(?:Nicht unterstützt|Not supported)", RegexOptions.IgnoreCase));
        // A system-wide capability line is conclusive here only when there is one WLAN interface.
        var unsupported = interfaces.Length == 1 && (monitorDenied ||
            npcap.Adapters.Any(adapter => adapter.MonitorQuery == 0));
        return new(unsupported ? "monitor-unavailable" : "unverified",
            unsupported ? "Der Adapter meldet keinen Monitor-Modus. Ein AWDL-Funkzugang ist nicht nachgewiesen."
                : "Ein AWDL-Funkzugang ist nicht nachgewiesen. Die Diagnose prüft gemeldete Fähigkeiten.",
            interfaces.Select(item => item.Description).ToArray(), interfaces, capabilities, npcap, notes.ToArray());
    }

    private static async Task<string[]> ReadNetshAsync(string query, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var process = new Process
            {
                StartInfo = new(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                }
            };
            foreach (var argument in new[] { "wlan", "show", query }) process.StartInfo.ArgumentList.Add(argument);
            if (!process.Start()) return [];
            try
            {
                using var buffer = new MemoryStream();
                var legacyEncoding = process.StandardOutput.CurrentEncoding;
                var output = process.StandardOutput.BaseStream.CopyToAsync(buffer, limit.Token);
                var errors = process.StandardError.ReadToEndAsync(limit.Token);
                await process.WaitForExitAsync(limit.Token);
                await errors;
                await output;
                if (process.ExitCode != 0) return [];
                var bytes = buffer.ToArray();
                string text;
                try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
                catch (DecoderFallbackException) { text = legacyEncoding.GetString(bytes); }
                return text.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            }
            finally
            {
                if (!process.HasExited)
                    try { process.Kill(); } catch (InvalidOperationException) { }
            }
        }
        catch (Win32Exception) { return []; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return []; }
    }
}

internal sealed record WlanInterface(Guid Id, string Description, int State, uint? OperationMode,
    uint? Channel, uint OperationModeError, uint ChannelError, string? Ssid = null);

internal static class NativeWifi
{
    internal static WlanInterface[] Read()
    {
        Check(WlanOpenHandle(2, IntPtr.Zero, out _, out var client));
        try
        {
            Check(WlanEnumInterfaces(client, IntPtr.Zero, out var list));
            try
            {
                var count = Marshal.ReadInt32(list);
                if (count is < 0 or > 256) throw new Win32Exception(13);
                var size = Marshal.SizeOf<InterfaceInfo>();
                var result = new WlanInterface[count];
                for (var index = 0; index < count; index++)
                {
                    var item = Marshal.PtrToStructure<InterfaceInfo>(IntPtr.Add(list, 8 + index * size));
                    var id = item.Id;
                    var mode = Query(client, ref id, 12, out var modeError);
                    var channel = Query(client, ref id, 8, out var channelError);
                    result[index] = new(id, item.Description, item.State, mode, channel, modeError, channelError,
                        item.State == 1 ? QuerySsid(client, ref id) : null);
                }
                return result;
            }
            finally { WlanFreeMemory(list); }
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
    }

    private static uint? Query(IntPtr client, ref Guid id, int opcode, out uint error)
    {
        error = WlanQueryInterface(client, ref id, opcode, IntPtr.Zero, out var length, out var data, out _);
        if (error != 0) return null;
        try
        {
            if (data != IntPtr.Zero && length == sizeof(uint))
                return unchecked((uint)Marshal.ReadInt32(data));
            error = 13;
            return null;
        }
        finally { if (data != IntPtr.Zero) WlanFreeMemory(data); }
    }

    // WLAN_CONNECTION_ATTRIBUTES: two DWORDs, a 256-WCHAR profile name,
    // then WLAN_ASSOCIATION_ATTRIBUTES beginning with DOT11_SSID.
    private static string? QuerySsid(IntPtr client, ref Guid id)
    {
        const int ssidOffset = 8 + 256 * 2;
        var error = WlanQueryInterface(client, ref id, 7, IntPtr.Zero, out var length, out var data, out _);
        if (error != 0) return null;
        try
        {
            if (data == IntPtr.Zero || length < ssidOffset + 36) return null;
            var count = Marshal.ReadInt32(data, ssidOffset);
            if (count is <= 0 or > 32) return null;
            var bytes = new byte[count];
            Marshal.Copy(IntPtr.Add(data, ssidOffset + 4), bytes, 0, count);
            return Encoding.UTF8.GetString(bytes);
        }
        finally { if (data != IntPtr.Zero) WlanFreeMemory(data); }
    }

    private static void Check(uint code)
    {
        if (code != 0) throw new Win32Exception(unchecked((int)code));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct InterfaceInfo
    {
        public Guid Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        public int State;
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr client);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr client, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr client, ref Guid id, int opcode, IntPtr reserved, out uint size, out IntPtr data, out int type);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);
}

