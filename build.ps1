$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $Csc)) {
    throw "csc.exe not found at $Csc"
}

$WinRtInterop = Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\System.Runtime.InteropServices.WindowsRuntime" -Filter "System.Runtime.InteropServices.WindowsRuntime.dll" -Recurse | Select-Object -First 1 -ExpandProperty FullName
$SysRuntime = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll"

$WinMdFoundation = Join-Path $env:WINDIR "System32\WinMetadata\Windows.Foundation.winmd"
$WinMdDevices = Join-Path $env:WINDIR "System32\WinMetadata\Windows.Devices.winmd"
$WinMdStorage = Join-Path $env:WINDIR "System32\WinMetadata\Windows.Storage.winmd"

foreach ($req in @($WinMdFoundation, $WinMdDevices, $WinMdStorage, $WinRtInterop)) {
    if (-not $req -or -not (Test-Path $req)) {
        throw "Required Windows Runtime metadata or interop assembly not found: $req"
    }
}

$OutExe = Join-Path $Root "MobKey.exe"
$IconPath = Join-Path $Root "companion\mobkey.ico"
if (-not (Test-Path $IconPath)) {
    throw "Required application icon not found: $IconPath"
}
$Sources = Get-ChildItem (Join-Path $Root "companion\*.cs") | ForEach-Object { $_.FullName }
$WebRoot = (Resolve-Path (Join-Path $Root "web")).Path
$WebFiles = Get-ChildItem $WebRoot -Recurse -File

$ArgsList = @(
    "/nologo",
    "/target:winexe",
    "/optimize+",
    "/warn:4",
    "/platform:anycpu",
    "/win32icon:$IconPath",
    "/out:$OutExe",
    "/resource:$IconPath,mobkey.ico",
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:$WinRtInterop",
    "/r:$WinMdFoundation",
    "/r:$WinMdDevices",
    "/r:$WinMdStorage"
)

if (Test-Path $SysRuntime) {
    $ArgsList += "/r:$SysRuntime"
}

foreach ($wf in $WebFiles) {
    $rel = $wf.FullName.Substring($WebRoot.Length).TrimStart('\', '/').Replace('\', '/')
    $ArgsList += "/resource:$($wf.FullName),web/$rel"
}

$ArgsList += $Sources

Write-Host "Building $OutExe (embedding $($WebFiles.Count) web assets) ..."
& $Csc @ArgsList
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}
Write-Host "Build succeeded: $OutExe"
