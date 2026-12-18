#Requires -Version 5.1
<#
.SYNOPSIS
  可选：为客户端口添加入站防火墙规则（需管理员）。非管理员则跳过并提示。
#>
param(
    [Parameter(Mandatory)][string]$InstallDir
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '_common.ps1')

$meta = Read-CustomerMeta -InstallDir $InstallDir
$port = [int]$meta.Port
$ruleName = "DataTrace-$($meta.CustomerId)-$port"

if (-not (Test-DtElevated)) {
    Write-DtWarn "未提升权限，跳过防火墙规则。局域网访问若被拦，请管理员执行本脚本。"
    Write-DtInfo "规则名: $ruleName  端口: $port/TCP"
    exit 0
}

$existing = @(Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)
if ($existing.Count -gt 0) {
    # 已存在规则：校验启用状态/方向/动作/协议/端口；正确则直接成功，不正确则原地校准，不产生重复规则。
    $primary = $existing[0]
    $portFilter = $primary | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
    $enabledOk = ([string]$primary.Enabled -eq 'True')
    $directionOk = ([string]$primary.Direction -eq 'Inbound')
    $actionOk = ([string]$primary.Action -eq 'Allow')
    $profileOk = ([string]$primary.Profile -match 'Any')
    $portOk = $portFilter -and ([string]$portFilter.Protocol -eq 'TCP') -and (@($portFilter.LocalPort) -contains [string]$port)
    if ($existing.Count -eq 1 -and $enabledOk -and $directionOk -and $actionOk -and $profileOk -and $portOk) {
        Write-DtOk "防火墙规则已存在且配置正确: $ruleName (TCP $port)"
        exit 0
    }

    Write-DtInfo "检测到已存在防火墙规则 $ruleName，校准为 TCP $port / Allow / Inbound..."
    $updated = $false
    try {
        Set-NetFirewallRule -Name $primary.Name -Direction Inbound -Action Allow -Profile Any -Enabled True -ErrorAction Stop
        if ($portFilter) {
            $portFilter | Set-NetFirewallPortFilter -Protocol TCP -LocalPort $port -ErrorAction Stop
        } else {
            throw "缺少端口过滤器"
        }
        $updated = $true
    } catch {
        $updated = $false
    }

    if (-not $updated) {
        # 极少数旧系统不支持原地修改端口过滤器：删除同名规则后重建一条，仍保证幂等。
        $existing | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow -Profile Any -Enabled True | Out-Null
    }

    # 清理历史重复的同名规则，只保留一条。
    $after = @(Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)
    if ($after.Count -gt 1) {
        $after | Select-Object -Skip 1 | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    }
    Write-DtOk "已校准入站规则: $ruleName (TCP $port)"
    exit 0
}

New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow -Profile Any -Enabled True | Out-Null
Write-DtOk "已添加入站规则: $ruleName (TCP $port)"
exit 0
