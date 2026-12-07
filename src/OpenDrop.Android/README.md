# OpenDrop für Android

Die Android-App sendet eine ausgewählte Datei an die laufende Windows-App. Verbinde beide Geräte mit demselben WLAN, aktiviere auf dem PC **Im WLAN sichtbar** und füge auf dem Handy die **Windows-Einladung** ein. Bei korrekt konfiguriertem HTTPS kann auch der normale HTTPS-Einladungslink verwendet werden.

Der Client verwendet den bestehenden Upload-Endpunkt. Bei einer Windows-Einladung prüft er das empfangene TLS-Zertifikat gegen den SHA-256-Fingerabdruck im Einladungslink. Verwende einen Link, den du direkt vom empfangenden PC erhalten hast.

## Test-APK bauen

Android SDK Platform 35, Android Build Tools 35.0.0 und ein JDK mit `java`, `javac`, `jar` und `keytool` im PATH werden benötigt. Gib für `SdkDirectory` den Ordner an, der die entpackte Plattform und die Build Tools enthält.

```powershell
.\src\OpenDrop.Android\Build-Apk.ps1 -SdkDirectory 'C:\Pfad\zum\Android-SDK' -OutputDirectory '.\artifacts\OpenDrop-Android'
```

Der Build erzeugt eine lokal signierte Test-APK für Android 8 oder neuer. Bewahre den lokalen Testschlüssel außerhalb des Repositories auf, wenn du später weitere APKs über diese APK installieren willst.
