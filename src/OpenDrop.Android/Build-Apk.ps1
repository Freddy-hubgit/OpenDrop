param(
    [Parameter(Mandatory)][string]$SdkDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$tools = Split-Path (Get-ChildItem -LiteralPath $SdkDirectory -Recurse -Filter aapt2.exe |
    Select-Object -First 1 -ExpandProperty FullName)
$platform = Get-ChildItem -LiteralPath $SdkDirectory -Recurse -Filter android.jar |
    Select-Object -First 1 -ExpandProperty FullName
if (!$tools -or !$platform) { throw 'Android platform and build tools required.' }

function Invoke-BuildTool($Executable, $Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable exited with $LASTEXITCODE" }
}

$output = (New-Item -ItemType Directory -Force $OutputDirectory).FullName
$work = (New-Item -ItemType Directory -Force (Join-Path $output 'build')).FullName
$classes = (New-Item -ItemType Directory -Force (Join-Path $work 'classes')).FullName
$jar = Join-Path $work 'classes.jar'
$unsigned = Join-Path $work 'unsigned.apk'
$aligned = Join-Path $work 'aligned.apk'
$apk = Join-Path $output 'OpenDrop-Android-0.1.0.apk'
$key = Join-Path $output 'opendrop-test-signing.p12'

Invoke-BuildTool javac @('--release', '8', '-encoding', 'UTF-8', '-classpath', $platform,
    '-d', $classes, (Join-Path $PSScriptRoot 'MainActivity.java'))
Invoke-BuildTool jar @('cf', $jar, '-C', $classes, '.')
Invoke-BuildTool (Join-Path $tools 'd8.bat') @('--min-api', '26', '--lib', $platform, '--output', $work, $jar)
Invoke-BuildTool (Join-Path $tools 'aapt2.exe') @('link', '-I', $platform,
    '--manifest', (Join-Path $PSScriptRoot 'AndroidManifest.xml'),
    '--version-code', '1', '--version-name', '0.1.0', '-o', $unsigned)
Invoke-BuildTool jar @('uf', $unsigned, '-C', $work, 'classes.dex')
Invoke-BuildTool (Join-Path $tools 'zipalign.exe') @('-f', '4', $unsigned, $aligned)

if (!(Test-Path -LiteralPath $key)) {
    Invoke-BuildTool keytool @('-genkeypair', '-keystore', $key, '-storetype', 'PKCS12',
        '-storepass', 'android', '-alias', 'opendrop-test', '-keyalg', 'RSA', '-keysize', '2048',
        '-validity', '3650', '-dname', 'CN=OpenDrop Local Test')
}
Invoke-BuildTool (Join-Path $tools 'apksigner.bat') @('sign', '--ks', $key, '--ks-pass', 'pass:android',
    '--ks-key-alias', 'opendrop-test', '--out', $apk, $aligned)
Invoke-BuildTool (Join-Path $tools 'apksigner.bat') @('verify', '--verbose', $apk)
Invoke-BuildTool (Join-Path $tools 'aapt2.exe') @('dump', 'badging', $apk)
