#!/usr/bin/env bash
set -euo pipefail

INSTALL_DIR="/opt/roon-openhome"
ROON_DIR=""
CONFIG_PATH="/etc/roon-openhome/config.json"
SERVICE_NAME="roonserver.service"
PURGE=0
RESTART_SERVICE=0

usage() {
    cat <<EOF
Usage: $(basename "$0") [options]

Cleanly restores original Roon.Broker.Core.dll and removes roon-openhome RoonServer integration.

Options:
  --install-dir <path>   Install directory (default: /opt/roon-openhome)
  --roon-dir <path>      RoonServer root directory (auto-loaded from install.env)
  --service <unit>       systemd service name (auto-loaded from install.env)
  --purge                Also remove install directory and config file
  --restart              Restart systemd RoonServer service after uninstall
  -h, --help             Show this help
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --install-dir)  INSTALL_DIR="$2"; shift 2 ;;
        --roon-dir)     ROON_DIR="$2"; shift 2 ;;
        --service)      SERVICE_NAME="$2"; shift 2 ;;
        --purge)        PURGE=1; shift ;;
        --restart)      RESTART_SERVICE=1; shift ;;
        -h|--help)      usage; exit 0 ;;
        *)              echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

DOTNET_BIN=""
if [ -f "${INSTALL_DIR}/install.env" ]; then
    # shellcheck disable=SC1090
    source "${INSTALL_DIR}/install.env"
fi

ROON_APPLIANCE_DIR="${ROON_DIR:+${ROON_DIR}/Appliance}"
if [ -z "$DOTNET_BIN" ]; then
    if [ -n "$ROON_DIR" ] && [ -x "${ROON_DIR}/RoonDotnet/dotnet" ]; then
        DOTNET_BIN="${ROON_DIR}/RoonDotnet/dotnet"
    elif command -v dotnet >/dev/null 2>&1; then
        DOTNET_BIN="$(command -v dotnet)"
    fi
fi

# 1. Restore original Roon.Broker.Core.dll
if [ -n "$ROON_APPLIANCE_DIR" ] && [ -d "$ROON_APPLIANCE_DIR" ]; then
    if [ -n "$DOTNET_BIN" ] && [ -f "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" ]; then
        echo "==> Restoring ${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll via patcher"
        "${DOTNET_BIN}" "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" restore "${ROON_APPLIANCE_DIR}" || true
    elif [ -f "${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll.roon-openhome.orig" ]; then
        echo "==> Restoring ${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll from backup"
        mv -f "${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll.roon-openhome.orig" "${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll"
    fi
fi

# 2. Remove systemd drop-in if present
DROPIN_FILE="/etc/systemd/system/${SERVICE_NAME}.d/roon-openhome.conf"
if [ -f "${DROPIN_FILE}" ]; then
    echo "==> Removing systemd drop-in ${DROPIN_FILE}"
    rm -f "${DROPIN_FILE}"
    rmdir "/etc/systemd/system/${SERVICE_NAME}.d" 2>/dev/null || true
    if command -v systemctl >/dev/null 2>&1; then
        systemctl daemon-reload
    fi
fi

# 3. Clean start.sh wrapper block if present
if [ -n "$ROON_DIR" ] && [ -f "${ROON_DIR}/start.sh" ]; then
    START_SH="${ROON_DIR}/start.sh"
    if grep -q "# >>> roon-openhome begin >>>" "${START_SH}" 2>/dev/null; then
        echo "==> Removing roon-openhome block from ${START_SH}"
        awk '
            $0 == "# >>> roon-openhome begin >>>" { skip=1; next }
            $0 == "# <<< roon-openhome end <<<" { skip=0; next }
            !skip { print }
        ' "${START_SH}" > "${START_SH}.tmp"
        chmod --reference="${START_SH}" "${START_SH}.tmp" 2>/dev/null || chmod +x "${START_SH}.tmp"
        mv "${START_SH}.tmp" "${START_SH}"
        rm -f "${START_SH}.roon-openhome.orig"
    fi
fi

# 4. Remove CLI symlink
if [ -L "/usr/local/bin/roon-openhome-ctl" ]; then
    rm -f /usr/local/bin/roon-openhome-ctl
fi

# 5. Optional purge
if [ "$PURGE" -eq 1 ]; then
    echo "==> Purging ${INSTALL_DIR} and ${CONFIG_PATH}"
    rm -rf "${INSTALL_DIR}"
    rm -f "${CONFIG_PATH}"
    rmdir "$(dirname "${CONFIG_PATH}")" 2>/dev/null || true
fi

if [ "$RESTART_SERVICE" -eq 1 ] && command -v systemctl >/dev/null 2>&1; then
    echo "==> Restarting ${SERVICE_NAME}"
    systemctl restart "${SERVICE_NAME}"
else
    echo "==> Uninstall complete. Restart RoonServer to return to stock behavior."
fi
