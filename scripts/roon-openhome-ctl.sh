#!/usr/bin/env bash
set -euo pipefail

INSTALL_DIR="${ROON_OPENHOME_DIR:-/opt/roon-openhome}"
CONFIG_PATH="${ROON_OPENHOME_CONFIG:-/etc/roon-openhome/config.json}"
ROON_DIR="${ROON_SERVER_DIR:-}"
SERVICE_NAME="roonserver.service"
DOTNET_BIN=""

if [ -f "${INSTALL_DIR}/install.env" ]; then
    # shellcheck disable=SC1090
    source "${INSTALL_DIR}/install.env"
fi

ROON_APPLIANCE_DIR="${ROON_APPLIANCE_DIR:-${ROON_DIR:+${ROON_DIR}/Appliance}}"
if [ -z "$DOTNET_BIN" ]; then
    if [ -n "$ROON_DIR" ] && [ -x "${ROON_DIR}/RoonDotnet/dotnet" ]; then
        DOTNET_BIN="${ROON_DIR}/RoonDotnet/dotnet"
    elif command -v dotnet >/dev/null 2>&1; then
        DOTNET_BIN="$(command -v dotnet)"
    fi
fi

usage() {
    cat <<EOF
Usage: $(basename "$0") <command> [args]

Commands:
  status                    Show patch status, integration mode, and active config
  enable                    Set "enabled": true in config.json
  disable                   Set "enabled": false in config.json
  set-queue-depth <N>       Update "queue_depth" (2..1000) in config.json
  set-cloud-mode <mode>     Set "cloud_delivery_mode" (cache_proxy|direct_redirect|direct_url)
  repatch                   Re-apply IL hooks into Roon.Broker.Core.dll
  restore                   Restore original Roon.Broker.Core.dll from backup
  config                    Print active config.json
EOF
}

update_json_key() {
    local key="$1"
    local value="$2"
    if [ ! -f "$CONFIG_PATH" ]; then
        echo "ERROR: Config file not found: $CONFIG_PATH" >&2
        exit 1
    fi
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$CONFIG_PATH" "$key" "$value" <<'PY'
import json, sys
path, key, raw_val = sys.argv[1], sys.argv[2], sys.argv[3]
with open(path, "r", encoding="utf-8") as f:
    data = json.load(f)
if raw_val in ("true", "false"):
    data[key] = (raw_val == "true")
elif raw_val.isdigit():
    data[key] = int(raw_val)
else:
    data[key] = raw_val
tmp = path + ".tmp"
with open(tmp, "w", encoding="utf-8") as f:
    json.dump(data, f, indent=2)
    f.write("\n")
import os
os.replace(tmp, path)
PY
    else
        case "$value" in
            true|false|[0-9]*)
                sed -i.bak -E "s/(\"${key}\"[[:space:]]*:[[:space:]]*)[^,}]*/\1${value}/" "$CONFIG_PATH"
                ;;
            *)
                sed -i.bak -E "s/(\"${key}\"[[:space:]]*:[[:space:]]*)[^,}]*/\1\"${value}\"/" "$CONFIG_PATH"
                ;;
        esac
        rm -f "${CONFIG_PATH}.bak"
    fi
}

CMD="${1:-status}"
shift || true

case "$CMD" in
    status)
        echo "Install dir:  ${INSTALL_DIR}"
        echo "Config file:  ${CONFIG_PATH}"
        echo "RoonServer:   ${ROON_DIR:-(not detected)}"
        echo "Service:      ${SERVICE_NAME}"
        if [ -n "$ROON_APPLIANCE_DIR" ] && [ -n "$DOTNET_BIN" ] && [ -f "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" ]; then
            echo "--- Patch Status ---"
            "${DOTNET_BIN}" "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" status "${ROON_APPLIANCE_DIR}" || true
        fi
        if [ -f "$CONFIG_PATH" ]; then
            echo "--- Config ---"
            cat "$CONFIG_PATH"
        fi
        ;;

    enable)
        update_json_key "enabled" "true"
        echo "Enabled roon-openhome in ${CONFIG_PATH}. Restart RoonServer to apply."
        ;;

    disable)
        update_json_key "enabled" "false"
        echo "Disabled roon-openhome in ${CONFIG_PATH}. Restart RoonServer to apply."
        ;;

    set-queue-depth)
        DEPTH="${1:-}"
        if ! [[ "$DEPTH" =~ ^[0-9]+$ ]] || [ "$DEPTH" -lt 2 ] || [ "$DEPTH" -gt 1000 ]; then
            echo "ERROR: Queue depth must be an integer between 2 and 1000." >&2
            exit 2
        fi
        update_json_key "queue_depth" "$DEPTH"
        echo "Updated queue_depth=${DEPTH} in ${CONFIG_PATH}. Restart RoonServer to apply."
        ;;

    set-cloud-mode)
        MODE="${1:-}"
        case "$MODE" in
            cache_proxy|direct_redirect|direct_url)
                update_json_key "cloud_delivery_mode" "$MODE"
                echo "Updated cloud_delivery_mode=${MODE} in ${CONFIG_PATH}. Restart RoonServer to apply."
                ;;
            *)
                echo "ERROR: Mode must be one of: cache_proxy, direct_redirect, direct_url" >&2
                exit 2
                ;;
        esac
        ;;

    repatch)
        if [ -z "$ROON_APPLIANCE_DIR" ] || [ -z "$DOTNET_BIN" ]; then
            echo "ERROR: RoonServer Appliance dir or dotnet binary not found." >&2
            exit 1
        fi
        "${DOTNET_BIN}" "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" apply "${ROON_APPLIANCE_DIR}" --runtime-dir "${INSTALL_DIR}" --force
        ;;

    restore)
        if [ -z "$ROON_APPLIANCE_DIR" ] || [ -z "$DOTNET_BIN" ]; then
            echo "ERROR: RoonServer Appliance dir or dotnet binary not found." >&2
            exit 1
        fi
        "${DOTNET_BIN}" "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" restore "${ROON_APPLIANCE_DIR}"
        ;;

    config)
        cat "$CONFIG_PATH"
        ;;

    -h|--help)
        usage
        ;;

    *)
        echo "Unknown command: $CMD" >&2
        usage >&2
        exit 2
        ;;
esac
