#Requires -Version 5.1
<#
.SYNOPSIS
  Install/upgrade a published DataTrace build into a per-customer directory (one customer = one deploy).
.PARAMETER CustomerId
  Customer id / folder name, e.g. ACME / CustomerA / _cfg-smoke
.PARAMETER InstallRoot
  Root folder; actual path = InstallRoot\CustomerId (default D:\Apps\DataTrace)
.PARAMETER Port
  HTTP port (default 5080)
.PARAMETER SiteName
  Factory/site display name (AppBar / login). Default = CustomerId. Preserved on upgrade if omitted.
.PARAMETER DataRootRelative
  Data directory relative to install dir, or absolute path (default data)
.PARAMETER PublishDir
  Publish output; default deploy\publish. Auto-publish if exe missing.
.PARAMETER ForceData
  DANGER: recreate data dir (backup then delete). Default preserves data.
.PARAMETER SkipPublish
  Do not auto-publish; PublishDir must already contain exe.
.PARAMETER MinFreeSpaceMB
  磁盘可用空间最低要求，默认 1024 MB。
.PARAMETER SkipPreflight
  跳过发布前检查（仅用于紧急恢复，不建议日常使用）。
.EXAMPLE
  .\install.ps1 -CustomerId ACME -Port 5080 -SiteName "ACME Line 1"
  .\install.ps1 -CustomerId SiteB -Port 5082
#>
param(
    [Parameter(Mandatory)][string]$CustomerId,
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [int]$Port = 5080,
    [string]$SiteName = '',
    [string]$DataRootRelative = '',
    [string]$PublishDir = '',
    [switch]$ForceData,
    [switch]$SkipPublish,
    [int]$MinFreeSpaceMB = 1024,
    [int]$HttpsPort = 0,
    [string]$CertPath = '',
    [string]$CertKeyPath = '',
    [switch]$AllowInsecureHttp,
    [switch]$SkipPreflight
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if ($CustomerId -notmatch '^[A-Za-z0-9_\-]+$') {
    Write-DtFail "CustomerId must be letters/digits/_/- : $CustomerId"
    exit 1
}
if ($Port -lt 1 -or $Port -gt 65535) {
    Write-DtFail "Invalid port: $Port"
    exit 1
}

if (-not $PublishDir) {
    $PublishDir = Join-Path $PSScriptRoot 'publish'
}

$needPublish = -not (Test-Path (Join-Path $PublishDir 'DataTrace.Web.exe'))
if ($needPublish) {
    if ($SkipPublish) {
        Write-DtFail "PublishDir missing DataTrace.Web.exe: $PublishDir"
        exit 1
    }
    Write-DtInfo "Publish output missing; running publish.ps1 ..."
    & (Join-Path $PSScriptRoot 'publish.ps1') -Output $PublishDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path
$InstallDir = Join-Path $InstallRoot $CustomerId

# 重复执行 install 时保留现场已有的端口、DataRoot、厂名与配置，避免默认参数把现场改坏。
$existingMeta = $null
$existingMetaPath = Get-CustomerMetaPath -InstallDir $InstallDir
if (Test-Path -LiteralPath $existingMetaPath) {
    try { $existingMeta = Get-Content -LiteralPath $existingMetaPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $existingMeta = $null }
}
if (-not $PSBoundParameters.ContainsKey('Port') -and $existingMeta -and
    $existingMeta.PSObject.Properties['Port'] -and [int]$existingMeta.Port -gt 0) {
    $Port = [int]$existingMeta.Port
    Write-DtInfo "沿用已有端口: $Port"
}
if (-not $PSBoundParameters.ContainsKey('DataRootRelative') -and $existingMeta -and
    $existingMeta.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$existingMeta.DataRoot)) {
    $DataRootRelative = [string]$existingMeta.DataRoot
    Write-DtInfo "沿用已有 DataRoot: $DataRootRelative"
}
if (-not $PSBoundParameters.ContainsKey('SiteName') -and $existingMeta -and
    $existingMeta.PSObject.Properties['SiteName'] -and -not [string]::IsNullOrWhiteSpace([string]$existingMeta.SiteName)) {
    $SiteName = [string]$existingMeta.SiteName
}
if (-not $SiteName) { $SiteName = $CustomerId }
if (-not $DataRootRelative) {
    # 未显式指定时统一从现有配置（customer.json / appsettings.Production.json）读取，最后才用默认值。
    $DataRootRelative = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $existingMeta
}

$dataDir = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $DataRootRelative
$hadData = Test-Path -LiteralPath (Join-Path $dataDir 'config.db')

Write-DtInfo "CustomerId : $CustomerId"
Write-DtInfo "SiteName   : $SiteName"
Write-DtInfo "InstallDir : $InstallDir"
Write-DtInfo "Publish    : $PublishDir"
Write-DtInfo "HTTP Port  : $Port"
Write-DtInfo "DataRoot   : $DataRootRelative"
Write-DtInfo "Had data   : $hadData"

if (-not $SkipPreflight) {
    $pfArgs = @{
        Mode = 'Install'; InstallDir = $InstallDir; DataRootPath = $dataDir
        Port = $Port; Output = $PublishDir; MinFreeSpaceMB = $MinFreeSpaceMB
        HttpsPort = $HttpsPort; CertPath = $CertPath; CertKeyPath = $CertKeyPath
    }
    if ($AllowInsecureHttp) { $pfArgs['AllowInsecureHttp'] = $true }
    & (Join-Path $PSScriptRoot 'preflight.ps1') @pfArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# 端口占用处理：本安装旧进程 -> 先停再覆盖；其它进程 -> 不杀、不改目录，直接失败。
$portOwner = Get-DtPortOwner -Port $Port
$portOwnedByThisInstall = $portOwner.Listening -and (Test-DtProcessBelongsToInstall -ProcessId $portOwner.ProcessId -InstallDir $InstallDir)
if ($portOwner.Listening -and -not $portOwnedByThisInstall) {
    Write-DtFail "端口 $Port 已被其它进程占用（PID=$($portOwner.ProcessId) $($portOwner.ProcessName)）。"
    Write-DtInfo "为避免破坏现场，install 已停止，未修改安装目录。请更换 -Port 或先停止占用进程。"
    exit 3
}

# 已存在服务：正在运行时先停（需管理员），结束后按原状态恢复；已停止则保留停止状态。
$serviceName = Get-DtServiceNameForInstall -InstallDir $InstallDir
$existingService = Get-DtServiceForInstall -InstallDir $InstallDir
$serviceWasRunning = $false
$consoleWasRunning = $false
if ($existingService) {
    if ($existingService.Status -eq 'Running') {
        if (-not (Test-DtElevated)) {
            Write-DtFail "已存在服务 $serviceName 正在运行；请以管理员身份执行 install.ps1，或先停止该服务后再安装。"
            Write-DtInfo "未修改安装目录，现场保持原状。"
            exit 5
        }
        Write-DtInfo "检测到已存在服务 $serviceName 正在运行，先停止再覆盖程序文件..."
        Stop-Service -Name $serviceName -Force
        $stopDeadline = (Get-Date).AddSeconds(30)
        while ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status -ne 'Stopped' -and (Get-Date) -lt $stopDeadline) {
            Start-Sleep -Milliseconds 500
        }
        if ((Get-Service -Name $serviceName -ErrorAction SilentlyContinue).Status -ne 'Stopped') {
            Write-DtFail "服务 $serviceName 未能停止，已中止安装（未修改程序文件）。"
            exit 1
        }
        $serviceWasRunning = $true
    } else {
        Write-DtInfo "检测到已存在服务 $serviceName（$($existingService.Status)），保留其停止状态。"
    }
}

if ($serviceWasRunning) {
    # 服务停止后端口应释放；若仍有本安装旧控制台进程占着则一并停止，若被外部进程抢占了则恢复原服务并中止。
    $freeDeadline = (Get-Date).AddSeconds(15)
    while ((Test-PortListening -Port $Port) -and (Get-Date) -lt $freeDeadline) {
        Start-Sleep -Milliseconds 500
    }
    if (Test-PortListening -Port $Port) {
        $ownerAfterServiceStop = Get-DtPortOwner -Port $Port
        if ($ownerAfterServiceStop.ProcessId -gt 0 -and
            (Test-DtProcessBelongsToInstall -ProcessId $ownerAfterServiceStop.ProcessId -InstallDir $InstallDir)) {
            Write-DtWarn "端口 $Port 仍由本安装进程 PID=$($ownerAfterServiceStop.ProcessId) 占用，先停止旧进程..."
            Stop-DtProcessByPid -ProcessId $ownerAfterServiceStop.ProcessId -Force | Out-Null
            $consoleWasRunning = $true
            Start-Sleep -Seconds 1
        }
        if (Test-PortListening -Port $Port) {
            Write-DtFail "端口 $Port 被其它进程占用（PID=$($ownerAfterServiceStop.ProcessId) $($ownerAfterServiceStop.ProcessName)），已中止安装（未修改程序文件）。"
            try { Start-Service -Name $serviceName -ErrorAction Stop } catch { Write-DtWarn "原服务恢复启动失败: $($_.Exception.Message)" }
            exit 3
        }
    }
} elseif ($portOwnedByThisInstall) {
    Write-DtWarn "端口 $Port 由本安装旧进程 PID=$($portOwner.ProcessId) 占用，先停止旧版本..."
    Stop-DtProcessByPid -ProcessId $portOwner.ProcessId -Force | Out-Null
    $consoleWasRunning = $true
    $freeDeadline = (Get-Date).AddSeconds(15)
    while ((Test-PortListening -Port $Port) -and (Get-Date) -lt $freeDeadline) {
        Start-Sleep -Milliseconds 500
    }
    if (Test-PortListening -Port $Port) {
        Write-DtFail "旧进程已停止但端口 $Port 仍被占用，已中止安装（未修改程序文件）。"
        exit 3
    }
}

$completed = $false
try {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

    Write-DtInfo "Copying publish files (preserving customer data/config/backups)..."
    $dataExclusions = Get-DtRobocopyDataExclusions -InstallDir $InstallDir -DataRootPath $dataDir
    $rcArgs = @(
        $PublishDir, $InstallDir,
        '/E', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS',
        '/XD', 'branding', 'backups'
    ) + $dataExclusions + @(
        '/XF', 'customer.json', 'appsettings.Production.json', '.datatrace.pid', 'console.out.log', 'console.err.log'
    )
    & robocopy @rcArgs | Out-Null
    $rc = $LASTEXITCODE
    if ($rc -ge 8) {
        throw "robocopy failed, exit $rc"
    }

    if ($ForceData -and (Test-Path -LiteralPath $dataDir)) {
        $backup = Resolve-DtUniqueDirectory -Path (Join-Path $InstallDir ("data-backup-" + (Get-Date).ToString('yyyyMMdd-HHmmss')))
        Write-DtWarn "ForceData: moving data to $backup then recreate"
        Move-Item -LiteralPath $dataDir -Destination $backup
        New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
    } elseif (-not (Test-Path -LiteralPath $dataDir)) {
        New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
        Write-DtInfo "Created data dir (first start will init config.db + default users)"
    } else {
        Write-DtOk "Preserved existing data directory"
    }

    $brandingDir = Join-Path $InstallDir 'branding'
    if (-not (Test-Path -LiteralPath $brandingDir)) {
        New-Item -ItemType Directory -Path $brandingDir -Force | Out-Null
        $brandReadme = Join-Path $brandingDir 'README.txt'
        $brandLines = @(
            'Put customer logo here, e.g. logo.png',
            'Set LogoPath=logo.png in customer.json or Settings UI',
            'App serves it as /branding/logo.png'
        )
        [System.IO.File]::WriteAllLines($brandReadme, $brandLines, [System.Text.UTF8Encoding]::new($false))
        Write-DtInfo "Created branding directory"
    }

    $existingLogo = $null
    if ($existingMeta -and $existingMeta.PSObject.Properties['LogoPath'] -and $existingMeta.LogoPath) {
        $existingLogo = [string]$existingMeta.LogoPath
    }
    $existingSim = $null
    if ($existingMeta -and $existingMeta.PSObject.Properties['SimulatorAutoRun']) {
        $existingSim = [bool]$existingMeta.SimulatorAutoRun
    }
    $psArgs = @{
        InstallDir = $InstallDir; Port = $Port; DataRoot = $DataRootRelative
        CustomerId = $CustomerId; SiteName = $SiteName; SimulatorAutoRun = $existingSim; LogoPath = $existingLogo
        HttpsPort = $HttpsPort; CertPath = $CertPath; CertKeyPath = $CertKeyPath
    }
    if ($AllowInsecureHttp) { $psArgs['AllowInsecureHttp'] = $true }
    Write-ProductionAppsettings @psArgs
    Write-CustomerMeta -InstallDir $InstallDir -CustomerId $CustomerId -Port $Port -DataRoot $DataRootRelative `
        -SiteName $SiteName -Environment Production

    $installedExe = Join-Path $InstallDir 'DataTrace.Web.exe'
    $installedVer = Get-DtAppVersion -ExePath $installedExe
    if ($installedVer) {
        $previousVersion = $null
        if ($existingMeta -and $existingMeta.PSObject.Properties['AppVersion'] -and $existingMeta.AppVersion) {
            $previousVersion = [string]$existingMeta.AppVersion
        } elseif (Test-Path -LiteralPath (Get-VersionMetaPath -InstallDir $InstallDir)) {
            $oldVm = Read-VersionMeta -InstallDir $InstallDir
            if ($oldVm -and $oldVm.AppVersion) { $previousVersion = [string]$oldVm.AppVersion }
        }
        if ($previousVersion -and [string]::Equals($previousVersion, $installedVer, [StringComparison]::OrdinalIgnoreCase)) {
            $previousVersion = $null
        }
        Write-VersionMeta -InstallDir $InstallDir -AppVersion $installedVer -PreviousVersion $previousVersion `
            -BuildStamp (Get-DtBuildStamp -ExePath $installedExe)
        Update-CustomerMetaVersion -InstallDir $InstallDir -AppVersion $installedVer -PreviousVersion $previousVersion
        Write-DtInfo "AppVersion=$installedVer (build $(Get-DtBuildStamp -ExePath $installedExe))"
    }

    # 已存在服务且具备管理员权限时同步服务登记信息（binPath/环境变量），不删除、不重复注册。
    if ($existingService -and (Test-DtElevated)) {
        & (Join-Path $PSScriptRoot 'install-service.ps1') -InstallDir $InstallDir
        if ($LASTEXITCODE -ne 0) {
            throw "install-service.ps1 failed, exit $LASTEXITCODE"
        }
    } elseif ($existingService) {
        Write-DtWarn "已存在服务 $serviceName 但当前未提升权限，未同步服务环境变量；如端口/DataRoot 有变化请管理员重跑 install-service.ps1。"
    }

    $probe = Join-Path $dataDir '.write-probe'
    try {
        [System.IO.File]::WriteAllText($probe, (Get-Date).ToString('o'))
        Remove-Item -LiteralPath $probe -Force
        Write-DtOk "data directory writable"
    } catch {
        throw "data directory not writable: $dataDir — $($_.Exception.Message)"
    }

    $completed = $true
} catch {
    Write-DtFail $_.Exception.Message
} finally {
    if (-not $completed) {
        # 安装失败时尽量恢复安装前运行状态，避免把原本在跑的服务/进程留在停止状态。
        if ($serviceWasRunning) {
            try {
                Write-DtWarn "安装失败，恢复启动原服务 $serviceName ..."
                Start-Service -Name $serviceName -ErrorAction Stop
            } catch {
                Write-DtFail "原服务 $serviceName 恢复启动失败: $($_.Exception.Message)"
            }
        } elseif ($consoleWasRunning) {
            try {
                Write-DtWarn "安装失败，恢复启动原控制台实例..."
                & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir | Out-Null
            } catch {
                Write-DtFail "原实例恢复启动失败: $($_.Exception.Message)"
            }
        }
    }
}
if (-not $completed) {
    exit 1
}

# 保持安装前运行状态：原来在跑的恢复运行，原来停止的保持停止。
if ($serviceWasRunning) {
    Write-DtInfo "恢复启动服务 $serviceName ..."
    Start-Service -Name $serviceName
    $portDeadline = (Get-Date).AddSeconds(60)
    while (-not (Test-PortListening -Port $Port) -and (Get-Date) -lt $portDeadline) {
        Start-Sleep -Milliseconds 500
    }
    if (-not (Test-PortListening -Port $Port)) {
        Write-DtFail "服务 $serviceName 已启动但端口 $Port 未监听，请检查事件日志/应用日志。"
        exit 1
    }
    Write-DtOk "服务 $serviceName 已恢复运行（端口 $Port）"
} elseif ($consoleWasRunning) {
    Write-DtInfo "恢复启动原控制台实例..."
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 4) {
        Write-DtFail "原实例恢复启动失败，exit $LASTEXITCODE"
        exit $LASTEXITCODE
    }
}

$exe = Get-ExePath -InstallDir $InstallDir
Write-DtOk "Install complete: $exe"
Write-Host ""
Write-Host "Next:"
Write-Host "  .\start.ps1 -InstallDir `"$InstallDir`""
Write-Host "  .\verify.ps1 -InstallDir `"$InstallDir`""
Write-Host "  Open http://127.0.0.1:$Port/"
Write-Host ""
if (-not $hadData) {
    Write-Host "Default accounts (change password after first login):"
    Write-Host "  (Admin@123 meets Identity password policy: len>=8, upper, lower, digit)"
    Write-Host "  admin / Admin@123"
    Write-Host "  engineer / Engineer@123"
    Write-Host "  operator / Operator@123"
    Write-Host "  viewer / Viewer@123"
}
Write-Host "INSTALL_DIR=$InstallDir"
exit 0