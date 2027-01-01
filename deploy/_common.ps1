# DataTrace deploy shared helpers. Dot-source from other scripts.
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

function Get-DataTraceRepoRoot {
    param([string]$ScriptDir)
    if (-not $ScriptDir) { $ScriptDir = $PSScriptRoot }
    return (Resolve-Path (Join-Path $ScriptDir '..')).Path
}

function Get-DataTraceWebProject {
    param([string]$RepoRoot)
    return (Join-Path $RepoRoot 'src\DataTrace.Web\DataTrace.Web.csproj')
}

function Get-DtRepoVersionInfo {
    param([string]$RepoRoot)
    if (-not $RepoRoot) { $RepoRoot = Get-DataTraceRepoRoot }
    $propsPath = Join-Path $RepoRoot 'Directory.Build.props'
    $globalPath = Join-Path $RepoRoot 'global.json'
    $productVersion = ''
    $targetFramework = ''
    $mismatches = @()
    if (Test-Path -LiteralPath $propsPath) {
        try {
            [xml]$props = Get-Content -LiteralPath $propsPath -Raw -Encoding UTF8
            $versionNode = $props.SelectSingleNode("//PropertyGroup/Version")
            if ($versionNode) { $productVersion = [string]$versionNode.InnerText.Trim() }
        } catch { $mismatches += "无法解析 Directory.Build.props: $($_.Exception.Message)" }
    } else {
        $mismatches += '缺少 Directory.Build.props'
    }
    $sdkVersion = ''
    $rollForward = ''
    if (Test-Path -LiteralPath $globalPath) {
        try {
            $global = Get-Content -LiteralPath $globalPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($global.sdk) {
                $sdkVersion = [string]$global.sdk.version
                $rollForward = [string]$global.sdk.rollForward
            }
        } catch { $mismatches += "无法解析 global.json: $($_.Exception.Message)" }
    } else {
        $mismatches += '缺少 global.json'
    }
    if (-not $sdkVersion) { $mismatches += 'global.json 未指定 sdk.version' }
    if (-not $productVersion) { $mismatches += 'Directory.Build.props 未指定 Version' }

    $expectedTfm = ''
    $tfmSet = @{}
    $csprojFiles = @(Get-ChildItem -Path (Join-Path $RepoRoot 'src') -Recurse -Filter '*.csproj' -ErrorAction SilentlyContinue)
    $csprojFiles += @(Get-ChildItem -Path (Join-Path $RepoRoot 'tests') -Recurse -Filter '*.csproj' -ErrorAction SilentlyContinue)
    foreach ($proj in $csprojFiles) {
        try {
            [xml]$px = Get-Content -LiteralPath $proj.FullName -Raw -Encoding UTF8
            $node = $px.SelectSingleNode("//PropertyGroup/TargetFramework")
            if ($node) {
                $tfm = [string]$node.InnerText.Trim()
                if ($tfm) {
                    $tfmSet[$tfm] = $true
                    if (-not $expectedTfm) { $expectedTfm = $tfm }
                    if ($tfm -ne $expectedTfm) {
                        $mismatches += "TargetFramework 不一致: $($proj.Name)=$tfm，期望 $expectedTfm"
                    }
                }
            }
        } catch { $mismatches += "无法解析 $($proj.Name): $($_.Exception.Message)" }
    }
    if ($tfmSet.Count -eq 0) { $mismatches += '未找到 TargetFramework 定义' }
    $majorMinor = ($sdkVersion -split '\.')[0..1] -join '.'
    if ($productVersion -and ($productVersion -notmatch '^\d+\.\d+\.\d+')) {
        $mismatches += "Directory.Build.props Version 非法: $productVersion"
    }
    return [pscustomobject]@{
        ProductVersion  = $productVersion
        SdkVersion      = $sdkVersion
        SdkMajorMinor   = $majorMinor
        RollForward     = $rollForward
        TargetFramework = $expectedTfm
        TargetFrameworks = @($tfmSet.Keys | Sort-Object)
        Consistent      = ($mismatches.Count -eq 0)
        Mismatches      = @($mismatches)
    }
}

function Test-DtSdkSatisfiesVersion {
    param([string]$InstalledSdkVersion, [string]$RequiredSdkVersion)
    try {
        $installed = [version]$InstalledSdkVersion
        $required = [version]$RequiredSdkVersion
        if ($installed.Major -ne $required.Major -or $installed.Minor -ne $required.Minor) { return $false }
        # global.json rollForward=latestPatch：同 feature band 且 patch 不低于要求
        $installedBand = [math]::Floor($installed.Build / 100)
        $requiredBand = [math]::Floor($required.Build / 100)
        return ($installedBand -eq $requiredBand) -and ($installed.Build -ge $required.Build)
    } catch {
        return $false
    }
}

function Write-DtInfo([string]$Message)  { Write-Host "[INFO] $Message" -ForegroundColor Cyan }
function Write-DtOk([string]$Message)    { Write-Host "[PASS] $Message" -ForegroundColor Green }
function Write-DtWarn([string]$Message)  { Write-Host "[WARN] $Message" -ForegroundColor Yellow }
function Write-DtFail([string]$Message)  { Write-Host "[FAIL] $Message" -ForegroundColor Red }

function ConvertFrom-DtJson {
    <#
      PowerShell 7 默认会把 ISO-8601 时间转成 DateTime，再用当前区域格式回写成字符串。
      发布清单和备份清单的摘要依赖原始时间文本，必须按字符串读回。
    #>
    param(
        [Parameter(Mandatory, ValueFromPipeline = $true)]
        [AllowEmptyString()]
        [string]$Json
    )
    process {
        if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) {
            return ($Json | ConvertFrom-Json -DateKind String)
        }
        return ($Json | ConvertFrom-Json)
    }
}

function Test-DtElevated {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $p = New-Object Security.Principal.WindowsPrincipal($id)
    return $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-CustomerMetaPath {
    param([Parameter(Mandatory)][string]$InstallDir)
    return (Join-Path $InstallDir 'customer.json')
}

function Read-CustomerMeta {
    param([Parameter(Mandatory)][string]$InstallDir)
    $path = Get-CustomerMetaPath -InstallDir $InstallDir
    if (-not (Test-Path $path)) {
        throw "customer.json not found: $path (run install.ps1 first)"
    }
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Get-DtDefaultDataRoot {
    # 唯一默认值来源：所有脚本通过配置解析函数读取，不在各脚本重复写死安装目录下的 data。
    return 'data'
}

function Get-DtUpgradeBackupDataFolder {
    # 升级备份集内部的 DataRoot 载荷目录名（与安装目录下的实际 DataRoot 无关）。
    return 'data'
}

function Get-DtDataRootSetting {
    param([Parameter(Mandatory)][string]$InstallDir, $CustomerMeta = $null)
    # 1) customer.json / 显式传入的部署元数据优先
    if ($CustomerMeta -and $CustomerMeta.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$CustomerMeta.DataRoot)) {
        return [string]$CustomerMeta.DataRoot
    }
    $metaPath = Get-CustomerMetaPath -InstallDir $InstallDir
    if (Test-Path -LiteralPath $metaPath) {
        try {
            $fileMeta = Get-Content -LiteralPath $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($fileMeta.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$fileMeta.DataRoot)) {
                return [string]$fileMeta.DataRoot
            }
        } catch { }
    }
    # 2) customer.json 缺失或未写 DataRoot 时，回退读取运行时配置 appsettings.Production.json
    $prodPath = Join-Path $InstallDir 'appsettings.Production.json'
    if (Test-Path -LiteralPath $prodPath) {
        try {
            $prod = Get-Content -LiteralPath $prodPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($prod.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$prod.DataRoot)) {
                return [string]$prod.DataRoot
            }
        } catch { }
    }
    return (Get-DtDefaultDataRoot)
}

function Resolve-DtDataRoot {
    param([Parameter(Mandatory)][string]$InstallDir, [string]$DataRoot = '', $CustomerMeta = $null)
    if ([string]::IsNullOrWhiteSpace($DataRoot)) {
        $DataRoot = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $CustomerMeta
    }
    if ([System.IO.Path]::IsPathRooted($DataRoot)) {
        return [System.IO.Path]::GetFullPath($DataRoot)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $InstallDir $DataRoot))
}

function Write-CustomerMeta {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][string]$CustomerId,
        [Parameter(Mandatory)][int]$Port,
        [string]$DataRoot = '',
        [string]$ServiceName = $null,
        [string]$SiteName = $null,
        [object]$SimulatorAutoRun = $null,
        [string]$Environment = 'Production',
        [string]$LogoPath = $null
    )
    if (-not $ServiceName) { $ServiceName = "DataTrace-$CustomerId" }
    $metaPath = Get-CustomerMetaPath -InstallDir $InstallDir
    $existing = $null
    if (Test-Path -LiteralPath $metaPath) {
        try { $existing = Get-Content -LiteralPath $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $existing = $null }
    }
    if ([string]::IsNullOrWhiteSpace($DataRoot)) {
        if ($existing -and $existing.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$existing.DataRoot)) {
            $DataRoot = [string]$existing.DataRoot
        } else {
            $DataRoot = Get-DtDefaultDataRoot
        }
    }
    if (-not $SiteName) {
        if ($existing -and $existing.SiteName) { $SiteName = [string]$existing.SiteName }
        else { $SiteName = $CustomerId }
    }
    if (-not $LogoPath -and $existing -and $existing.LogoPath) {
        $LogoPath = [string]$existing.LogoPath
    }
    # 重复执行 install 时保留现场已调好的仿真开关与备份策略，避免被默认值覆盖。
    $effectiveSim = $false
    if ($null -ne $SimulatorAutoRun) {
        $effectiveSim = [bool]$SimulatorAutoRun
    } elseif ($existing -and $existing.PSObject.Properties['SimulatorAutoRun']) {
        $effectiveSim = [bool]$existing.SimulatorAutoRun
    }
    $backup = [ordered]@{
        Enabled          = $true
        DailyTime        = '02:30'
        BackupDirectory  = ''
        RetentionDays    = 30
        MaxBackups       = 60
    }
    if ($existing -and $existing.PSObject.Properties['Backup'] -and $existing.Backup) {
        foreach ($key in @('Enabled', 'DailyTime', 'BackupDirectory', 'RetentionDays', 'MaxBackups')) {
            if ($existing.Backup.PSObject.Properties[$key] -and $null -ne $existing.Backup.$key) {
                $backup[$key] = $existing.Backup.$key
            }
        }
    }
    # Upgrade merge: keep SiteName/Logo/Backup settings if already customized; Port/DataRoot from this install.
    $obj = [ordered]@{
        CustomerId         = $CustomerId
        SiteName           = $SiteName
        Port               = $Port
        InstallPath        = $InstallDir
        DataRoot           = $DataRoot
        ServiceName        = $ServiceName
        Environment        = $Environment
        SimulatorAutoRun   = $effectiveSim
        Backup             = $backup
        UpdatedAt          = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    }
    if ($LogoPath) { $obj['LogoPath'] = $LogoPath }
    # Preserve AppVersion / soft license caps across install re-runs
    if ($existing) {
        if ($existing.PSObject.Properties['AppVersion'] -and $existing.AppVersion) {
            $obj['AppVersion'] = [string]$existing.AppVersion
        }
        if ($existing.PSObject.Properties['PreviousVersion'] -and $existing.PreviousVersion) {
            $obj['PreviousVersion'] = [string]$existing.PreviousVersion
        }
        if ($existing.PSObject.Properties['UpgradedAt'] -and $existing.UpgradedAt) {
            $obj['UpgradedAt'] = [string]$existing.UpgradedAt
        }
        if ($existing.PSObject.Properties['MaxStations'] -and $null -ne $existing.MaxStations) {
            $obj['MaxStations'] = [int]$existing.MaxStations
        }
        if ($existing.PSObject.Properties['MaxPlcs'] -and $null -ne $existing.MaxPlcs) {
            $obj['MaxPlcs'] = [int]$existing.MaxPlcs
        }
    }
    $json = $obj | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($metaPath, $json, [System.Text.UTF8Encoding]::new($false))
}

function Get-PidFilePath {
    param([Parameter(Mandatory)][string]$InstallDir)
    return (Join-Path $InstallDir '.datatrace.pid')
}

function Get-ExePath {
    param([Parameter(Mandatory)][string]$InstallDir)
    $exe = Join-Path $InstallDir 'DataTrace.Web.exe'
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "Executable not found: $exe"
    }
    return $exe
}

function Write-ProductionAppsettings {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][int]$Port,
        [string]$DataRoot = '',
        [string]$CustomerId = '',
        [string]$SiteName = '',
        [object]$SimulatorAutoRun = $null,
        [string]$LogoPath = $null,
        [int]$HttpsPort = 0,
        [string]$CertPath = '',
        [string]$CertKeyPath = '',
        [switch]$AllowInsecureHttp
    )
    $path = Join-Path $InstallDir 'appsettings.Production.json'
    $existing = $null
    if (Test-Path -LiteralPath $path) {
        try { $existing = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $existing = $null }
    }
    if ([string]::IsNullOrWhiteSpace($DataRoot)) {
        if ($existing -and $existing.PSObject.Properties['DataRoot'] -and -not [string]::IsNullOrWhiteSpace([string]$existing.DataRoot)) {
            $DataRoot = [string]$existing.DataRoot
        } else {
            $DataRoot = Get-DtDefaultDataRoot
        }
    }
    $effectiveSim = $false
    if ($null -ne $SimulatorAutoRun) {
        $effectiveSim = [bool]$SimulatorAutoRun
    } elseif ($existing -and $existing.PSObject.Properties['Customer'] -and $existing.Customer -and
        $existing.Customer.PSObject.Properties['SimulatorAutoRun']) {
        $effectiveSim = [bool]$existing.Customer.SimulatorAutoRun
    }
    if (-not $LogoPath -and $existing -and $existing.PSObject.Properties['Customer'] -and $existing.Customer -and
        $existing.Customer.PSObject.Properties['LogoPath']) {
        $LogoPath = [string]$existing.Customer.LogoPath
    }
    $customer = [ordered]@{
        SimulatorAutoRun = $effectiveSim
    }
    if ($CustomerId) { $customer['CustomerId'] = $CustomerId }
    if ($SiteName) { $customer['SiteName'] = $SiteName }
    if ($LogoPath) { $customer['LogoPath'] = $LogoPath }
    $backup = [ordered]@{
        Enabled = $true
        DailyTime = '02:30'
        BackupDirectory = ''
        RetentionDays = 30
        MaxBackups = 60
    }
    if ($existing -and $existing.PSObject.Properties['Backup'] -and $existing.Backup) {
        foreach ($key in @('Enabled', 'DailyTime', 'BackupDirectory', 'RetentionDays', 'MaxBackups')) {
            if ($existing.Backup.PSObject.Properties[$key] -and $null -ne $existing.Backup.$key) {
                $backup[$key] = $existing.Backup.$key
            }
        }
    }
    $endpoints = [ordered]@{
        Http = [ordered]@{
            Url = "http://0.0.0.0:$Port"
        }
    }
    $existingHttps = $null
    if ($existing -and $existing.PSObject.Properties['Kestrel'] -and $existing.Kestrel -and
        $existing.Kestrel.PSObject.Properties['Endpoints'] -and $existing.Kestrel.Endpoints -and
        $existing.Kestrel.Endpoints.PSObject.Properties['Https']) {
        $existingHttps = $existing.Kestrel.Endpoints.Https
    }
    if ($HttpsPort -gt 0 -or $existingHttps) {
        $https = [ordered]@{}
        if ($existingHttps -and $existingHttps.PSObject.Properties['Url']) {
            $https['Url'] = [string]$existingHttps.Url
        }
        if ($HttpsPort -gt 0) { $https['Url'] = "https://0.0.0.0:$HttpsPort" }
        $cert = [ordered]@{}
        if ($existingHttps -and $existingHttps.PSObject.Properties['Certificate'] -and $existingHttps.Certificate) {
            foreach ($p in $existingHttps.Certificate.PSObject.Properties) {
                # 证书密码绝不写入仓库/配置文件；如需密码请通过环境变量 Kestrel__Endpoints__Https__Certificate__Password 提供。
                if ($p.Name -in @('Path', 'KeyPath', 'Subject', 'Store', 'Location', 'AllowInvalid')) {
                    $cert[$p.Name] = $p.Value
                }
            }
        }
        if ($CertPath) { $cert['Path'] = $CertPath; $cert.Remove('Subject'); $cert.Remove('Store') }
        if ($CertKeyPath) { $cert['KeyPath'] = $CertKeyPath }
        if ($cert.Count -gt 0) { $https['Certificate'] = $cert }
        $endpoints['Https'] = $https
    }
    $obj = [ordered]@{
        DataRoot = $DataRoot
        Customer = $customer
        Backup = $backup
        Kestrel  = [ordered]@{
            Endpoints = $endpoints
        }
    }
    if ($AllowInsecureHttp) {
        $obj['Security'] = [ordered]@{ AllowInsecureHttp = $true }
    } elseif ($existing -and $existing.PSObject.Properties['Security'] -and $existing.Security -and
            $existing.Security.PSObject.Properties['AllowInsecureHttp'] -and [bool]$existing.Security.AllowInsecureHttp) {
        $obj['Security'] = [ordered]@{ AllowInsecureHttp = $true }
    }
    $json = $obj | ConvertTo-Json -Depth 8
    [System.IO.File]::WriteAllText($path, $json, [System.Text.UTF8Encoding]::new($false))
}

function Test-PortListening {
    param([Parameter(Mandatory)][int]$Port)
    $lines = netstat -ano | Select-String -Pattern ":$Port\s+.*LISTENING"
    return [bool]$lines
}

function Get-ListeningPid {
    param([Parameter(Mandatory)][int]$Port)
    $m = netstat -ano | Select-String -Pattern ":$Port\s+.*LISTENING"
    if (-not $m) { return $null }
    $parts = ($m[0].ToString() -split '\s+') | Where-Object { $_ }
    return [int]$parts[-1]
}

function Test-HttpReachable {
    param(
        [Parameter(Mandatory)][int]$Port,
        [int]$TimeoutSec = 5
    )
    $url = "http://127.0.0.1:$Port/"
    try {
        $resp = Invoke-WebRequest -Uri $url -UseBasicParsing -MaximumRedirection 0 -TimeoutSec $TimeoutSec -ErrorAction Stop
        return @{ Ok = $true; StatusCode = [int]$resp.StatusCode; Detail = "HTTP $($resp.StatusCode)" }
    } catch {
        $ex = $_.Exception
        if ($ex.Response -and $ex.Response.StatusCode) {
            $code = [int]$ex.Response.StatusCode
            if ($code -ge 200 -and $code -lt 400) {
                return @{ Ok = $true; StatusCode = $code; Detail = "HTTP $code (redirect/ok)" }
            }
            return @{ Ok = $false; StatusCode = $code; Detail = "HTTP $code" }
        }
        if ($_.ErrorDetails -or $ex.Message -match '302|301|307|308') {
            return @{ Ok = $true; StatusCode = 302; Detail = "HTTP redirect (login)" }
        }
        return @{ Ok = $false; StatusCode = 0; Detail = $ex.Message }
    }
}

function Stop-DtProcessByPid {
    param([int]$ProcessId, [switch]$Force)
    if ($ProcessId -le 0) { return $false }
    $p = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if (-not $p) { return $false }
    if ($Force) {
        Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
    } else {
        try {
            $p.CloseMainWindow() | Out-Null
            if (-not $p.WaitForExit(8000)) {
                Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
            }
        } catch {
            Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    return $true
}

function Get-DtAppVersion {
    param([string]$ExePath = '')
    if ($ExePath -and (Test-Path -LiteralPath $ExePath)) {
        $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath)
        if ($vi.ProductVersion) {
            $pv = [string]$vi.ProductVersion
            $plus = $pv.IndexOf('+')
            if ($plus -gt 0) { $pv = $pv.Substring(0, $plus) }
            return $pv.Trim()
        }
        if ($vi.FileVersion) { return ([string]$vi.FileVersion).Trim() }
    }
    return $null
}

<#
.SYNOPSIS
  产物里烘焙的提交号（ProductVersion 的 "+<短 sha>" 段），形如 d279acf；取不到时返回 $null。
.DESCRIPTION
  与 Get-DtAppVersion 的区别：后者刻意剥掉 "+" 段（客户看到的是干净的版本号），
  这个函数专门取那一段 —— 它回答"这台机器跑的是哪次提交"。
#>
function Get-DtBuildStamp {
    param([string]$ExePath = '')
    if ($ExePath -and (Test-Path -LiteralPath $ExePath)) {
        $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath)
        if ($vi.ProductVersion) {
            $pv = [string]$vi.ProductVersion
            $plus = $pv.IndexOf('+')
            if ($plus -gt 0 -and $plus -lt $pv.Length - 1) {
                $stamp = $pv.Substring($plus + 1).Trim()
                if ($stamp) { return $stamp }
            }
        }
    }
    return $null
}

function Get-VersionMetaPath {
    param([Parameter(Mandatory)][string]$InstallDir)
    return (Join-Path $InstallDir 'version.json')
}

function Read-VersionMeta {
    param([Parameter(Mandatory)][string]$InstallDir)
    $path = Get-VersionMetaPath -InstallDir $InstallDir
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try {
        return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
    } catch {
        return $null
    }
}

function Write-VersionMeta {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][string]$AppVersion,
        [string]$PreviousVersion = $null,
        [string]$Note = 'Schema applied on app startup (EF Migrate)',
        [string]$BuildStamp = $null
    )
    $path = Get-VersionMetaPath -InstallDir $InstallDir
    $obj = [ordered]@{
        AppVersion      = $AppVersion
        PreviousVersion = $PreviousVersion
        UpgradedAt      = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        SchemaNote      = $Note
    }
    # 记录这次装上去的产物的提交号：verify.ps1 拿它与 exe 里烘焙的比对，防止"装错包/换错文件"。
    if ($BuildStamp) { $obj['BuildStamp'] = $BuildStamp }
    $json = $obj | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($path, $json, [System.Text.UTF8Encoding]::new($false))
}

function Update-CustomerMetaVersion {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][string]$AppVersion,
        [string]$PreviousVersion = $null
    )
    $metaPath = Get-CustomerMetaPath -InstallDir $InstallDir
    if (-not (Test-Path -LiteralPath $metaPath)) {
        Write-DtWarn "customer.json missing; skip AppVersion merge: $metaPath"
        return
    }
    $raw = Get-Content -LiteralPath $metaPath -Raw -Encoding UTF8
    $obj = $raw | ConvertFrom-Json
    $ht = [ordered]@{}
    foreach ($p in $obj.PSObject.Properties) {
        $ht[$p.Name] = $p.Value
    }
    if ($PreviousVersion) { $ht['PreviousVersion'] = $PreviousVersion }
    $ht['AppVersion'] = $AppVersion
    $ht['UpgradedAt'] = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    $ht['UpdatedAt'] = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    $json = $ht | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($metaPath, $json, [System.Text.UTF8Encoding]::new($false))
}

function Get-DtDataRootBinaryExclusion {
    param([Parameter(Mandatory)][string]$InstallDir, [Parameter(Mandatory)][string]$DataRootPath)
    $binaryInstallPath = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
    $binaryDataPath = [IO.Path]::GetFullPath($DataRootPath).TrimEnd('\')
    if ([string]::Equals($binaryInstallPath, $binaryDataPath, [StringComparison]::OrdinalIgnoreCase) -or
        $binaryInstallPath.StartsWith($binaryDataPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'DataRoot must not be the installation directory or its parent.'
    }
    if ($binaryDataPath.StartsWith($binaryInstallPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
        # Robocopy exclusions must match both source and destination, even when they
        # have different absolute prefixes. Protect the containing top-level folder.
        return $binaryDataPath.Substring($binaryInstallPath.Length + 1).Split('\')[0]
    }
    return $binaryDataPath
}

function Get-DtRobocopyDataExclusions {
    <#
    .SYNOPSIS
      返回 robocopy /XD 需要排除的数据目录列表：配置的实际 DataRoot + 默认 data 目录（去重）。
    #>
    param([Parameter(Mandatory)][string]$InstallDir, [Parameter(Mandatory)][string]$DataRootPath)
    $configured = Get-DtDataRootBinaryExclusion -InstallDir $InstallDir -DataRootPath $DataRootPath
    $defaultName = Get-DtDefaultDataRoot
    $list = New-Object System.Collections.Generic.List[string]
    if (-not [string]::Equals($configured, $defaultName, [StringComparison]::OrdinalIgnoreCase)) {
        $list.Add($defaultName)
    }
    $list.Add($configured)
    return $list.ToArray()
}

function Resolve-DtUniqueDirectory {
    <#
    .SYNOPSIS
      返回一个尚不存在的目录路径；重复执行备份/重建时追加 -2/-3 后缀，不覆盖已有备份。
    #>
    param([Parameter(Mandatory)][string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $full)) { return $full }
    $parent = Split-Path -Parent $full
    $leaf = Split-Path -Leaf $full
    $suffix = 2
    while ($true) {
        $candidate = Join-Path $parent ($leaf + '-' + $suffix)
        if (-not (Test-Path -LiteralPath $candidate)) { return $candidate }
        $suffix++
    }
}

function Get-DtPortOwner {
    <#
    .SYNOPSIS
      查询端口监听者 PID 与可执行路径，用于区分本安装旧进程与外部占用进程。
    #>
    param([Parameter(Mandatory)][int]$Port)
    $listeners = netstat -ano | Select-String -Pattern ":$Port\s+.*LISTENING"
    if (-not $listeners) {
        return [pscustomobject]@{ Listening = $false; ProcessId = 0; ProcessName = ''; Path = '' }
    }
    $parts = ($listeners[0].ToString() -split '\s+') | Where-Object { $_ }
    $ownerPid = 0
    [void][int]::TryParse([string]$parts[-1], [ref]$ownerPid)
    $proc = $null
    if ($ownerPid -gt 0) { $proc = Get-Process -Id $ownerPid -ErrorAction SilentlyContinue }
    $path = ''
    $procName = ''
    if ($proc) {
        try { $path = [string]$proc.Path } catch { $path = '' }
        $procName = [string]$proc.ProcessName
    }
    return [pscustomobject]@{
        Listening   = $true
        ProcessId   = $ownerPid
        ProcessName = $procName
        Path        = $path
    }
}

function Test-DtProcessBelongsToInstall {
    param(
        [int]$ProcessId,
        [Parameter(Mandatory)][string]$InstallDir
    )
    if ($ProcessId -le 0 -or [string]::IsNullOrWhiteSpace($InstallDir)) { return $false }
    $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if (-not $proc) { return $false }
    $path = $null
    try { $path = [string]$proc.Path } catch { return $false }
    if ([string]::IsNullOrWhiteSpace($path)) { return $false }
    $fullPath = [System.IO.Path]::GetFullPath($path)
    $installRoot = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\') + '\'
    if ($fullPath.StartsWith($installRoot, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    $exe = [System.IO.Path]::GetFullPath((Join-Path $InstallDir 'DataTrace.Web.exe'))
    return [string]::Equals($fullPath, $exe, [StringComparison]::OrdinalIgnoreCase)
}

function Get-DtServiceNameForInstall {
    param([Parameter(Mandatory)][string]$InstallDir)
    $metaPath = Get-CustomerMetaPath -InstallDir $InstallDir
    if (Test-Path -LiteralPath $metaPath) {
        try {
            $meta = Get-Content -LiteralPath $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($meta.PSObject.Properties['ServiceName'] -and -not [string]::IsNullOrWhiteSpace([string]$meta.ServiceName)) {
                return [string]$meta.ServiceName
            }
            if ($meta.PSObject.Properties['CustomerId'] -and -not [string]::IsNullOrWhiteSpace([string]$meta.CustomerId)) {
                return "DataTrace-$([string]$meta.CustomerId)"
            }
        } catch {}
    }
    $leaf = Split-Path -Leaf ([System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\'))
    return "DataTrace-$leaf"
}

function Get-DtServiceForInstall {
    param([Parameter(Mandatory)][string]$InstallDir)
    $name = Get-DtServiceNameForInstall -InstallDir $InstallDir
    return (Get-Service -Name $name -ErrorAction SilentlyContinue)
}

function Test-DtInstanceRunning {
    <#
    .SYNOPSIS
      判断本安装实例当前是否在运行（Windows 服务运行中，或本安装目录进程占用配置端口）。
    #>
    param([Parameter(Mandatory)][string]$InstallDir)
    $svc = Get-DtServiceForInstall -InstallDir $InstallDir
    if ($svc -and $svc.Status -eq 'Running') { return $true }
    $metaPath = Get-CustomerMetaPath -InstallDir $InstallDir
    if (Test-Path -LiteralPath $metaPath) {
        try {
            $meta = Get-Content -LiteralPath $metaPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $port = [int]$meta.Port
            if ($port -gt 0 -and (Test-PortListening -Port $port)) {
                $owner = Get-DtPortOwner -Port $port
                if (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir) {
                    return $true
                }
            }
        } catch {}
    }
    return $false
}

function Get-DtSchemaStatePath {
    param([Parameter(Mandatory)][string]$InstallDir)
    return (Join-Path $InstallDir 'schema-state.json')
}

function Read-DtSchemaState {
    param([Parameter(Mandatory)][string]$InstallDir)
    $path = Get-DtSchemaStatePath -InstallDir $InstallDir
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json) } catch { return $null }
}

function Write-DtSchemaState {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [string]$AppVersion = '',
        [string]$Status = 'Applied',
        [string]$Note = 'EF MigrateAsync + RuntimeSchema (idempotent)'
    )
    $obj = [ordered]@{
        AppVersion = $AppVersion
        Status     = $Status
        AppliedAt  = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        Note       = $Note
    }
    [System.IO.File]::WriteAllText(
        (Get-DtSchemaStatePath -InstallDir $InstallDir),
        ($obj | ConvertTo-Json -Depth 4),
        [System.Text.UTF8Encoding]::new($false))
}

function Backup-DtUpgrade {
    <#
    .SYNOPSIS
      Backup data\, customer.json, and binaries (excluding data/branding/backups) before upgrade.
    #>
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [string]$Stamp = ''
    )
    if (-not $Stamp) { $Stamp = (Get-Date).ToString('yyyyMMdd-HHmmss') }
    $backupRoot = Join-Path $InstallDir 'backups'
    # 同一秒内重复执行升级/备份时自动追加 -2/-3，绝不覆盖已有升级快照。
    $dest = Resolve-DtUniqueDirectory -Path (Join-Path $backupRoot ("upgrade-" + $Stamp))
    New-Item -ItemType Directory -Path $dest -Force | Out-Null

    $meta = Read-CustomerMeta -InstallDir $InstallDir
    $dataRootSetting = Get-DtDataRootSetting -InstallDir $InstallDir -CustomerMeta $meta
    $dataSrc = Resolve-DtDataRoot -InstallDir $InstallDir -DataRoot $dataRootSetting
    $dataExclusions = Get-DtRobocopyDataExclusions -InstallDir $InstallDir -DataRootPath $dataSrc
    if ([IO.Path]::GetFullPath($dest).StartsWith($dataSrc.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Upgrade backup must not be stored inside the configured DataRoot.'
    }
    if (-not (Test-Path -LiteralPath $dataSrc -PathType Container)) {
        throw "Configured DataRoot does not exist; upgrade backup refused: $dataSrc"
    }
    $dataBackupFolder = Get-DtUpgradeBackupDataFolder
    $dataDest = Join-Path $dest $dataBackupFolder
    New-Item -ItemType Directory -Path $dataDest -Force | Out-Null
    & robocopy $dataSrc $dataDest /E /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Backup configured DataRoot robocopy failed: $LASTEXITCODE ($dataSrc)" }

    $cust = Join-Path $InstallDir 'customer.json'
    if (Test-Path -LiteralPath $cust) {
        Copy-Item -LiteralPath $cust -Destination (Join-Path $dest 'customer.json') -Force
    }
    $ver = Join-Path $InstallDir 'version.json'
    if (Test-Path -LiteralPath $ver) {
        Copy-Item -LiteralPath $ver -Destination (Join-Path $dest 'version.json') -Force
    }
    $prod = Join-Path $InstallDir 'appsettings.Production.json'
    if (Test-Path -LiteralPath $prod) {
        Copy-Item -LiteralPath $prod -Destination (Join-Path $dest 'appsettings.Production.json') -Force
    }

    $binDest = Join-Path $dest 'binaries'
    New-Item -ItemType Directory -Path $binDest -Force | Out-Null
    $rcArgs = @(
        $InstallDir, $binDest,
        '/E', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS',
        '/XD', 'branding', 'backups'
    ) + $dataExclusions + @(
        '/XF', 'customer.json', 'appsettings.Production.json', '.datatrace.pid',
        'console.out.log', 'console.err.log', 'version.json'
    )
    & robocopy @rcArgs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Backup binaries robocopy failed: $LASTEXITCODE" }

    $manifest = [ordered]@{
        Stamp       = $Stamp
        InstallDir  = $InstallDir
        DataRootSetting = $dataRootSetting
        DataRootPath = $dataSrc
        DataBackupPath = $dataBackupFolder
        DataIncluded = $true
        CreatedAt   = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        AppVersion  = (Get-DtAppVersion -ExePath (Join-Path $InstallDir 'DataTrace.Web.exe'))
    }
    [System.IO.File]::WriteAllText(
        (Join-Path $dest 'backup-manifest.json'),
        ($manifest | ConvertTo-Json -Depth 5),
        [System.Text.UTF8Encoding]::new($false))

    return $dest
}

function Get-DtUpgradeStatePath([string]$InstallDir) {
    return (Join-Path (Join-Path $InstallDir 'backups') 'upgrade-in-progress.json')
}

function Write-DtUpgradeState {
    param(
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][string]$BackupDir,
        [Parameter(Mandatory)][string]$Stage,
        [string]$PreviousVersion = '',
        [string]$TargetVersion = ''
    )
    $statePath = Get-DtUpgradeStatePath -InstallDir $InstallDir
    $dir = Split-Path -Parent $statePath
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $state = [ordered]@{
        BackupDir       = $BackupDir
        Stage           = $Stage
        PreviousVersion = $PreviousVersion
        TargetVersion   = $TargetVersion
        UpdatedAt       = (Get-Date).ToString('o')
    }
    [System.IO.File]::WriteAllText(
        $statePath,
        ($state | ConvertTo-Json -Depth 4),
        [System.Text.UTF8Encoding]::new($false))
}

function Read-DtUpgradeState([string]$InstallDir) {
    $statePath = Get-DtUpgradeStatePath -InstallDir $InstallDir
    if (-not (Test-Path -LiteralPath $statePath -PathType Leaf)) { return $null }
    try {
        return (Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json)
    } catch {
        return $null
    }
}

function Clear-DtUpgradeState([string]$InstallDir) {
    $statePath = Get-DtUpgradeStatePath -InstallDir $InstallDir
    if (Test-Path -LiteralPath $statePath -PathType Leaf) {
        Remove-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue
    }
}
