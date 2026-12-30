#requires -Version 7.0
# Run from a Windows terminal. All optional test modes run in child processes.
[CmdletBinding()]
param(
    [switch] $NoRestore,
    [switch] $Everything,
    [switch] $Activities,
    [switch] $Hardware,
    [ValidateRange(1, 120)] [int] $TransferSeconds,
    [string] $TransferFolder,
    [switch] $ExplorerTransfers,
    [switch] $FrameChecks,
    [string] $SilentVideo,
    [switch] $Stress
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'WinBar tests require Windows.' }
if ($TransferFolder -and -not $TransferSeconds) { throw 'Supply -TransferSeconds to observe local downloads.' }
if ($ExplorerTransfers -and (!$TransferSeconds -or $TransferFolder)) { throw 'Use -ExplorerTransfers with -TransferSeconds and no download folder.' }
if ($Stress -and -not $SilentVideo) { throw 'Supply -SilentVideo with a local silent video longer than 30 seconds.' }
if ($SilentVideo) {
    $video = Get-Item -LiteralPath $SilentVideo
    if ($video.PSIsContainer) { throw 'Expected a video file.' }
}
$root = Split-Path -Path $PSScriptRoot -Parent
$project = Join-Path $root 'tests\WinBar.Tests.csproj'
$runner = Join-Path $root 'tests\bin\Release\net10.0-windows10.0.19041.0\WinBar.Tests.dll'

function Invoke-WinBarCheck([hashtable] $Options) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $root
    $start.ArgumentList.Add($runner)
    foreach ($key in @($start.Environment.Keys)) {
        if ($key -like 'WINBAR_TEST_*') { [void]$start.Environment.Remove($key) }
    }
    foreach ($key in $Options.Keys) { $start.Environment[$key] = $Options[$key] }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { throw "WinBar checks failed with exit code $($child.ExitCode)." }
    } finally { $child.Dispose() }
}

$arguments = @('build', $project, '-c', 'Release', '--verbosity', 'quiet')
if ($NoRestore) { $arguments += '--no-restore' }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw 'WinBar build failed.' }
Invoke-WinBarCheck @{}
if ($Everything) { Invoke-WinBarCheck @{ WINBAR_TEST_IPC = '1' } }
if ($Activities) { Invoke-WinBarCheck @{ WINBAR_TEST_ACTIVITY = '1' } }
if ($Hardware) { Invoke-WinBarCheck @{ WINBAR_TEST_HARDWARE = '1' } }
if ($TransferSeconds) {
    $options = @{ WINBAR_TEST_TRANSFERS = [string]$TransferSeconds }
    if ($TransferFolder) { $options.WINBAR_TEST_TRANSFER_FOLDER = $TransferFolder }
    if ($ExplorerTransfers) { $options.WINBAR_TEST_EXPLORER = '1' }
    Invoke-WinBarCheck $options
}

if ($FrameChecks) {
    $ffmpeg = (Get-Command -Name ffmpeg -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $temp = [IO.Directory]::CreateTempSubdirectory('WinBar.FrameTest-')
    $clip = Join-Path $temp.FullName 'Long-bands.mp4'
    try {
        # One ten-second GOP. Red/blue tests orientation. Yellow begins past the original frame cap.
        $filter = "drawbox=y=180:w=iw:h=180:color=blue:t=fill,drawbox=w=iw:h=ih:color=green:t=fill:enable='gte(t,1)',drawbox=w=iw:h=ih:color=yellow:t=fill:enable='gte(t,8.5)'"
        & $ffmpeg -nostdin -loglevel error -f lavfi -i 'color=red:s=640x360:r=25:d=10' -vf $filter -c:v libx264 -preset veryfast -x264-params 'scenecut=0:keyint=250:min-keyint=250' -an -n $clip
        if ($LASTEXITCODE -ne 0) { throw 'Failed to generate test clip.' }
        Invoke-WinBarCheck @{ WINBAR_TEST_FRAME = $clip }
    } finally {
        if (Test-Path -LiteralPath $clip -PathType Leaf) { Remove-Item -LiteralPath $clip }
        $temp.Delete($false)
    }
}
if ($SilentVideo) {
    Invoke-WinBarCheck @{ WINBAR_TEST_CYCLE = $video.FullName; WINBAR_TEST_STRESS = [int]$Stress.IsPresent }
}
