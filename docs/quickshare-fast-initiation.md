# Quick Share: Fast Initiation (1.8.0 preview)

Samsung interoperability testing on an S23 Ultra with BlueZ 5.85 showed that the
same mDNS endpoint can advertise a public name during a 45-second FE2C BLE
broadcast and hide it again afterwards. This feature asks for ordinary public
discovery. It does not derive account identifiers or reveal private names.

## Implementation
- Linux: use BlueZ's system D-Bus LEAdvertisingManager/LEAdvertisement interfaces;
  no sudo, pairing-agent changes, permanent Bluetooth settings or driver changes.
- The active nearby view starts one bounded 45-second search on entry when
  Quick Share and WLAN visibility are enabled. Refresh renews that window;
  leaving the view stops it. A background timeout also limits the radio lease.
- The normal mDNS browser continues and performs periodic queries while the
  pulse is active. Public-name flags and the existing PIN/transfer approval
  remain unchanged. No caching of newly received public names beyond the
  ordinary peer snapshot. Existing opt-in learned-name functionality is separate.
- On Windows or if BlueZ, authorization, Bluetooth or a free advertising
  instance is unavailable, the original WLAN discovery remains functional.
  Windows WinRT advertising experiments on the test laptop reported
  STARTED_WITHOUT_ALL_ADVERTISEMENT_DATA; no unreliable Windows advertising
  implementation is enabled in this preview.

## Build
The Linux Quick Share build virtual environment additionally needs
`python -m pip install dbus-next==0.2.3`. The update workflow pins this dependency
and packages it with the Linux helper. BlueZ must already be running on the
target machine; missing BlueZ is a nonfatal discovery fallback.

## Hardware acceptance test (not automated)
1. Use own devices and set Android Quick Share visibility to Everyone.
2. Keep the second Android device's share sheet closed. Enable OpenDrop WLAN
   visibility and Quick Share, navigate into nearby devices on Linux.
3. Check `GET http://127.0.0.1:5180/owner/quick-share` for
   `fastInitiation: "active"` and the public device name.
4. Refresh while active, leave the page, or wait 45 seconds. Confirm that
   advertising is released and app/network functionality remains intact,
   including with Bluetooth disabled or no free advertising instances.
5. Check file-transfer PIN and explicit approval in both directions. Check
   Windows continues using normal WLAN discovery and correct update packages.

The payload format is the public FE2C Fast Initiation protocol, based on the
Google Nearby discussion #2446 and the Bada protocol description. A manual 23-byte
broadcast was tried on the user's own Linux hardware. This implementation
constructs its corresponding session payload as follows:
`fc 12 8e 00 42`, nine zero bytes, one fresh salt and eight bytes of a SHA-256
hash of the local sender endpoint ID.

The application-generated payload and complete integration still need the hardware
acceptance test above; the manual experiment is not a test of this code.
