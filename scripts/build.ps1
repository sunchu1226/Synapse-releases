[CmdletBinding()]
param([string]$DotNet = 'dotnet')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dist = Join-Path $root 'dist'
$publish = Join-Path $dist 'win-x64'
$exe = Join-Path $publish 'Synapse.Windows.exe'
$project = Join-Path $root 'src/Synapse.Windows.csproj'
[xml]$manifest = Get-Content -LiteralPath $project -Raw
$version = $manifest.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package version.' }
$archive = Join-Path $dist "Synapse-Windows-$version-win-x64.zip"
$report = Join-Path $dist 'smoke.txt'

& $DotNet publish $project -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $publish

$argsForApp = '--self-test "' + $report + '"'
$process = Start-Process -FilePath $exe -ArgumentList $argsForApp -WindowStyle Hidden -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "Self-test failed. See $report" }

# Archive the publish directory itself so extracting the ZIP preserves runtime DLLs.
Compress-Archive -LiteralPath $publish -DestinationPath $archive -Force
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $archive).Hash.ToLowerInvariant()
"$hash  $(Split-Path -Leaf $archive)" | Set-Content -Encoding ascii -LiteralPath (Join-Path $dist 'SHA256SUMS.txt')
Get-Item -LiteralPath $archive
