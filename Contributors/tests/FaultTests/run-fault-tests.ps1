# Builds and runs the SABT fault/soak tests against the Release plugin build.
# Reads SimHub DLLs from the SimHub folder (read-only); everything is written to .\bin under this folder.
#   powershell -ExecutionPolicy Bypass -File run-fault-tests.ps1 [-SoakSeconds 60]
param(
    [double]$SoakSeconds = 60,
    [string]$Filter = "",
    [string]$SimHub = $(if ($env:SIMHUB_INSTALL_PATH) { $env:SIMHUB_INSTALL_PATH } else { 'C:\Program Files (x86)\SimHub' })
)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$plugin = Resolve-Path (Join-Path $here '..\..\..\Sources\Plugin\bin\Release\User.ActiveBeltTensioner.dll')
$out = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

$csc = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio', 'C:\Program Files (x86)\Microsoft Visual Studio' -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match 'Roslyn\\csc\.exe$' } | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) { throw 'Roslyn csc.exe not found (install Visual Studio or the Build Tools)' }

$ref = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
$simhubRefs = 'SimHub.Logging.dll', 'SimHub.Plugins.dll', 'GameReaderCommon.dll', 'WoteverCommon.dll', 'WoteverLocalization.dll', 'log4net.dll', 'Newtonsoft.Json.dll', 'OxyPlot.dll', 'OxyPlot.Wpf.dll', 'MahApps.Metro.dll'
foreach ($dll in $simhubRefs) { Copy-Item (Join-Path $SimHub $dll) $out -Force }
Copy-Item $plugin $out -Force

$refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Management.dll', 'System.Xaml.dll', 'WindowsBase.dll', 'PresentationCore.dll', 'PresentationFramework.dll', 'Facades\netstandard.dll') |
    ForEach-Object { '/reference:' + (Join-Path $ref $_) }
$refs += @('log4net.dll', 'SimHub.Logging.dll', 'User.ActiveBeltTensioner.dll', 'Newtonsoft.Json.dll') | ForEach-Object { '/reference:' + (Join-Path $out $_) }

& $csc /nologo /noconfig /nostdlib+ /target:exe /platform:anycpu /langversion:latest /out:"$out\SABT.FaultTests.exe" @refs "$here\Program.cs" "$here\SimulatedBus.cs"
if ($LASTEXITCODE -ne 0) { throw "test build failed ($LASTEXITCODE)" }

if ($Filter) { & "$out\SABT.FaultTests.exe" $SoakSeconds $Filter } else { & "$out\SABT.FaultTests.exe" $SoakSeconds }
exit $LASTEXITCODE
