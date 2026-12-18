#Requires -Version 5.1
<#
.SYNOPSIS
  停止本安装目录对应的控制台进程（按 PID 文件），不误杀其它端口实例。
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not $InstallDir) {
    if (-not $CustomerId) { Write-DtFail "请指定 -InstallDir 或 -CustomerId"; exit 1 }
    $InstallDir = Join-Path $InstallRoot $CustomerId
}

$pidFile = Get-PidFilePath -InstallDir $InstallDir

# 已存在服务且正在运行：优先停服务（需管理员）；服务已停止时继续检查是否有遗留控制台进程。
$service = Get-DtServiceForInstall -InstallDir $InstallDir
if ($service -and $service.Status -eq 'Running') {
    if (-not (Test-DtElevated)) {
        Write-DtFail "服务 $($service.Name) 正在运行；请以管理员身份执行 stop.ps1，或使用 Stop-Service -Name $($service.Name)。"
        exit 5
    }
    Write-DtInfo "停止服务 $($service.Name) ..."
    Stop-Service -Name $service.Name -Force
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Service -Name $service.Name -ErrorAction SilentlyContinue).Status -ne 'Stopped' -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
    }
    if ((Get-Service -Name $service.Name -ErrorAction SilentlyContinue).Status -ne 'Stopped') {
        Write-DtFail "服务 $($service.Name) 未能在 30 秒内停止"
        exit 1
    }
    Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    Write-DtOk "服务已停止: $($service.Name)"
    exit 0
}

if (-not (Test-Path -LiteralPath $pidFile)) {
    Write-DtWarn "无 PID 文件，可能未以 start.ps1 启动: $pidFile"
    # 尝试按 customer.json 端口匹配本目录 exe（仅匹配路径属于本安装的进程，不误杀外部进程）
    if (Test-Path (Get-CustomerMetaPath -InstallDir $InstallDir)) {
        $meta = Read-CustomerMeta -InstallDir $InstallDir
        $listenPid = Get-ListeningPid -Port ([int]$meta.Port)
        if ($listenPid -and (Test-DtProcessBelongsToInstall -ProcessId $listenPid -InstallDir $InstallDir)) {
            Write-DtInfo "按端口+路径匹配到本实例 PID=$listenPid，停止中..."
            Stop-DtProcessByPid -ProcessId $listenPid -Force:$Force | Out-Null
            Write-DtOk "已停止 PID=$listenPid"
            exit 0
        }
    }
    if ($service) {
        Write-DtOk "服务已停止: $($service.Name)；未发现本实例控制台进程"
    } else {
        Write-DtOk "无需停止（未发现本实例进程）"
    }
    exit 0
}

$oldPid = 0
[void][int]::TryParse(([string](Get-Content -LiteralPath $pidFile -ErrorAction SilentlyContinue | Select-Object -First 1)), [ref]$oldPid)
$alive = if ($oldPid -gt 0) { Get-Process -Id $oldPid -ErrorAction SilentlyContinue } else { $null }
if (-not $alive) {
    Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    Write-DtOk "进程已不存在，已清理 PID 文件"
    exit 0
}
if (-not (Test-DtProcessBelongsToInstall -ProcessId $oldPid -InstallDir $InstallDir)) {
    Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    Write-DtWarn "PID 文件指向的进程不属于本安装，未结束该进程，仅清理过期 PID 文件: $oldPid"
    exit 0
}

Write-DtInfo "停止 PID=$oldPid ..."
Stop-DtProcessByPid -ProcessId $oldPid -Force:$Force | Out-Null
Start-Sleep -Milliseconds 500
Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
Write-DtOk "已停止"
exit 0
