# 用本地 gh 替身运行实际上传脚本，记录草稿公开瞬间的字段，不访问 GitHub。
$ErrorActionPreference = 'Stop'
$tag = 'v1.2.3.4'
$dir = [IO.Directory]::CreateTempSubdirectory('ggea-draft-test-')
try {
    $zip = "GGEA-$tag-from-v1.2.3.3-win-x64.delta.zip"
    $file = Join-Path $dir.FullName $zip
    Set-Content -LiteralPath $file -Value 'fixture'
    $digest = (Get-FileHash $file).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$file.sha256" -Value "$digest  $zip"

    $assets = @(Get-ChildItem $dir.FullName | ForEach-Object {
        @{name=$_.Name; state='uploaded'; digest='sha256:' + (Get-FileHash $_.FullName).Hash.ToLowerInvariant()}
    })
    $draft = @{tagName=$tag; databaseId=1; isDraft=$true; isPrerelease=$false; edits=0
        name='旧版标题：主程序功能修复'; body="主程序更新日志`n- 旧功能记录"}
    function gh {
        $global:LASTEXITCODE = 0
        switch ("$($args[0]) $($args[1])") {
            'release view' { $draft | ConvertTo-Json -Compress }
            "api repos/GundamCC/GGEA-Release/releases/1/assets?per_page=100" { ConvertTo-Json -InputObject $assets -Compress }
            'release edit' {
                if (!$draft.isDraft -or $args -cnotcontains '--draft=false') { throw '意外的公开操作' }
                foreach ($pair in @(@('--title','name'), @('--notes','body'))) {
                    $i = [array]::IndexOf($args,$pair[0])
                    if ($i -ge 0) { $draft[$pair[1]] = $args[$i+1] }
                }
                $draft.isDraft = $false
                $draft.edits++
            }
            default { throw "意外的 gh 调用：$args" }
        }
    }
    $publisher = Join-Path $PSScriptRoot 'upload-release-deltas.ps1'
    & $publisher -Tag $tag -Directory $dir.FullName
    if ($draft.isDraft -or $draft.edits -ne 1 -or $draft.name -cne "$tag 文件级增量更新" -or
        $draft.body -cne "供 GGEA 客户端自动更新。完整包：https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/releases/tag/$tag") {
        throw '公开时的标题或正文不符合更新包格式'
    }
    & $publisher -Tag $tag -Directory $dir.FullName -VerifyOnly
    if ($draft.edits -ne 1) { throw '只读验证修改了公开 Release' }
    'PASS: 旧草稿在公开时覆盖标题与正文，重复验证未编辑公开版本。'
} finally { $dir.Delete($true) }
