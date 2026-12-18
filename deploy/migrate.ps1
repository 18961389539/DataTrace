#Requires -Version 5.1
<#
.SYNOPSIS
  Trigger / verify idempotent DB schema migration for an install.
.DESCRIPTION
  Schema is applied by normal app startup and is idempotent on repeated execution:
    Config DB  : DatabaseSeeder -> EF MigrateAsync / bootstrap + SqliteSchema.AddColumnIfMissing
    Runtime DB : RuntimeDbFactory -> EnsureCreated + additive column/table patches
  Repeated runs never re-run destructive SQL. A successful run writes schema-state.json;
  if the marker already matches the current AppVersion and the instance is running, this script
  skips the restart and only verifies health. Use -Force to force stop+start anyway.
  Optional -MigrateOnly is NOT a separate host; it is an alias for stop+start (same path).
.EXAMPLE
  .\migrate.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [switch]$MigrateOnly,
    [switch]$Force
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

Write-Host "======== DataTrace migrate (idempotent startup schema) ========"
Write-DtInfo "InstallDir: $InstallDir"
Write-DtInfo "Mode: EF MigrateAsync/bootstrap + RuntimeSchema (idempotent; no manual SQL)"

$exe = Get-ExePath -InstallDir $InstallDir
$currentVersion = Get-DtAppVersion -ExePath $exe
if (-not $currentVersion) { $currentVersion = 'unknown' }
$schemaState = Read-DtSchemaState -InstallDir $InstallDir

# 已迁移检测：同一程序版本且上次迁移已成功、实例正在运行 -> 跳过重启，只做健康校验。
if (-not $Force -and -not $MigrateOnly -and $schemaState -and $schemaState.Status -eq 'Applied' -and
    [string]::Equals([string]$schemaState.AppVersion, $currentVersion, [StringComparison]::OrdinalIgnoreCase)) {
    $running = Test-DtInstanceRunning -InstallDir $InstallDir
    if ($running) {
        Write-DtOk "迁移已执行且版本一致（AppVersion=$currentVersion，AppliedAt=$($schemaState.AppliedAt)），跳过重复迁移/重启。"
        & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
        exit $LASTEXITCODE
    }
    Write-DtInfo "检测到迁移标记但实例未运行，继续执行启动迁移流程。"
} elseif ($Force) {
    Write-DtInfo "-Force: 忽略迁移标记，强制执行 stop + start + verify。"
} elseif ($schemaState -and $schemaState.Status -eq 'Applied') {
    Write-DtInfo "程序版本已变化（$($schemaState.AppVersion) -> $currentVersion），执行幂等迁移流程。"
}

if ($MigrateOnly) {
    Write-DtInfo "-MigrateOnly: restart only (same idempotent seeder path; no separate migrate host)"
}

& (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir -Force
if ($LASTEXITCODE -ne 0 -and (Test-DtInstanceRunning -InstallDir $InstallDir)) {
    Write-DtFail "目标实例未能停止（stop.ps1 exit $LASTEXITCODE），已中止迁移，未改动任何数据。"
    exit $LASTEXITCODE
}
Start-Sleep -Seconds 1
& (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir -Replace
if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 4) { exit $LASTEXITCODE }
Start-Sleep -Seconds 2
& (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
$verifyExit = $LASTEXITCODE
if ($verifyExit -eq 0) {
    Write-DtSchemaState -InstallDir $InstallDir -AppVersion $currentVersion -Status 'Applied'
    Write-DtOk "迁移标记已更新: schema-state.json（AppVersion=$currentVersion）"
}
exit $verifyExit