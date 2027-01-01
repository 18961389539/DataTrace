#Requires -Version 5.1
<#
.SYNOPSIS
  Rollback after upgrade: restore binaries (and optionally data) from backups\upgrade-* folder.
.NOTES
  Schema changes are applied by the current EF migration chain. Prefer restoring binaries + data together
  from the same backup if a destructive migration ever exists. Today migrations are additive;
  rolling back binaries alone is usually enough if data was not corrupted.
.PARAMETER InstallDir
  Customer install directory
.PARAMETER BackupDir
  Path to backups\upgrade-yyyyMMdd-HHmmss (required unless -List)
.PARAMETER RestoreData
  Also restore configured DataRoot payload from backup (overwrites current data after safety rename)
.PARAMETER List
  List available upgrade backups under InstallDir\backups
.EXAMPLE
  .\rollback.ps1 -InstallDir D:\Apps\DataTrace\CustomerA -List
  .\rollback.ps1 -InstallDir D:\Apps\DataTrace\CustomerA -BackupDir D:\Apps\DataTrace\CustomerA\backups\upgrade-20260101-120000
  .\rollback.ps1 -InstallDir D:\Apps\DataTrace\CustomerA -BackupDir ... -RestoreData
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [string]$BackupDir = '',
    [switch]$RestoreData,
    [switch]$Auto,
    [switch]$List,
    [switch]$SkipStart,
    [switch]$SkipVerify
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not $InstallDir) {
    if (-not $CustomerId) { Write-DtFail "Specify -InstallDir or -CustomerId"; exit 1 }
    $InstallDir = Join-Path $InstallRoot $CustomerId
}
if (-not (Test-Path -LiteralPath $InstallDir)) {
    Write-DtFail "Install dir missing: $InstallDir"
    exit 1
}

$backupsRoot = Join-Path $InstallDir 'backups'
if ($List) {
    Write-Host "======== Upgrade backups ========"
    if (-not (Test-Path -LiteralPath $backupsRoot)) {
        Write-DtWarn "No backups folder: $backupsRoot"
        exit 0
    }
    Get-ChildItem -LiteralPath $backupsRoot -Directory -Filter 'upgrade-*' |
        Sort-Object Name -Descending |
        ForEach-Object {
            $m = Join-Path $_.FullName 'backup-manifest.json'
            $ver = ''
            if (Test-Path $m) {
                try { $ver = (Get-Content $m -Raw -Encoding UTF8 | ConvertFrom-Json).AppVersion } catch {}
            }
            Write-Host ("  {0}  version={1}" -f $_.FullName, $(if ($ver) { $ver } else { '?' }))
        }
    exit 0
}

if (-not $BackupDir) {
    $pendingUpgrade = Read-DtUpgradeState -InstallDir $InstallDir
    if ($pendingUpgrade -and $pendingUpgrade.PSObject.Properties['BackupDir'] -and -not [string]::IsNullOrWhiteSpace([string]$pendingUpgrade.BackupDir)) {
        $BackupDir = [string]$pendingUpgrade.BackupDir
        Write-DtWarn "检测到未完成的升级状态（stage=$($pendingUpgrade.Stage)），自动定位升级前备份：$BackupDir"
        if (-not $RestoreData) {
            $mPath = Join-Path $BackupDir 'backup-manifest.json'
            if (Test-Path -LiteralPath $mPath -PathType Leaf) {
                try {
                    $mObj = Get-Content -LiteralPath $mPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($mObj.PSObject.Properties['DataIncluded'] -and [bool]$mObj.DataIncluded) {
                        $RestoreData = $true
                        Write-DtInfo "自动启用 -RestoreData 以恢复升级前数据快照"
                    }
                } catch {}
            }
        }
    } elseif ($Auto) {
        $latestUpgrade = Get-ChildItem -LiteralPath $backupsRoot -Directory -Filter 'upgrade-*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1
        if ($latestUpgrade) {
            $BackupDir = $latestUpgrade.FullName
            Write-DtInfo "Auto 模式选取最新升级备份：$BackupDir"
        }
    }
}

if (-not $BackupDir) {
    Write-DtFail "Specify -BackupDir (or -Auto / -List). Example: .\rollback.ps1 -InstallDir ... -List"
    exit 1
}
if (-not (Test-Path -LiteralPath $BackupDir)) {
    Write-DtFail "BackupDir missing: $BackupDir"
    exit 1
}
$binSrc = Join-Path $BackupDir 'binaries'
if (-not (Test-Path -LiteralPath $binSrc)) {
    Write-DtFail "Backup missing binaries\: $binSrc"
    exit 1
}

$meta = $null
if (Test-Path (Get-CustomerMetaPath -InstallDir $InstallDir)) {
    $meta = Read-CustomerMeta -InstallDir $InstallDir
}
$port = if ($meta) { [int]$meta.Port } else { 0 }

Write-Host "======== DataTrace rollback ========"
Write-DtInfo "InstallDir : $InstallDir"
Write-DtInfo "BackupDir  : $BackupDir"
Write-DtInfo "RestoreData: $RestoreData"
Write-DtWarn "Schema is forward-only (additive columns). Restore binaries+data together if unsure."

& (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir -Force
if ($LASTEXITCODE -ne 0 -and (Test-DtInstanceRunning -InstallDir $InstallDir)) {
    Write-DtFail "目标实例未能停止（stop.ps1 exit $LASTEXITCODE），已中止回滚，未改动任何文件。"
    exit $LASTEXITCODE
}
Start-Sleep -Seconds 1

Write-DtInfo "Restoring binaries from backup..."
$currentBinaryData = Resolve-DtDataRoot -InstallDir $InstallDir -CustomerMeta $meta
$currentExclusions = Get-DtRobocopyDataExclusions -InstallDir $InstallDir -DataRootPath $currentBinaryData
$backupBinaryMeta = if (Test-Path -LiteralPath (Join-Path $BackupDir 'customer.json')) { Read-CustomerMeta -InstallDir $BackupDir } else { $null }
$backupDataRootSetting = Get-DtDataRootSetting -InstallDir $BackupDir -CustomerMeta $backupBinaryMeta
$backupBinaryData = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $backupDataRootSetting
$backupExclusions = Get-DtRobocopyDataExclusions -InstallDir $InstallDir -DataRootPath $backupBinaryData
$dataExclusions = @($currentExclusions + $backupExclusions | Select-Object -Unique)
$rcArgs = @(
    $binSrc, $InstallDir,
    '/E', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS',
    '/XD', 'branding', 'backups'
) + $dataExclusions + @(
    '/XF', 'customer.json', 'appsettings.Production.json', '.datatrace.pid',
    'console.out.log', 'console.err.log', 'version.json'
)
& robocopy @rcArgs | Out-Null
if ($LASTEXITCODE -ge 8) {
    Write-DtFail "restore binaries robocopy failed: $LASTEXITCODE"
    exit 1
}

# Restore customer.json / Production / version from backup snapshot (preserves SiteName of that era)
foreach ($name in @('customer.json', 'appsettings.Production.json', 'version.json')) {
    $src = Join-Path $BackupDir $name
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $InstallDir $name) -Force
        Write-DtInfo "Restored $name"
    }
}

if ($RestoreData) {
    $manifestPath = Join-Path $BackupDir 'backup-manifest.json'
    $manifest = $null
    if (Test-Path -LiteralPath $manifestPath) {
        try { $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json }
        catch { Write-DtFail "Invalid backup manifest: $manifestPath"; exit 1 }
    }
    $snapshotMetaPath = Join-Path $BackupDir 'customer.json'
    $snapshotMeta = $null
    if (Test-Path -LiteralPath $snapshotMetaPath) {
        try { $snapshotMeta = Get-Content -LiteralPath $snapshotMetaPath -Raw -Encoding UTF8 | ConvertFrom-Json }
        catch { Write-DtFail "Invalid backup customer.json: $snapshotMetaPath"; exit 1 }
    }
    $dataBackupFolder = Get-DtUpgradeBackupDataFolder
    if ($manifest -and $manifest.PSObject.Properties['DataBackupPath'] -and
        -not [string]::IsNullOrWhiteSpace([string]$manifest.DataBackupPath)) {
        $manifestFolder = [string]$manifest.DataBackupPath
        if ([IO.Path]::IsPathRooted($manifestFolder)) {
            Write-DtFail "Backup DataBackupPath must be relative to the backup set: $manifestFolder"
            exit 1
        }
        $dataBackupFolder = $manifestFolder
    }
    $backupRootFull = [IO.Path]::GetFullPath($BackupDir).TrimEnd('\')
    $dataBak = [IO.Path]::GetFullPath((Join-Path $BackupDir $dataBackupFolder))
    if (-not $dataBak.StartsWith($backupRootFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
        Write-DtFail "Backup DataBackupPath escapes the backup set: $dataBackupFolder"
        exit 1
    }
    if (-not (Test-Path -LiteralPath $dataBak -PathType Container)) {
        Write-DtFail "Backup has no configured data payload folder: $dataBak"
        exit 1
    }
    $snapshotRoot = $null
    if ($snapshotMeta) {
        $snapshotDataRootSetting = Get-DtDataRootSetting -InstallDir $BackupDir -CustomerMeta $snapshotMeta
        $snapshotRoot = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $snapshotDataRootSetting
    }
    if ($manifest -and $manifest.PSObject.Properties['DataRootPath'] -and
        -not [string]::IsNullOrWhiteSpace([string]$manifest.DataRootPath)) {
        $dataDir = [System.IO.Path]::GetFullPath([string]$manifest.DataRootPath)
        if ($snapshotRoot -and -not [string]::Equals($dataDir.TrimEnd('\'), $snapshotRoot.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
            Write-DtFail "Backup DataRoot metadata mismatch: manifest=$dataDir customer.json=$snapshotRoot"
            exit 1
        }
    } elseif ($snapshotRoot) {
        # Legacy upgrade backups have no manifest path; use the saved deployment setting, never InstallDir\data by assumption.
        $dataDir = $snapshotRoot
    } else {
        Write-DtFail "Backup does not identify its DataRoot; refusing to restore into an assumed directory."
        exit 1
    }

    Write-DtInfo "Restore source: $dataBak"
    Write-DtInfo "Restore target: $dataDir"
    $validatedRestoreRoot = [IO.Path]::GetFullPath($dataDir).TrimEnd('\')
    $validatedBackupPath = [IO.Path]::GetFullPath($BackupDir).TrimEnd('\')
    if ([string]::Equals($validatedRestoreRoot, $validatedBackupPath, [StringComparison]::OrdinalIgnoreCase) -or
        $validatedBackupPath.StartsWith($validatedRestoreRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Restore backup must not be contained in the DataRoot being replaced.'
    }
    $bad = $null
    if (Test-Path -LiteralPath $dataDir) {
        $bad = $dataDir.TrimEnd('\') + "-bad-" + (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        Write-DtWarn "Moving current data to $bad"
        Move-Item -LiteralPath $dataDir -Destination $bad -Force
    }
    $dataParent = Split-Path -Parent $dataDir
    if ($dataParent) { New-Item -ItemType Directory -Path $dataParent -Force | Out-Null }
    New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
    & robocopy $dataBak $dataDir /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
    $restoreRc = $LASTEXITCODE
    if ($restoreRc -ge 8) {
        $partial = $dataDir.TrimEnd('\') + "-restore-failed-" + (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
        if (Test-Path -LiteralPath $dataDir) {
            Move-Item -LiteralPath $dataDir -Destination $partial -Force
        }
        if ($bad -and (Test-Path -LiteralPath $bad)) {
            Move-Item -LiteralPath $bad -Destination $dataDir -Force
            Write-DtWarn "Restore failed; the pre-rollback DataRoot was put back. Partial restore preserved at $partial"
        } else {
            Write-DtWarn "Restore failed; partial data preserved at $partial"
        }
        Write-DtFail "restore data robocopy failed: $restoreRc"
        exit 1
    }
    $restoreManifest = [ordered]@{
        RestoredAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        DataBackupPath = (Resolve-Path -LiteralPath $dataBak).Path
        DataRootTarget = $dataDir
        InstallDir = [System.IO.Path]::GetFullPath($InstallDir)
    }
    [System.IO.File]::WriteAllText(
        (Join-Path $BackupDir 'rollback-restore-manifest.json'),
        ($restoreManifest | ConvertTo-Json -Depth 5),
        [System.Text.UTF8Encoding]::new($false))
    Write-DtOk "configured DataRoot restored from backup"
} else {
    Write-DtInfo "Configured DataRoot left as-is (pass -RestoreData to restore DB from backup)"
}

$restoredVer = Get-DtAppVersion -ExePath (Join-Path $InstallDir 'DataTrace.Web.exe')
if ($restoredVer) {
    Write-VersionMeta -InstallDir $InstallDir -AppVersion $restoredVer -PreviousVersion 'rollback' `
        -BuildStamp (Get-DtBuildStamp -ExePath (Join-Path $InstallDir 'DataTrace.Web.exe'))
    Update-CustomerMetaVersion -InstallDir $InstallDir -AppVersion $restoredVer -PreviousVersion 'rollback'
}

if (-not $SkipStart) {
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir -Replace
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 4) { exit $LASTEXITCODE }
    Start-Sleep -Seconds 2
    if (-not $SkipVerify) {
        & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        # 回滚后旧版本已成功启动并校验，更新迁移标记，避免 migrate.ps1 对已应用版本重复重启。
        $markerVersion = if ($restoredVer) { $restoredVer } else { 'unknown' }
        Write-DtSchemaState -InstallDir $InstallDir -AppVersion $markerVersion -Status 'Applied' -Note 'rollback verified'
    }
}

Clear-DtUpgradeState -InstallDir $InstallDir
Write-DtOk "Rollback complete; version=$(if ($restoredVer) { $restoredVer } else { '?' })"
exit 0
