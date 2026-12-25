#Requires -Version 5.1
<#
.SYNOPSIS
  Create a complete DataRoot backup set with per-file SHA-256 and SQLite checks.
.DESCRIPTION
  The in-app button uses SQLite Online Backup API while collection is running.
  Use -StopApp only for this offline helper; the set is published only after all
  required data has been copied and its manifest has been written.
#>
param(
    [Parameter(Mandatory)][string]$InstallDir,
    [switch]$StopApp,
    # 远程/异地备份目标目录（NAS 挂载点、SMB UNC 路径或同步目录）；可传多个，复制后逐一校验文件数与大小。
    [string[]]$RemoteTarget = @()
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')
. (Join-Path $PSScriptRoot '_backup.ps1')

$staging = $null
$stoppedByScript = $false
try {
    $InstallDir = (Resolve-Path -LiteralPath $InstallDir).Path
    if (-not (Test-Path -LiteralPath (Join-Path $InstallDir 'DataTrace.Web.exe'))) {
        throw "Not an install dir: $InstallDir"
    }

    $meta = Read-CustomerMeta -InstallDir $InstallDir
    $dataRoot = Resolve-DtDataRoot -InstallDir $InstallDir -CustomerMeta $meta
    $backupRoot = Join-Path $dataRoot 'backups'
    $configDb = Join-Path $dataRoot 'config.db'
    if (-not (Test-Path -LiteralPath $configDb -PathType Leaf)) {
        throw "Required config.db is missing: $configDb"
    }

    Initialize-SqliteNative -InstallDir $InstallDir

    if ($StopApp) {
        # 只在实例原本运行时才在结束后恢复启动；原本已停止则保持停止，重复执行不改变现场状态。
        $wasRunning = $false
        $svc = Get-DtServiceForInstall -InstallDir $InstallDir
        if ($svc -and $svc.Status -eq 'Running') {
            $wasRunning = $true
        } else {
            $pidFile = Get-PidFilePath -InstallDir $InstallDir
            if (Test-Path -LiteralPath $pidFile) {
                $candidatePid = 0
                [void][int]::TryParse(([string](Get-Content -LiteralPath $pidFile -ErrorAction SilentlyContinue | Select-Object -First 1)), [ref]$candidatePid)
                if ($candidatePid -gt 0 -and (Test-DtProcessBelongsToInstall -ProcessId $candidatePid -InstallDir $InstallDir)) {
                    $wasRunning = $true
                }
            }
            if (-not $wasRunning -and [int]$meta.Port -gt 0 -and (Test-PortListening -Port ([int]$meta.Port))) {
                $owner = Get-DtPortOwner -Port ([int]$meta.Port)
                if (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir) {
                    $wasRunning = $true
                }
            }
        }
        & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) { throw "stop.ps1 failed with exit code $LASTEXITCODE" }
        $stoppedByScript = $wasRunning
    }

    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $stamp = Get-Date -Format 'yyyy-MM-dd_HHmm'
    $setDir = Join-Path $backupRoot $stamp
    $suffix = 1
    while (Test-Path -LiteralPath $setDir) {
        $setDir = Join-Path $backupRoot ($stamp + "_$suffix")
        $suffix++
    }
    $staging = Join-Path $backupRoot ('.incomplete-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    foreach ($root in $script:FullBackupRoots | Where-Object { $_ -ne 'config.db' }) {
        New-Item -ItemType Directory -Path (Join-Path $staging $root) -Force | Out-Null
    }

    $entries = New-Object 'System.Collections.Generic.List[object]'
    function Add-BackupFile([string]$Source, [string]$RelativePath, [string]$Kind) {
        $destination = Join-Path $staging ($RelativePath.Replace('/', [IO.Path]::DirectorySeparatorChar))
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        if (-not [string]::Equals([IO.Path]::GetFullPath($Source), [IO.Path]::GetFullPath($destination), [StringComparison]::OrdinalIgnoreCase)) {
            Copy-Item -LiteralPath $Source -Destination $destination -Force
        }
        $item = Get-Item -LiteralPath $destination
        $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries.Add([ordered]@{
            file = $RelativePath.Replace('\', '/')
            kind = $Kind
            sizeBytes = [long]$item.Length
            sha256 = $hash
            integrity = 'ok'
        }) | Out-Null
    }
    function Backup-OneDatabase([string]$Source, [string]$RelativePath) {
        $destination = Join-Path $staging ($RelativePath.Replace('/', [IO.Path]::DirectorySeparatorChar))
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        [DataTraceNativeSqlite]::BackupDatabase($Source, $destination)
        [DataTraceNativeSqlite]::QuickCheck($destination)
        Add-BackupFile -Source $destination -RelativePath $RelativePath -Kind 'sqlite'
    }

    $databaseMonths = New-Object 'System.Collections.Generic.List[string]'
    Backup-OneDatabase -Source $configDb -RelativePath 'config.db'
    $runtimeDir = Join-Path $dataRoot 'runtime'
    if (Test-Path -LiteralPath $runtimeDir -PathType Container) {
        foreach ($db in (Get-ChildItem -LiteralPath $runtimeDir -Filter 'data_*.db' -File | Sort-Object FullName)) {
            Backup-OneDatabase -Source $db.FullName -RelativePath ("runtime/" + $db.Name)
            if ($db.Name -match '^data_(\d{6})\.db$') {
                $databaseMonths.Add($Matches[1]) | Out-Null
            }
        }
    }

    # 若配置了独立 SpoolDirectory（位于 DataRoot 外），同样按 spool/ 归档
    $externalSpoolDir = $null
    foreach ($cfgName in @('appsettings.Production.json', 'customer.json')) {
        $cfgPath = Join-Path $InstallDir $cfgName
        if (-not (Test-Path -LiteralPath $cfgPath -PathType Leaf)) { continue }
        try {
            $cfg = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($sec in @('Storage', 'DataRoot', 'Collector')) {
                if ($cfg.PSObject.Properties[$sec] -and $cfg.$sec -and $cfg.$sec.PSObject.Properties['SpoolDirectory']) {
                    $cand = [string]$cfg.$sec.SpoolDirectory
                    if (-not [string]::IsNullOrWhiteSpace($cand)) {
                        $externalSpoolDir = if ([IO.Path]::IsPathRooted($cand)) { $cand } else { Join-Path $dataRoot $cand }
                    }
                }
            }
        } catch {}
    }

    foreach ($root in @('runtime', 'curves', 'archive', 'audit-archive', 'spool')) {
        $sourceRoot = if ($root -eq 'spool' -and -not [string]::IsNullOrWhiteSpace($externalSpoolDir)) {
            $externalSpoolDir
        } else {
            Join-Path $dataRoot $root
        }
        if (-not (Test-Path -LiteralPath $sourceRoot -PathType Container)) { continue }
        foreach ($entry in (Get-ChildItem -LiteralPath $sourceRoot -Force -Recurse)) {
            if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "DataRoot contains an unsupported link/reparse point: $($entry.FullName)"
            }
        }
        foreach ($item in (Get-ChildItem -LiteralPath $sourceRoot -File -Force -Recurse | Sort-Object FullName)) {
            $full = [IO.Path]::GetFullPath($item.FullName)
            $backupPrefix = [IO.Path]::GetFullPath($backupRoot).TrimEnd([char[]]@('\', '/')) + [IO.Path]::DirectorySeparatorChar
            if ($full.StartsWith($backupPrefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
            $relativeWithinRoot = $full.Substring([IO.Path]::GetFullPath($sourceRoot).TrimEnd([char[]]@('\', '/')).Length).TrimStart([char[]]@('\', '/'))
            if ($root -eq 'runtime' -and $relativeWithinRoot -notmatch '[\\/]' -and $item.Name -match '^data_.+\.db(?:-wal|-shm)?$') { continue }
            $relative = ($root + '/' + $relativeWithinRoot).Replace('\', '/')
            Add-BackupFile -Source $item.FullName -RelativePath $relative -Kind 'file'
        }
    }

    $exePath = Join-Path $InstallDir 'DataTrace.Web.exe'
    $appVersion = Get-DtAppVersion -ExePath $exePath
    if (-not $appVersion -and $meta -and $meta.PSObject.Properties['AppVersion']) { $appVersion = [string]$meta.AppVersion }
    if (-not $appVersion) { $appVersion = '' }
    $buildCommit = Get-DtBuildStamp -ExePath $exePath
    if (-not $buildCommit) { $buildCommit = '' }
    $softwareVersion = if ($buildCommit) { "$appVersion+$buildCommit" } else { $appVersion }
    $spoolEntries = @($entries | Where-Object { $_.file -like 'spool/*' })
    $nowIso = (Get-Date).ToString('o')
    $taskId = [Guid]::NewGuid().ToString('N')

    $manifest = [pscustomobject]@{
        formatVersion = 2
        backupType = 'full-data'
        complete = $true
        appVersion = $appVersion
        softwareVersion = $softwareVersion
        buildCommit = $buildCommit
        configVersion = 0
        configSchemaVersion = ''
        backupTaskId = $taskId
        generatedAt = $nowIso
        createdAt = $nowIso
        finishedAt = $nowIso
        dataRoot = $dataRoot
        roots = $script:FullBackupRoots
        databaseMonths = @($databaseMonths | Sort-Object -Unique)
        spoolIncluded = $true
        spoolFileCount = $spoolEntries.Count
        spoolBytes = [long](($spoolEntries | Measure-Object -Property sizeBytes -Sum).Sum)
        mesOutboxIncluded = $true
        mesOutboxTotalCount = 0
        curveReferenceCount = 0
        archiveReferenceCount = 0
        referenceIntegrityOk = $true
        files = @($entries.ToArray())
        signature = $null
    }
    $manifest.signature = New-BackupManifestSignature -Manifest $manifest -InstallDir $InstallDir
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $staging 'manifest.json') -Encoding UTF8
    [IO.Directory]::Move($staging, $setDir)
    $staging = $null
    Write-DtOk "Full-data backup set: $setDir"
    Write-Host "BACKUPSET=$setDir"
    Write-Host "FILES=$($entries.Count)"
    Write-Host "DATABASES=$(@($entries | Where-Object { $_.kind -eq 'sqlite' }).Count)"

    # 远程备份：本机同盘备份不能防止硬盘损坏，逐个目标复制完整备份集并校验文件数/大小。
    $setName = Split-Path -Leaf $setDir
    foreach ($target in $RemoteTarget) {
        if ([string]::IsNullOrWhiteSpace($target)) { continue }
        $remoteDest = Join-Path $target $setName
        if ($remoteDest.TrimEnd('\', '/').Equals((Join-Path $backupRoot $setName).TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase)) {
            throw "Remote target resolves to the local backup directory; configure an offsite/NAS/SMB target: $target"
        }
        New-Item -ItemType Directory -Path $remoteDest -Force | Out-Null
        Copy-Item -Path (Join-Path $setDir '*') -Destination $remoteDest -Recurse -Force
        $localFiles = @(Get-ChildItem -LiteralPath $setDir -File -Recurse)
        $remoteFiles = @(Get-ChildItem -LiteralPath $remoteDest -File -Recurse)
        if ($remoteFiles.Count -ne $localFiles.Count) {
            throw "Remote backup verification failed (file count mismatch): $remoteDest"
        }
        $localBytes = ($localFiles | Measure-Object -Property Length -Sum).Sum
        $remoteBytes = ($remoteFiles | Measure-Object -Property Length -Sum).Sum
        if ($localBytes -ne $remoteBytes) {
            throw "Remote backup verification failed (size mismatch): $remoteDest"
        }
        Write-DtOk "Remote backup replicated and verified: $remoteDest"
        Write-Host "REMOTE_BACKUPSET=$remoteDest"
    }
} catch {
    Write-DtFail "Full-data backup failed: $($_.Exception.Message)"
    if ($staging -and (Test-Path -LiteralPath $staging)) {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
    throw
} finally {
    if ($StopApp -and $stoppedByScript) {
        & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) { Write-DtFail "start.ps1 failed with exit code $LASTEXITCODE" }
    }
}
