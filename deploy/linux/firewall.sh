#!/usr/bin/env bash
# DataTrace 防火墙配置：仅开放 Web 端口；如配置了 PLC/外部访问可再按需放行。
set -euo pipefail

PORT="${1:-5080}"
if command -v ufw >/dev/null 2>&1; then
  ufw allow "${PORT}/tcp" comment "DataTrace Web"
  ufw status verbose
elif command -v firewall-cmd >/dev/null 2>&1; then
  firewall-cmd --permanent --add-port="${PORT}/tcp"
  firewall-cmd --reload
  firewall-cmd --list-ports
else
  echo "未检测到 ufw 或 firewalld，请按现场防火墙策略手工开放 TCP ${PORT}" >&2
fi
