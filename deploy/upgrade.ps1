#Requires -Version 5.1
<#
.SYNOPSIS
  Safe in-place upgrade (升得了): stop this InstallDir only, backup, swap binaries, preserve data/branding/customer.json, restart + verify.
.PARAMETER InstallDir
  Customer install directory, e.g. D:\Apps\DataTrace\CustomerA
.PARAMETER CustomerId
  If InstallDir omitted: InstallRoot\CustomerId
.PARAMETER PublishDir
  Publish output (default deploy\publish). Rebuilds unless -SkipPublish.
.PARAMETER SkipPublish
  Use existing PublishDir without running publish.ps1
.PARAMETER SkipStart
  After binary swap, do not start (caller will start / service)
.PARAMETER SkipVerify
  Do not run verify.ps1 after start
.PARAMETER MinFreeSpaceMB
  磁盘可用空间最低要求，默认 1024 MB。
.PARAMETER SkipPreflight
  跳过发布前检查（仅用于紧急恢复，不建议日常使用）。
.EXAMPLE
  .\upgrade.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
  .\upgrade.ps1 -CustomerId CustomerA -SkipPublish
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [string]$PublishDir = '',
    [switch]$SkipPublish,
    [switch]$SkipStart,
    [switch]$SkipVerify,
    [int]$MinFreeSpaceMB = 1024,
    [switch]$AllowInsecureHttp,
    [switch]$SkipPreflight
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not $InstallDir) {
    if (-not $CustomerId) { Write-DtFail "Specify -InstallDir or -CustomerId"; exit 1 }
    $InstallDir = Join-Path $InstallRoot $CustomerId
}
if (-not (Test-Path -LiteralPath $InstallDir)) {
    Write-DtFail "Install dir missing: $InstallDir (run install.ps1 first)"
    exit 1
}

$meta = Read-CustomerMeta -InstallDir $InstallDir
$port = [int]$meta.Port
$cid = [string]$meta.CustomerId
if (-not $cid) { $cid = Split-Path $InstallDir -Leaf }

Write-Host "======== DataTrace upgrade (升得了) ========"
Write-DtInfo "InstallDir : $InstallDir"
Write-DtInfo "CustomerId : $cid"
Write-DtInfo "Port       : $port"

if (-not $SkipPreflight) {
    $publishDirForCheck = if ($PublishDir) { $PublishDir } else { Join-Path $PSScriptRoot 'publish' }
    $pfArgs = @{
        Mode = 'Upgrade'; InstallDir = $InstallDir; Port = $port
        Output = $publishDirForCheck; MinFreeSpaceMB = $MinFreeSpaceMB
    }
    if ($AllowInsecureHttp) { $pfArgs['AllowInsecureHttp'] = $true }
    & (Join-Path $PSScriptRoot 'preflight.ps1') @pfArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Never touch other ports (e.g. demo 5080) unless this install owns that port
$demoPort = 5080
$demoBefore = Test-PortListening -Port $demoPort
$demoPidBefore = if ($demoBefore) { Get-ListeningPid -Port $demoPort } else { $null }
if ($port -ne $demoPort -and $demoBefore) {
    Write-DtInfo "Demo port $demoPort running PID=$demoPidBefore (will not touch)"
}

$oldExe = Join-Path $InstallDir 'DataTrace.Web.exe'
# Prefer recorded AppVersion (customer.json / version.json) so ops stamps win over same-binary smoke/reinstall
$prevVersion = $null
if ($meta.PSObject.Properties['AppVersion'] -and $meta.AppVersion) {
    $prevVersion = [string]$meta.AppVersion
}
if (-not $prevVersion) {
    $vm = Read-VersionMeta -InstallDir $InstallDir
    if ($vm -and $vm.AppVersion) { $prevVersion = [string]$vm.AppVersion }
}
if (-not $prevVersion) {
    $prevVersion = Get-DtAppVersion -ExePath $oldExe
}
Write-DtInfo "Previous version: $(if ($prevVersion) { $prevVersion } else { '(unknown)' })"

# 1) Stop ONLY this InstallDir instance
Write-DtInfo "Stopping target instance only..."
& (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir -Force
if ($LASTEXITCODE -ne 0) {
    if (Test-DtInstanceRunning -InstallDir $InstallDir) {
        Write-DtFail "目标实例未能停止（stop.ps1 exit $LASTEXITCODE），已中止升级，未改动任何文件。"
        exit $LASTEXITCODE
    }
    Write-DtWarn "stop.ps1 exit $LASTEXITCODE; 实例已不存在，继续升级"
}
Start-Sleep -Seconds 1

# 2) Backup
$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
Write-DtInfo "Backing up data + binaries to backups\upgrade-$stamp ..."
$backupDir = Backup-DtUpgrade -InstallDir $InstallDir -Stamp $stamp
Write-DtUpgradeState -InstallDir $InstallDir -BackupDir $backupDir -Stage 'backup-complete' -PreviousVersion ([string]$prevVersion)
Write-DtOk "Backup: $backupDir"

# 3) Publish
if (-not $PublishDir) {
    $PublishDir = Join-Path $PSScriptRoot 'publish'
}
$needPublish = -not $SkipPublish
if ($needPublish) {
    Write-DtInfo "Publishing Release build..."
    & (Join-Path $PSScriptRoot 'publish.ps1') -Output $PublishDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    Write-DtInfo "SkipPublish: using existing $PublishDir"
}
if (-not (Test-Path (Join-Path $PublishDir 'DataTrace.Web.exe'))) {
    Write-DtFail "PublishDir missing DataTrace.Web.exe: $PublishDir"
    exit 1
}
$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path

$releaseManifestPath = Join-Path $PublishDir 'release-manifest.json'
if (Test-Path -LiteralPath $releaseManifestPath -PathType Leaf) {
    Write-DtInfo "Verifying release package manifest & signature..."
    $rm = Get-Content -LiteralPath $releaseManifestPath -Raw -Encoding UTF8 | ConvertFrom-DtJson
    $pubPrefix = $PublishDir.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $lines = @()
    foreach ($rf in @($rm.files)) {
        $rel = ([string]$rf.file).Replace('/', [IO.Path]::DirectorySeparatorChar)
        $fp = Join-Path $PublishDir $rel
        if (-not (Test-Path -LiteralPath $fp -PathType Leaf)) {
            Write-DtFail "Release package missing file: $($rf.file)"
            exit 1
        }
        $actualHash = (Get-FileHash -LiteralPath $fp -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -cne ([string]$rf.sha256).ToLowerInvariant()) {
            Write-DtFail "Release package tampered (SHA-256 mismatch): $($rf.file)"
            exit 1
        }
        $lines += "$($rf.file)|$($rf.sizeBytes)|$($rf.sha256)"
    }
    $canonical = ($lines -join "`n")
    $canonicalBytes = [System.Text.Encoding]::UTF8.GetBytes("appVersion=$($rm.appVersion)`nbuildCommit=$($rm.buildCommit)`npublishedAt=$($rm.publishedAt)`n$canonical")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $actualSha = ([BitConverter]::ToString($sha.ComputeHash($canonicalBytes))).Replace('-', '').ToLowerInvariant() } finally { $sha.Dispose() }
    if ($actualSha -cne ([string]$rm.signature.canonicalSha256).ToLowerInvariant()) {
        Write-DtFail "Release manifest canonical digest mismatch (tampered)"
        Write-DtFail "Expected canonicalSha256=$($rm.signature.canonicalSha256); actual=$actualSha; publishedAt=$($rm.publishedAt)"
        exit 1
    }
    if ([string]$rm.signature.algorithm -eq 'hmac-sha256') {
        $rk = $env:DATATRACE_RELEASE_SIGNING_KEY
        if ([string]::IsNullOrWhiteSpace($rk)) {
            Write-DtFail "Release manifest requires DATATRACE_RELEASE_SIGNING_KEY for HMAC verification"
            exit 1
        }
        $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,[System.Text.Encoding]::UTF8.GetBytes($rk.Trim()))
        try { $expectedSig = ([BitConverter]::ToString($hmac.ComputeHash($canonicalBytes))).Replace('-', '').ToLowerInvariant() } finally { $hmac.Dispose() }
        if ($expectedSig -cne ([string]$rm.signature.signature).ToLowerInvariant()) {
            Write-DtFail "Release manifest HMAC-SHA256 signature verification failed"
            exit 1
        }
    }
    if ([bool]$rm.authenticodeSigned) {
        $authSig = Get-AuthenticodeSignature -FilePath (Join-Path $PublishDir 'DataTrace.Web.exe')
        if ($authSig.Status -ne 'Valid') {
            Write-DtFail "DataTrace.Web.exe Authenticode signature invalid: $($authSig.Status)"
            exit 1
        }
    }
    Write-DtOk "Release package verified ($($rm.signature.algorithm), $($rm.files.Count) files)"
}

# 4) Copy binaries WITHOUT wiping data\ / branding\ / customer.json
Write-DtUpgradeState -InstallDir $InstallDir -BackupDir $backupDir -Stage 'swapping-binaries' -PreviousVersion ([string]$prevVersion)
Write-DtInfo "Copying binaries (preserve configured DataRoot/branding/customer.json)..."
$upgradeDataRootSetting = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $meta
$upgradeDataRoot = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $upgradeDataRootSetting
$upgradeDataExclusions = Get-DtRobocopyDataExclusions -InstallDir $InstallDir -DataRootPath $upgradeDataRoot
$rcArgs = @(
    $PublishDir, $InstallDir,
    '/E', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS',
    '/XD', 'branding', 'backups'
) + $upgradeDataExclusions + @(
    '/XF', 'customer.json', 'appsettings.Production.json', '.datatrace.pid',
    'console.out.log', 'console.err.log', 'version.json'
)
& robocopy @rcArgs | Out-Null
$rc = $LASTEXITCODE
if ($rc -ge 8) {
    Write-DtFail "robocopy failed, exit $rc"
    exit 1
}
Write-DtOk "Binaries updated"

# Keep Production appsettings / SiteName etc.: do NOT rewrite customer branding unless missing
$prodPath = Join-Path $InstallDir 'appsettings.Production.json'
if (-not (Test-Path -LiteralPath $prodPath)) {
    Write-DtWarn "appsettings.Production.json missing; rewriting from customer.json"
    $site = if ($meta.SiteName) { [string]$meta.SiteName } else { $cid }
    $dataRoot = $upgradeDataRootSetting
    $sim = $false
    if ($meta.PSObject.Properties['SimulatorAutoRun']) { $sim = [bool]$meta.SimulatorAutoRun }
    $logo = $null
    if ($meta.PSObject.Properties['LogoPath'] -and $meta.LogoPath) { $logo = [string]$meta.LogoPath }
    Write-ProductionAppsettings -InstallDir $InstallDir -Port $port -DataRoot $dataRoot `
        -CustomerId $cid -SiteName $site -SimulatorAutoRun:$sim -LogoPath $logo
}

# 5) Record versions (schema runs on next app start via DatabaseSeeder)
$newExe = Get-ExePath -InstallDir $InstallDir
$newVersion = Get-DtAppVersion -ExePath $newExe
if (-not $newVersion) { $newVersion = 'unknown' }
Write-VersionMeta -InstallDir $InstallDir -AppVersion $newVersion -PreviousVersion $prevVersion `
    -BuildStamp (Get-DtBuildStamp -ExePath $newExe)
Update-CustomerMetaVersion -InstallDir $InstallDir -AppVersion $newVersion -PreviousVersion $prevVersion
Write-DtOk "Version recorded: $prevVersion -> $newVersion (build $(Get-DtBuildStamp -ExePath $newExe))"

Write-DtInfo "DB schema: app startup runs idempotent EF MigrateAsync/bootstrap + RuntimeSchema (same as normal boot). No separate SQL required."

# 6) Start + verify
if (-not $SkipStart) {
    Write-DtUpgradeState -InstallDir $InstallDir -BackupDir $backupDir -Stage 'starting' -PreviousVersion ([string]$prevVersion) -TargetVersion $newVersion
    Write-DtInfo "Starting upgraded instance..."
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir -Replace
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 4) {
        Write-DtFail "start.ps1 failed exit $LASTEXITCODE; backup at $backupDir"
        Write-DtInfo "Rollback: .\rollback.ps1 -InstallDir `"$InstallDir`" -Auto"
        exit $LASTEXITCODE
    }
    Start-Sleep -Seconds 2

    if (-not $SkipVerify) {
        Write-DtUpgradeState -InstallDir $InstallDir -BackupDir $backupDir -Stage 'verifying' -PreviousVersion ([string]$prevVersion) -TargetVersion $newVersion
        & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) {
            Write-DtFail "verify failed; backup at $backupDir"
            Write-DtInfo "Rollback: .\rollback.ps1 -InstallDir `"$InstallDir`" -Auto"
            exit $LASTEXITCODE
        }
        # 启动并校验成功说明本次版本迁移已应用；migrate.ps1 可据此避免重复重启。
        Write-DtSchemaState -InstallDir $InstallDir -AppVersion $newVersion -Status 'Applied'
    }
}

Clear-DtUpgradeState -InstallDir $InstallDir

# Confirm demo untouched when this upgrade is not on 5080
$demoAfter = Test-PortListening -Port $demoPort
$demoPidAfter = if ($demoAfter) { Get-ListeningPid -Port $demoPort } else { $null }
if ($port -ne $demoPort -and $demoBefore) {
    if ($demoAfter -and ($demoPidBefore -eq $demoPidAfter)) {
        Write-DtOk "Demo port $demoPort still PID=$demoPidBefore (untouched)"
    } elseif ($demoAfter) {
        Write-DtWarn "Demo port $demoPort PID changed $demoPidBefore -> $demoPidAfter"
    } else {
        Write-DtFail "Demo port $demoPort stopped unexpectedly during upgrade"
        exit 2
    }
}

Write-Host ""
Write-DtOk "Upgrade complete: $prevVersion -> $newVersion"
Write-Host "BACKUP=$backupDir"
Write-Host "INSTALL_DIR=$InstallDir"
Write-Host "APP_VERSION=$newVersion"
exit 0
