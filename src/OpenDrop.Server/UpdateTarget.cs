using System.Runtime.InteropServices;

internal sealed record UpdateTarget(string Platform, string Architecture, string Rid, string AssetName)
{
    public string Label => $"{Platform} {Architecture}";

    public static UpdateTarget? Current => Detect(
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "",
        RuntimeInformation.ProcessArchitecture);

    internal static UpdateTarget? Detect(string platform, System.Runtime.InteropServices.Architecture architecture)
    {
        var arch = architecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => "x64",
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            _ => null
        };
        if (arch is null) return null;
        return platform switch
        {
            "Windows" => new(platform, arch, $"win-{arch}", $"OpenDrop-Windows-win-{arch}.zip"),
            "Linux" => new(platform, arch, $"linux-{arch}", $"OpenDrop-Linux-linux-{arch}.tar.gz"),
            _ => null
        };
    }
}
