#!/bin/sh
set -eu

: "${SYSDBA_PWD:?SYSDBA_PWD 必须注入}"
: "${SYSAUDITOR_PWD:?SYSAUDITOR_PWD 必须注入}"

DM_HOME="${DM_HOME:-/opt/dmdbms/bin}"
DATA_DIR="${DATA_DIR:-/dbdata}"
ARCH_DIR="${ARCH_DIR:-/dbarch}"
DB_NAME="${DB_NAME:-DAMENG}"
DM_INI="${DATA_DIR}/${DB_NAME}/dm.ini"

mkdir -p "$DATA_DIR" "$ARCH_DIR"
chown -R dmdba:dinstall "$DATA_DIR" "$ARCH_DIR"

if [ ! -f "$DM_INI" ]; then
  echo "[entrypoint] 初始化达梦实例 ${DB_NAME}"
  gosu dmdba "$DM_HOME/dminit" \
    PATH="$DATA_DIR" \
    DB_NAME="$DB_NAME" \
    INSTANCE_NAME="${INSTANCE_NAME:-DMSERVER}" \
    PORT_NUM="${PORT_NUM:-5236}" \
    PAGE_SIZE="${PAGE_SIZE:-16}" \
    EXTENT_SIZE="${EXTENT_SIZE:-16}" \
    LOG_SIZE="${LOG_SIZE:-256}" \
    CHARSET="${CHARSET:-1}" \
    CASE_SENSITIVE="${CASE_SENSITIVE:-0}" \
    SYSDBA_PWD="$SYSDBA_PWD" \
    SYSAUDITOR_PWD="$SYSAUDITOR_PWD"
fi

echo "[entrypoint] 启动 ${DM_INI}"
exec gosu dmdba "$DM_HOME/dmserver" "$DM_INI"
