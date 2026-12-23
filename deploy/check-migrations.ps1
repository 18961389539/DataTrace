#Requires -Version 7.0
<#
.SYNOPSIS
  迁移待提交检查：验证配置库/运行月库无待迁移模型变化，并阻止未提交的迁移/快照遗漏。
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$NoBuild,
    [string]$OutputDirectory = 'artifacts/migrations'
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory = Join-Path $repoRoot $OutputDirectory }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

# 1) 工作区若存在迁移/模型快照改动但尚未提交，CI/门禁应提醒并失败。
try {
    $dirty = @(& git -C $repoRoot status --porcelain -- 'src/DataTrace.Infrastructure/Persistence/Migrations' 'src/DataTrace.Infrastructure/Persistence/RuntimeSchema.cs' 2>$null)
    if ($LASTEXITCODE -eq 0 -and $dirty.Count -gt 0) {
        Write-Host '检测到未提交的迁移或模型快照改动：' -ForegroundColor Red
        $dirty | ForEach-Object { Write-Host "  $_" }
        Write-Host '请提交迁移与快照，或撤销本地临时改动后再运行检查。'
        exit 3
    }
} catch {
    Write-Host "跳过 git 脏文件检查：$($_.Exception.Message)" -ForegroundColor Yellow
}

# 2) EF 模型漂移与历史升级回归测试：HasPendingModelChanges + 多历史版本升级。
$args = @(
    'test', (Join-Path $repoRoot 'tests/DataTrace.Tests/DataTrace.Tests.csproj'),
    '-c', $Configuration, '--nologo',
    '--filter', 'FullyQualifiedName~UpgradeRegressionTests|FullyQualifiedName~PersistenceReviewTests',
    '--logger', 'trx;LogFileName=migrations.trx',
    '--results-directory', $OutputDirectory
)
if ($NoBuild) { $args += '--no-build' }
& dotnet @args
if ($LASTEXITCODE -ne 0) {
    Write-Host '迁移回归或待迁移模型检查失败。' -ForegroundColor Red
    exit $LASTEXITCODE
}
Write-Host '迁移检查通过：无待迁移模型变化，历史升级回归通过。' -ForegroundColor Green
exit 0
