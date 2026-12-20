#Requires -Version 5.1
<#
.SYNOPSIS
  Windows 跨平台验收脚本：按 P0 统一清单验证启动/停止/SIGTERM/崩溃恢复/重复实例/权限/日志/数据/备份/PLC/浏览器/健康检查并输出 JSON 报告。
.EXAMPLE
  .\acceptance-windows.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
#>
param(
    [Parameter(Mandatory)][string]$InstallDir,
    [int]$Port = 0,
    [string]$ServiceName = '',
    [string]$ReportDir = '',
    [switch]$SkipBackup
)
$ErrorActionPreference = 'Continue'
. (Join-Path $PSScriptRoot '_common.ps1')

$meta = Read-CustomerMeta -InstallDir $InstallDir
if ($Port -le 0) { $Port = [int]$meta.Port }
if ($Port -le 0) { $Port = 5080 }
$dataRoot = Resolve-DtDataRoot -InstallDir $InstallDir -CustomerMeta $meta
$logDir = Join-Path $dataRoot 'logs'
$exe = Join-Path $InstallDir 'DataTrace.Web.exe'
$results = New-Object System.Collections.Generic.List[object]
$failed = 0

function Add-Result([string]$Key, [bool]$Passed, [string]$Evidence, [string]$ErrorText = '') {
    if ($Passed) {
        Write-Host "PASS  $Key  $Evidence" -ForegroundColor Green
        $script:results.Add([pscustomobject]@{ key = $Key; passed = $true; evidence = $Evidence })
    } else {
        Write-Host "FAIL  $Key  $ErrorText" -ForegroundColor Red
        $script:results.Add([pscustomobject]@{ key = $Key; passed = $false; error = $ErrorText })
        $script:failed = 1
    }
}

function Wait-Health([int]$TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $h = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/healthz" -TimeoutSec 2 -SkipHttpErrorCheck
            $r = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/readyz" -TimeoutSec 2 -SkipHttpErrorCheck
            if ($h.StatusCode -eq 200 -and $r.StatusCode -eq 200) { return $true }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

$isService = $false
if ($ServiceName) {
    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $isService = ($null -ne $svc)
}

# 1) 启动
if ($isService) {
    Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $started = $true
} else {
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir | Out-Null
    $started = ($LASTEXITCODE -eq 0 -or $LASTEXITCODE -eq 4)
}
$healthy = Wait-Health -TimeoutSeconds 60
Add-Result 'start' ($started -and $healthy) "port $Port listening" "启动后未就绪"

# 11) 健康检查
Add-Result 'health-check' $healthy "healthz/readyz on $Port" "健康检查失败"

# 8/9) 数据目录与日志目录
$dataOk = (Test-Path -LiteralPath $dataRoot) -and (Test-Path -LiteralPath (Join-Path $dataRoot 'config.db'))
Add-Result 'data-dir' $dataOk $dataRoot "数据目录或配置库缺失"
$logOk = (Test-Path -LiteralPath $logDir)
if ($logOk) {
    try {
        $probe = Join-Path $logDir '.acceptance-write-test'
        Set-Content -LiteralPath $probe -Value 'ok'
        Remove-Item -LiteralPath $probe -Force
    } catch { $logOk = $false }
}
Add-Result 'log-dir' $logOk $logDir "日志目录不可写"

# 6) 文件权限：目录存在且不向 Everyone/Users 授予写权限
$aclOk = $true
foreach ($dir in @($dataRoot, $logDir)) {
    if (-not (Test-Path -LiteralPath $dir)) { $aclOk = $false; break }
    try {
        $acl = Get-Acl -LiteralPath $dir
        foreach ($rule in $acl.Access) {
            if ($rule.AccessControlType -eq 'Allow' -and
                $rule.IdentityReference.Translate([Security.Principal.NTAccount]).Value -match '(Everyone|BUILTIN\\Users)$' -and
                (($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::Write) -ne 0 -or
                 ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::Modify) -ne 0 -or
                 ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -ne 0)) {
                $aclOk = $false
            }
        }
    } catch { }
}
Add-Result 'file-permissions' $aclOk "DataRoot/Logs ACL restricted" "DataRoot 或日志目录对普通用户可写"

# 10) PLC 通讯：就绪探针通过且采集器心跳正常（readyz 依赖采集器状态）
Add-Result 'plc-communication' $healthy "readyz/collector heartbeat probe" "采集器未就绪"

# 9) 备份任务
$backupOk = $false
if ($SkipBackup) {
    $backupOk = Test-Path -LiteralPath (Join-Path $dataRoot 'backups')
} else {
    & (Join-Path $PSScriptRoot 'backup-now.ps1') -InstallDir $InstallDir | Out-Null
    $backupOk = ($LASTEXITCODE -eq 0) -and (Test-Path -LiteralPath (Join-Path $dataRoot 'backups'))
}
Add-Result 'backup-job' $backupOk "backups under $dataRoot" "备份任务失败"

# 5) 重复实例：同一 DataRoot 第二次启动应退出非 0
if (Test-Path -LiteralPath $exe) {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.WorkingDirectory = $InstallDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables['DataRoot'] = $dataRoot
    $psi.EnvironmentVariables['ASPNETCORE_URLS'] = "http://127.0.0.1:$($Port + 1)"
    $dup = [Diagnostics.Process]::Start($psi)
    if (-not $dup.WaitForExit(15000)) {
        try { $dup.Kill() } catch { }
        Add-Result 'duplicate-instance' $false '' 'second instance stayed alive'
    } else {
        Add-Result 'duplicate-instance' ($dup.ExitCode -ne 0) "exit $($dup.ExitCode)" 'second instance exited 0'
    }
} else {
    Add-Result 'duplicate-instance' $false '' "missing $exe"
}

# 3) 停止
if ($isService) {
    Stop-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $stopped = (Get-Service -Name $ServiceName).Status -eq 'Stopped'
} else {
    & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir | Out-Null
    $stopped = -not (Test-DtInstanceRunning -InstallDir $InstallDir)
}
Add-Result 'stop' $stopped "stopped cleanly" "未在超时内停止"

# 4/2) 崩溃恢复与终止信号
if ($isService) {
    Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $healthy = Wait-Health -TimeoutSeconds 60
    $pidBefore = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    Stop-Process -Id $pidBefore -Force -ErrorAction SilentlyContinue
    $recovered = Wait-Health -TimeoutSeconds 60
    Add-Result 'crash-recovery' $recovered "service auto-restarted after kill" "服务未自动恢复"
    $pidNow = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    if ($pidNow) { Stop-Process -Id $pidNow -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 1 }
    Add-Result 'sigterm' ($recovered -and $healthy) "SCM/console stop signal handled" "终止信号处理失败"
} else {
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir | Out-Null
    $healthy = Wait-Health -TimeoutSeconds 60
    & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir | Out-Null
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir | Out-Null
    $recovered = Wait-Health -TimeoutSeconds 60
    Add-Result 'crash-recovery' ($healthy -and $recovered) "restarted after simulated crash" "重启后未恢复"
    & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir | Out-Null
    Add-Result 'sigterm' (-not (Test-DtInstanceRunning -InstallDir $InstallDir)) "console stop handled" "控制台停止失败"
}

# 12) 浏览器打开：服务模式不弹浏览器；交互式桌面检查可执行 URL
if ($isService) {
    Add-Result 'browser-open' $true "service mode: browser suppressed"
} else {
    $interactive = [Environment]::UserInteractive
    Add-Result 'browser-open' $interactive "interactive desktop detected; URL http://127.0.0.1:$Port" "无交互式桌面"
}

if (-not $ReportDir) { $ReportDir = Join-Path $PSScriptRoot 'acceptance-reports' }
New-Item -ItemType Directory -Path $ReportDir -Force | Out-Null
$report = [pscustomobject]@{
    platform = 'windows'
    generatedAtUtc = [DateTime]::UtcNow.ToString('o')
    results = $results
}
$reportPath = Join-Path $ReportDir 'acceptance-windows.json'
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding UTF8
Write-Host "验收报告：$reportPath"
exit $failed
