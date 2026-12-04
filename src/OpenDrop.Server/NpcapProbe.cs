using System.Runtime.InteropServices;
using System.Text;

internal sealed record NpcapAdapter(Guid Id, int? MonitorQuery, string? Error,
    string? LinkType, string? LinkTypeError);
internal sealed record NpcapResult(string? Version, NpcapAdapter[] Adapters, string? Error);

internal static class NpcapProbe
{
    public static NpcapResult Read(WlanInterface[] interfaces)
    {
        var path = Path.Combine(Environment.SystemDirectory, "Npcap", "wpcap.dll");
        if (!File.Exists(path)) return new(null, [], "Npcap wurde im Windows-Systemordner nicht gefunden.");
        var module = LoadLibraryEx(path, IntPtr.Zero, 0x1100); // DLL directory and default system search locations.
        if (module == IntPtr.Zero) return new(null, [], $"Npcap konnte nicht geladen werden: Windows-Fehler {Marshal.GetLastWin32Error()}.");

        try
        {
            T Export<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
            var version = Text(Export<VersionFunction>("pcap_lib_version")());
            var find = Export<FindDevices>("pcap_findalldevs");
            var free = Export<FreeDevices>("pcap_freealldevs");
            var create = Export<CreateHandle>("pcap_create");
            var canSet = Export<HandleInt>("pcap_can_set_rfmon");
            var activate = Export<HandleInt>("pcap_activate");
            var dataLink = Export<HandleInt>("pcap_datalink");
            var errorText = Export<HandleString>("pcap_geterr");
            var close = Export<FreeDevices>("pcap_close");
            var error = new byte[256];
            if (find(out var list, error) != 0) return new(version, [], Decode(error));
            try
            {
                const string prefix = @"\Device\NPF_";
                var wlan = interfaces.Select(item => item.Id).ToHashSet();
                var result = new List<NpcapAdapter>();
                for (var node = list; node != IntPtr.Zero && wlan.Count > 0; node = Marshal.ReadIntPtr(node))
                {
                    var name = Text(Marshal.ReadIntPtr(node, IntPtr.Size));
                    if (name is null || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !Guid.TryParse(name.AsSpan(prefix.Length), out var id) || !wlan.Remove(id)) continue;

                    Array.Clear(error);
                    var handle = create(name, error);
                    if (handle == IntPtr.Zero)
                    {
                        result.Add(new(id, null, Decode(error), null, null));
                        continue;
                    }
                    try
                    {
                        var status = canSet(handle);
                        var monitorError = status < 0 ? Text(errorText(handle)) : null;
                        // Open in the current mode to query the link type without reading packets.
                        var opened = activate(handle);
                        var link = opened < 0 ? opened : dataLink(handle);
                        var linkName = link switch
                        {
                            1 => "Ethernet (DLT 1)",
                            105 => "802.11 (DLT 105)",
                            127 => "802.11 mit Radiotap (DLT 127)",
                            >= 0 => $"DLT {link}",
                            _ => null
                        };
                        result.Add(new(id, status, monitorError, linkName,
                            link < 0 ? Text(errorText(handle)) ?? $"Npcap-Fehler {link}" : null));
                    }
                    finally { close(handle); }
                }
                return new(version, result.ToArray(), null);
            }
            finally { if (list != IntPtr.Zero) free(list); }
        }
        catch (EntryPointNotFoundException) { return new(null, [], "Das installierte Npcap stellt die benötigten Diagnosefunktionen nicht bereit."); }
        finally { NativeLibrary.Free(module); }
    }

    private static string? Text(IntPtr value) => Marshal.PtrToStringAnsi(value);
    private static string Decode(byte[] value)
    {
        var end = Array.IndexOf(value, (byte)0);
        return Encoding.UTF8.GetString(value.AsSpan(0, end < 0 ? value.Length : end));
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr VersionFunction();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FindDevices(out IntPtr list, [Out] byte[] error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeDevices(IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateHandle([MarshalAs(UnmanagedType.LPStr)] string name, [Out] byte[] error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleInt(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr HandleString(IntPtr handle);
}
