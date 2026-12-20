#!/usr/bin/env bash
# DataTrace Linux 回滚脚本：从 upgrade-* 备份恢复二进制与数据后重启并检查健康。
set -euo pipefail

BACKUP_DIR="${1:?用法: rollback-linux.sh <备份目录>}"
PORT="${DATATRACE_PORT:-5080}"
INSTALL_DIR="/opt/datatrace"
DATA_ROOT="/var/lib/datatrace"

if [[ $EUID -ne 0 ]]; then
  echo "请使用 root 或 sudo 运行 rollback-linux.sh" >&2
  exit 1
fi
if [[ ! -d "$BACKUP_DIR" ]]; then
  echo "备份目录不存在：$BACKUP_DIR" >&2
  exit 1
fi

systemctl stop datatrace.service || true
if [[ -f "$BACKUP_DIR/DataTrace.Web" ]]; then
  install -m 0750 -o root -g root "$BACKUP_DIR/DataTrace.Web" "$INSTALL_DIR/DataTrace.Web"
fi
if [[ -d "$BACKUP_DIR/wwwroot" ]]; then
  rm -rf "$INSTALL_DIR/wwwroot"
  cp -a "$BACKUP_DIR/wwwroot" "$INSTALL_DIR/"
fi
if [[ -f "$BACKUP_DIR/datatrace-data.tar.gz" ]]; then
  tar -xzf "$BACKUP_DIR/datatrace-data.tar.gz" -C "$(dirname "$DATA_ROOT")"
  chown -R datatrace:datatrace "$DATA_ROOT"
fi
systemctl daemon-reload
systemctl start datatrace.service
for i in $(seq 1 30); do
  if curl -fsS "http://127.0.0.1:${PORT}/healthz" >/dev/null 2>&1; then
    echo "回滚完成且健康检查通过：$BACKUP_DIR"
    exit 0
  fi
  sleep 1
done
echo "回滚后健康检查未通过，请查看 journalctl -u datatrace" >&2
exit 1
