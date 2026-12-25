# OpenDrop 1.7.9 – Linux and Windows

The same owner UI displays the server's version, OS and CPU architecture.
The Windows desktop updater still downloads and checks Windows ZIP packages.
Linux checks the exact Linux tar.gz asset in the shared release manifest, but
does not run an automatic installer.

## Linux (x64)

With the existing Python/Qt desktop launcher and .NET 10 SDK, build from
the repository root:

```bash
source ~/.local/share/opendrop/quickshare-build-venv/bin/activate
bash src/OpenDrop.QuickShare/Build-Receiver.sh "$HOME/.cache/opendrop/quickshare-build"
dotnet publish src/OpenDrop.Server -c Release --self-contained false -o "$HOME/.local/share/opendrop/dev-server"
mkdir -p "$HOME/.local/share/opendrop/dev-server/quickshare"
cp -a "$HOME/.cache/opendrop/quickshare-build/dist/OpenDrop.QuickShare/." "$HOME/.local/share/opendrop/dev-server/quickshare/"
dotnet "$HOME/.local/share/opendrop/dev-server/OpenDrop.Server.dll" --update-target
```

Close the existing desktop app before replacing its server files. Start it with
its existing desktop launcher afterward. Alternatively, start the published
server directly and open http://127.0.0.1:5180/owner locally.

If the launcher explicitly passes `--OpenDrop:Inbox=...`, the folder setting
is locked by design. Omit that argument to use the saved preference or default
Downloads/OpenDrop folder. A change to this preference takes effect on restart.

Enable "Im WLAN sichtbar" and Quick Share in the nearby devices view. Send and
receive use the existing Quick Share Wi-Fi protocol implementation and its PIN
and confirmation flow. The browser file picker accepts up to 100 MiB per file.
Actual Android/Windows interoperability should be tested on a real device.

Linux does not support Windows taskbar and Win+A integrations. Existing native
Windows HTTPS certificate settings are not exposed in the Linux UI. Linux
AirDrop/Owly integration is not included in this Quick Share update.

## Release packaging

An update branch builds Windows x64/arm64 ZIPs and a Linux x64 tar.gz without
publishing a release. The workflow publishes a common SHA-256 manifest and
three platform-specific packages only for a matching numeric version tag
after both platform builds succeed. The Windows ZIP and Linux tar.gz are
not interchangeable.
