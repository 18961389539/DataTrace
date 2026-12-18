#Requires -Version 5.1
<#
.SYNOPSIS
  Start an installed DataTrace as a background console process; write PID file.
.PARAMETER InstallDir
  Customer install directory, e.g. D:\Apps\DataTrace\ACME
.PARAMETER CustomerId
  If InstallDir omitted, path = InstallRoot\CustomerId
.PARAMETER Replace
  If already running under this install, stop and restart. Default: leave running and exit 0.
.EXAMPLE
  .\start.ps1 -InstallDir D:\Apps\DataTrace\ACME
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [switch]$Replace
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

$meta = Read-CustomerMeta -InstallDir $InstallDir
$port = [int]$meta.Port
$exe = Get-ExePath -InstallDir $InstallDir
$pidFile = Get-PidFilePath -InstallDir $InstallDir
$dataRootEnv = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $meta

# 已存在服务时优先按服务方式启停，避免控制台进程与服务争抢端口。
$service = Get-DtServiceForInstall -InstallDir $InstallDir
if ($service) {
    $serviceName = [string]$service.Name
    if ($service.Status -eq 'Running') {
        if (-not $Replace) {
            Write-DtOk "服务已运行: $serviceName（端口 $port）；跳过启动"
            exit 0
        }
        if (-not (Test-DtElevated)) {
            Write-DtFail "服务 $serviceName 正在运行；-Replace 需要管理员权限。"
            exit 5
        }
        Write-DtWarn "服务 $serviceName 正在运行，-Replace 先停止再启动..."
        Stop-Service -Name $serviceName -Force
        $deadline = (Get-Date).AddSeconds(30)
        while ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status -ne 'Stopped' -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
        }
        if ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status -ne 'Stopped') {
            Write-DtFail "服务 $serviceName 未能停止"
            exit 1
        }
    } else {
        if (Test-PortListening -Port $port) {
            $owner = Get-DtPortOwner -Port $port
            if (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir) {
                if ($Replace) {
                    Write-DtWarn "端口 $port 由本安装旧控制台进程 PID=$($owner.ProcessId) 占用，先停止再启动服务..."
                    Stop-DtProcessByPid -ProcessId $owner.ProcessId -Force | Out-Null
                    Start-Sleep -Seconds 1
                } else {
                    Write-DtOk "本安装已有进程运行（PID=$($owner.ProcessId)），跳过启动"
                    exit 0
                }
            } else {
                Write-DtFail "端口 $port 已被其它进程占用（PID=$($owner.ProcessId) $($owner.ProcessName)），不会自动结束未知进程。"
                exit 3
            }
        }
        if (-not (Test-DtElevated)) {
            Write-DtFail "服务 $serviceName 已安装但处于停止状态；请以管理员执行 Start-Service -Name $serviceName。"
            exit 5
        }
        Write-DtInfo "启动服务 $serviceName ..."
        Start-Service -Name $serviceName
    }

    $deadline = (Get-Date).AddSeconds(60)
    $ready = $false
    while ((Get-Date) -lt $deadline) {
        if ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status -eq 'Running' -and
            (Test-PortListening -Port $port)) {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) {
        Write-DtFail "服务 $serviceName 未能在 60 秒内监听端口 $port，请检查事件日志与数据目录日志。"
        exit 4
    }
    Write-DtOk "服务已运行: $serviceName（端口 $port）"
    exit 0
}

if (Test-Path -LiteralPath $pidFile) {
    $oldPid = 0
    [void][int]::TryParse(([string](Get-Content -LiteralPath $pidFile -ErrorAction SilentlyContinue | Select-Object -First 1)), [ref]$oldPid)
    $alive = if ($oldPid -gt 0) { Get-Process -Id $oldPid -ErrorAction SilentlyContinue } else { $null }
    if ($alive -and (Test-DtProcessBelongsToInstall -ProcessId $oldPid -InstallDir $InstallDir)) {
        if ($Replace) {
            Write-DtWarn "Instance running (PID=$oldPid); -Replace stopping it"
            Stop-DtProcessByPid -ProcessId $oldPid -Force | Out-Null
            Start-Sleep -Seconds 1
            Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
        } else {
            Write-DtOk "Already running (PID=$oldPid) port $($meta.Port); skip start"
            exit 0
        }
    } else {
        # PID 文件过期或 PID 已被其它进程复用：只清理文件，不误判为已运行，更不误杀。
        if ($alive) { Write-DtWarn "PID 文件指向的进程不属于本安装，清理过期 PID 文件: $oldPid" }
        Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
    }
}

if (Test-PortListening -Port $port) {
    $owner = Get-DtPortOwner -Port $port
    if (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir) {
        if ($Replace) {
            Write-DtWarn "Port $port held by this install PID=$($owner.ProcessId); -Replace stopping it"
            Stop-DtProcessByPid -ProcessId $owner.ProcessId -Force | Out-Null
            Start-Sleep -Seconds 1
        } else {
            [System.IO.File]::WriteAllText($pidFile, "$($owner.ProcessId)")
            Write-DtOk "Already running (PID=$($owner.ProcessId)) port $port; skip start"
            exit 0
        }
    } else {
        Write-DtFail "Port $port already in use by another process PID=$($owner.ProcessId) $($owner.ProcessName). Use another port."
        Write-DtInfo "Do not auto-kill unknown processes (may be demo on 5080)."
        exit 3
    }
}

$logOut = Join-Path $InstallDir 'console.out.log'
$logErr = Join-Path $InstallDir 'console.err.log'
$dataDir = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $dataRootEnv
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null

Remove-Item -LiteralPath $logOut, $logErr -Force -ErrorAction SilentlyContinue

Write-DtInfo "Starting: $exe"
Write-DtInfo "Port: $port  Env: Production  DataRoot: $dataRootEnv"

$keys = @('ASPNETCORE_ENVIRONMENT', 'Kestrel__Endpoints__Http__Url', 'DataRoot')
$saved = @{}
foreach ($k in $keys) { $saved[$k] = [Environment]::GetEnvironmentVariable($k, 'Process') }

try {
    [Environment]::SetEnvironmentVariable('ASPNETCORE_ENVIRONMENT', 'Production', 'Process')
    [Environment]::SetEnvironmentVariable('Kestrel__Endpoints__Http__Url', "http://0.0.0.0:$port", 'Process')
    [Environment]::SetEnvironmentVariable('DataRoot', $dataRootEnv, 'Process')

    $proc = Start-Process -FilePath $exe -WorkingDirectory $InstallDir `
        -RedirectStandardOutput $logOut -RedirectStandardError $logErr `
        -WindowStyle Hidden -PassThru
} finally {
    foreach ($k in $keys) {
        [Environment]::SetEnvironmentVariable($k, $saved[$k], 'Process')
    }
}

if (-not $proc) {
    Write-DtFail "Start-Process failed"
    exit 1
}

$newPid = $proc.Id
[System.IO.File]::WriteAllText($pidFile, "$newPid")

$deadline = (Get-Date).AddSeconds(60)
$ready = $false
while ((Get-Date) -lt $deadline) {
    $still = Get-Process -Id $newPid -ErrorAction SilentlyContinue
    if (-not $still) {
        Write-DtFail "Process exited early; see $logErr / $logOut and DataRoot logs ($dataDir\logs\)"
        if (Test-Path $logErr) { Get-Content $logErr -Tail 40 | ForEach-Object { Write-Host $_ } }
        if (Test-Path $logOut) { Get-Content $logOut -Tail 40 | ForEach-Object { Write-Host $_ } }
        Remove-Item -LiteralPath $pidFile -Force -ErrorAction SilentlyContinue
        exit 1
    }
    if (Test-PortListening -Port $port) {
        $ready = $true
        break
    }
    Start-Sleep -Milliseconds 500
}

if (-not $ready) {
    Write-DtWarn "Process alive (PID=$newPid) but port $port not listening yet; check status/verify/logs"
    exit 4
}

Write-DtOk "Started PID=$newPid  listen http://0.0.0.0:$port/"
Write-Host "PID=$newPid"
exit 0