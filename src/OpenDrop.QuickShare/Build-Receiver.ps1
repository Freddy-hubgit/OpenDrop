param(
    [Parameter(Mandatory)][string]$Dependencies,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$env:PYTHONPATH = (Resolve-Path -LiteralPath $Dependencies).Path
$out = (New-Item -ItemType Directory -Force $OutputDirectory).FullName
$stage = (New-Item -ItemType Directory -Force (Join-Path $out 'source')).FullName
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'receiver.py'),(Join-Path $PSScriptRoot 'wifi_mdns.py'),(Join-Path $PSScriptRoot 'LICENSE-NearShare'),(Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES') -Destination $stage
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'nearshare') -Destination $stage -Recurse -Force
$protos = Join-Path $PSScriptRoot 'protos'
$generated = Join-Path $stage 'nearshare/proto'
$schemaFiles = @(Get-ChildItem -LiteralPath $protos -Filter '*.proto' | ForEach-Object FullName)
python -m grpc_tools.protoc "-I$protos" "--python_out=$generated" @schemaFiles
if ($LASTEXITCODE) { exit $LASTEXITCODE }
Get-ChildItem -LiteralPath $generated -Filter '*_pb2.py' | ForEach-Object {
    $source = [IO.File]::ReadAllText($_.FullName)
    $source = $source -replace '(?m)^import ([a-z_]+_pb2) as ', 'from . import $1 as '
    [IO.File]::WriteAllText($_.FullName, $source)
}
python (Join-Path $stage 'receiver.py') --self-test
if ($LASTEXITCODE) { exit $LASTEXITCODE }
python -m PyInstaller --noconfirm --clean --onedir --name OpenDrop.QuickShare --paths $env:PYTHONPATH `
    --distpath (Join-Path $out 'dist') --workpath (Join-Path $out 'work') --specpath $out `
    --version-file (Join-Path $PSScriptRoot 'WindowsVersionInfo.txt') --collect-submodules zeroconf --add-data "$(Join-Path $stage 'LICENSE-NearShare'):." `
    --add-data "$(Join-Path $stage 'THIRD-PARTY-NOTICES'):." (Join-Path $stage 'receiver.py')
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& (Join-Path $out 'dist/OpenDrop.QuickShare/OpenDrop.QuickShare.exe') --self-test
if ($LASTEXITCODE) { exit $LASTEXITCODE }
