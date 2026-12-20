#Requires -Version 5.1
<#
.SYNOPSIS
  安装锁定版本的 Playwright Chromium：先校验包内 browsers.json 与 browser.lock.json 一致，再安装。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$lockPath = Join-Path $PSScriptRoot 'browser.lock.json'
if (-not (Test-Path -LiteralPath $lockPath)) { throw "缺少浏览器锁定文件：$lockPath" }
$lock = Get-Content -Raw -LiteralPath $lockPath | ConvertFrom-Json

$binDir = Join-Path $PSScriptRoot "bin\$Configuration\net10.0"
$playwrightScript = Join-Path $binDir 'playwright.ps1'
$browsersJson = Join-Path $binDir '.playwright\package\browsers.json'
if (-not (Test-Path -LiteralPath $playwrightScript)) { throw "找不到 playwright.ps1：$playwrightScript（请先构建 E2E 工程）" }
if (-not (Test-Path -LiteralPath $browsersJson)) { throw "找不到 browsers.json：$browsersJson" }

$browsers = (Get-Content -Raw -LiteralPath $browsersJson | ConvertFrom-Json).browsers
$chromium = $browsers | Where-Object { $_.name -eq $lock.browser } | Select-Object -First 1
if (-not $chromium) { throw "Playwright 包内找不到浏览器：$($lock.browser)" }
if ([string]$chromium.revision -ne [string]$lock.revision -or
    [string]$chromium.browserVersion -ne [string]$lock.browserVersion) {
    throw ("Playwright 浏览器版本与锁定文件不一致：锁定 revision={0} version={1}，实际 revision={2} version={3}。" +
        "请同步更新 browser.lock.json 并重新审核视觉基线。" -f $lock.revision, $lock.browserVersion, $chromium.revision, $chromium.browserVersion)
}

Write-Host "Installing locked $($lock.browser) revision=$($lock.revision) version=$($lock.browserVersion) (Playwright $($lock.packageVersion))"
& $playwrightScript install $lock.browser
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Locked Chromium installed: $($lock.browserVersion) revision $($lock.revision)" -ForegroundColor Green
exit 0
