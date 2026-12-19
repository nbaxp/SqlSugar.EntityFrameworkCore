# 达梦 DM8 本地测试镜像：介质取自达梦官方 zip，用户/路径参照官方社区 Dockerfile 教程。
FROM ubuntu:24.04@sha256:b70dd3c4c01054b2d52f59986b17a9b070612a0a8eee1bc8a8dde885bd120e18

ARG DM_IMAGE_VERSION=20261104-r1
ARG VCS_REF=unknown
ARG DM_ZIP_URL=https://download.dameng.com/eco/adapter/DM8/202611/dm8_20261104_x86_rh6_64.zip
ARG DM_ZIP_SHA256=5f22b3fea53c85b2c0597635b94ffb12c5795eb192e6118fa11ca65d6dc2bd22
ARG TINI_VERSION=v0.19.0
ARG TINI_SHA256=93dcc18adc78c65a028a84799ecf8ad40c936fdfc5f2a57b1acda5a8117fa82c
ARG DMDBA_UID=1001
ARG DMDBA_GID=1001

LABEL org.opencontainers.image.ref.name="dameng" \
      org.opencontainers.image.version="${DM_IMAGE_VERSION}" \
      org.opencontainers.image.revision="${VCS_REF}" \
      org.opencontainers.image.source="https://github.com/nbaxp/SqlSugar.EntityFrameworkCore" \
      org.opencontainers.image.title="DM8 image" \
      org.opencontainers.image.licenses="proprietary"

ENV TZ=Asia/Shanghai \
    LANG=C.UTF-8 \
    INSTALL_DIR=/opt/dmdbms \
    DM_HOME=/opt/dmdbms/bin \
    DATA_DIR=/dbdata \
    ARCH_DIR=/dbarch \
    PATH=/opt/dmdbms/bin:$PATH \
    LD_LIBRARY_PATH=/opt/dmdbms/bin \
    PAGE_SIZE=16 \
    EXTENT_SIZE=16 \
    LOG_SIZE=256 \
    CHARSET=1 \
    CASE_SENSITIVE=0 \
    INSTANCE_NAME=DMSERVER \
    PORT_NUM=5236

RUN ln -snf /usr/share/zoneinfo/$TZ /etc/localtime \
 && echo "$TZ" > /etc/timezone \
 && apt-get -o Acquire::http::Proxy=false -o Acquire::https::Proxy=false update \
 && apt-get -o Acquire::http::Proxy=false -o Acquire::https::Proxy=false install -y --no-install-recommends \
      ca-certificates curl gosu libaio1t64 libstdc++6 unzip libarchive-tools \
 && rm -rf /var/lib/apt/lists/*

RUN groupadd -g ${DMDBA_GID} -r dinstall \
 && useradd -u ${DMDBA_UID} -r -g dinstall -m -d /home/dmdba -s /bin/bash dmdba \
 && mkdir -p ${DATA_DIR} ${ARCH_DIR} /soft \
 && chown -R dmdba:dinstall /home/dmdba ${DATA_DIR} ${ARCH_DIR} /soft

RUN set -eux; \
    curl -fsSL --retry 3 "https://github.com/krallin/tini/releases/download/${TINI_VERSION}/tini" -o /tini; \
    echo "${TINI_SHA256}  /tini" | sha256sum -c -; \
    chmod 755 /tini

RUN set -eux; \
    curl -fsSL --retry 3 "${DM_ZIP_URL}" -o /tmp/dm8.zip; \
    echo "${DM_ZIP_SHA256}  /tmp/dm8.zip" | sha256sum -c -; \
    mkdir -p /tmp/dmpkg /tmp/dmcd; \
    unzip -q /tmp/dm8.zip -d /tmp/dmpkg; \
    ISO_PATH="$(find /tmp/dmpkg -maxdepth 3 -iname '*.iso' | head -n 1)"; \
    [ -n "$ISO_PATH" ] || { echo 'zip 中未找到 iso'; exit 1; }; \
    bsdtar -xf "$ISO_PATH" -C /tmp/dmcd; \
    DM_BIN_PATH="$(find /tmp/dmcd -maxdepth 3 -iname 'DMInstall.bin' | head -n 1)"; \
    [ -n "$DM_BIN_PATH" ] || { echo 'ISO 中未找到 DMInstall.bin'; exit 1; }; \
    chmod 755 "$DM_BIN_PATH"; \
    printf '%s\n' \
      '<?xml version="1.0"?>' \
      '<DATABASE>' \
      '    <LANGUAGE>EN</LANGUAGE>' \
      '    <TIME_ZONE>+08:00</TIME_ZONE>' \
      '    <KEY></KEY>' \
      '    <INSTALL_TYPE>1</INSTALL_TYPE>' \
      "    <INSTALL_PATH>${INSTALL_DIR}</INSTALL_PATH>" \
      '    <INIT_DB>N</INIT_DB>' \
      '</DATABASE>' \
    > /tmp/db_install.ini; \
    cd "$(dirname "$DM_BIN_PATH")" && ./"$(basename "$DM_BIN_PATH")" -q /tmp/db_install.ini; \
    rm -rf /tmp/dm8.zip /tmp/dmpkg /tmp/dmcd /tmp/db_install.ini; \
    rm -rf /opt/dmdbms/doc /opt/dmdbms/drivers /opt/dmdbms/include /opt/dmdbms/jdk \
           /opt/dmdbms/uninstall /opt/dmdbms/samples /opt/dmdbms/bin2 /opt/dmdbms/desktop; \
    chown -R dmdba:dinstall ${INSTALL_DIR}

COPY docker/dameng/entrypoint.sh /soft/entrypoint.sh
RUN chmod 755 /soft/entrypoint.sh

WORKDIR ${DM_HOME}
EXPOSE 5236
VOLUME ["/dbdata", "/dbarch"]

HEALTHCHECK --interval=10s --timeout=10s --retries=20 --start-period=120s \
  CMD /opt/dmdbms/bin/disql "SYSDBA/${SYSDBA_PWD}@localhost:${PORT_NUM}" -e "SELECT 1;" >/dev/null 2>&1 || exit 1

ENTRYPOINT ["/tini", "--", "/soft/entrypoint.sh"]
