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
$deadline = [DateTime]::UtcNow.AddMinutes(65)
do {
    $existing = gh release view $Tag --repo $repo --json tagName,isDraft 2>&1
    $missing = $LASTEXITCODE -ne 0
    if ($missing -and "$existing" -notmatch 'release not found|HTTP 404') { throw "Cannot inspect delta release: $existing" }
    if (!$VerifyOnly -or (!$missing -and !($existing | ConvertFrom-Json).isDraft)) { break }
    if ([DateTime]::UtcNow -ge $deadline) { throw "Timed out waiting for public deltas: $repo $Tag" }
    Start-Sleep -Seconds 30
} while ($true)
if ($missing) {
    gh release create $Tag --repo $repo --draft --latest=false --title "$Tag 文件级增量更新" --notes "供 GGEA 客户端自动更新。完整包：https://github.com/GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant/releases/tag/$Tag"
    if ($LASTEXITCODE) { throw 'Could not create delta draft' }
}
$release = Read-DeltaRelease
if ($release.tagName -cne $Tag -or $release.isPrerelease -or ($VerifyOnly -and $release.isDraft)) { throw 'Unexpected delta release identity' }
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
    gh release edit $Tag --repo $repo --draft=false --latest=false
    if ($LASTEXITCODE) { throw 'Could not publish verified delta release' }
}
Write-Host "Verified $($hashes.Count) public delta assets for $Tag."
