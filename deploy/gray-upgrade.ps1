#Requires -Version 5.1
<#
.SYNOPSIS
  灰度/金丝雀升级：预发布验证 → 版本兼容检查 → 备份后升级 → 健康检查 → 失败自动回滚 → 升级报告与失败告警。
.PARAMETER InstallDir
  生产客户安装目录（或与 -CustomerId 搭配）。
.PARAMETER PreprodInstallDir
  预发布环境安装目录；若提供，升级生产前先验证预发布环境健康与版本。
.PARAMETER PublishDir
  新版本发布目录（默认 deploy\publish，必要时发布）。
.PARAMETER AlertWebhook
  失败告警 Webhook（POST JSON）；未提供时写入错误日志/事件日志。
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [string]$PreprodInstallDir = '',
    [string]$PublishDir = '',
    [switch]$SkipPublish,
    [switch]$AllowInsecureHttp,
    [int]$MinFreeSpaceMB = 1024,
    [string]$AlertWebhook = '',
    [string]$ReportDirectory = '',
    [switch]$ForceCompatibility
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not $InstallDir) {
    if (-not $CustomerId) { Write-DtFail '请指定 -InstallDir 或 -CustomerId'; exit 1 }
    $InstallDir = Join-Path $InstallRoot $CustomerId
}
if (-not (Test-Path -LiteralPath $InstallDir)) { Write-DtFail "安装目录不存在: $InstallDir"; exit 1 }
if (-not $PublishDir) { $PublishDir = Join-Path $PSScriptRoot 'publish' }
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $InstallDir 'upgrade-reports' }
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null

$startedAt = Get-Date
$report = [ordered]@{
    kind = 'gray-upgrade'
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    installDir = $InstallDir
    preprodInstallDir = $PreprodInstallDir
    productVersion = (Get-DtRepoVersionInfo -RepoRoot (Get-DataTraceRepoRoot -ScriptDir $PSScriptRoot)).ProductVersion
    steps = @()
    success = $false
    rolledBack = $false
    failure = $null
}
function Add-Step([string]$Name, [bool]$Ok, [string]$Detail = '') {
    $script:report.steps += [pscustomobject]@{ name = $Name; ok = $Ok; detail = $Detail; atUtc = [DateTime]::UtcNow.ToString('o') }
    if ($Ok) { Write-DtOk "$Name — $Detail" } else { Write-DtFail "$Name — $Detail" }
}
function Save-Report {
    $path = Join-Path $ReportDirectory ("gray-upgrade-{0}.json" -f $startedAt.ToString('yyyyMMdd-HHmmss'))
    $script:report.finishedAtUtc = [DateTime]::UtcNow.ToString('o')
    $script:report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $path -Encoding UTF8
    Write-Host "UPGRADE_REPORT=$path"
    return $path
}
function Send-FailureAlert([string]$Message, [string]$ReportPath) {
    Write-DtFail "升级失败告警：$Message"
    try {
        if (Test-DtElevated) {
            if (-not [System.Diagnostics.EventLog]::SourceExists('DataTrace')) {
                New-EventLog -LogName Application -Source 'DataTrace' -ErrorAction SilentlyContinue
            }
            if ([System.Diagnostics.EventLog]::SourceExists('DataTrace')) {
                Write-EventLog -LogName Application -Source 'DataTrace' -EntryType Error -EventId 2001 `
                    -Message "DataTrace 灰度升级失败: $Message（报告: $ReportPath）"
            }
        }
    } catch { }
    if ($AlertWebhook) {
        try {
            $payload = [pscustomobject]@{
                source = 'DataTrace'
                eventType = 'upgrade-failed'
                message = $Message
                reportPath = $ReportPath
                installDir = $InstallDir
                generatedAtUtc = [DateTime]::UtcNow.ToString('o')
            } | ConvertTo-Json -Depth 5
            Invoke-RestMethod -Uri $AlertWebhook -Method Post -ContentType 'application/json; charset=utf-8' -Body $payload -TimeoutSec 10 | Out-Null
            Write-DtInfo "已发送升级失败告警到 $AlertWebhook"
        } catch {
            Write-DtWarn "发送升级失败告警失败: $($_.Exception.Message)"
        }
    }
}

$meta = Read-CustomerMeta -InstallDir $InstallDir
$port = [int]$meta.Port
$prevVersion = Get-DtAppVersion -ExePath (Join-Path $InstallDir 'DataTrace.Web.exe')
if (-not $prevVersion) { $prevVersion = [string]$meta.AppVersion }
$report['previousVersion'] = $prevVersion

# 1) 预发布环境验证
if ($PreprodInstallDir) {
    if (-not (Test-Path -LiteralPath $PreprodInstallDir)) {
        Add-Step 'preprod-verify' $false "预发布目录不存在: $PreprodInstallDir"
        $path = Save-Report
        Send-FailureAlert '预发布目录不存在' $path
        exit 1
    }
    & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $PreprodInstallDir
    $preprodOk = ($LASTEXITCODE -eq 0)
    Add-Step 'preprod-verify' $preprodOk "verify.ps1 on $PreprodInstallDir"
    if (-not $preprodOk) {
        $path = Save-Report
        Send-FailureAlert '预发布环境验证失败，已中止生产升级' $path
        exit 1
    }
} else {
    Add-Step 'preprod-verify' $true '未提供预发布环境，跳过（由升级前 preflight 与后续健康检查兜底）'
}

# 2) 发布新构建（可选）并做版本兼容检查
$needPublish = -not $SkipPublish
if ($needPublish) {
    & (Join-Path $PSScriptRoot 'publish.ps1') -Output $PublishDir -MinFreeSpaceMB $MinFreeSpaceMB
    if ($LASTEXITCODE -ne 0) {
        Add-Step 'publish' $false "publish.ps1 exit $LASTEXITCODE"
        $path = Save-Report
        Send-FailureAlert '发布新版本失败' $path
        exit 1
    }
    Add-Step 'publish' $true $PublishDir
} else {
    Add-Step 'publish' $true "使用已有发布目录 $PublishDir"
}
if (-not (Test-Path -LiteralPath (Join-Path $PublishDir 'DataTrace.Web.exe'))) {
    Add-Step 'version-compatibility' $false "发布目录缺少 DataTrace.Web.exe: $PublishDir"
    $path = Save-Report
    Send-FailureAlert '发布产物缺失' $path
    exit 1
}
$newVersion = Get-DtAppVersion -ExePath (Join-Path $PublishDir 'DataTrace.Web.exe')
$report['newVersion'] = $newVersion
$compatible = $true
$compatDetail = "旧版本=$prevVersion 新版本=$newVersion"
if ($prevVersion -and $newVersion) {
    try {
        $pv = [version]($prevVersion -split '\+')[0]
        $nv = [version]($newVersion -split '\+')[0]
        if ($nv.Major -ne $pv.Major) {
            $compatible = $false
            $compatDetail += '（主版本变化，需要人工确认数据库/配置兼容）'
        } elseif ($nv -lt $pv) {
            $compatible = $false
            $compatDetail += '（目标版本低于当前版本，禁止自动降级；请使用 rollback.ps1）'
        }
    } catch {
        $compatDetail += '（版本号无法解析，按需人工确认）'
    }
}
if (-not $compatible -and -not $ForceCompatibility) {
    Add-Step 'version-compatibility' $false $compatDetail
    $path = Save-Report
    Send-FailureAlert "版本兼容检查失败: $compatDetail" $path
    exit 1
}
Add-Step 'version-compatibility' $true $compatDetail

# 3) 备份后升级（upgrade.ps1 内完成停止/备份/替换/启动/校验）
$upgradeArgs = @{
    InstallDir = $InstallDir; PublishDir = $PublishDir; SkipPublish = $true
    MinFreeSpaceMB = $MinFreeSpaceMB
}
if ($AllowInsecureHttp) { $upgradeArgs['AllowInsecureHttp'] = $true }
$upgradeLog = Join-Path $ReportDirectory ("gray-upgrade-{0}.log" -f $startedAt.ToString('yyyyMMdd-HHmmss'))
$upgradeOutput = & (Join-Path $PSScriptRoot 'upgrade.ps1') @upgradeArgs 2>&1 | Tee-Object -FilePath $upgradeLog
$upgradeCode = $LASTEXITCODE
$report['upgradeLog'] = $upgradeLog
$backupPath = ''
foreach ($line in @($upgradeOutput)) {
    $text = [string]$line
    if ($text -match 'Backup:\s*(.+)$') { $backupPath = $Matches[1].Trim() }
}
if ($backupPath) { $report['backupPath'] = $backupPath }

if ($upgradeCode -eq 0) {
    Add-Step 'backup-and-upgrade' $true "升级成功，备份: $backupPath"
    # 健康检查（upgrade.ps1 默认已 verify，这里做一次独立健康确认）
    $healthOk = $false
    try {
        & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
        $healthOk = ($LASTEXITCODE -eq 0)
    } catch { $healthOk = $false }
    Add-Step 'health-check' $healthOk "verify.ps1 after upgrade"
    if ($healthOk) {
        $report['success'] = $true
        $path = Save-Report
        exit 0
    }
    $report['failure'] = '升级后健康检查失败'
} else {
    Add-Step 'backup-and-upgrade' $false "upgrade.ps1 exit $upgradeCode"
    $report['failure'] = "upgrade.ps1 失败（exit $upgradeCode）"
}

# 4) 自动回滚
if (-not $backupPath) {
    $latestBackup = Get-ChildItem -Path (Join-Path $InstallDir 'backups') -Directory -Filter 'upgrade-*' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($latestBackup) { $backupPath = $latestBackup.FullName }
}
$rollbackOk = $false
if ($backupPath -and (Test-Path -LiteralPath $backupPath)) {
    $report['backupPath'] = $backupPath
    & (Join-Path $PSScriptRoot 'rollback.ps1') -InstallDir $InstallDir -BackupDir $backupPath -RestoreData
    $rollbackOk = ($LASTEXITCODE -eq 0)
    try {
        & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) { $rollbackOk = $false }
    } catch { $rollbackOk = $false }
    Add-Step 'auto-rollback' $rollbackOk "回滚到 $backupPath"
    $report['rolledBack'] = $true
    $report['rollbackOk'] = $rollbackOk
} else {
    Add-Step 'auto-rollback' $false '未找到可用升级备份，无法自动回滚'
}
$path = Save-Report
$rollbackLabel = if ($rollbackOk) { '成功回滚' } else { '尝试回滚失败' }
Send-FailureAlert "升级失败并已${rollbackLabel}: $($report.failure)" $path
exit 1
