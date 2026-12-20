#!/usr/bin/env bash
# DataTrace Linux 安装脚本：创建 systemd 用户、目录权限、证书目录、journald、systemd 服务并启动。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RELEASE_DIR="${1:-$SCRIPT_DIR/../publish}"
PORT="${DATATRACE_PORT:-5080}"
INSTALL_DIR="/opt/datatrace"
DATA_ROOT="/var/lib/datatrace"
LOG_DIR="/var/log/datatrace"
CONFIG_DIR="/etc/datatrace"
CERT_DIR="/etc/datatrace/certs"
SERVICE_USER="datatrace"

if [[ $EUID -ne 0 ]]; then
  echo "请使用 root 或 sudo 运行 install-linux.sh" >&2
  exit 1
fi
if [[ ! -f "$RELEASE_DIR/DataTrace.Web" ]]; then
  echo "发布目录缺少 DataTrace.Web：$RELEASE_DIR" >&2
  exit 1
fi

# 1. 系统用户与组
if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
  useradd --system --home-dir "$INSTALL_DIR" --shell /usr/sbin/nologin "$SERVICE_USER"
fi

# 2. 目录与权限：DataRoot 750、日志 750、证书目录 750 root:datatrace
install -d -m 0750 -o root -g root "$INSTALL_DIR"
install -d -m 0750 -o "$SERVICE_USER" -g "$SERVICE_USER" "$DATA_ROOT" "$DATA_ROOT/backups" "$LOG_DIR"
install -d -m 0750 -o root -g "$SERVICE_USER" "$CONFIG_DIR" "$CERT_DIR"
install -m 0750 -o root -g root "$RELEASE_DIR/DataTrace.Web" "$INSTALL_DIR/DataTrace.Web"
if [[ -d "$RELEASE_DIR/wwwroot" ]]; then
  cp -a "$RELEASE_DIR/wwwroot" "$INSTALL_DIR/" || true
fi

# 3. 配置文件
if [[ ! -f "$CONFIG_DIR/datatrace.env" ]]; then
  install -m 0640 -o root -g "$SERVICE_USER" "$SCRIPT_DIR/datatrace.env" "$CONFIG_DIR/datatrace.env"
fi
TMP_UNIT="$(mktemp)"
cp "$SCRIPT_DIR/datatrace.service" "$TMP_UNIT"
sed -i "s#^Environment=ASPNETCORE_URLS=.*#Environment=ASPNETCORE_URLS=http://0.0.0.0:${PORT}#" "$TMP_UNIT"
install -m 0644 "$TMP_UNIT" /etc/systemd/system/datatrace.service
rm -f "$TMP_UNIT"

# 4. journald 与 tmpfiles
install -d -m 0755 /etc/systemd/journald.conf.d
install -m 0644 "$SCRIPT_DIR/journald-datatrace.conf" /etc/systemd/journald.conf.d/datatrace.conf
install -m 0644 "$SCRIPT_DIR/datatrace.tmpfiles.conf" /etc/tmpfiles.d/datatrace.conf
systemd-tmpfiles --create /etc/tmpfiles.d/datatrace.conf || true
systemctl restart systemd-journald || true
systemctl daemon-reload
systemctl enable datatrace.service
systemctl restart datatrace.service

# 5. 健康检查与端口提示
for i in $(seq 1 30); do
  if curl -fsS "http://127.0.0.1:${PORT}/healthz" >/dev/null 2>&1; then
    echo "DataTrace 已启动：http://127.0.0.1:${PORT}/healthz"
    break
  fi
  sleep 1
done
systemctl --no-pager --full status datatrace.service || true
echo "如需开放防火墙，请运行：$SCRIPT_DIR/firewall.sh ${PORT}"
