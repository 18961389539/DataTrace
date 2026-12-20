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
