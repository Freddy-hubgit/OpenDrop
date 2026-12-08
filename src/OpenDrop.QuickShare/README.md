# OpenDrop Quick Share für Windows

Der Empfänger basiert auf dem Protokollkern von Dhiva Labs NearShare, Commit
64de0e2b9feced2cd936279a08913e2e2fb05c75. Die Lizenz und die Hinweise zu den
Protobuf-Dateien liegen bei. Die Windows-Anpassungen betreffen Dateinamen,
den binären und exklusiven Dateizugriff und die gewählte WLAN-Schnittstelle.

Das Testbuild empfängt einzelne Dateien bis 100 MiB über das lokale Netzwerk.
OpenDrop startet den mitgelieferten Empfänger nur bei aktiver allgemeiner
WLAN-Sichtbarkeit. Der Empfänger sendet seine mDNS-Ankündigung direkt über die gewählte WLAN-Schnittstelle. Windows-Bluetooth-Ankündigungen
sind in diesem Build noch nicht implementiert. Die Bestätigung erfolgt über
einen Windows-Dialog mit dem Quick-Share-Code. Vollständig empfangene Dateien
landen im eingerichteten OpenDrop-Empfangsordner.

Zum Bauen Python und die Bibliotheken zeroconf, cryptography, grpcio-tools und
PyInstaller verwenden. Die Build-Abhängigkeiten können mit pip in einen separaten
Ordner installiert werden. Diesen Ordner mit -Dependencies an Build-Receiver.ps1
übergeben. Den Inhalt von dist/OpenDrop.QuickShare anschließend in den
Unterordner quickshare der publizierten Windows-App kopieren.
