#Requires -Version 5.1
<#
.SYNOPSIS
  配置 Windows 服务恢复策略：异常自动重启、延迟递增、次数限制、失败写入事件日志、启动超时检测。
.EXAMPLE
  .\windows-service-recovery.ps1 -ServiceName 'DataTrace (CustomerA)' -StartCheck
#>
param(
    [Parameter(Mandatory)][string]$ServiceName,
    [int[]]$RestartDelaysSeconds = @(5, 15, 60),
    [int]$ResetHours = 24,
    [string]$EventSource = 'DataTrace',
    [switch]$StartCheck,
    [int]$StartTimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host '需要管理员权限配置服务恢复策略。' -ForegroundColor Red
    exit 5
}

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) {
    Write-Host "服务不存在: $ServiceName" -ForegroundColor Red
    exit 1
}

# 1) 失败动作：restart/5s, restart/15s, restart/60s；动作列表耗尽后 SCM 不再重启（次数限制），24h 后重置计数。
$actions = ($RestartDelaysSeconds | ForEach-Object { "restart/$($_ * 1000)" }) -join '/'
$resetSeconds = [int]($ResetHours * 3600)
& sc.exe failure $ServiceName reset= $resetSeconds actions= $actions | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host "配置失败恢复动作失败 (exit $LASTEXITCODE)" -ForegroundColor Red
    exit 1
}
& sc.exe failureflag $ServiceName 1 | Out-Null

# 2) 事件日志源（幂等）：失败与启动超时写 Application 事件日志，SCM 同时写 System 日志 7031/7034。
$sourceExists = $false
try { $sourceExists = [System.Diagnostics.EventLog]::SourceExists($EventSource) } catch { $sourceExists = $false }
if (-not $sourceExists) {
    try { New-EventLog -LogName Application -Source $EventSource } catch { Write-Host "创建事件日志源失败: $($_.Exception.Message)" -ForegroundColor Yellow }
}

function Write-DtServiceEvent {
    param([string]$Message, [string]$EntryType = 'Information', [int]$EventId = 1000)
    try {
        if ([System.Diagnostics.EventLog]::SourceExists($EventSource)) {
            Write-EventLog -LogName Application -Source $EventSource -EntryType $EntryType -EventId $EventId -Message $Message
        }
    } catch { }
}

Write-DtServiceEvent -Message "已配置恢复策略: delays=[$($RestartDelaysSeconds -join ',')]s reset=${ResetHours}h"
Write-Host "恢复策略已配置: $ServiceName -> $actions (重置 ${ResetHours}h)" -ForegroundColor Green
Write-Host "失败将写入事件日志: Application / $EventSource"

# 3) 启动超时检测：仅在显式 -StartCheck 时启动并限时等待 Running。
if ($StartCheck) {
    if ($svc.Status -ne 'Running') {
        Start-Service -Name $ServiceName
    }
    $deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
    while ((Get-Service -Name $ServiceName).Status -ne 'Running' -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
    $final = (Get-Service -Name $ServiceName).Status
    if ($final -ne 'Running') {
        $message = "DataTrace 服务启动超时: $ServiceName 在 ${StartTimeoutSeconds}s 内未进入 Running 状态（当前 $final）。"
        Write-DtServiceEvent -Message $message -EntryType Error -EventId 1001
        Write-Host $message -ForegroundColor Red
        exit 1
    }
    Write-Host "服务启动成功，耗时在 ${StartTimeoutSeconds}s 限制内。" -ForegroundColor Green
}
exit 0
