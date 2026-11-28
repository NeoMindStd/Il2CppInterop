param(
    [Parameter(Mandatory)][string]$RuntimeDirectory,
    [Parameter(Mandatory)][string]$DependencyDirectory,
    [string]$BaselineRuntimeDirectory,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference='Stop'
$output=Join-Path $PSScriptRoot 'bin/Release/net10.0'
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs=& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if(!$vs){throw 'Visual Studio x64 C++ build tools are required'}
$vc=Get-ChildItem -LiteralPath (Join-Path $vs 'VC/Tools/MSVC') -Directory | Sort-Object {[version]$_.Name} -Descending | Select-Object -First 1
$compiler=Join-Path $vc.FullName 'bin/Hostx64/x64/cl.exe'
$linker=Join-Path $vc.FullName 'bin/Hostx64/x64/link.exe'
& $Dotnet build (Join-Path $PSScriptRoot 'FieldWriteBarrier.csproj') -c Release -m:1 --disable-build-servers -p:UseSharedCompilation=false -p:NuGetAudit=false
if($LASTEXITCODE -ne 0){throw 'Fixture build failed'}
foreach($variant in @('with','without')) {
    $dir=Join-Path $output $variant
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $flags=@('/nologo','/c','/O2','/W4','/WX','/GS-','/Zl',('/Fo'+(Join-Path $dir 'fixture.obj')),(Join-Path $PSScriptRoot 'fixture.c'))
    if($variant -eq 'with'){$flags+='/DHAS_BARRIER'}
    & $compiler @flags
    if($LASTEXITCODE -ne 0){throw 'Native fixture compilation failed'}
    & $linker /nologo /DLL /NOENTRY /NODEFAULTLIB /MACHINE:X64 /INCREMENTAL:NO (Join-Path $dir 'fixture.obj') ('/OUT:'+(Join-Path $dir 'GameAssembly.dll'))
    if($LASTEXITCODE -ne 0){throw 'Native fixture linking failed'}
}
function Invoke-Fixture([string]$Runtime,[string]$Variant,[bool]$ExpectFailure) {
    $info=[Diagnostics.ProcessStartInfo]::new()
    $info.FileName=$Dotnet
    foreach($arg in @((Join-Path $output 'FieldWriteBarrier.dll'),$Runtime,$DependencyDirectory,(Join-Path $output "$Variant/GameAssembly.dll"),[string]($Variant -eq 'with'))) {$info.ArgumentList.Add($arg)}
    $info.UseShellExecute=$false
    $info.CreateNoWindow=$true
    $info.RedirectStandardOutput=$true
    $info.RedirectStandardError=$true
    $process=[Diagnostics.Process]::Start($info)
    try {
        $stdout=$process.StandardOutput.ReadToEndAsync()
        $stderr=$process.StandardError.ReadToEndAsync()
        if(!$process.WaitForExit(30000)){$process.Kill($true);throw 'Fixture exceeded 30 seconds'}
        $message=$stdout.GetAwaiter().GetResult()+$stderr.GetAwaiter().GetResult()
        if($ExpectFailure) {
            if($process.ExitCode -ne 1 -or !$message.Contains('Available GC barrier was skipped')){throw "Baseline did not reproduce the expected failure: $message"}
            Write-Output 'PASS: baseline reproduces the missing barrier'
        } else {
            if($process.ExitCode -ne 0){throw "Fixture failed: $message"}
            Write-Output $message.Trim()
        }
    } finally {$process.Dispose()}
}
if($BaselineRuntimeDirectory) {
    Invoke-Fixture $BaselineRuntimeDirectory 'with' $true
    Invoke-Fixture $BaselineRuntimeDirectory 'without' $false
}
Invoke-Fixture $RuntimeDirectory 'with' $false
Invoke-Fixture $RuntimeDirectory 'without' $false
