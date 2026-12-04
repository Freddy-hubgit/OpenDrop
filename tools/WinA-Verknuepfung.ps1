param([switch]$Remove)

$ErrorActionPreference = 'Stop'
$protocol = 'Software\Classes\opendrop-quick'
$app = Join-Path $PSScriptRoot 'OpenDrop.Windows.exe'
$command = '"{0}" --quick-visibility "%1"' -f $app
$registry = [Microsoft.Win32.Registry]::CurrentUser
$existing = $registry.OpenSubKey($protocol + '\shell\open\command')
try {
    $registeredCommand = if ($existing) { $existing.GetValue('') }
} finally {
    if ($existing) { $existing.Dispose() }
}

if ($Remove) {
    if ($registeredCommand -ne $command) {
        throw 'Dieses Paket hat keine eigene Win+A-Verknüpfung registriert.'
    }
    $registry.DeleteSubKeyTree($protocol)
    Write-Host 'OpenDrop-Win+A-Verknüpfung entfernt.'
    return
}

if (!(Test-Path -LiteralPath $app -PathType Leaf)) { throw "OpenDrop.Windows.exe fehlt neben diesem Skript." }
if ($registeredCommand -and $registeredCommand -ne $command) {
    throw 'Eine andere OpenDrop-Installation ist bereits registriert. Entferne zuerst deren Verknüpfung.'
}
$key = $registry.CreateSubKey($protocol)
try {
    $key.SetValue('', 'URL: OpenDrop-Sichtbarkeit')
    $key.SetValue('URL Protocol', '')
    $handler = $key.CreateSubKey('shell\open\command')
    try { $handler.SetValue('', $command) } finally { $handler.Dispose() }
} finally {
    $key.Dispose()
}
Write-Host 'OpenDrop-Win+A-Verknüpfung für dieses Windows-Konto eingerichtet.'
