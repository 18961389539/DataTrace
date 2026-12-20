#!/usr/bin/env bash
# DataTrace Linux 升级脚本：停止服务、备份二进制与数据、替换发布文件、启动并健康检查，失败自动回滚。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RELEASE_DIR="${1:-$SCRIPT_DIR/../publish}"
PORT="${DATATRACE_PORT:-5080}"
INSTALL_DIR="/opt/datatrace"
DATA_ROOT="/var/lib/datatrace"
BACKUP_ROOT="/var/backups/datatrace"
STAMP="$(date +%Y%m%d-%H%M%S)"
BACKUP_DIR="$BACKUP_ROOT/upgrade-$STAMP"

if [[ $EUID -ne 0 ]]; then
  echo "请使用 root 或 sudo 运行 upgrade-linux.sh" >&2
  exit 1
fi
if [[ ! -f "$RELEASE_DIR/DataTrace.Web" ]]; then
  echo "发布目录缺少 DataTrace.Web：$RELEASE_DIR" >&2
  exit 1
fi

echo "[1/6] 停止服务并等待优雅退出"
systemctl stop datatrace.service

echo "[2/6] 自动备份二进制与数据到 $BACKUP_DIR"
install -d -m 0750 "$BACKUP_DIR"
cp -a "$INSTALL_DIR/DataTrace.Web" "$BACKUP_DIR/" 2>/dev/null || true
if [[ -d "$INSTALL_DIR/wwwroot" ]]; then cp -a "$INSTALL_DIR/wwwroot" "$BACKUP_DIR/"; fi
if [[ -d "$DATA_ROOT" ]]; then tar -czf "$BACKUP_DIR/datatrace-data.tar.gz" -C "$(dirname "$DATA_ROOT")" "$(basename "$DATA_ROOT")"; fi
cat > "$BACKUP_DIR/rollback.path" <<EOF
$INSTALL_DIR
$DATA_ROOT
EOF

echo "[3/6] 替换发布文件（保留 DataRoot/配置/证书）"
install -m 0750 -o root -g root "$RELEASE_DIR/DataTrace.Web" "$INSTALL_DIR/DataTrace.Web"
if [[ -d "$RELEASE_DIR/wwwroot" ]]; then
  rm -rf "$INSTALL_DIR/wwwroot"
  cp -a "$RELEASE_DIR/wwwroot" "$INSTALL_DIR/"
fi
chown -R datatrace:datatrace "$DATA_ROOT"

echo "[4/6] 启动服务"
systemctl daemon-reload
systemctl start datatrace.service

echo "[5/6] 健康检查"
healthy=0
for i in $(seq 1 30); do
  if curl -fsS "http://127.0.0.1:${PORT}/healthz" >/dev/null 2>&1; then healthy=1; break; fi
  sleep 1
done
if [[ "$healthy" -ne 1 ]]; then
  echo "[6/6] 健康检查失败，自动回滚到 $BACKUP_DIR" >&2
  "$SCRIPT_DIR/rollback-linux.sh" "$BACKUP_DIR" || true
  exit 1
fi

echo "[6/6] 升级完成，备份位于 $BACKUP_DIR"
