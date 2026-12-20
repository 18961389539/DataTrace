#Requires -Version 5.1
<#
.SYNOPSIS
  DataTrace 发布/安装/升级前检查。
.DESCRIPTION
  检查项：.NET 运行环境、端口可用性、数据目录权限、磁盘空间、数据库迁移状态、
  HTTPS 证书、服务账号权限、防火墙规则、备份可用性、当前运行实例。
  指定 -InstallDir（或 -CustomerId）时检查目标安装现场；仅发布构建产物时可只检查
  通用项（.NET、输出目录磁盘空间/权限），目标相关项会提示跳过而不阻断。
.PARAMETER InstallDir
  目标客户安装目录；未指定且未指定 CustomerId 时只做通用发布检查。
.PARAMETER CustomerId
  与 InstallRoot 组合定位安装目录。
.PARAMETER InstallRoot
  CustomerId 的上级目录，默认 D:\Apps\DataTrace。
.PARAMETER Port
  目标 HTTP 端口；未指定时读取 customer.json。
.PARAMETER DataRootPath
  首次安装尚未写入配置时显式指定 DataRoot 路径（相对安装目录或绝对路径）。
.PARAMETER Output
  发布输出目录；用于检查磁盘空间与输出父目录写权限。
.PARAMETER Mode
  Publish / Install / Upgrade / Auto。Publish 要求 .NET SDK 10+；Install/Upgrade 要求 ASP.NET Core 10 运行时。
.PARAMETER MinFreeSpaceMB
  磁盘可用空间最低要求，默认 1024 MB；低于该值判为失败。
.PARAMETER CertWarnDays
  HTTPS 证书到期提醒天数，默认 30 天。
.PARAMETER SkipPreflight
  兼容参数：由调用方跳过 preflight（本脚本自身不使用）。
.EXAMPLE
  .\preflight.ps1
  .\preflight.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
  .\preflight.ps1 -InstallDir D:\Apps\DataTrace\CustomerA -Mode Upgrade
  .\publish.ps1 -InstallDir D:\Apps\DataTrace\CustomerA
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [int]$Port = 0,
    [string]$DataRootPath = '',
    [string]$Output = '',
    [ValidateSet('Auto', 'Publish', 'Install', 'Upgrade')]
    [string]$Mode = 'Auto',
    [int]$MinFreeSpaceMB = 1024,
    [int]$CertWarnDays = 30,
    [int]$HttpsPort = 0,
    [string]$CertPath = '',
    [string]$CertKeyPath = '',
    [switch]$AllowInsecureHttp,
    [switch]$SkipPreflight
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

$script:IsWin = ($PSVersionTable.PSEdition -eq 'Desktop') -or ($env:OS -eq 'Windows_NT')
$script:PassCount = 0
$script:WarnCount = 0
$script:FailCount = 0
$script:PortConflict = $false

function Add-PreflightResult {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][ValidateSet('PASS', 'WARN', 'FAIL')][string]$Status,
        [string]$Detail = ''
    )
    switch ($Status) {
        'PASS' {
            $script:PassCount++
            Write-DtOk "$Name — $Detail"
        }
        'WARN' {
            $script:WarnCount++
            Write-DtWarn "$Name — $Detail"
        }
        'FAIL' {
            $script:FailCount++
            Write-DtFail "$Name — $Detail"
        }
    }
}

function Get-DtConfigValue {
    param($Config, [string[]]$Path)
    $cur = $Config
    foreach ($part in $Path) {
        if ($null -eq $cur) { return $null }
        $prop = $cur.PSObject.Properties | Where-Object { $_.Name -ieq $part } | Select-Object -First 1
        if (-not $prop) { return $null }
        $cur = $prop.Value
    }
    return $cur
}

function Resolve-DtRelativePath {
    param([string]$Path, [string]$BaseDir)
    if ([string]::IsNullOrWhiteSpace($Path)) { return '' }
    if ([IO.Path]::IsPathRooted($Path)) { return [IO.Path]::GetFullPath($Path) }
    $base = if ($BaseDir) { $BaseDir } else { (Get-Location).Path }
    return [IO.Path]::GetFullPath((Join-Path $base $Path))
}

function Test-DtWritablePath {
    param([Parameter(Mandatory)][string]$Path)
    $probeDir = [IO.Path]::GetFullPath($Path)
    if (Test-Path -LiteralPath $probeDir -PathType Leaf) {
        return [pscustomobject]@{ Ok = $false; Checked = $probeDir; Error = '目标是文件而不是目录' }
    }
    while (-not (Test-Path -LiteralPath $probeDir -PathType Container)) {
        $parent = Split-Path -Parent $probeDir
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $probeDir) { break }
        $probeDir = $parent
    }
    if (-not (Test-Path -LiteralPath $probeDir -PathType Container)) {
        return [pscustomobject]@{ Ok = $false; Checked = $probeDir; Error = '找不到可写的父目录' }
    }
    $probe = Join-Path $probeDir ('.datatrace-preflight-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllText($probe, 'ok')
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
        return [pscustomobject]@{ Ok = $true; Checked = $probeDir; Error = '' }
    } catch {
        try { Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue } catch { }
        return [pscustomobject]@{ Ok = $false; Checked = $probeDir; Error = $_.Exception.Message }
    }
}

function Get-DtAccountSid {
    param([Parameter(Mandatory)][string]$Account)
    $name = $Account.Trim()
    $wellKnown = @{
        'LocalSystem'                 = 'S-1-5-18'
        'SYSTEM'                      = 'S-1-5-18'
        'NT AUTHORITY\SYSTEM'         = 'S-1-5-18'
        'LocalService'                = 'S-1-5-19'
        'NT AUTHORITY\LocalService'   = 'S-1-5-19'
        'NetworkService'              = 'S-1-5-20'
        'NT AUTHORITY\NetworkService' = 'S-1-5-20'
    }
    foreach ($key in $wellKnown.Keys) {
        if ([string]::Equals($key, $name, [StringComparison]::OrdinalIgnoreCase)) {
            return $wellKnown[$key]
        }
    }
    try {
        $nt = New-Object System.Security.Principal.NTAccount($name)
        return $nt.Translate([System.Security.Principal.SecurityIdentifier]).Value
    } catch {
        return $null
    }
}

function Test-DtAclWriteAccess {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Sid)
    $acl = Get-Acl -LiteralPath $Path
    $allow = $false
    $deny = $false
    # 仅判断写相关位，避免把 ReadAndExecute 与 Modify 的公共位误判为写权限。
    $writeMask = 2 -bor 4 -bor 16 -bor 64 -bor 256 -bor 65536
    foreach ($rule in $acl.Access) {
        $ruleSid = $null
        try {
            if ($rule.IdentityReference -is [System.Security.Principal.SecurityIdentifier]) {
                $ruleSid = $rule.IdentityReference.Value
            } else {
                $ruleSid = $rule.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value
            }
        } catch { continue }
        if (-not [string]::Equals($ruleSid, $Sid, [StringComparison]::OrdinalIgnoreCase)) { continue }
        if ((([int]$rule.FileSystemRights) -band $writeMask) -eq 0) { continue }
        if ($rule.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Deny) { $deny = $true }
        elseif ($rule.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow) { $allow = $true }
    }
    return [pscustomobject]@{ Allow = $allow; Deny = $deny }
}

function Test-DtCertLoad {
    param([string]$CertPath, [string]$Password)
    try {
        if ($Password) {
            $sec = New-Object System.Security.SecureString
            foreach ($ch in $Password.ToCharArray()) { $sec.AppendChar($ch) }
            $sec.MakeReadOnly()
            return (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList $CertPath, $sec)
        }
        return (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList $CertPath)
    } catch {
        # 兼容 PEM 文本证书（Windows PowerShell 5.1 构造器不直接解析 PEM）。
        try {
            $text = Get-Content -LiteralPath $CertPath -Raw -Encoding UTF8
            $m = [regex]::Match($text, '-----BEGIN CERTIFICATE-----(?<b>[\s\S]+?)-----END CERTIFICATE-----')
            if ($m.Success) {
                $b64 = ($m.Groups['b'].Value -replace '\s', '')
                $bytes = [Convert]::FromBase64String($b64)
                return (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (,$bytes))
            }
        } catch { }
        return $null
    }
}

# ---------------- 目标解析 ----------------
$effectiveMode = $Mode
if ($Mode -eq 'Auto') {
    if ($InstallDir -or $CustomerId) { $effectiveMode = 'Upgrade' } else { $effectiveMode = 'Publish' }
}
if (-not $InstallDir -and $CustomerId) {
    $InstallDir = Join-Path $InstallRoot $CustomerId
}
$hasTarget = -not [string]::IsNullOrWhiteSpace($InstallDir)
if ($hasTarget) { $InstallDir = [IO.Path]::GetFullPath($InstallDir) }
$installExists = $hasTarget -and (Test-Path -LiteralPath $InstallDir -PathType Container)
if (-not $Output -and $effectiveMode -eq 'Publish') { $Output = Join-Path $PSScriptRoot 'publish' }
if ($Output) { $Output = [IO.Path]::GetFullPath($Output) }

$meta = $null
$metaError = ''
if ($installExists -and (Test-Path -LiteralPath (Get-CustomerMetaPath -InstallDir $InstallDir))) {
    try { $meta = Read-CustomerMeta -InstallDir $InstallDir } catch { $metaError = $_.Exception.Message }
}
if ($Port -le 0 -and $meta -and $meta.PSObject.Properties['Port'] -and [int]$meta.Port -gt 0) {
    $Port = [int]$meta.Port
}
$prod = $null
$prodError = ''
if ($installExists) {
    $prodPath = Join-Path $InstallDir 'appsettings.Production.json'
    if (Test-Path -LiteralPath $prodPath) {
        try { $prod = Get-Content -LiteralPath $prodPath -Raw -Encoding UTF8 | ConvertFrom-Json }
        catch { $prodError = $_.Exception.Message }
    }
}
$dataDir = $null
if ($DataRootPath) {
    $baseDir = if ($hasTarget) { $InstallDir } else { $PSScriptRoot }
    $dataDir = Resolve-DtDataRoot -InstallDir $baseDir -DataRoot $DataRootPath
} elseif ($hasTarget) {
    $dataDir = Resolve-DtDataRoot -InstallDir $InstallDir -CustomerMeta $meta
}

Write-Host "======== DataTrace preflight ========"
Write-DtInfo "Mode       : $effectiveMode"
Write-DtInfo "InstallDir : $(if ($hasTarget) { $InstallDir } else { '(未指定，仅通用发布检查)' })"
Write-DtInfo "Port       : $(if ($Port -gt 0) { $Port } else { '(未指定)' })"
if ($dataDir) { Write-DtInfo "DataRoot   : $dataDir" }
Write-Host ""

# 0) 发布版本一致性（global.json / Directory.Build.props / 工程 TargetFramework / CI SDK）
$repoRootForVersion = Get-DataTraceRepoRoot -ScriptDir $PSScriptRoot
$verInfo = Get-DtRepoVersionInfo -RepoRoot $repoRootForVersion
if ($verInfo.Consistent) {
    Add-PreflightResult '版本一致性' 'PASS' "产品 $($verInfo.ProductVersion)，SDK $($verInfo.SdkVersion)（$($verInfo.RollForward)），TargetFramework $($verInfo.TargetFramework)"
} else {
    Add-PreflightResult '版本一致性' 'FAIL' ("发布版本配置不一致：" + ($verInfo.Mismatches -join '；'))
}
$majorMinor = $verInfo.SdkMajorMinor
$requiredSdk = $verInfo.SdkVersion

# 1) .NET 运行环境
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    Add-PreflightResult '.NET 运行环境' 'FAIL' "未找到 dotnet 命令；请安装 .NET SDK $requiredSdk 或 ASP.NET Core $majorMinor Runtime / Hosting Bundle。"
} else {
    $runtimes = ''
    $sdks = ''
    try { $runtimes = (& dotnet --list-runtimes 2>&1 | Out-String) } catch { }
    try { $sdks = (& dotnet --list-sdks 2>&1 | Out-String) } catch { }
    $hasAspNet = $runtimes -match ("Microsoft\.AspNetCore\.App\s+" + [regex]::Escape($majorMinor) + "\.")
    $hasNet = $runtimes -match ("Microsoft\.NETCore\.App\s+" + [regex]::Escape($majorMinor) + "\.")
    $sdkVersions = @()
    foreach ($line in ($sdks -split "`r?`n")) {
        if ($line -match '^\s*(\d+\.\d+\.\d+)') { $sdkVersions += $Matches[1] }
    }
    $hasRequiredSdk = @($sdkVersions | Where-Object { Test-DtSdkSatisfiesVersion -InstalledSdkVersion $_ -RequiredSdkVersion $requiredSdk }).Count -gt 0
    $hasAnySdk = $sdkVersions.Count -gt 0
    $requireSdk = $effectiveMode -eq 'Publish'
    if (-not $hasAspNet) {
        Add-PreflightResult '.NET 运行环境' 'FAIL' "缺少 Microsoft.AspNetCore.App $majorMinor.x（dotnet: $($dotnet.Source)）"
    } elseif (-not $hasNet) {
        Add-PreflightResult '.NET 运行环境' 'WARN' "检测到 ASP.NET Core $majorMinor，但未检测到 Microsoft.NETCore.App $majorMinor.x"
    } elseif ($requireSdk -and -not $hasRequiredSdk) {
        Add-PreflightResult '.NET 运行环境' 'FAIL' "缺少满足 global.json 的 .NET SDK $requiredSdk（当前: $($sdkVersions -join ', ')），无法执行 publish"
    } else {
        $sdkNote = if ($hasRequiredSdk) { "SDK $requiredSdk" } elseif ($hasAnySdk) { "SDK 不满足 publish 要求（当前: $($sdkVersions -join ', ')）" } else { '仅运行时（未检测到 SDK）' }
        Add-PreflightResult '.NET 运行环境' 'PASS' "ASP.NET Core $majorMinor.x + .NET $majorMinor.x，$sdkNote；目标框架 $($verInfo.TargetFramework)"
    }
}

# 2) 端口可用性
if ($Port -le 0) {
    Add-PreflightResult '端口可用性' 'WARN' '未指定端口或安装配置；可通过 -Port 或 -InstallDir 提供目标端口。'
} elseif ($Port -lt 1 -or $Port -gt 65535) {
    Add-PreflightResult '端口可用性' 'FAIL' "端口值非法: $Port"
} else {
    $owner = Get-DtPortOwner -Port $Port
    if (-not $owner.Listening) {
        $bindOk = $true
        $bindErr = ''
        try {
            $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Any, $Port)
            $listener.Start()
            $listener.Stop()
        } catch {
            $bindOk = $false
            $bindErr = $_.Exception.Message
        }
        if ($bindOk) {
            Add-PreflightResult '端口可用性' 'PASS' "端口 $Port 空闲且可绑定"
        } else {
            Add-PreflightResult '端口可用性' 'FAIL' "端口 $Port 当前无法绑定（可能被系统保留或抢占）: $bindErr"
        }
    } elseif ($hasTarget -and (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir)) {
        Add-PreflightResult '端口可用性' 'PASS' "端口 $Port 由本安装当前进程占用（PID=$($owner.ProcessId) $($owner.ProcessName)），发布/升级会按流程停止后重启"
    } else {
        $script:PortConflict = $true
        Add-PreflightResult '端口可用性' 'FAIL' "端口 $Port 已被其它进程占用（PID=$($owner.ProcessId) $($owner.ProcessName)），不会自动结束未知进程"
    }
}

# 3) 数据目录权限
if (-not $dataDir) {
    Add-PreflightResult '数据目录权限' 'WARN' '未指定安装目录或 DataRoot，跳过数据目录权限检查。'
} else {
    $dataRootValid = $true
    try {
        $baseForCheck = if ($hasTarget) { $InstallDir } else { $PSScriptRoot }
        $null = Get-DtDataRootBinaryExclusion -InstallDir $baseForCheck -DataRootPath $dataDir
    } catch {
        $dataRootValid = $false
        Add-PreflightResult '数据目录权限' 'FAIL' $_.Exception.Message
    }
    if ($dataRootValid) {
        if (Test-Path -LiteralPath $dataDir -PathType Leaf) {
            Add-PreflightResult '数据目录权限' 'FAIL' "DataRoot 路径是文件而不是目录: $dataDir"
        } else {
            $dataExists = Test-Path -LiteralPath $dataDir -PathType Container
            $writeProbe = Test-DtWritablePath -Path $dataDir
            $readOnlyDb = $false
            $dbPath = Join-Path $dataDir 'config.db'
            if (Test-Path -LiteralPath $dbPath -PathType Leaf) {
                try {
                    if (([IO.File]::GetAttributes($dbPath) -band [IO.FileAttributes]::ReadOnly) -ne 0) { $readOnlyDb = $true }
                } catch { }
            }
            if (-not $writeProbe.Ok) {
                Add-PreflightResult '数据目录权限' 'FAIL' "数据目录不可写（检查路径 $($writeProbe.Checked)）: $($writeProbe.Error)"
            } elseif ($readOnlyDb) {
                Add-PreflightResult '数据目录权限' 'FAIL' "数据库文件为只读: $dbPath"
            } elseif ($dataExists) {
                Add-PreflightResult '数据目录权限' 'PASS' "数据目录存在且可写: $dataDir"
            } else {
                Add-PreflightResult '数据目录权限' 'PASS' "数据目录尚未创建，父目录可写: $($writeProbe.Checked)（将创建 $dataDir）"
            }
        }
    }
}

# 4) 磁盘空间（同时检查发布输出父目录写权限）
$spacePaths = @()
if ($Output) { $spacePaths += $Output }
if ($hasTarget) { $spacePaths += $InstallDir }
if ($dataDir) { $spacePaths += $dataDir }
$spacePaths = @($spacePaths | Where-Object { $_ } | Select-Object -Unique)
if ($spacePaths.Count -eq 0) {
    Add-PreflightResult '磁盘空间' 'WARN' '没有可检查的目标路径。'
} else {
    $spaceOk = $true
    $spaceDetails = @()
    $seenRoots = @{}
    foreach ($p in $spacePaths) {
        try {
            $full = [IO.Path]::GetFullPath($p)
            $root = [IO.Path]::GetPathRoot($full)
            if (-not $root -or $seenRoots.ContainsKey($root.ToUpperInvariant())) { continue }
            $seenRoots[$root.ToUpperInvariant()] = $true
            $di = New-Object System.IO.DriveInfo($root)
            if (-not $di.IsReady) {
                $spaceOk = $false
                $spaceDetails += "磁盘未就绪 $root"
                continue
            }
            $freeMB = [math]::Floor($di.AvailableFreeSpace / 1MB)
            if ($freeMB -lt $MinFreeSpaceMB) {
                $spaceOk = $false
                $spaceDetails += "$root 可用 ${freeMB}MB < 阈值 ${MinFreeSpaceMB}MB"
            } else {
                $spaceDetails += "$root 可用 ${freeMB}MB"
            }
        } catch {
            $spaceOk = $false
            $spaceDetails += "无法读取磁盘空间 ${p}: $($_.Exception.Message)"
        }
    }
    if ($Output) {
        $outParent = Split-Path -Parent $Output
        if (-not $outParent) { $outParent = $Output }
        $outProbe = Test-DtWritablePath -Path $outParent
        if (-not $outProbe.Ok) {
            $spaceOk = $false
            $spaceDetails += "发布输出不可写 $outParent : $($outProbe.Error)"
        } else {
            $spaceDetails += "输出父目录可写: $($outProbe.Checked)"
        }
    }
    if ($spaceOk) {
        Add-PreflightResult '磁盘空间' 'PASS' ($spaceDetails -join '；')
    } else {
        Add-PreflightResult '磁盘空间' 'FAIL' ($spaceDetails -join '；')
    }
}

# 5) 数据库迁移状态
if (-not $hasTarget) {
    Add-PreflightResult '数据库迁移状态' 'WARN' '未指定安装目录，跳过数据库迁移状态检查。'
} elseif (-not $installExists) {
    Add-PreflightResult '数据库迁移状态' 'PASS' '首次安装：尚无迁移标记，启动时将执行幂等 EF MigrateAsync/RuntimeSchema。'
} else {
    $schemaPath = Get-DtSchemaStatePath -InstallDir $InstallDir
    $exeForVersion = Join-Path $InstallDir 'DataTrace.Web.exe'
    $currentVersion = if (Test-Path -LiteralPath $exeForVersion) { Get-DtAppVersion -ExePath $exeForVersion } else { $null }
    if (-not (Test-Path -LiteralPath $schemaPath)) {
        $dbPath = if ($dataDir) { Join-Path $dataDir 'config.db' } else { '' }
        if ($dbPath -and (Test-Path -LiteralPath $dbPath -PathType Leaf)) {
            Add-PreflightResult '数据库迁移状态' 'WARN' '未找到 schema-state.json；现有数据库将在启动时执行幂等迁移并补写标记。'
        } else {
            Add-PreflightResult '数据库迁移状态' 'PASS' '尚无数据库与迁移标记；首次启动将执行幂等迁移。'
        }
    } else {
        $state = Read-DtSchemaState -InstallDir $InstallDir
        if (-not $state) {
            Add-PreflightResult '数据库迁移状态' 'WARN' 'schema-state.json 无法解析；启动时会重新校验并执行幂等迁移。'
        } elseif ($state.Status -eq 'Failed') {
            Add-PreflightResult '数据库迁移状态' 'FAIL' "上次迁移状态为 Failed（AppVersion=$($state.AppVersion)），请先排查日志后再发布。"
        } elseif ($state.Status -ne 'Applied') {
            Add-PreflightResult '数据库迁移状态' 'WARN' "迁移状态为 $($state.Status)（AppVersion=$($state.AppVersion)）；启动时会继续执行幂等迁移。"
        } elseif (-not $currentVersion) {
            Add-PreflightResult '数据库迁移状态' 'WARN' "迁移标记为 Applied（AppVersion=$($state.AppVersion)），但当前程序版本不可读。"
        } elseif ([string]::Equals([string]$state.AppVersion, $currentVersion, [StringComparison]::OrdinalIgnoreCase)) {
            Add-PreflightResult '数据库迁移状态' 'PASS' "迁移已应用且版本一致: $currentVersion（AppliedAt=$($state.AppliedAt)）"
        } else {
            Add-PreflightResult '数据库迁移状态' 'WARN' "迁移标记版本 $($state.AppVersion) 与当前程序版本 $currentVersion 不一致；启动时将执行幂等迁移。"
        }
    }
}

# 6) HTTPS 证书
$httpsUrl = ''
$certPathSetting = ''
$certPassword = ''
$certKeyPathSetting = ''
$certSubjectSetting = ''
$certStoreSetting = ''
if ($prod) {
    $httpsUrl = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Url'))
    $certPathSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Certificate', 'Path'))
    $certPassword = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Certificate', 'Password'))
    $certKeyPathSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Certificate', 'KeyPath'))
    $certSubjectSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Certificate', 'Subject'))
    $certStoreSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Endpoints', 'Https', 'Certificate', 'Store'))
    if (-not $certPathSetting -and -not $certSubjectSetting) {
        $certPathSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Certificates', 'Default', 'Path'))
        $certPassword = [string](Get-DtConfigValue $prod @('Kestrel', 'Certificates', 'Default', 'Password'))
        $certKeyPathSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Certificates', 'Default', 'KeyPath'))
        $certSubjectSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Certificates', 'Default', 'Subject'))
        $certStoreSetting = [string](Get-DtConfigValue $prod @('Kestrel', 'Certificates', 'Default', 'Store'))
    }
}
if (-not $httpsUrl -and $HttpsPort -gt 0) { $httpsUrl = "https://0.0.0.0:$HttpsPort" }
if (-not $certPathSetting -and $CertPath) { $certPathSetting = $CertPath }
if (-not $certKeyPathSetting -and $CertKeyPath) { $certKeyPathSetting = $CertKeyPath }
if (-not $httpsUrl) { $httpsUrl = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Url') }
if (-not $certPathSetting) { $certPathSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Certificate__Path') }
if (-not $certPassword) { $certPassword = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Certificate__Password') }
if (-not $certKeyPathSetting) { $certKeyPathSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Certificate__KeyPath') }
if (-not $certPathSetting) { $certPathSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Certificates__Default__Path') }
if (-not $certPassword) { $certPassword = [string][Environment]::GetEnvironmentVariable('Kestrel__Certificates__Default__Password') }
if (-not $certKeyPathSetting) { $certKeyPathSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Certificates__Default__KeyPath') }
if (-not $certSubjectSetting) { $certSubjectSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Certificate__Subject') }
if (-not $certStoreSetting) { $certStoreSetting = [string][Environment]::GetEnvironmentVariable('Kestrel__Endpoints__Https__Certificate__Store') }
if ($prodError) {
    Add-PreflightResult 'HTTPS 证书' 'FAIL' "appsettings.Production.json 无法解析，无法检查 HTTPS 证书: $prodError"
} elseif (-not $httpsUrl) {
    $mcpEnabled = $false
    $mcpRequireHttps = $true
    $mcpAllowInsecure = $false
    if ($prod) {
        $mcpEnabled = [string](Get-DtConfigValue $prod @('Mcp', 'Enabled')) -match '^(?i:true)$'
        $rh = Get-DtConfigValue $prod @('Mcp', 'RequireHttps')
        if ($null -ne $rh) { $mcpRequireHttps = [string]$rh -notmatch '^(?i:false)$' }
        $ai = Get-DtConfigValue $prod @('Mcp', 'AllowInsecureHttp')
        if ($null -ne $ai) { $mcpAllowInsecure = [string]$ai -match '^(?i:true)$' }
    }
    $allowHttpSetting = $AllowInsecureHttp -or ($env:DATATRACE_ALLOW_INSECURE_HTTP -eq '1')
    if ($prod) {
        $secAllow = Get-DtConfigValue $prod @('Security', 'AllowInsecureHttp')
        if ($null -ne $secAllow -and ([string]$secAllow -match '^(?i:true)$')) { $allowHttpSetting = $true }
    }
    if ($mcpEnabled -and $mcpRequireHttps -and -not $mcpAllowInsecure) {
        Add-PreflightResult 'HTTPS 证书' 'FAIL' 'MCP 已启用并要求 HTTPS，但未配置 Kestrel:Endpoints:Https 端点与证书。'
    } elseif ($allowHttpSetting) {
        Add-PreflightResult 'HTTPS 证书' 'WARN' '已显式允许生产 HTTP（Security:AllowInsecureHttp=true / -AllowInsecureHttp）；仅限隔离网络临时使用。'
    } elseif ($effectiveMode -in @('Install', 'Upgrade')) {
        Add-PreflightResult 'HTTPS 证书' 'FAIL' '生产环境默认拒绝 HTTP：首次安装/升级必须配置 Kestrel:Endpoints:Https 与证书（路径/密码不要写入仓库）。'
    } else {
        Add-PreflightResult 'HTTPS 证书' 'WARN' '未配置 HTTPS 端点；生产正式启动将拒绝 HTTP，请配置 HTTPS 证书后再安装。'
    }
} elseif ([string]::IsNullOrWhiteSpace($certPathSetting) -and -not [string]::IsNullOrWhiteSpace($certSubjectSetting)) {
    $storeNote = if ($certStoreSetting) { "Store=$certStoreSetting" } else { '默认 Store' }
    Add-PreflightResult 'HTTPS 证书' 'WARN' "HTTPS 使用证书存储配置（Subject=$certSubjectSetting，$storeNote），脚本无法自动校验有效期与私钥，请人工确认。"
} elseif ([string]::IsNullOrWhiteSpace($certPathSetting)) {
    Add-PreflightResult 'HTTPS 证书' 'FAIL' "已配置 HTTPS 端点（$httpsUrl），但未配置证书路径（Kestrel:Endpoints:Https:Certificate:Path）或证书存储 Subject。"
} else {
    $baseDir = if ($hasTarget) { $InstallDir } else { $PSScriptRoot }
    $certFull = Resolve-DtRelativePath -Path $certPathSetting -BaseDir $baseDir
    if (-not (Test-Path -LiteralPath $certFull -PathType Leaf)) {
        Add-PreflightResult 'HTTPS 证书' 'FAIL' "HTTPS 证书文件不存在: $certFull"
    } else {
        $cert = Test-DtCertLoad -CertPath $certFull -Password $certPassword
        if (-not $cert) {
            Add-PreflightResult 'HTTPS 证书' 'FAIL' "HTTPS 证书无法加载（密码错误或格式不支持）: $certFull"
        } else {
            try {
                $keyFull = ''
                if ($certKeyPathSetting) {
                    $keyFull = Resolve-DtRelativePath -Path $certKeyPathSetting -BaseDir $baseDir
                }
                $hasKey = $cert.HasPrivateKey
                $keyOk = $true
                if (-not $hasKey) {
                    if ($keyFull -and (Test-Path -LiteralPath $keyFull -PathType Leaf)) { $keyOk = $true }
                    else { $keyOk = $false }
                }
                $now = Get-Date
                if (-not $keyOk) {
                    Add-PreflightResult 'HTTPS 证书' 'FAIL' "HTTPS 证书缺少私钥（需包含私钥的 PFX，或配置可用的 Certificate:KeyPath）: $certFull"
                } elseif ($cert.NotAfter -lt $now) {
                    Add-PreflightResult 'HTTPS 证书' 'FAIL' "HTTPS 证书已过期（NotAfter=$($cert.NotAfter.ToString('yyyy-MM-dd HH:mm:ss'))）: $certFull"
                } elseif ($cert.NotAfter -lt $now.AddDays($CertWarnDays)) {
                    Add-PreflightResult 'HTTPS 证书' 'WARN' "HTTPS 证书即将过期（NotAfter=$($cert.NotAfter.ToString('yyyy-MM-dd HH:mm:ss'))，剩余不足 $CertWarnDays 天）: $certFull"
                } else {
                    Add-PreflightResult 'HTTPS 证书' 'PASS' "证书有效且私钥可用，有效期至 $($cert.NotAfter.ToString('yyyy-MM-dd'))（$httpsUrl）"
                }
            } finally {
                if ($cert -and ($cert -is [IDisposable])) { $cert.Dispose() }
            }
        }
    }
}

# 7) 服务账号权限
if (-not $hasTarget -or -not $installExists) {
    $elevatedNote = if (Test-DtElevated) { '当前会话为管理员' } else { '当前会话非管理员' }
    Add-PreflightResult '服务账号权限' 'WARN' "未指定已安装实例，无法检查服务账号 ACL；$elevatedNote。"
} else {
    $svcForAccount = Get-DtServiceForInstall -InstallDir $InstallDir
    if (-not $svcForAccount) {
        if (Test-DtElevated) {
            Add-PreflightResult '服务账号权限' 'PASS' '未注册 Windows 服务（控制台模式）；当前会话为管理员，可安装服务/防火墙。'
        } else {
            Add-PreflightResult '服务账号权限' 'WARN' '未注册 Windows 服务（控制台模式）；当前会话非管理员，仅控制台运行可继续，安装服务/防火墙需管理员。'
        }
    } elseif (-not $script:IsWin) {
        Add-PreflightResult '服务账号权限' 'WARN' '非 Windows 平台，跳过 Windows 服务账号权限检查。'
    } else {
        $startName = ''
        try {
            $cimSvc = Get-CimInstance Win32_Service -Filter "Name='$($svcForAccount.Name)'" -ErrorAction SilentlyContinue
            if ($cimSvc -and $cimSvc.StartName) { $startName = [string]$cimSvc.StartName }
        } catch { }
        if (-not $startName) {
            Add-PreflightResult '服务账号权限' 'WARN' "无法读取服务 $($svcForAccount.Name) 的登录账号；请确认服务账号可访问安装目录与 DataRoot。"
        } else {
            $sid = Get-DtAccountSid -Account $startName
            $aclTarget = if ($dataDir -and (Test-Path -LiteralPath $dataDir -PathType Container)) { $dataDir } else { $InstallDir }
            if (-not $sid) {
                Add-PreflightResult '服务账号权限' 'FAIL' "服务 $($svcForAccount.Name) 的账号不存在或无法解析: $startName"
            } elseif ($sid -eq 'S-1-5-18') {
                Add-PreflightResult '服务账号权限' 'PASS' "服务 $($svcForAccount.Name) 使用 $startName（SYSTEM），具备安装目录与 DataRoot 访问权限。"
            } else {
                try {
                    $aclCheck = Test-DtAclWriteAccess -Path $aclTarget -Sid $sid
                    if ($aclCheck.Deny) {
                        Add-PreflightResult '服务账号权限' 'FAIL' "服务账号 $startName 在 $aclTarget 上存在写/修改拒绝规则。"
                    } elseif ($aclCheck.Allow) {
                        Add-PreflightResult '服务账号权限' 'PASS' "服务账号 $startName 对 $aclTarget 具有写权限。"
                    } else {
                        Add-PreflightResult '服务账号权限' 'WARN' "服务账号 $startName 未在 $aclTarget 的 ACL 中显式授予写权限（可能通过组继承，请确认服务可读写 DataRoot）。"
                    }
                } catch {
                    Add-PreflightResult '服务账号权限' 'WARN' "无法读取 $aclTarget 的 ACL: $($_.Exception.Message)"
                }
            }
        }
    }
}

# 8) 防火墙规则
if (-not $hasTarget) {
    Add-PreflightResult '防火墙规则' 'WARN' '未指定安装目录，跳过防火墙规则检查。'
} elseif ($Port -le 0) {
    Add-PreflightResult '防火墙规则' 'WARN' '未确定端口，跳过防火墙规则检查。'
} elseif (-not $script:IsWin -or -not (Get-Command Get-NetFirewallRule -ErrorAction SilentlyContinue)) {
    Add-PreflightResult '防火墙规则' 'WARN' '当前环境无 NetSecurity/防火墙模块，跳过防火墙规则检查。'
} else {
    $cid = if ($meta -and $meta.PSObject.Properties['CustomerId'] -and $meta.CustomerId) { [string]$meta.CustomerId } else { Split-Path -Leaf $InstallDir.TrimEnd('\') }
    $ruleName = "DataTrace-$cid-$Port"
    try {
        $rules = @(Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)
        if ($rules.Count -eq 0) {
            Add-PreflightResult '防火墙规则' 'WARN' "未找到入站规则 $ruleName（仅本机访问可忽略；局域网访问请管理员运行 set-firewall.ps1）。"
        } else {
            $primary = $rules[0]
            $portFilter = $primary | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
            $enabledOk = ([string]$primary.Enabled -eq 'True')
            $directionOk = ([string]$primary.Direction -eq 'Inbound')
            $actionOk = ([string]$primary.Action -eq 'Allow')
            $profileOk = ([string]$primary.Profile -match 'Any')
            $portOk = $portFilter -and ([string]$portFilter.Protocol -eq 'TCP') -and (@($portFilter.LocalPort) -contains [string]$Port)
            if ($rules.Count -eq 1 -and $enabledOk -and $directionOk -and $actionOk -and $profileOk -and $portOk) {
                Add-PreflightResult '防火墙规则' 'PASS' "规则 $ruleName 已启用并允许 TCP $Port 入站。"
            } else {
                Add-PreflightResult '防火墙规则' 'FAIL' "已存在规则 $ruleName 但配置不完整、状态异常或存在重复规则；请管理员运行 set-firewall.ps1 校准。"
            }
        }
    } catch {
        Add-PreflightResult '防火墙规则' 'WARN' "无法读取防火墙规则（可能权限不足）: $($_.Exception.Message)"
    }
}

# 9) 备份可用性
if (-not $hasTarget) {
    Add-PreflightResult '备份可用性' 'WARN' '未指定安装目录，跳过备份可用性检查。'
} else {
    $backupSetting = ''
    if ($prod) {
        $bSetting = Get-DtConfigValue $prod @('Backup', 'BackupDirectory')
        if ($null -ne $bSetting) { $backupSetting = [string]$bSetting }
    }
    if (-not $backupSetting -and $meta -and $meta.PSObject.Properties['Backup'] -and $meta.Backup -and
        $meta.Backup.PSObject.Properties['BackupDirectory']) {
        $backupSetting = [string]$meta.Backup.BackupDirectory
    }
    if ([string]::IsNullOrWhiteSpace($backupSetting)) {
        $backupRoot = Join-Path $dataDir 'backups'
    } elseif ([IO.Path]::IsPathRooted($backupSetting)) {
        $backupRoot = [IO.Path]::GetFullPath($backupSetting)
    } else {
        $backupRoot = [IO.Path]::GetFullPath((Join-Path $dataDir $backupSetting))
    }

    $backupWritable = Test-DtWritablePath -Path $backupRoot
    $latestFull = $null
    $latestUpgrade = $null
    $requiredRoots = @('config.db', 'runtime', 'curves', 'archive', 'audit-archive', 'spool')
    if (Test-Path -LiteralPath $backupRoot -PathType Container) {
        foreach ($d in (Get-ChildItem -LiteralPath $backupRoot -Directory | Sort-Object Name -Descending)) {
            if ($d.Name -like 'pre-restore-*' -or $d.Name -like 'upgrade-*' -or $d.Name -like '.incomplete-*') { continue }
            $mp = Join-Path $d.FullName 'manifest.json'
            if (-not (Test-Path -LiteralPath $mp -PathType Leaf)) { continue }
            try {
                $m = Get-Content -LiteralPath $mp -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([int]$m.formatVersion -eq 2 -and [string]$m.backupType -eq 'full-data' -and $m.complete -eq $true) {
                    $roots = @($m.roots | ForEach-Object { [string]$_ } | Sort-Object)
                    $expected = @($requiredRoots | Sort-Object)
                    if (($roots -join '|') -ceq ($expected -join '|') -and
                        (Test-Path -LiteralPath (Join-Path $d.FullName 'config.db') -PathType Leaf)) {
                        $latestFull = $d.FullName
                        break
                    }
                }
            } catch { }
        }
    }
    $upgradeRoot = Join-Path $InstallDir 'backups'
    if (Test-Path -LiteralPath $upgradeRoot -PathType Container) {
        foreach ($d in (Get-ChildItem -LiteralPath $upgradeRoot -Directory -Filter 'upgrade-*' | Sort-Object Name -Descending)) {
            $mp = Join-Path $d.FullName 'backup-manifest.json'
            if (-not (Test-Path -LiteralPath $mp -PathType Leaf)) { continue }
            try {
                $um = Get-Content -LiteralPath $mp -Raw -Encoding UTF8 | ConvertFrom-Json
                $folder = if ($um.PSObject.Properties['DataBackupPath'] -and -not [string]::IsNullOrWhiteSpace([string]$um.DataBackupPath)) {
                    [string]$um.DataBackupPath
                } else { Get-DtUpgradeBackupDataFolder }
                $payload = Join-Path $d.FullName $folder
                if ((Test-Path -LiteralPath $payload -PathType Container) -and
                    (Test-Path -LiteralPath (Join-Path $d.FullName 'binaries') -PathType Container)) {
                    $latestUpgrade = $d.FullName
                    break
                }
            } catch { }
        }
    }

    $backupDisabled = $false
    if ($prod) {
        $en = Get-DtConfigValue $prod @('Backup', 'Enabled')
        if ($null -ne $en -and ([string]$en -match '^(?i:false)$')) { $backupDisabled = $true }
    }
    if (-not $backupWritable.Ok) {
        Add-PreflightResult '备份可用性' 'FAIL' "备份目录不可写（检查路径 $($backupWritable.Checked)）: $($backupWritable.Error)"
    } elseif ($latestFull) {
        $note = if ($backupDisabled) { '；注意 Backup:Enabled=false 已关闭自动备份' } else { '' }
        Add-PreflightResult '备份可用性' 'PASS' "发现可用完整备份: $latestFull；备份目录可写: $backupRoot$note"
    } elseif ($latestUpgrade) {
        $note = if ($backupDisabled) { '；注意 Backup:Enabled=false 已关闭自动备份' } else { '' }
        Add-PreflightResult '备份可用性' 'PASS' "发现可用升级快照: $latestUpgrade；备份目录可写: $backupRoot$note"
    } elseif (-not (Test-Path -LiteralPath $dataDir -PathType Container)) {
        Add-PreflightResult '备份可用性' 'WARN' "首次安装尚无历史备份；备份父目录可写: $($backupWritable.Checked)（升级前会自动创建升级快照）。"
    } else {
        $note = if ($backupDisabled) { '；且 Backup:Enabled=false 已关闭自动备份' } else { '' }
        Add-PreflightResult '备份可用性' 'WARN' "未发现可用完整备份（升级前会自动创建升级快照；建议先运行 backup-now.ps1）$note；备份目录可写: $backupRoot"
    }
}

# 10) 当前运行实例
if (-not $hasTarget) {
    Add-PreflightResult '当前运行实例' 'WARN' '未指定安装目录，跳过当前运行实例检查。'
} elseif (-not $installExists) {
    Add-PreflightResult '当前运行实例' 'PASS' '尚未安装，无运行实例。'
} else {
    $svcForRun = Get-DtServiceForInstall -InstallDir $InstallDir
    $running = Test-DtInstanceRunning -InstallDir $InstallDir
    $portListening = if ($Port -gt 0) { Test-PortListening -Port $Port } else { $false }
    $owner = if ($Port -gt 0) { Get-DtPortOwner -Port $Port } else { $null }
    if ($svcForRun -and $svcForRun.Status -eq 'Running') {
        if ($Port -gt 0 -and -not $portListening) {
            Add-PreflightResult '当前运行实例' 'WARN' "Windows 服务 $($svcForRun.Name) 在运行，但端口 $Port 未监听（可能启动中或异常）。"
        } else {
            Add-PreflightResult '当前运行实例' 'PASS' "Windows 服务 $($svcForRun.Name) 运行中；发布/升级会按流程停止并恢复。"
        }
    } elseif ($running) {
        Add-PreflightResult '当前运行实例' 'PASS' "本安装控制台进程运行中；发布/升级会按流程停止并恢复。"
    } elseif ($owner -and $owner.Listening -and -not (Test-DtProcessBelongsToInstall -ProcessId $owner.ProcessId -InstallDir $InstallDir)) {
        Add-PreflightResult '当前运行实例' 'FAIL' "本安装未运行，但端口 $Port 被外部进程占用（PID=$($owner.ProcessId) $($owner.ProcessName)）。"
    } elseif ($svcForRun) {
        Add-PreflightResult '当前运行实例' 'PASS' "当前实例未运行（Windows 服务 $($svcForRun.Name) 状态: $($svcForRun.Status)）。"
    } else {
        Add-PreflightResult '当前运行实例' 'PASS' '当前实例未运行。'
    }
}

Write-Host ""
Write-Host ("======== Preflight summary: PASS={0} WARN={1} FAIL={2} ========" -f $script:PassCount, $script:WarnCount, $script:FailCount)
if ($script:FailCount -gt 0) {
    if ($script:PortConflict) { exit 3 }
    exit 1
}
Write-DtOk '发布前检查通过。'
exit 0
