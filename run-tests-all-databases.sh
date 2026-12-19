#!/usr/bin/env bash
# 真实三方数据库测试入口：先启动 compose 中的 MySQL / PostgreSQL，再跑全量 dotnet test。
# SQLite 用例使用临时文件；MySQL/PG/人大金仓用例连接 compose 服务并在结束后清理随机库。
# 达梦/人大金仓/openGauss/Doris/SQL Server/Oracle 为可选矩阵，分别由 WTA_TEST_DM / WTA_TEST_KINGBASE / WTA_TEST_OPENGAUSS / WTA_TEST_DORIS / WTA_TEST_SQLSERVER / WTA_TEST_ORACLE 启用。
set -euo pipefail
cd "$(dirname "$0")"

services=(mysql postgres)
if [[ "${WTA_TEST_DM:-0}" == "1" ]]; then
  services+=(dameng)
fi
if [[ "${WTA_TEST_KINGBASE:-0}" == "1" ]]; then
  services+=(kingbase)
fi
if [[ "${WTA_TEST_OPENGAUSS:-0}" == "1" ]]; then
  services+=(opengauss)
fi
if [[ "${WTA_TEST_DORIS:-0}" == "1" ]]; then
  services+=(doris)
fi
if [[ "${WTA_TEST_SQLSERVER:-0}" == "1" ]]; then
  services+=(sqlserver)
fi
if [[ "${WTA_TEST_ORACLE:-0}" == "1" ]]; then
  services+=(oracle)
fi

initial_running="$(docker compose ps --status running --services | tr -d '\r')"
docker compose up -d --wait --build "${services[@]}"

cleanup() {
  current_running="$(docker compose ps --status running --services | tr -d '\r')"
  for service in "${services[@]}"; do
    if ! printf '%s\n' "$initial_running" | grep -qx "$service" \
      && printf '%s\n' "$current_running" | grep -qx "$service"; then
      docker compose stop "$service"
    fi
  done
}
trap cleanup EXIT

export WTA_TEST_ALL_DB=1
dotnet test "$@"
