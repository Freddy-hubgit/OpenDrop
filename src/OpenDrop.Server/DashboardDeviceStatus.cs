using System.ComponentModel;
using System.Globalization;

internal sealed record DashboardDeviceStatus(string Name, string? Ssid, int? Channel)
{
    internal static async Task<DashboardDeviceStatus> ReadAsync(CancellationToken token)
    {
        var name = Environment.MachineName;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                // Inspect the cached access-point list only: never rescan or change the connection.
                var result = await OwlyProcess.RunAsync("nmcli",
                    ["--wait", "3", "--terse", "--escape", "yes", "--fields", "IN-USE,SSID,CHAN",
                        "device", "wifi", "list", "--rescan", "no"], TimeSpan.FromSeconds(4), token);
                if (result.Code == 0)
                {
                    var active = result.Output.Select(AirDropWifi.Fields)
                        .Where(f => f.Length == 3 && f[0] == "*").ToArray();
                    if (active.Length == 1)
                        return new(name, string.IsNullOrEmpty(active[0][1]) ? null : active[0][1],
                            int.TryParse(active[0][2], NumberStyles.None, CultureInfo.InvariantCulture, out var channel)
                                && channel > 0 ? channel : null);
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                var connected = NativeWifi.Read().Where(item => item.State == 1).ToArray();
                if (connected.Length == 1)
                    return new(name, connected[0].Ssid,
                        connected[0].Channel is uint channel && channel is > 0 and <= 233 ? (int)channel : null);
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or TimeoutException
            or IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Wi-Fi permission, disconnected interface or missing utility; do not guess the values.
        }
        return new(name, null, null);
    }
}
