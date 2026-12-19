#!/usr/bin/env bash
# 真实三方数据库测试入口：按库串行执行；每批只启一个 compose 服务，跑该 DbType 的多库用例后停止。
# 非多库用例与官方规格测试只跑一次；SQLite 不需要容器，其余库按 DbType 逐库启停。
# 默认覆盖 SQLite / MySQL / PostgreSQL；可选库由 WTA_TEST_DM / WTA_TEST_KINGBASE / WTA_TEST_OPENGAUSS /
# WTA_TEST_DORIS / WTA_TEST_SQLSERVER / WTA_TEST_ORACLE 启用；WTA_TEST_ALL_OPTIONAL=1 一次性覆盖全部可选库。
set -euo pipefail
cd "$(dirname "$0")"

databases=(Sqlite MySql PostgreSQL)
if [[ "${WTA_TEST_ALL_OPTIONAL:-0}" == "1" ]]; then
  databases+=(Dm Kdbndp OpenGauss Doris SqlServer Oracle)
else
  if [[ "${WTA_TEST_DM:-0}" == "1" ]]; then
    databases+=(Dm)
  fi
  if [[ "${WTA_TEST_KINGBASE:-0}" == "1" ]]; then
    databases+=(Kdbndp)
  fi
  if [[ "${WTA_TEST_OPENGAUSS:-0}" == "1" ]]; then
    databases+=(OpenGauss)
  fi
  if [[ "${WTA_TEST_DORIS:-0}" == "1" ]]; then
    databases+=(Doris)
  fi
  if [[ "${WTA_TEST_SQLSERVER:-0}" == "1" ]]; then
    databases+=(SqlServer)
  fi
  if [[ "${WTA_TEST_ORACLE:-0}" == "1" ]]; then
    databases+=(Oracle)
  fi
fi

service_for() {
  case "$1" in
    Sqlite) printf '' ;;
    MySql) printf 'mysql' ;;
    PostgreSQL) printf 'postgres' ;;
    Dm) printf 'dameng' ;;
    Kdbndp) printf 'kingbase' ;;
    OpenGauss) printf 'opengauss' ;;
    Doris) printf 'doris' ;;
    SqlServer) printf 'sqlserver' ;;
    Oracle) printf 'oracle' ;;
    *) printf 'unknown' ;;
  esac
}

initial_running="$(docker compose ps --status running --services | tr -d '\r')"
current_service=""
service_started_by_us=0

cleanup() {
  if [[ "$service_started_by_us" == "1" && -n "$current_service" ]]; then
    docker compose stop "$current_service"
  fi
}
trap cleanup EXIT

unset WTA_TEST_DBTYPE
unset WTA_TEST_ALL_DB
dotnet test --filter 'FullyQualifiedName!~SqlSugarMultiDatabaseTests' "$@"

for db in "${databases[@]}"; do
  service="$(service_for "$db")"
  current_service="$service"
  service_started_by_us=0

  if [[ -n "$service" ]]; then
    if ! printf '%s\n' "$initial_running" | grep -qx "$service"; then
      service_started_by_us=1
    fi
    docker compose up -d --wait --build "$service"
  fi

  # 单库批次只跑自建测试工程：SpecificationTests 在该过滤下零测试会返回 MTP 退出码 8。
  WTA_TEST_DBTYPE="$db" dotnet test \
    --project tests/SqlSugar.EntityFrameworkCore.Tests/SqlSugar.EntityFrameworkCore.Tests.csproj \
    --filter 'FullyQualifiedName~SqlSugarMultiDatabaseTests' "$@"

  if [[ "$service_started_by_us" == "1" ]]; then
    docker compose stop "$service"
  fi
  current_service=""
  service_started_by_us=0
done
