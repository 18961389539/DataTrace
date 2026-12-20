#Requires -Version 7.0
<#
.SYNOPSIS
  代码质量门禁本地入口：Secret 扫描、格式检查、SAST 构建、迁移待提交检查、依赖漏洞与 SBOM。
#>
param(
    [string]$Solution = 'DataTrace.sln',
    [string]$OutputDirectory = 'artifacts/quality',
    [switch]$SkipFormat,
    [switch]$SkipSecurityScan,
    [switch]$SkipMigrationCheck,
    [string]$ContainerImage = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory = Join-Path $repoRoot $OutputDirectory }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

function Fail([string]$Message) {
    Write-Host $Message -ForegroundColor Red
    exit 1
}

# 1) Secret 扫描：高置信度令牌与私钥；避免把演示密码误判为泄漏。
Write-Host '[1/5] Secret 扫描...'
$secretPatterns = @(
    '-----BEGIN (RSA |EC |OPENSSH |DSA )?PRIVATE KEY-----',
    'AKIA[0-9A-Z]{16}',
    'ghp_[A-Za-z0-9]{36}',
    'github_pat_[A-Za-z0-9_]{40,}',
    'xox[baprs]-[A-Za-z0-9-]{10,}',
    'sk-[A-Za-z0-9]{32,}'
)
$files = @()
try { $files = @(& git -C $repoRoot ls-files 2>$null) } catch { $files = @() }
if ($files.Count -eq 0) {
    $files = @(Get-ChildItem -Path $repoRoot -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\(bin|obj|\.git|artifacts|node_modules)\\' } |
        ForEach-Object { $_.FullName.Substring($repoRoot.Length).TrimStart('\', '/') })
}
$findings = @()
foreach ($relative in $files) {
    if ($relative -match '\.(png|jpg|jpeg|gif|zip|dll|pdb|db|exe|pdf|woff2?)$') { continue }
    $full = Join-Path $repoRoot $relative
    if (-not (Test-Path -LiteralPath $full)) { continue }
    $content = Get-Content -Raw -LiteralPath $full -ErrorAction SilentlyContinue
    if (-not $content) { continue }
    foreach ($pattern in $secretPatterns) {
        if ($content -match $pattern) {
            $findings += [pscustomobject]@{ file = $relative; pattern = $pattern }
        }
    }
}
$secretReport = Join-Path $OutputDirectory 'secret-scan.json'
$findings | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $secretReport -Encoding UTF8
if ($findings.Count -gt 0) {
    $findings | Format-Table -AutoSize | Out-String | Write-Host
    Fail "检测到疑似 Secret，详见 $secretReport"
}
Write-Host 'Secret 扫描通过。'

# 2) 格式检查
if (-not $SkipFormat) {
    Write-Host '[2/5] 格式检查 (dotnet format --verify-no-changes)...'
    & dotnet format $Solution --verify-no-changes --no-restore --verbosity minimal 2>&1 |
        Tee-Object -FilePath (Join-Path $OutputDirectory 'format.log')
    if ($LASTEXITCODE -ne 0) { Fail '格式检查失败：请运行 dotnet format 后提交。' }
} else {
    Write-Host '[2/5] 跳过格式检查。'
}

# 3) SAST：启用分析器并按警告即错误构建
Write-Host '[3/5] SAST 构建（分析器 + 警告即错误）...'
& dotnet build $Solution -c Release --nologo /p:EnableNETAnalyzers=true /p:TreatWarningsAsErrors=true 2>&1 |
    Tee-Object -FilePath (Join-Path $OutputDirectory 'sast-build.log')
if ($LASTEXITCODE -ne 0) { Fail 'SAST 构建失败：请修复分析器告警。' }

# 4) 迁移待提交检查
if (-not $SkipMigrationCheck) {
    Write-Host '[4/5] 迁移待提交检查...'
    & (Join-Path $PSScriptRoot 'check-migrations.ps1') -Configuration Release -NoBuild -OutputDirectory (Join-Path $OutputDirectory 'migrations')
    if ($LASTEXITCODE -ne 0) { Fail '迁移待提交检查失败。' }
} else {
    Write-Host '[4/5] 跳过迁移检查。'
}

# 5) 依赖漏洞扫描 + SBOM
if (-not $SkipSecurityScan) {
    Write-Host '[5/5] 依赖漏洞扫描与 SBOM...'
    & (Join-Path $PSScriptRoot 'security-scan.ps1') -Solution $Solution -OutputDirectory (Join-Path $OutputDirectory 'security')
    if ($LASTEXITCODE -ne 0) { Fail '依赖漏洞扫描或 SBOM 生成失败。' }
} else {
    Write-Host '[5/5] 跳过依赖漏洞扫描。'
}

# 可选容器镜像扫描（存在 trivy 且传入了镜像时执行）
if ($ContainerImage) {
    $trivy = Get-Command trivy -ErrorAction SilentlyContinue
    if (-not $trivy) { Fail '指定了 -ContainerImage 但未安装 trivy。' }
    Write-Host "[容器] 扫描镜像 $ContainerImage ..."
    & trivy image --exit-code 1 --severity HIGH,CRITICAL --format json --output (Join-Path $OutputDirectory 'container-trivy.json') $ContainerImage
    if ($LASTEXITCODE -ne 0) { Fail '容器镜像扫描发现高危漏洞。' }
}

Write-Host '代码质量门禁全部通过。' -ForegroundColor Green
exit 0
