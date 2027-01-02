param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9._:-]+$')]
    [string] $Serial,
    [Parameter(Mandatory = $true)]
    [string] $OutputDirectory,
    [ValidatePattern('^[A-Za-z0-9_.]+$')]
    [string] $TargetPackage,
    [ValidateRange(15, 28800)]
    [int] $Seconds = 600,
    [string] $Adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"
)

# Read-only on the phone: do not wake it, launch apps, clear logcat or restart
# the service. If a package was specified, record only whether it is focused.
$ErrorActionPreference = 'Stop'
if ((& $Adb -s $Serial get-state) -ne 'device' -or $LASTEXITCODE -ne 0) {
    throw 'The selected device is not connected.'
}

function Get-ServiceProcess([string[]] $lines) {
    # pidof can also return other processes with the same name. Use the
    # process owning the exact service record instead.
    $ids = @($lines | ForEach-Object {
        if ($_ -match '^\s*app=ProcessRecord\{\S+\s+(\d+):cn\.codex\.autoflip/') { $Matches[1] }
    } | Select-Object -Unique)
    if ($ids.Count -eq 1) { return $ids[0] }
    return ''
}

$binding = @(& $Adb -s $Serial shell dumpsys activity services cn.codex.autoflip/.KeywordFlipService)
$initial = Get-ServiceProcess $binding
if ($LASTEXITCODE -ne 0 -or -not $initial) { throw 'AutoFlip accessibility service is not bound.' }

$directory = New-Item -ItemType Directory -Path $OutputDirectory -ErrorAction Stop
$profilePath = Join-Path $directory.FullName 'recognition.txt'
$samplesPath = Join-Path $directory.FullName 'device-state.csv'
$exitPath = Join-Path $directory.FullName 'exit-info.txt'
$started = [DateTimeOffset]::UtcNow
$trace = Start-Process -FilePath $Adb -ArgumentList @(
    '-s', $Serial, 'logcat', "--pid=$initial", '-v', 'epoch', '-T', '1', '-s', 'KeywordFlipService:V'
) -WindowStyle Hidden -RedirectStandardOutput $profilePath -RedirectStandardError "$profilePath.err" -PassThru
$watch = [Diagnostics.Stopwatch]::StartNew()
$result = 'duration elapsed'
$missing = 0
try {
    while ($true) {
        $state = @(& $Adb -s $Serial shell 'date +%s; dumpsys activity services cn.codex.autoflip/.KeywordFlipService | grep app=ProcessRecord; dumpsys window | grep mCurrentFocus')
        $transportOk = $LASTEXITCODE -eq 0 -and $state.Count -ge 2 -and $state[0] -match '^\d+$'
        $processId = if ($transportOk) { Get-ServiceProcess $state } else { '' }
        $inTarget = if ($TargetPackage) {
            $transportOk -and [bool]($state -match ('mCurrentFocus=.*[ {]' + [regex]::Escape($TargetPackage) + '/'))
        }
        [pscustomobject]@{
            ElapsedSeconds = [int]$watch.Elapsed.TotalSeconds
            DeviceEpoch = if ($transportOk) { $state[0] } else { '' }
            Process = $processId
            TargetForeground = $inTarget
            TransportOk = $transportOk
        } | Export-Csv -LiteralPath $samplesPath -Append -NoTypeInformation -Encoding UTF8
        if (-not $transportOk) { $result = 'transport unavailable'; break }
        if ($processId -and $processId -ne $initial) { $result = 'service process changed'; break }
        $missing = if ($processId) { 0 } else { $missing + 1 }
        if ($missing -ge 2) { $result = 'service not bound in two samples'; break }
        if ($trace.HasExited) { $result = 'log stream ended early'; break }
        $remaining = [int]($Seconds * 1000 - $watch.ElapsedMilliseconds)
        if ($remaining -le 0) { break }
        if ($trace.WaitForExit([Math]::Min(15000, $remaining))) { $result = 'log stream ended early'; break }
    }
} finally {
    if (-not $trace.HasExited) {
        $trace.Kill()
        $trace.WaitForExit()
    }
    $trace.Dispose()
}
if ((& $Adb -s $Serial get-state) -eq 'device' -and $LASTEXITCODE -eq 0) {
    & $Adb -s $Serial shell dumpsys activity exit-info cn.codex.autoflip |
        Set-Content -LiteralPath $exitPath -Encoding UTF8
}
$samples = @(Import-Csv -LiteralPath $samplesPath)
$foreground = @($samples | Where-Object { $_.TargetForeground -eq 'True' })
Write-Output "started=$($started.ToString('o')) elapsed=$([int]$watch.Elapsed.TotalSeconds)s process=$initial result=$result"
Write-Output "foregroundSamples=$($foreground.Count)/$($samples.Count) logs=$($directory.FullName)"
& (Join-Path $PSScriptRoot 'Measure-AutoFlip.ps1') -LogFile $profilePath
