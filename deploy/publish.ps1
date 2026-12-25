#Requires -Version 5.1
<#
.SYNOPSIS
  发布 DataTrace.Web（Release）到输出目录。
.PARAMETER Output
  发布输出目录，默认 <repo>\deploy\publish
.PARAMETER InstallDir
  可选：目标客户安装目录；指定后发布前同时检查端口、DataRoot、迁移状态、证书、服务账号、防火墙、备份与运行实例。
.PARAMETER CustomerId
  可选：与 InstallRoot 组合定位目标安装目录。
.PARAMETER Port
  可选：目标端口；默认读取目标安装配置。
.PARAMETER MinFreeSpaceMB
  磁盘可用空间最低要求，默认 1024 MB。
.PARAMETER SkipPreflight
  跳过发布前检查（仅用于紧急恢复，不建议日常使用）。
.EXAMPLE
  .\publish.ps1
  .\publish.ps1 -Output D:\Temp\dt-publish
  .\publish.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
#>
param(
    [string]$Output = '',
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [int]$Port = 0,
    [int]$MinFreeSpaceMB = 1024,
    [switch]$SkipPreflight,
    [string]$SigningCertThumbprint = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

$repoRoot = Get-DataTraceRepoRoot -ScriptDir $PSScriptRoot
$project = Get-DataTraceWebProject -RepoRoot $repoRoot
if (-not $Output) {
    $Output = Join-Path $PSScriptRoot 'publish'
}

if (-not $SkipPreflight) {
    Write-DtInfo "发布前检查..."
    $preflightArgs = @{
        Mode            = 'Publish'
        Output          = $Output
        MinFreeSpaceMB  = $MinFreeSpaceMB
    }
    if ($InstallDir) { $preflightArgs['InstallDir'] = $InstallDir }
    if ($CustomerId) {
        $preflightArgs['CustomerId'] = $CustomerId
        $preflightArgs['InstallRoot'] = $InstallRoot
    }
    if ($Port -gt 0) { $preflightArgs['Port'] = $Port }
    & (Join-Path $PSScriptRoot 'preflight.ps1') @preflightArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    Write-DtWarn '已指定 -SkipPreflight，跳过发布前检查。'
}

if (-not (Test-Path -LiteralPath $project)) {
    Write-DtFail "未找到项目: $project"
    exit 1
}

$outputParent = Split-Path -Parent ([System.IO.Path]::GetFullPath($Output))
if ($outputParent -and -not (Test-Path -LiteralPath $outputParent)) {
    New-Item -ItemType Directory -Path $outputParent -Force | Out-Null
}
$Output = [System.IO.Path]::GetFullPath($Output)
$stageDir = $Output + '.staging-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$oldDir = $null

Write-DtInfo "发布项目: $project"
Write-DtInfo "输出目录: $Output"

# 先发布到临时目录再原子替换：重复发布不会残留旧版本 DLL，发布失败也不会破坏已有输出目录。
$failureCode = $null
try {
    & dotnet publish $project -c Release -o $stageDir --nologo
    if ($LASTEXITCODE -ne 0) {
        $failureCode = $LASTEXITCODE
        throw "dotnet publish 失败（退出码 $LASTEXITCODE）。已停止，未改动客户安装目录。"
    }

    $stagedExe = Join-Path $stageDir 'DataTrace.Web.exe'
    if (-not (Test-Path -LiteralPath $stagedExe)) {
        $failureCode = 1
        throw "发布完成但未找到 DataTrace.Web.exe: $stagedExe"
    }

    if (Test-Path -LiteralPath $Output) {
        $oldDir = $Output + '.old-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        Move-Item -LiteralPath $Output -Destination $oldDir
    }
    try {
        Move-Item -LiteralPath $stageDir -Destination $Output
        $stageDir = $null
    } catch {
        if ($oldDir -and (Test-Path -LiteralPath $oldDir) -and -not (Test-Path -LiteralPath $Output)) {
            Move-Item -LiteralPath $oldDir -Destination $Output
            $oldDir = $null
        }
        throw
    }
    if ($oldDir -and (Test-Path -LiteralPath $oldDir)) {
        Remove-Item -LiteralPath $oldDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    if ($null -eq $failureCode) { $failureCode = 1 }
    Write-DtFail "发布失败: $($_.Exception.Message)"
} finally {
    if ($stageDir -and (Test-Path -LiteralPath $stageDir)) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
if ($null -ne $failureCode) {
    exit $failureCode
}

$exe = Join-Path $Output 'DataTrace.Web.exe'

if ($SigningCertThumbprint) {
    $signCert = Get-ChildItem -Path Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $SigningCertThumbprint } | Select-Object -First 1
    if (-not $signCert) {
        Write-DtFail "未找到代码签名证书: $SigningCertThumbprint"
        exit 1
    }
    $sigRes = Set-AuthenticodeSignature -FilePath $exe -Certificate $signCert
    if ($sigRes.Status -ne 'Valid') {
        Write-DtFail "Authenticode 签名失败: $($sigRes.StatusMessage)"
        exit 1
    }
    Write-DtOk "已使用证书签名 DataTrace.Web.exe ($SigningCertThumbprint)"
}

# 生成发布包完整性清单与签名（release-manifest.json）
$releaseFiles = @()
$outputPrefix = [IO.Path]::GetFullPath($Output).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
foreach ($item in (Get-ChildItem -LiteralPath $Output -File -Recurse | Sort-Object FullName)) {
    if ($item.Name -eq 'release-manifest.json') { continue }
    $rel = $item.FullName.Substring($outputPrefix.Length).Replace('\', '/')
    $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $releaseFiles += [ordered]@{
        file = $rel
        sizeBytes = [long]$item.Length
        sha256 = $hash
    }
}
$appVer = Get-DtAppVersion -ExePath $exe
$buildCommit = Get-DtBuildStamp -ExePath $exe
$publishedAt = (Get-Date).ToString('o')
$canonical = (($releaseFiles | ForEach-Object { "$($_.file)|$($_.sizeBytes)|$($_.sha256)" }) -join "`n")
$canonicalBytes = [System.Text.Encoding]::UTF8.GetBytes("appVersion=$appVer`nbuildCommit=$buildCommit`npublishedAt=$publishedAt`n$canonical")
$sha = [System.Security.Cryptography.SHA256]::Create()
try { $canonicalSha = ([BitConverter]::ToString($sha.ComputeHash($canonicalBytes))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
$releaseKey = $env:DATATRACE_RELEASE_SIGNING_KEY
$sigAlg = 'sha256-digest'
$sigVal = $canonicalSha
if (-not [string]::IsNullOrWhiteSpace($releaseKey)) {
    $sigAlg = 'hmac-sha256'
    $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,[System.Text.Encoding]::UTF8.GetBytes($releaseKey.Trim()))
    try { $sigVal = ([BitConverter]::ToString($hmac.ComputeHash($canonicalBytes))).Replace('-', '').ToLowerInvariant() } finally { $hmac.Dispose() }
}
$releaseManifest = [ordered]@{
    formatVersion = 1
    appVersion = $appVer
    buildCommit = $buildCommit
    publishedAt = $publishedAt
    authenticodeSigned = [bool](-not [string]::IsNullOrWhiteSpace($SigningCertThumbprint))
    signature = [ordered]@{
        algorithm = $sigAlg
        canonicalSha256 = $canonicalSha
        signature = $sigVal
    }
    files = $releaseFiles
}
[System.IO.File]::WriteAllText(
    (Join-Path $Output 'release-manifest.json'),
    ($releaseManifest | ConvertTo-Json -Depth 6),
    [System.Text.UTF8Encoding]::new($false))
Write-DtOk "发布成功（含完整性清单 $sigAlg, $($releaseFiles.Count) 个文件）: $exe"
Write-Host "OUTPUT=$Output"
exit 0
