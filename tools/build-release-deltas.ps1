# 从主仓库实际发布的 ZIP 重建基线，避免同版本的本地开发构建混入线上增量包。
param([Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+\.\d+$')][string]$Tag,
    [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = 'GundamCC/GGEA-SD-Gundam-G-Generation-Eternal-Assistant'
$targetVersion = [version]$Tag.Substring(1)
$output = [IO.Path]::GetFullPath($OutputDirectory)
$work = [IO.Directory]::CreateTempSubdirectory('ggea-file-delta-').FullName
function Read-OfficialPackage([string]$VersionTag) {
    $dir = Join-Path $work $VersionTag
    $name = "GGEA-$VersionTag-win-x64.zip"
    $release = gh api "repos/$repo/releases/tags/$VersionTag" | ConvertFrom-Json
    if ($LASTEXITCODE -or $release.draft -or $release.prerelease -or $release.tag_name -cne $VersionTag) {
        throw "Expected official stable release: $VersionTag"
    }
    $asset = @($release.assets | Where-Object { $_.name -ceq $name -and $_.state -eq 'uploaded' })
    if ($VersionTag -ceq $Tag -and @($release.assets | Where-Object { $_.name -cnotin @($name, "$name.sha256") }).Count) {
        throw "Main release should contain only $name and its checksum"
    }
    if ($asset.Count -ne 1) { throw "Missing official ZIP: $name" }
    gh release download $VersionTag --repo $repo --dir $dir --pattern $name --pattern "$name.sha256" | Out-Host
    if ($LASTEXITCODE) { throw "Release download failed: $VersionTag" }
    $zip = Join-Path $dir $name
    $hash = (Get-FileHash -LiteralPath $zip).Hash.ToLowerInvariant()
    if ((Get-Item -LiteralPath $zip).Length -ne $asset[0].size -or
        ($asset[0].digest -and $asset[0].digest -cne "sha256:$hash") -or
        (Get-Content -Raw -LiteralPath "$zip.sha256").Trim() -cne "$hash  $name") { throw "Invalid ZIP: $name" }
    $unpacked = Join-Path $dir 'unpacked'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $unpacked)
    $roots = @(Get-ChildItem -Force -LiteralPath $unpacked)
    if ($roots.Count -ne 1 -or !$roots[0].PSIsContainer) { throw "Invalid ZIP root: $name" }
    $info = Get-Content -Raw -LiteralPath (Join-Path $roots[0].FullName 'build-info.json') | ConvertFrom-Json
    if ("v$($info.version)" -cne $VersionTag) { throw "Wrong manifest version: $name" }
    return @{ Path = $roots[0].FullName; Hash = $hash }
}
try {
    $list = gh release list --repo $repo --exclude-drafts --exclude-pre-releases --limit 100 --json tagName | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'Could not list baseline releases' }
    $bases = @($list.tagName | Where-Object { $_ -cmatch '^v\d+\.\d+\.\d+\.\d+$' -and [version]$_.Substring(1) -lt $targetVersion } |
        Sort-Object { [version]$_.Substring(1) } -Descending | Select-Object -First 2)
    if (!$bases) { Write-Host "No older stable release for $Tag"; return }
    $target = Read-OfficialPackage $Tag
    foreach ($base in $bases) {
        $previous = Read-OfficialPackage $base
        & (Join-Path $PSScriptRoot 'package-delta.ps1') -BaseDirectory $previous.Path -PublishDirectory $target.Path -TargetArchiveHash $target.Hash -OutputDirectory $output
    }
} finally {
    $resolved = [IO.Path]::GetFullPath($work)
    if ([IO.Path]::GetDirectoryName($resolved) -ne [IO.Path]::GetTempPath().TrimEnd('\','/') -or
        [IO.Path]::GetFileName($resolved) -notlike 'ggea-file-delta-*') { throw 'Unsafe delta workspace' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
