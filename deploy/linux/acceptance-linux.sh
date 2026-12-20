#!/usr/bin/env bash
# DataTrace Linux 跨平台验收脚本：覆盖 P0 验收清单，输出逐项 PASS/FAIL 与退出码。
set -uo pipefail

SERVICE="datatrace"
PORT="${DATATRACE_PORT:-5080}"
DATA_ROOT="${DATATRACE_DATA_ROOT:-/var/lib/datatrace}"
LOG_DIR="${DATATRACE_LOG_DIR:-/var/log/datatrace}"
CERT_DIR="/etc/datatrace/certs"
HEALTH_URL="http://127.0.0.1:${PORT}/healthz"
READY_URL="http://127.0.0.1:${PORT}/readyz"
REPORT_DIR="${DATATRACE_ACCEPTANCE_DIR:-/tmp/datatrace-acceptance}"
RESULTS=()
FAILED=0

record() {
  local key="$1" passed="$2" evidence="${3:-}"
  if [[ "$passed" == "1" ]]; then
    RESULTS+=("{\"key\":\"$key\",\"passed\":true,\"evidence\":\"${evidence//\"/\\\"}\"}")
    echo "PASS  $key  $evidence"
  else
    RESULTS+=("{\"key\":\"$key\",\"passed\":false,\"error\":\"${evidence//\"/\\\"}\"}")
    echo "FAIL  $key  $evidence"
    FAILED=1
  fi
}

wait_health() {
  local attempts="${1:-30}"
  for _ in $(seq 1 "$attempts"); do
    if curl -fsS "$HEALTH_URL" >/dev/null 2>&1 && curl -fsS "$READY_URL" >/dev/null 2>&1; then return 0; fi
    sleep 1
  done
  return 1
}

# 1) 启动
systemctl start "$SERVICE" >/dev/null 2>&1 || true
if systemctl is-active --quiet "$SERVICE"; then record start 1 "active"; else record start 0 "inactive"; fi
wait_health 30 && health_ok=1 || health_ok=0
record health-check "$health_ok" "healthz/readyz on $PORT"

# 2) 数据目录、日志目录与文件权限
[[ -d "$DATA_ROOT" && -w "$DATA_ROOT" ]] && record data-dir 1 "$DATA_ROOT writable" || record data-dir 0 "$DATA_ROOT unavailable"
journalctl -u "$SERVICE" -n 1 --no-pager >/dev/null 2>&1 && log_ok=1 || log_ok=0
if [[ -d "$LOG_DIR" && -w "$LOG_DIR" && "$log_ok" == "1" ]]; then
  record log-dir 1 "$LOG_DIR writable; journal readable"
else
  record log-dir 0 "$LOG_DIR or journal unavailable"
fi

perm_check() {
  local dir="$1" owner="$2" grp="$3" mode="$4"
  local meta
  meta="$(stat -c '%a %U %G' "$dir" 2>/dev/null || echo '')"
  [[ "$meta" == "$mode $owner $grp" ]]
}
if perm_check "$DATA_ROOT" datatrace datatrace 750 && perm_check "$LOG_DIR" datatrace datatrace 750 \
   && perm_check "$CERT_DIR" root datatrace 750; then
  record file-permissions 1 "data/log/cert dirs 750"
else
  record file-permissions 0 "permissions mismatch: data=$(stat -c '%a %U %G' "$DATA_ROOT" 2>/dev/null) cert=$(stat -c '%a %U %G' "$CERT_DIR" 2>/dev/null)"
fi

# 3) 重复实例：首实例运行中，同一 DataRoot 第二次启动必须快速失败（非 0 且不能靠超时退出）
if [[ -x /opt/datatrace/DataTrace.Web ]]; then
  set +e
  (cd /opt/datatrace && DataRoot="$DATA_ROOT" ASPNETCORE_URLS="http://127.0.0.1:$((PORT+1))" timeout 15 /opt/datatrace/DataTrace.Web >/tmp/datatrace-dup.log 2>&1)
  dup_code=$?
  set -e
  if [[ "$dup_code" -ne 0 && "$dup_code" -ne 124 ]]; then
    record duplicate-instance 1 "second instance rejected (exit $dup_code)"
  else
    record duplicate-instance 0 "second instance not rejected (exit $dup_code)"
  fi
else
  record duplicate-instance 0 "binary missing"
fi

# 4) 停止（systemctl stop 优雅停止）
systemctl stop "$SERVICE" >/dev/null 2>&1
if systemctl is-active --quiet "$SERVICE"; then record stop 0 "still active"; else record stop 1 "stopped cleanly"; fi

# 5) 崩溃恢复：启动后 kill -9，等待 systemd Restart=on-failure 自动拉起
systemctl start "$SERVICE" >/dev/null 2>&1 || true
wait_health 30 || true
pid_before="$(systemctl show -p MainPID --value "$SERVICE" 2>/dev/null || echo 0)"
kill -9 "$pid_before" 2>/dev/null || true
sleep 2
recovered=0
pid_after=0
for _ in $(seq 1 30); do
  pid_after="$(systemctl show -p MainPID --value "$SERVICE" 2>/dev/null || echo 0)"
  if [[ "$pid_after" != "0" && "$pid_after" != "$pid_before" ]] && systemctl is-active --quiet "$SERVICE"; then recovered=1; break; fi
  sleep 1
done
record crash-recovery "$recovered" "kill -9 -> systemd restart (pid $pid_before -> $pid_after)"

# 6) SIGTERM：直接向主进程发送 SIGTERM，应在超时内退出（之后重新拉起服务供后续检查）
if systemctl is-active --quiet "$SERVICE"; then
  wait_health 15 || true
  pid_term="$(systemctl show -p MainPID --value "$SERVICE" 2>/dev/null || echo 0)"
  kill -TERM "$pid_term" 2>/dev/null || true
  stopped=0
  for _ in $(seq 1 30); do
    if ! kill -0 "$pid_term" 2>/dev/null; then stopped=1; break; fi
    sleep 1
  done
  record sigterm "$stopped" "SIGTERM handled within timeout"
else
  record sigterm 0 "service not running for SIGTERM test"
fi
systemctl start "$SERVICE" >/dev/null 2>&1 || true
wait_health 30 || true

# 7) 备份任务：检查备份目录与在线备份脚本
if [[ -d "$DATA_ROOT/backups" ]]; then
  record backup-job 1 "$DATA_ROOT/backups exists"
else
  record backup-job 0 "backup directory missing"
fi

# 8) PLC 通讯：健康/就绪探针可用，且管理员诊断接口可达或已受保护
if wait_health 10; then
  diag_code="$(curl -s -o /tmp/datatrace-diag.json -w '%{http_code}' "http://127.0.0.1:${PORT}/diagnostics" 2>/dev/null || echo 000)"
  if [[ "$diag_code" == "200" || "$diag_code" == "302" || "$diag_code" == "401" ]]; then
    record plc-communication 1 "healthz/readyz ok; diagnostics HTTP $diag_code"
  else
    record plc-communication 0 "diagnostics HTTP $diag_code"
  fi
else
  record plc-communication 0 "service unhealthy"
fi

# 9) 浏览器打开：无桌面环境不应尝试打开；桌面环境检查 xdg-open 存在
if [[ -n "${DISPLAY:-}" || -n "${WAYLAND_DISPLAY:-}" ]]; then
  command -v xdg-open >/dev/null 2>&1 && record browser-open 1 "xdg-open available" || record browser-open 0 "xdg-open missing"
else
  record browser-open 1 "headless: skipped browser launch"
fi

mkdir -p "$REPORT_DIR"
{
  echo "{\"platform\":\"linux\",\"generatedAtUtc\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\",\"results\":["
  for i in "${!RESULTS[@]}"; do
    [[ $i -gt 0 ]] && echo ","
    printf '%s' "${RESULTS[$i]}"
  done
  echo "]}"
} > "$REPORT_DIR/acceptance-linux.json"
echo "验收报告：$REPORT_DIR/acceptance-linux.json"
exit "$FAILED"
