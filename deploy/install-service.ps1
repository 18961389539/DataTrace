#Requires -Version 5.1
<#
.SYNOPSIS
  将已安装实例注册为 Windows 服务（需要管理员）。失败时给出中文说明，不中断其它实例。
#>
param(
    [Parameter(Mandatory)][string]$InstallDir,
    [string]$DisplayName = '',
    [int]$ServiceStartTimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not (Test-DtElevated)) {
    Write-DtFail "当前未以管理员身份运行，无法注册 Windows 服务。"
    Write-DtInfo "请右键 PowerShell「以管理员身份运行」，然后执行:"
    Write-DtInfo "  cd `"$PSScriptRoot`""
    Write-DtInfo "  .\install-service.ps1 -InstallDir `"$InstallDir`""
    Write-DtInfo "或继续使用 .\start.ps1 以控制台方式运行（无需管理员）。"
    exit 5
}

$meta = Read-CustomerMeta -InstallDir $InstallDir
$exe = Get-ExePath -InstallDir $InstallDir
$name = [string]$meta.ServiceName
if (-not $DisplayName) { $DisplayName = "DataTrace ($($meta.CustomerId))" }

$existing = Get-Service -Name $name -ErrorAction SilentlyContinue

# 确保 Production 配置含端口，并保留已有 Customer/Backup/Logo 配置
$dataRoot = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $meta
$simSetting = $null
if ($meta.PSObject.Properties['SimulatorAutoRun']) { $simSetting = [bool]$meta.SimulatorAutoRun }
$logoSetting = $null
if ($meta.PSObject.Properties['LogoPath'] -and $meta.LogoPath) { $logoSetting = [string]$meta.LogoPath }
Write-ProductionAppsettings -InstallDir $InstallDir -Port ([int]$meta.Port) -DataRoot $dataRoot `
    -CustomerId ([string]$meta.CustomerId) -SiteName ([string]$meta.SiteName) `
    -SimulatorAutoRun $simSetting -LogoPath $logoSetting

# binPath：引号包裹；环境变量通过服务 registry Environment 写入
$binPath = "`"$exe`""
$description = "DataTrace 一客户一套部署 ($($meta.CustomerId))"
$regPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
$envValues = @(
    "ASPNETCORE_ENVIRONMENT=Production",
    "Kestrel__Endpoints__Http__Url=http://0.0.0.0:$($meta.Port)",
    "DataRoot=$dataRoot"
)

if ($existing) {
    # 已存在服务：不删除、不重复注册；只校准 binPath/显示名/启动类型/描述与环境变量。
    Write-DtInfo "服务已存在: $name ($($existing.Status))，校验并同步配置..."
    $wasRunning = $existing.Status -eq 'Running'
    $cim = $null
    try { $cim = Get-CimInstance Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue } catch { $cim = $null }
    if (-not $PSBoundParameters.ContainsKey('DisplayName') -and $cim -and $cim.DisplayName) {
        $DisplayName = [string]$cim.DisplayName
    }
    $currentPath = ''
    if ($cim -and $cim.PathName) {
        $rawPath = [string]$cim.PathName
        if ($rawPath -match '^\s*"([^"]+)"') { $currentPath = $Matches[1] }
        else { $currentPath = ($rawPath.Trim() -split '\s+')[0] }
    }
    $desiredPath = $exe.Trim().Trim('"')
    $pathChanged = $currentPath -and -not [string]::Equals($currentPath, $desiredPath, [StringComparison]::OrdinalIgnoreCase)
    $currentDisplay = if ($cim) { [string]$cim.DisplayName } else { '' }
    $displayChanged = $currentDisplay -and -not [string]::Equals($currentDisplay, $DisplayName, [StringComparison]::Ordinal)
    $currentStartMode = if ($cim) { [string]$cim.StartMode } else { '' }
    $startModeChanged = $currentStartMode -and -not [string]::Equals($currentStartMode, 'Auto', [StringComparison]::OrdinalIgnoreCase)

    if ($pathChanged -or $displayChanged -or $startModeChanged) {
        if ($pathChanged) { Write-DtWarn "服务可执行路径已变化，更新为: $exe" }
        & sc.exe config $name binPath= $binPath DisplayName= $DisplayName start= auto | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-DtFail "更新服务配置失败: sc.exe config $name (exit $LASTEXITCODE)"
            exit 1
        }
    }
    & sc.exe description $name $description | Out-Null

    $existingEnv = @()
    try {
        $envProp = Get-ItemProperty -Path $regPath -Name Environment -ErrorAction SilentlyContinue
        if ($envProp -and $envProp.Environment) { $existingEnv = @($envProp.Environment) }
    } catch { $existingEnv = @() }
    $envChanged = (($existingEnv -join "`n") -ne ($envValues -join "`n"))
    if ($envChanged) {
        New-ItemProperty -Path $regPath -Name Environment -PropertyType MultiString -Value $envValues -Force | Out-Null
        Write-DtInfo "已同步服务环境变量（ASPNETCORE_ENVIRONMENT / Kestrel URL / DataRoot）"
    }

    if ($wasRunning -and ($pathChanged -or $envChanged)) {
        Write-DtInfo "配置已变化，重启服务使新配置生效..."
        Restart-Service -Name $name -Force
        $deadline = (Get-Date).AddSeconds($ServiceStartTimeoutSeconds)
        while ((Get-Service -Name $name -ErrorAction SilentlyContinue).Status -ne 'Running' -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
        }
        if ((Get-Service -Name $name -ErrorAction SilentlyContinue).Status -ne 'Running') {
            try {
                if ([System.Diagnostics.EventLog]::SourceExists('DataTrace')) {
                    Write-EventLog -LogName Application -Source 'DataTrace' -EntryType Error -EventId 1001 `
                        -Message "DataTrace 服务重启超时: $name 在 ${ServiceStartTimeoutSeconds}s 内未进入 Running 状态。"
                }
            } catch { }
            Write-DtFail "服务 $name 重启后未进入 Running 状态，请检查事件日志。"
            exit 1
        }
    }

    & (Join-Path $PSScriptRoot 'windows-service-recovery.ps1') -ServiceName $name -StartTimeoutSeconds $ServiceStartTimeoutSeconds
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-DtOk "服务已存在且配置已校准（未重复创建）: $name"
    Write-DtInfo "当前状态: $((Get-Service -Name $name).Status)"
    exit 0
}

Write-DtInfo "创建服务 $name ..."
New-Service -Name $name -BinaryPathName $binPath -DisplayName $DisplayName -StartupType Automatic -Description $description | Out-Null

# 写入服务环境变量（ASPNETCORE_ENVIRONMENT / URL）
New-ItemProperty -Path $regPath -Name Environment -PropertyType MultiString -Value $envValues -Force | Out-Null

# 恢复策略：异常自动重启（延迟递增、最多 3 次）、失败写事件日志、启动超时检测。
& (Join-Path $PSScriptRoot 'windows-service-recovery.ps1') -ServiceName $name -StartTimeoutSeconds $ServiceStartTimeoutSeconds
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-DtOk "服务已创建: $name"
Write-DtInfo "启动: Start-Service -Name $name"
Write-DtInfo "或: sc.exe start $name"
Write-DtInfo "升级请使用 upgrade.ps1（停止服务前自动备份数据与二进制）"
exit 0
