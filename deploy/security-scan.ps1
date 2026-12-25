param(
    [string]$Solution = "DataTrace.sln",
    [string]$OutputDirectory = "artifacts/security"
)

$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$vulnPath = Join-Path $OutputDirectory "vulnerabilities.json"
$packagesPath = Join-Path $OutputDirectory "packages.json"
$sbomPath = Join-Path $OutputDirectory "sbom.cyclonedx.json"

# 1. 依赖漏洞扫描（含传递依赖）
dotnet list $Solution package --vulnerable --include-transitive --format json > $vulnPath
$vulnJson = Get-Content -Raw -Path $vulnPath | ConvertFrom-Json
$vulnerable = @()
foreach ($project in $vulnJson.projects) {
    foreach ($framework in $project.frameworks) {
        foreach ($pkg in $framework.topLevelPackages) {
            if ($pkg.vulnerabilities -and $pkg.vulnerabilities.Count -gt 0) {
                $vulnerable += [pscustomobject]@{ Project = $project.path; Package = $pkg.id; Version = $pkg.resolvedVersion; Vulnerabilities = $pkg.vulnerabilities }
            }
        }
        foreach ($pkg in $framework.transitivePackages) {
            if ($pkg.vulnerabilities -and $pkg.vulnerabilities.Count -gt 0) {
                $vulnerable += [pscustomobject]@{ Project = $project.path; Package = $pkg.id; Version = $pkg.resolvedVersion; Vulnerabilities = $pkg.vulnerabilities }
            }
        }
    }
}
if ($vulnerable.Count -gt 0) {
    Write-Host "检测到依赖漏洞，详见 $vulnPath" -ForegroundColor Red
    $vulnerable | Format-Table -AutoSize | Out-String | Write-Host
    exit 2
}

# 2. 生成 CycloneDX 风格 SBOM
dotnet list $Solution package --include-transitive --format json > $packagesPath
$pkgJson = Get-Content -Raw -Path $packagesPath | ConvertFrom-Json
$components = @()
$seen = @{}
foreach ($project in $pkgJson.projects) {
    foreach ($framework in $project.frameworks) {
        foreach ($pkg in @($framework.topLevelPackages) + @($framework.transitivePackages)) {
            if ($null -eq $pkg) { continue }
            $key = "$($pkg.id)@$($pkg.resolvedVersion)"
            if ($seen.ContainsKey($key)) { continue }
            $seen[$key] = $true
            $components += [ordered]@{
                type = "library"
                "bom-ref" = $key
                name = $pkg.id
                version = $pkg.resolvedVersion
            }
        }
    }
}
$sbom = [ordered]@{
    bomFormat = "CycloneDX"
    specVersion = "1.5"
    version = 1
    metadata = [ordered]@{
        timestamp = (Get-Date).ToUniversalTime().ToString("o")
        tools = @([ordered]@{ name = "datatrace-security-scan"; version = "1.0" })
        component = [ordered]@{ type = "application"; name = "DataTrace" }
    }
    components = $components
}
$sbom | ConvertTo-Json -Depth 8 | Set-Content -Encoding UTF8 -Path $sbomPath
Write-Host "依赖漏洞扫描通过，SBOM 已生成：$sbomPath"

# 3. 配置文件与源码硬编码密钥扫描
$secretHits = @()
$scanPatterns = @(
    @{ Name = 'PrivateKey'; Pattern = '-----BEGIN [A-Z ]*PRIVATE KEY-----' },
    @{ Name = 'HardcodedToken'; Pattern = '\b(?:dtmcp_[A-Za-z0-9_]{12,}|ghp_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{40,}|AKIA[0-9A-Z]{16}|sk-[A-Za-z0-9_-]{24,})\b' },
    @{ Name = 'AppsettingsApiKey'; Pattern = '"ApiKey"\s*:\s*"(?!\s*")[^"]+' },
    @{ Name = 'AppsettingsCertPassword'; Pattern = '"Certificate"\s*:\s*\{[^}]*"Password"\s*:\s*"(?!\s*")[^"]+' }
)
$scanFiles = Get-ChildItem -Path 'src' -Recurse -File -Include '*.json', '*.cs', '*.ps1' -ErrorAction SilentlyContinue |
    Where-Object {
        $_.FullName -notmatch '[\\/](?:bin|obj|wwwroot[\\/]lib)[\\/]' -and
        $_.Name -ne 'SecretRedactor.cs'
    }
foreach ($file in $scanFiles) {
    $content = Get-Content -LiteralPath $file.FullName -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrEmpty($content)) { continue }
    foreach ($rule in $scanPatterns) {
        if ($content -match $rule.Pattern) {
            $secretHits += [pscustomobject]@{ File = $file.FullName; Rule = $rule.Name }
        }
    }
}
$secretReportPath = Join-Path $OutputDirectory "secret-scan.json"
$secretHits | ConvertTo-Json -Depth 4 | Set-Content -Encoding UTF8 -Path $secretReportPath
if ($secretHits.Count -gt 0) {
    Write-Host "检测到疑似硬编码密钥或配置文件明文凭据，详见 $secretReportPath" -ForegroundColor Red
    $secretHits | Format-Table -AutoSize | Out-String | Write-Host
    exit 3
}
Write-Host "硬编码密钥扫描通过（0 命中）：$secretReportPath"
