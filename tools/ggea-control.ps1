# GGEA 本机控制客户端。指定 PID 和设备才能启动或停止任务。
[CmdletBinding()]
param(
    [ValidateSet('list','status','devices','refresh','select','logs','start','stop','pause','resume',
        'progress','progressPause','progressResume','progressStop','progressStartMain')][string]$Action = 'list',
    [int]$InstanceId,
    [string]$Serial,
    [long]$After = 0,
    [string]$Session,
    [string]$RunId,
    [switch]$IncludeFrame,
    [long]$AfterFrame = 0,
    [string]$MainWork,
    [switch]$IncludeExpert
)
$ErrorActionPreference = 'Stop'

function Invoke-GgeaRequest([int]$TargetId, [hashtable]$Request) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "GGEA.Control.v1.$TargetId", [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(1500)
        $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $Request -Compress) + [char]10)
        $pipe.Write($bytes, 0, $bytes.Length)
        $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8)
        try {
            $read = $reader.ReadLineAsync()
            if (!$read.Wait(10000)) { throw '等待 GGEA 响应超时' }
            if (!$read.Result) { throw 'GGEA 已断开连接' }
            $result = $read.Result | ConvertFrom-Json
            if (!$result.ok) { throw "GGEA: $($result.error)" }
            return $result
        } finally { $reader.Dispose() }
    } finally { $pipe.Dispose() }
}

if ($Action -eq 'list') {
    foreach ($process in Get-Process -Name GGEA -ErrorAction SilentlyContinue) {
        try { Invoke-GgeaRequest $process.Id @{action='status'} }
        catch { Write-Verbose "PID $($process.Id): $_" }
    }
    return
}
if ($InstanceId -le 0) { throw '请用 -InstanceId 指定 list 返回的进程 PID' }
$request = @{action=$Action}
if ($Action -eq 'progressStartMain') {
    if (!$Serial -or !$Session -or !$MainWork -or $RunId) { throw '仅新开发版可按 PID、Session、Serial 和 MainWork 接续单个主线目标。' }
    $request.pid = $InstanceId
    $request.serial = $Serial
    $request.mainWork = $MainWork
    $request.includeExpert = $IncludeExpert.IsPresent
} elseif ($Action -like 'progress*') {
    if (!$Serial -or !$Session -or !$RunId) { throw '开发版推图命令需要 -Serial、-Session 和 -RunId，请先用 status 核对。' }
    $request.pid = $InstanceId
    $request.serial = $Serial
    $request.runId = $RunId
    if ($Action -eq 'progress') {
        $request.after = $After
        $request.includeFrame = $IncludeFrame.IsPresent
        $request.afterFrame = $AfterFrame
    }
}
if ($Action -in 'start','stop','pause','resume','select') {
    if (!$Serial) { throw '请用 -Serial 指定要操作的已选设备' }
    $request.serial = $Serial
}
if (!$Session -and $Action -in 'start','stop','pause','resume','select','refresh') {
    $Session = (Invoke-GgeaRequest $InstanceId @{action='status'}).session
}
if ($Session) { $request.session = $Session }
if ($Action -eq 'logs') { $request.after = $After }
Invoke-GgeaRequest $InstanceId $request
