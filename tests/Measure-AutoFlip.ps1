param(
    [string] $Serial,
    [string] $LogFile,
    [string] $Adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe",
    [ValidateRange(0, 3600)]
    [int] $TimelineSeconds = 0
)

# Read-only: report timings and service health, never print recognized text.
$ErrorActionPreference = 'Stop'
if ($LogFile) {
    $lines = @(Get-Content -LiteralPath $LogFile -Encoding UTF8)
} else {
    $device = @()
    if ($Serial) { $device = @('-s', $Serial) }
    $state = & $Adb @device get-state
    if ($LASTEXITCODE -ne 0 -or $state -ne 'device') { throw 'Connect one authorized device or specify -Serial.' }
    $lines = @(& $Adb @device logcat -d -v epoch -s KeywordFlipService:V)
    if ($LASTEXITCODE -ne 0) { throw 'Unable to read the service log.' }
}

$values = @{}
function Add-Time([string] $name, [int] $duration) {
    if (!$values.ContainsKey($name)) { $values[$name] = [Collections.Generic.List[int]]::new() }
    $values[$name].Add($duration)
}

$frames = $ocr = $swipes = $icon = $same = $binds = $unbinds = $resets = $stalls = $errors = $expired = 0
$reuse = $textTimeouts = $priorExits = $cropped = $intervalGaps = $queueDelays = 0
$pollSamples = 0
$peakPollsPerSecond = 0.0
$timeline = @{}
$firstEpoch = $null
foreach ($line in $lines) {
    $bucket = $null
    if ($TimelineSeconds -gt 0 -and $line -match '^\s*(\d{9,}\.\d+)\s+\d+\s+\d+\s+') {
        $epoch = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
        if ($null -eq $firstEpoch) { $firstEpoch = $epoch }
        $start = [int]([Math]::Floor(($epoch - $firstEpoch) / $TimelineSeconds) * $TimelineSeconds)
        if (!$timeline.ContainsKey($start)) {
            $timeline[$start] = @{
                Frames = 0; Gaps = 0; Gestures = 0; PollPeak = $null
                Queue = [Collections.Generic.List[int]]::new()
            }
        }
        $bucket = $timeline[$start]
    }
    if ($line -match 'Accessibility service connected') { $binds++ }
    if ($line -match 'Accessibility service unbound') { $unbinds++ }
    if ($line -match 'Pipeline recovery:') { $resets++ }
    if ($line -match 'Polling heartbeat overdue') { $stalls++ }
    if ($line -match 'Polling heartbeat: polls=(\d+), span=(\d+)ms' -and [int]$Matches[2] -gt 0) {
        $pollSamples++
        $rate = 1000.0 * [int]$Matches[1] / [int]$Matches[2]
        $peakPollsPerSecond = [Math]::Max($peakPollsPerSecond, $rate)
        if ($bucket -and ($null -eq $bucket.PollPeak -or $rate -gt $bucket.PollPeak)) {
            $bucket.PollPeak = $rate
        }
    }
    if ($line -match 'Dropped frame \d+:') { $expired++ }
    if ($line -match 'accessibility text deadline exceeded') { $textTimeouts++ }
    if ($line -match 'Previous process exit:') { $priorExits++ }
    if ($line -match 'poll failed|Gesture validation failed|Gesture identity check:|Window identity lookup failed|dispatch threw|Frame \d+: .*\u5931\u8d25') { $errors++ }
    if ($line -match 'no OCR, icons=True') { $icon++ }
    if ($line -match 'no OCR, .*unchanged=True') { $same++ }
    if ($line -match 'Gesture \d+ accepted, .*captureToGesture=(\d+)ms') {
        $swipes++
        if ($bucket) { $bucket.Gestures++ }
        Add-Time 'captureToGesture' $Matches[1]
        if ($line -match '\bcheck=(\d+)ms') { Add-Time 'check' $Matches[1] }
    }
    if ($line -notmatch 'Frame \d+ profile: .*ocr=(\d+)x(\d+)') { continue }
    $kind = 'visual'
    if ([int]$Matches[1] -gt 0) {
        $ocr++
        $kind = 'ocr'
    }
    $frames++
    if ($bucket) { $bucket.Frames++ }
    if ($line -match '\breuse=True\b') { $reuse++ }
    $croppedReadback = $line -match '\bcropped=True\b'
    if ($croppedReadback) { $cropped++ }
    foreach ($m in [regex]::Matches($line, '\b(interval|window|wait|copy|crop|scale|prepare|queue|ocr|match|fallback|total)=(\d+)ms')) {
        $name = $m.Groups[1].Value
        $ms = [int]$m.Groups[2].Value
        if ($name -eq 'interval' -and $ms -ge 1000) {
            $intervalGaps++
            if ($bucket) { $bucket.Gaps++ }
        }
        if ($name -eq 'queue' -and $ms -ge 250) { $queueDelays++ }
        if ($name -eq 'queue' -and $bucket) { $bucket.Queue.Add($ms) }
        if ($name -eq 'ocr' -and $kind -eq 'visual') { continue }
        if ($name -eq 'interval' -and $ms -eq 0) { continue }
        if ($name -eq 'fallback' -and $ms -eq 0) { continue }
        Add-Time $name $ms
        if ($name -eq 'total') { Add-Time "$kind.total" $ms }
        if ($name -eq 'copy' -and $croppedReadback) { Add-Time 'copy.cropped' $ms }
    }
}

Write-Output "frames=$frames ocr=$ocr icons=$icon unchanged=$same templateMissReused=$reuse croppedReadback=$cropped gesturesAccepted=$swipes"
Write-Output "connections=$binds unbinds=$unbinds pipelineResets=$resets heartbeatStalls=$stalls expiredChecks=$expired textTimeouts=$textTimeouts priorAbnormalExits=$priorExits errors=$errors"
Write-Output "intervalsAtLeast1000ms=$intervalGaps mainQueueAtLeast250ms=$queueDelays"
if ($pollSamples) { Write-Output ('pollSamples={0} peakPollsPerSecond={1:F1}' -f $pollSamples, $peakPollsPerSecond) }
if (!$frames) { Write-Warning 'No frame profiles. Enable timing logs and keep the target app in the foreground.' }
foreach ($name in ($values.Keys | Sort-Object)) {
    $ordered = @($values[$name] | Sort-Object)
    $count = $ordered.Count
    $p50 = $ordered[[Math]::Ceiling($count * 0.50) - 1]
    $p95 = $ordered[[Math]::Ceiling($count * 0.95) - 1]
    Write-Output "$name n=$count median=${p50}ms p95=${p95}ms max=$($ordered[-1])ms"
}
if ($TimelineSeconds -gt 0) {
    if ($null -eq $firstEpoch) {
        Write-Warning 'Timeline requires logcat -v epoch timestamps.'
    } else {
        foreach ($start in ($timeline.Keys | Sort-Object)) {
            $bucket = $timeline[$start]
            $queue = @($bucket.Queue | Sort-Object)
            $queueStat = if ($queue.Count) {
                $p95 = $queue[[Math]::Ceiling($queue.Count * 0.95) - 1]
                "queueP95=${p95}ms queueMax=$($queue[-1])ms"
            } else { 'queueP95=n/a queueMax=n/a' }
            $pollStat = if ($null -eq $bucket.PollPeak) { 'n/a' } else { '{0:F1}' -f $bucket.PollPeak }
            Write-Output ('timeline start={0}s frames={1} intervalsAtLeast1000ms={2} {3} peakPollsPerSecond={4} gesturesAccepted={5}' -f
                $start, $bucket.Frames, $bucket.Gaps, $queueStat, $pollStat, $bucket.Gestures)
        }
    }
}
