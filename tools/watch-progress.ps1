# 本机开发版推图监控。默认等待用户启动，逐次返回同一轮的状态及新增日志，到终局自动退出。
# -Once 立即读取当前一轮（含已结束任务）。-IncludeFrame 按需附上最近一张设备原图的 PNG 字节。
# 监控不会主动操作游戏、暂停任务或写文件。Ctrl+C 可随时停止监控。
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$InstanceId,
    [string]$Serial,
    [string]$Session,
    [string]$RunId,
    [ValidateRange(1,60)][int]$IntervalSeconds = 3,
    [long]$After = 0,
    [long]$AfterFrame = 0,
    [switch]$Once,
    [switch]$IncludeFrame
)
$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot 'ggea-control.ps1'
$bound = @{ InstanceId = $InstanceId }
if ($Session) { $bound.Session = $Session }
$waiting = $false
do {
    $instance = & $client @bound -Action status
    if (!$instance.canMonitorProgress -or $instance.pid -ne $InstanceId -or !$instance.session) {
        throw '目标实例未启用开发版推图监控，请核对程序版本和 PID。'
    }
    $bound.Session = $instance.session
    if ($Serial -and $instance.serial -and $instance.serial -cne $Serial) { throw '所选设备已改变，停止监控。' }
    if ($RunId -and $instance.progressRunId -cne $RunId) { throw '推图轮次已改变，停止监控。' }
    # 已知上一轮已结束，等待期间即便新一轮很快结束，也能读取其终局。
    if (!$waiting) { $initial = $instance.progressRunId }
    if ($instance.progressRunId -and ($Once -or $instance.progressRunning -or $RunId -or $instance.progressRunId -cne $initial)) {
        $bound.Serial = $instance.serial
        $bound.RunId = $instance.progressRunId
        break
    }
    if (!$waiting) {
        [pscustomobject]@{ pid = $InstanceId; session = $instance.session; serial = $instance.serial; state = 'idle' }
        if ($Once) { return }
        $waiting = $true
    }
    Start-Sleep -Seconds $IntervalSeconds
} while ($true)

$wasStale = $false
$lastPhase = ''
do {
    $snapshot = & $client @bound -Action progress -After $After -IncludeFrame:$IncludeFrame -AfterFrame $AfterFrame
    if ($snapshot.pid -ne $InstanceId -or $snapshot.session -cne $bound.Session -or
        $snapshot.serial -cne $bound.Serial -or $snapshot.runId -cne $bound.RunId) {
        throw '监控响应与目标实例、设备或轮次不符。'
    }
    if ($snapshot.frame.png) {
        $snapshot.frame.png = [Convert]::FromBase64String($snapshot.frame.png)
        $AfterFrame = $snapshot.frame.id
    }
    if ($snapshot.gap) { Write-Warning '本轮早期日志已移出缓冲区，完整记录请查看本机日志。' }
    if ($snapshot.stale -and !$wasStale) { Write-Warning '推图已超过 60 秒未产生新画面，请核对等待阶段和设备状态。' }
    $wasStale = $snapshot.stale
    if ($snapshot.phase -ne $lastPhase -and $snapshot.phase -in 'preparation-stalled','verify-sortie','home-recovery') {
        Write-Warning "推图进入复核或恢复阶段 $($snapshot.phase)  $($snapshot.stageLabel)  $($snapshot.detail)"
    }
    $lastPhase = $snapshot.phase
    foreach ($entry in $snapshot.entries) {
        if ($entry.level -in 'ERROR','WARN') { Write-Warning $entry.message }
    }
    $After = $snapshot.next
    $snapshot
    if ($Once -or $snapshot.state -ne 'running') { break }
    Start-Sleep -Seconds $IntervalSeconds
} while ($true)
