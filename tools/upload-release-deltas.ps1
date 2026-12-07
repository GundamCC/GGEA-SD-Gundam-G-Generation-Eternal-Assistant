# 只操作增量仓库的对应标签。先上传至草稿并核对远程摘要，再一次公开。
param([Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+\.\d+$')][string]$Tag,
    [Parameter(Mandatory)][string]$Directory, [switch]$VerifyOnly)
$ErrorActionPreference = 'Stop'
$repo = 'GundamCC/GGEA-Release'
$files = @(Get-ChildItem -LiteralPath $Directory -Force)
$hashes = @{}
$prefix = '^GGEA-' + [regex]::Escape($Tag) + '-from-v(\d+\.\d+\.\d+\.\d+)-win-x64\.delta\.zip$'
foreach ($file in $files) {
    if ($file.Name -cnotmatch $prefix) { continue }
    if ($file.PSIsContainer -or [version]$Matches[1] -ge [version]$Tag.Substring(1)) { throw "Invalid baseline: $file" }
    $hash = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
    $sum = "$($file.FullName).sha256"
    if ((Get-Content -Raw -LiteralPath $sum).Trim() -cne "$hash  $($file.Name)") { throw "Invalid checksum: $file" }
    $hashes[$file.Name] = "sha256:$hash"
    $hashes["$($file.Name).sha256"] = 'sha256:' + (Get-FileHash -LiteralPath $sum).Hash.ToLowerInvariant()
}
if (!$hashes.Count -or $hashes.Count -ne $files.Count) { throw 'Expected only delta ZIP/checksum pairs' }

function Read-DeltaRelease {
    $result = gh release view $Tag --repo $repo --json databaseId,tagName,isDraft,isPrerelease
    if ($LASTEXITCODE) { throw "Could not read $repo $Tag" }
    $releaseInfo = $result | ConvertFrom-Json
    $assets = gh api "repos/$repo/releases/$($releaseInfo.databaseId)/assets?per_page=100"
    if ($LASTEXITCODE) { throw "Could not read assets for $repo $Tag" }
    $releaseInfo | Add-Member -NotePropertyName assets -NotePropertyValue (ConvertFrom-Json -NoEnumerate -InputObject ($assets -join [Environment]::NewLine))
    return $releaseInfo
}

function Confirm-PublicDelta($zipFile, $remoteZip, $remoteSum) {
    # 已公开的 ZIP 可来自不同的压缩器。先校验实际下载，再逐项对照刚从正式包重建的内容。
    if ($remoteZip.size -le 0 -or $remoteZip.size -gt 1GB -or $remoteSum.size -le 0 -or $remoteSum.size -gt 256) {
        throw "Invalid public asset size: $($zipFile.Name)"
    }
    $temp = [IO.Directory]::CreateTempSubdirectory('ggea-public-delta-')
    try {
        gh release download $Tag --repo $repo --dir $temp.FullName --pattern $zipFile.Name --pattern $remoteSum.name
        if ($LASTEXITCODE) { throw "Could not download published pair: $($zipFile.Name)" }
        foreach ($asset in @($remoteZip, $remoteSum)) {
            $path = Join-Path $temp.FullName $asset.name
            $digest = 'sha256:' + (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
            if ($digest -cne $asset.digest -or (Get-Item -LiteralPath $path).Length -ne $asset.size) {
                throw "Public asset digest or size mismatch: $($asset.name)"
            }
        }
        $sum = (Get-Content -LiteralPath (Join-Path $temp.FullName $remoteSum.name) -Raw).TrimEnd([char]13, [char]10)
        if ($sum -cne "$($remoteZip.digest.Substring(7))  $($zipFile.Name)") { throw 'Public checksum mismatch' }
        $expected = [IO.Compression.ZipFile]::OpenRead($zipFile.FullName)
        try {
            $actual = [IO.Compression.ZipFile]::OpenRead((Join-Path $temp.FullName $zipFile.Name))
            try {
                if ($actual.Entries.Count -ne $expected.Entries.Count) { throw 'Public ZIP file set differs' }
                foreach ($entry in $expected.Entries) {
                    $other = $actual.GetEntry($entry.FullName)
                    if (!$other -or $other.Length -ne $entry.Length) { throw "Public ZIP entry differs: $($entry.FullName)" }
                    $left = $entry.Open()
                    try {
                        $right = $other.Open()
                        try {
                            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($left)) -cne
                                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($right))) {
                                throw "Public ZIP payload differs: $($entry.FullName)"
                            }
                        } finally { $right.Dispose() }
                    } finally { $left.Dispose() }
                }
            } finally { $actual.Dispose() }
        } finally { $expected.Dispose() }
        Write-Host "Verified all entries and published checksum: $($zipFile.Name)"
    } finally { $temp.Delete($true) }
}
$deadline = [DateTime]::UtcNow.AddMinutes(65)
do {
    $existing = gh release view $Tag --repo $repo --json tagName,isDraft 2>&1
    $missing = $LASTEXITCODE -ne 0
    if ($missing -and "$existing" -notmatch 'release not found|HTTP 404') { throw "Cannot inspect delta release: $existing" }
    if (!$VerifyOnly -or (!$missing -and !($existing | ConvertFrom-Json).isDraft)) { break }
    if ([DateTime]::UtcNow -ge $deadline) { throw "Timed out waiting for public deltas: $repo $Tag" }
    Start-Sleep -Seconds 30
} while ($true)
$releaseTitle = "$Tag 文件级增量更新"
$releaseNotes = "供 GGEA 客户端自动更新。完整包：https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/releases/tag/$Tag"
if ($missing) {
    gh release create $Tag --repo $repo --draft --latest=false --title $releaseTitle --notes $releaseNotes
    if ($LASTEXITCODE) { throw 'Could not create delta draft' }
}
$release = Read-DeltaRelease
if ($release.tagName -cne $Tag -or $release.isPrerelease -or ($VerifyOnly -and $release.isDraft)) { throw 'Unexpected delta release identity' }
if (!$release.isDraft) {
    if ($release.assets.Count -ne $hashes.Count) { throw 'Public release asset count mismatch' }
    foreach ($file in $files | Where-Object Extension -ceq '.zip') {
        $zip = @($release.assets | Where-Object name -ceq $file.Name)
        $sum = @($release.assets | Where-Object name -ceq "$($file.Name).sha256")
        if ($zip.Count -ne 1 -or $sum.Count -ne 1) { throw "Missing public pair: $($file.Name)" }
        if ($zip[0].digest -cne $hashes[$file.Name] -or $sum[0].digest -cne $hashes[$sum[0].name]) {
            Confirm-PublicDelta $file $zip[0] $sum[0]
            $hashes[$file.Name] = $zip[0].digest
            $hashes[$sum[0].name] = $sum[0].digest
        }
    }
}
foreach ($asset in $release.assets) {
    if (!$hashes.ContainsKey($asset.name) -or $hashes[$asset.name] -cne $asset.digest) {
        throw "Existing remote asset differs: $($asset.name)"
    }
}
foreach ($file in $files) {
    if ($release.assets.name -ccontains $file.Name) { continue }
    if (!$release.isDraft) { throw 'Public release is incomplete; refusing to alter it' }
    gh release upload $Tag $file.FullName --repo $repo
    if ($LASTEXITCODE) { throw "Failed to upload $($file.Name)" }
}
$verified = Read-DeltaRelease
if ($verified.assets.Count -ne $hashes.Count) { throw 'Remote asset count mismatch' }
foreach ($asset in $verified.assets) {
    if ($asset.state -ine 'uploaded' -or $hashes[$asset.name] -cne $asset.digest) { throw "Unverified upload: $($asset.name)" }
}
if ($verified.isDraft -and !$VerifyOnly) {
    # 旧草稿可能保留主程序日志，在同一次公开请求中覆盖标题和正文。
    gh release edit $Tag --repo $repo --draft=false --latest=false --title $releaseTitle --notes $releaseNotes
    if ($LASTEXITCODE) { throw 'Could not publish verified delta release' }
}
Write-Host "Verified $($hashes.Count) public delta assets for $Tag."
