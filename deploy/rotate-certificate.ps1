#Requires -Version 5.1
<#
.SYNOPSIS
  HTTPS 证书轮换：校验新证书（含私钥/有效期）→备份旧配置→更新证书路径（不写密码）→重启并健康检查，失败自动恢复旧配置。
.PARAMETER InstallDir
  客户安装目录（或与 -CustomerId 搭配）。
.PARAMETER PfxPath
  新证书文件（PFX/P12 或 PEM 证书，PEM 需同时提供 -KeyPath）。
.PARAMETER Password
  新证书密码；建议通过环境变量 DATATRACE_CERT_PASSWORD 或 Kestrel__Endpoints__Https__Certificate__Password 提供，不落盘。
.PARAMETER HttpsPort
  HTTPS 监听端口；默认沿用 appsettings.Production.json 已有 Https 端口，否则 5443。
#>
param(
    [string]$InstallDir = '',
    [string]$CustomerId = '',
    [string]$InstallRoot = 'D:\Apps\DataTrace',
    [string]$PfxPath = '',
    [string]$CertStoreSubject = '',
    [string]$Password = '',
    [string]$KeyPath = '',
    [int]$HttpsPort = 0,
    [switch]$SkipRestart
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

if (-not $InstallDir) {
    if (-not $CustomerId) { Write-DtFail '请指定 -InstallDir 或 -CustomerId'; exit 1 }
    $InstallDir = Join-Path $InstallRoot $CustomerId
}
if (-not (Test-Path -LiteralPath $InstallDir)) { Write-DtFail "安装目录不存在: $InstallDir"; exit 1 }
if (-not $Password) {
    $Password = $env:DATATRACE_CERT_PASSWORD
    if (-not $Password) { $Password = $env:Kestrel__Endpoints__Https__Certificate__Password }
}
if (-not $PfxPath -and -not $CertStoreSubject) {
    Write-DtFail '请指定 -PfxPath 或 -CertStoreSubject'
    exit 1
}

if ($CertStoreSubject) {
    $storeCert = Get-ChildItem -Path Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -like "*$CertStoreSubject*" -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $storeCert) {
        Write-DtFail "未在 Cert:\LocalMachine\My 找到有效且含私钥的证书（Subject 匹配：$CertStoreSubject）"
        exit 1
    }
    Write-DtOk "证书存储校验通过：$($storeCert.Subject) NotAfter=$($storeCert.NotAfter.ToString('yyyy-MM-dd HH:mm:ss'))"
} else {
    if (-not (Test-Path -LiteralPath $PfxPath -PathType Leaf)) { Write-DtFail "证书文件不存在: $PfxPath"; exit 1 }

    # 1) 校验新证书可加载、有私钥（或提供 KeyPath）且未过期
    $cert = $null
    try {
        $sec = $null
        if ($Password) {
            $sec = New-Object System.Security.SecureString
            foreach ($ch in $Password.ToCharArray()) { $sec.AppendChar($ch) }
            $sec.MakeReadOnly()
            $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList $PfxPath, $sec
        } else {
            $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList $PfxPath
        }
    } catch {
        Write-DtFail "新证书无法加载（密码错误或格式不支持）: $($_.Exception.Message)"
        exit 1
    }
    try {
        if ($cert.NotAfter -lt (Get-Date)) { Write-DtFail "新证书已过期: $($cert.NotAfter)"; exit 1 }
        $keyOk = $cert.HasPrivateKey -or ($KeyPath -and (Test-Path -LiteralPath $KeyPath -PathType Leaf))
        if (-not $keyOk) { Write-DtFail '新证书缺少私钥（需提供含私钥的 PFX 或 -KeyPath）'; exit 1 }
        Write-DtOk "新证书校验通过：NotAfter=$($cert.NotAfter.ToString('yyyy-MM-dd HH:mm:ss'))"
    } finally {
        if ($cert) { $cert.Dispose() }
    }
}

$prodPath = Join-Path $InstallDir 'appsettings.Production.json'
$backupDir = Join-Path $InstallDir ("cert-rotation-backup-" + (Get-Date).ToString('yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
$existingProd = $null
if (Test-Path -LiteralPath $prodPath) {
    Copy-Item -LiteralPath $prodPath -Destination (Join-Path $backupDir 'appsettings.Production.json') -Force
    $existingProd = Get-Content -LiteralPath $prodPath -Raw -Encoding UTF8 | ConvertFrom-Json
}

# 2) 复制证书到安装目录固定安全目录（或绑定证书存储 Subject），配置只写路径/Subject，不写密码
$relativeCertPath = ''
$relativeKeyPath = ''
if (-not $CertStoreSubject) {
    $certsDir = Join-Path $InstallDir 'certs'
    New-Item -ItemType Directory -Path $certsDir -Force | Out-Null
    & icacls $certsDir /inheritance:r /grant:r 'Administrators:(OI)(CI)F' 'SYSTEM:(OI)(CI)F' 2>$null | Out-Null
    $certFileName = Split-Path -Leaf $PfxPath
    $targetCertPath = Join-Path $certsDir $certFileName
    Copy-Item -LiteralPath $PfxPath -Destination $targetCertPath -Force
    $relativeCertPath = Join-Path 'certs' $certFileName
    if ($KeyPath) {
        if (-not (Test-Path -LiteralPath $KeyPath -PathType Leaf)) { Write-DtFail "私钥文件不存在: $KeyPath"; exit 1 }
        $keyFileName = Split-Path -Leaf $KeyPath
        Copy-Item -LiteralPath $KeyPath -Destination (Join-Path $certsDir $keyFileName) -Force
        $relativeKeyPath = Join-Path 'certs' $keyFileName
    }
}

$meta = $null
if (Test-Path -LiteralPath (Get-CustomerMetaPath -InstallDir $InstallDir)) {
    try { $meta = Read-CustomerMeta -InstallDir $InstallDir } catch { $meta = $null }
}
if ($HttpsPort -le 0 -and $existingProd -and $existingProd.PSObject.Properties['Kestrel'] -and $existingProd.Kestrel.Endpoints -and
    $existingProd.Kestrel.Endpoints.PSObject.Properties['Https'] -and $existingProd.Kestrel.Endpoints.Https.Url) {
    try { $HttpsPort = ([uri][string]$existingProd.Kestrel.Endpoints.Https.Url).Port } catch { $HttpsPort = 0 }
}
if ($HttpsPort -le 0) { $HttpsPort = 5443 }

$obj = [ordered]@{}
if ($existingProd) {
    foreach ($p in $existingProd.PSObject.Properties) { $obj[$p.Name] = $p.Value }
}
if (-not $obj.Contains('DataRoot')) { $obj['DataRoot'] = if ($meta -and $meta.DataRoot) { [string]$meta.DataRoot } else { 'data' } }
$kestrel = [ordered]@{}
if ($obj.Contains('Kestrel') -and $obj['Kestrel']) {
    foreach ($p in $obj['Kestrel'].PSObject.Properties) { $kestrel[$p.Name] = $p.Value }
}
$endpoints = [ordered]@{}
if ($kestrel.Contains('Endpoints') -and $kestrel['Endpoints']) {
    foreach ($p in $kestrel['Endpoints'].PSObject.Properties) { $endpoints[$p.Name] = $p.Value }
}
if (-not $endpoints.Contains('Http')) {
    $httpPort = if ($meta -and $meta.Port) { [int]$meta.Port } else { 5080 }
    $endpoints['Http'] = [ordered]@{ Url = "http://0.0.0.0:$httpPort" }
}
$certSection = [ordered]@{}
if ($CertStoreSubject) {
    $certSection['Subject'] = $CertStoreSubject
    $certSection['Store'] = 'My'
    $certSection['Location'] = 'LocalMachine'
} else {
    $certSection['Path'] = $relativeCertPath
    if ($relativeKeyPath) { $certSection['KeyPath'] = $relativeKeyPath }
}
$endpoints['Https'] = [ordered]@{
    Url = "https://0.0.0.0:$HttpsPort"
    Certificate = $certSection
}
$kestrel['Endpoints'] = $endpoints
$obj['Kestrel'] = $kestrel
# 不保存密码：如果旧配置里误写了 Password，轮换时主动移除。
if ($obj.Contains('Security') -and $obj['Security'] -and $obj['Security'].PSObject.Properties['AllowInsecureHttp'] -and [bool]$obj['Security'].AllowInsecureHttp) {
    Write-DtWarn '检测到 Security:AllowInsecureHttp=true；证书轮换后生产仍将优先使用 HTTPS。'
}
[System.IO.File]::WriteAllText($prodPath, ($obj | ConvertTo-Json -Depth 10), [System.Text.UTF8Encoding]::new($false))
Write-DtOk "证书配置已更新：https://0.0.0.0:$HttpsPort (证书相对路径 $relativeCertPath；密码仅从环境变量读取)"

$restartFailed = $false
if (-not $SkipRestart) {
    try {
        & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir -Force | Out-Null
        $env:Kestrel__Endpoints__Https__Certificate__Password = $Password
        & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir -Replace | Out-Null
        $startCode = $LASTEXITCODE
        Start-Sleep -Seconds 3
        if ($startCode -ne 0 -and $startCode -ne 4) { $restartFailed = $true }
        if (-not $restartFailed) {
            & (Join-Path $PSScriptRoot 'verify.ps1') -InstallDir $InstallDir
            if ($LASTEXITCODE -ne 0) { $restartFailed = $true }
        }
    } catch {
        $restartFailed = $true
        Write-DtFail "证书轮换重启失败: $($_.Exception.Message)"
    }
}

if ($restartFailed) {
    Write-DtWarn '证书轮换后健康检查/启动失败，恢复旧配置与旧证书环境...'
    if (Test-Path -LiteralPath (Join-Path $backupDir 'appsettings.Production.json')) {
        Copy-Item -LiteralPath (Join-Path $backupDir 'appsettings.Production.json') -Destination $prodPath -Force
    }
    & (Join-Path $PSScriptRoot 'stop.ps1') -InstallDir $InstallDir -Force | Out-Null
    & (Join-Path $PSScriptRoot 'start.ps1') -InstallDir $InstallDir -Replace | Out-Null
    Write-DtFail "证书轮换失败，已恢复旧配置。备份: $backupDir"
    exit 1
}
Write-DtOk "证书轮换成功，旧配置备份: $backupDir"
exit 0
