# 正式发布的验收以增量仓库记录的原版客户端结果为准；旧标签重跑不能回退 latest。
param([Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+\.\d+$')][string]$Tag)
$ErrorActionPreference = 'Stop'
$repo = 'GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant'
$latestUrl = "https://api.github.com/repos/$repo/releases/latest"
$receiptUrl = 'https://raw.githubusercontent.com/GundamCC/GGEA-Release/main/compat/latest/verified.json'
$deadline = [DateTime]::UtcNow.AddMinutes(55)
$headers = @{}
if ($env:GH_TOKEN) { $headers.Authorization = "Bearer $env:GH_TOKEN" }
do {
    $release = Invoke-RestMethod $latestUrl -Headers $headers -TimeoutSec 30 -MaximumRetryCount 2
    if ($release.tag_name -cne $Tag) { Write-Host "$Tag 已非最新正式版，保留当前兼容清单。"; return }
    $zip = @($release.assets | Where-Object { $_.name -ceq "GGEA-$Tag-win-x64.zip" -and $_.state -eq 'uploaded' })
    if ($zip.Count -ne 1 -or $zip[0].digest -cnotmatch '^sha256:[0-9a-f]{64}$') { throw '正式包摘要无效' }
    $response = Invoke-WebRequest $receiptUrl -TimeoutSec 30 -SkipHttpErrorCheck -MaximumRetryCount 2
    if ($response.StatusCode -eq 200) {
        $receipt = $response.Content | ConvertFrom-Json
        if ($receipt.tag -ceq $Tag -and $receipt.archiveDigest -ceq $zip[0].digest -and
            $receipt.client -ceq 'v1.5.20.1' -and $receipt.verifiedFiles -gt 0 -and $receipt.downloadedBytes -gt 0) {
            Write-Host "旧版升级已实测：$($receipt.run)"
            return
        }
    }
    Start-Sleep -Seconds 30
} while ([DateTime]::UtcNow -lt $deadline)
throw "$Tag 缺少旧客户端的成功验收记录。请检查 GGEA-Release 的 Verify legacy client upgrade 工作流。"
