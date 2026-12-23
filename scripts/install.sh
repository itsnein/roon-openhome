#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUNDLE_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

INSTALL_DIR="/opt/roon-openhome"
CONFIG_PATH="/etc/roon-openhome/config.json"
ROON_DIR="${ROON_SERVER_DIR:-}"
SERVICE_NAME="roonserver.service"
INTEGRATION_MODE="auto" # auto | systemd | wrapper | manual
RESTART_SERVICE=0

usage() {
    cat <<EOF
Usage: $(basename "$0") [options]

Installs roon-openhome into a Linux RoonServer installation.
Uses RoonServer's own bundled RoonDotnet runtime (no separate .NET install required).

Options:
  --roon-dir <path>          RoonServer root directory (auto-detected: /opt/RoonServer, etc.)
  --install-dir <path>       Install prefix (default: /opt/roon-openhome)
  --config <path>            Config file path (default: /etc/roon-openhome/config.json)
  --service <unit>           systemd service name (default: roonserver.service)
  --mode <auto|systemd|wrapper|manual>
                             Integration mode (default: auto)
                               systemd: install systemd drop-in (recommended on systemd Linux)
                               wrapper: hook RoonServer/start.sh directly (non-systemd/containers)
                               manual:  patch DLL + install binaries only; user exports env vars
  --restart                  Restart systemd RoonServer service after installation
  -h, --help                 Show this help
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --roon-dir)     ROON_DIR="$2"; shift 2 ;;
        --install-dir)  INSTALL_DIR="$2"; shift 2 ;;
        --config)       CONFIG_PATH="$2"; shift 2 ;;
        --service)      SERVICE_NAME="$2"; shift 2 ;;
        --mode)         INTEGRATION_MODE="$2"; shift 2 ;;
        --restart)      RESTART_SERVICE=1; shift ;;
        -h|--help)      usage; exit 0 ;;
        *)              echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

# Locate built artifacts (either running from dist/roon-openhome or directly from repo checkout)
ARTIFACT_DIR="${BUNDLE_ROOT}"
if [ ! -f "${ARTIFACT_DIR}/RoonOpenHome.Runtime.dll" ]; then
    if [ -f "${BUNDLE_ROOT}/dist/roon-openhome/RoonOpenHome.Runtime.dll" ]; then
        ARTIFACT_DIR="${BUNDLE_ROOT}/dist/roon-openhome"
    else
        echo "ERROR: Built binaries not found. Run scripts/build.sh first." >&2
        exit 1
    fi
fi

# Auto-detect RoonServer root
if [ -z "$ROON_DIR" ]; then
    for candidate in "/opt/RoonServer" "/usr/local/RoonServer" "${HOME}/RoonServer"; do
        if [ -f "${candidate}/Appliance/Roon.Broker.Core.dll" ]; then
            ROON_DIR="${candidate}"
            break
        fi
    done
fi

if [ -n "$ROON_DIR" ] && [ -f "${ROON_DIR}/Roon.Broker.Core.dll" ] && [ "$(basename "$ROON_DIR")" = "Appliance" ]; then
    ROON_DIR="$(dirname "$ROON_DIR")"
fi

if [ -z "$ROON_DIR" ] || [ ! -f "${ROON_DIR}/Appliance/Roon.Broker.Core.dll" ]; then
    echo "ERROR: Could not locate RoonServer installation (missing Appliance/Roon.Broker.Core.dll)." >&2
    echo "       Pass --roon-dir /path/to/RoonServer" >&2
    exit 1
fi

ROON_APPLIANCE_DIR="${ROON_DIR}/Appliance"

# Prefer RoonServer's bundled RoonDotnet runtime (legacy 2.6x), fall back to system dotnet.
# On self-contained RoonServer 2.76+ (Appliance/RoonAppliance.exe), no external dotnet binary
# is required: RoonOpenHome.Hook.dll auto-patches Roon.Broker.Core.dll inside RoonAppliance's
# own .NET 10 CoreCLR via DOTNET_STARTUP_HOOKS before Roon.Broker.Core.dll is loaded.
DOTNET_BIN=""
IS_SELF_CONTAINED=0
if [ -x "${ROON_APPLIANCE_DIR}/RoonAppliance.exe" ]; then
    IS_SELF_CONTAINED=1
fi
if [ -x "${ROON_DIR}/RoonDotnet/dotnet" ]; then
    DOTNET_BIN="${ROON_DIR}/RoonDotnet/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
    DOTNET_BIN="$(command -v dotnet)"
elif [ "$IS_SELF_CONTAINED" -eq 0 ]; then
    echo "ERROR: Neither ${ROON_DIR}/RoonDotnet/dotnet nor system dotnet was found." >&2
    exit 1
fi

# Determine integration mode
if [ "$INTEGRATION_MODE" = "auto" ]; then
    if command -v systemctl >/dev/null 2>&1 && systemctl list-unit-files "$SERVICE_NAME" 2>/dev/null | grep -q "$SERVICE_NAME"; then
        INTEGRATION_MODE="systemd"
    elif [ -f "${ROON_DIR}/start.sh" ]; then
        INTEGRATION_MODE="wrapper"
    else
        INTEGRATION_MODE="manual"
    fi
fi

echo "==> Installing roon-openhome"
echo "    RoonServer:   ${ROON_DIR}"
echo "    Install dir:  ${INSTALL_DIR}"
echo "    Config file:  ${CONFIG_PATH}"
echo "    Dotnet bin:   ${DOTNET_BIN:-<in-process StartupHook via RoonAppliance.exe>}"
echo "    Mode:         ${INTEGRATION_MODE}"

mkdir -p "${INSTALL_DIR}/scripts/systemd"
cp "${ARTIFACT_DIR}/RoonOpenHome.Runtime.dll" "${INSTALL_DIR}/"
cp "${ARTIFACT_DIR}/RoonOpenHome.Patcher.dll" "${INSTALL_DIR}/"
cp "${ARTIFACT_DIR}/RoonOpenHome.Patcher.deps.json" "${INSTALL_DIR}/"
cp "${ARTIFACT_DIR}/RoonOpenHome.Patcher.runtimeconfig.json" "${INSTALL_DIR}/"
cp "${ARTIFACT_DIR}/Mono.Cecil.dll" "${INSTALL_DIR}/"
cp "${ARTIFACT_DIR}/RoonOpenHome.Hook.dll" "${INSTALL_DIR}/"
cp "${SCRIPT_DIR}/uninstall.sh" "${INSTALL_DIR}/scripts/"
cp "${SCRIPT_DIR}/roon-openhome-ctl.sh" "${INSTALL_DIR}/scripts/"
cp "${SCRIPT_DIR}/roon-openhome-env.sh" "${INSTALL_DIR}/scripts/"
cp "${SCRIPT_DIR}/systemd/roonserver-openhome.conf.template" "${INSTALL_DIR}/scripts/systemd/"
chmod +x "${INSTALL_DIR}/scripts/"*.sh

# Record installation metadata for uninstall/ctl scripts
cat > "${INSTALL_DIR}/install.env" <<EOF
ROON_DIR="${ROON_DIR}"
ROON_APPLIANCE_DIR="${ROON_APPLIANCE_DIR}"
INSTALL_DIR="${INSTALL_DIR}"
CONFIG_PATH="${CONFIG_PATH}"
DOTNET_BIN="${DOTNET_BIN}"
SERVICE_NAME="${SERVICE_NAME}"
INTEGRATION_MODE="${INTEGRATION_MODE}"
EOF

# Install default config without clobbering existing settings
mkdir -p "$(dirname "${CONFIG_PATH}")"
if [ ! -f "${CONFIG_PATH}" ]; then
    if [ -f "${ARTIFACT_DIR}/config/config.example.json" ]; then
        cp "${ARTIFACT_DIR}/config/config.example.json" "${CONFIG_PATH}"
    else
        cp "${BUNDLE_ROOT}/config/config.example.json" "${CONFIG_PATH}"
    fi
    echo "==> Created default config at ${CONFIG_PATH}"
else
    echo "==> Preserving existing config at ${CONFIG_PATH}"
fi

# Apply idempotent IL hooks into Roon.Broker.Core.dll now when a dotnet CLI is available;
# otherwise RoonOpenHome.Hook.dll will auto-patch in-process on RoonAppliance startup.
if [ -n "${DOTNET_BIN}" ]; then
    echo "==> Patching ${ROON_APPLIANCE_DIR}/Roon.Broker.Core.dll"
    "${DOTNET_BIN}" "${INSTALL_DIR}/RoonOpenHome.Patcher.dll" ensure "${ROON_APPLIANCE_DIR}" --runtime-dir "${INSTALL_DIR}"
else
    echo "==> Self-contained RoonServer detected (no external dotnet CLI): RoonOpenHome.Hook.dll will auto-patch Roon.Broker.Core.dll on RoonAppliance startup."
fi

# Configure launcher integration
case "${INTEGRATION_MODE}" in
    systemd)
        DROPIN_DIR="/etc/systemd/system/${SERVICE_NAME}.d"
        DROPIN_FILE="${DROPIN_DIR}/roon-openhome.conf"
        mkdir -p "${DROPIN_DIR}"
        sed \
            -e "s|__INSTALL_DIR__|${INSTALL_DIR}|g" \
            -e "s|__CONFIG_PATH__|${CONFIG_PATH}|g" \
            -e "s|__DOTNET_BIN__|${DOTNET_BIN}|g" \
            -e "s|__ROON_APPLIANCE_DIR__|${ROON_APPLIANCE_DIR}|g" \
            "${INSTALL_DIR}/scripts/systemd/roonserver-openhome.conf.template" > "${DROPIN_FILE}"
        echo "==> Installed systemd drop-in: ${DROPIN_FILE}"
        systemctl daemon-reload
        if [ "$RESTART_SERVICE" -eq 1 ]; then
            echo "==> Restarting ${SERVICE_NAME}"
            systemctl restart "${SERVICE_NAME}"
        else
            echo "    Run: systemctl restart ${SERVICE_NAME}"
        fi
        ;;

    wrapper)
        START_SH="${ROON_DIR}/start.sh"
        MARKER_BEGIN="# >>> roon-openhome begin >>>"
        MARKER_END="# <<< roon-openhome end <<<"
        if [ ! -f "${START_SH}" ]; then
            echo "ERROR: ${START_SH} not found for wrapper mode." >&2
            exit 1
        fi
        if [ ! -f "${START_SH}.roon-openhome.orig" ]; then
            cp -p "${START_SH}" "${START_SH}.roon-openhome.orig"
        fi
        # Remove any prior block cleanly before inserting updated block
        awk -v b="$MARKER_BEGIN" -v e="$MARKER_END" '
            $0 == b { skip=1; next }
            $0 == e { skip=0; next }
            !skip { print }
        ' "${START_SH}" > "${START_SH}.tmp"

        awk -v b="$MARKER_BEGIN" -v e="$MARKER_END" \
            -v idir="$INSTALL_DIR" -v cfg="$CONFIG_PATH" -v dbin="$DOTNET_BIN" '
            NR == 1 && /^#!/ {
                print
                print b
                print "export ROON_OPENHOME_DIR=\"" idir "\""
                print "export ROON_OPENHOME_CONFIG=\"" cfg "\""
                print "if [ -f \"" idir "/scripts/roon-openhome-env.sh\" ]; then . \"" idir "/scripts/roon-openhome-env.sh\"; fi"
                print "_ROON_OH_ADIR=\"$(cd \"$(dirname \"$0\")\" && pwd)/Appliance\""
                print "if [ -n \"" dbin "\" ] && [ -x \"" dbin "\" ] && [ -f \"" idir "/RoonOpenHome.Patcher.dll\" ] && [ -f \"$_ROON_OH_ADIR/Roon.Broker.Core.dll\" ]; then"
                print "    \"" dbin "\" \"" idir "/RoonOpenHome.Patcher.dll\" ensure \"$_ROON_OH_ADIR\" --runtime-dir \"" idir "\" >/dev/null 2>&1 || true"
                print "fi"
                print e
                next
            }
            { print }
        ' "${START_SH}.tmp" > "${START_SH}.new"
        chmod --reference="${START_SH}" "${START_SH}.new" 2>/dev/null || chmod +x "${START_SH}.new"
        mv "${START_SH}.new" "${START_SH}"
        rm -f "${START_SH}.tmp"
        echo "==> Integrated roon-openhome hook into ${START_SH}"
        echo "    Restart RoonServer to activate."
        ;;

    manual)
        echo "==> Manual mode complete. Export before starting RoonServer:"
        echo "    source ${INSTALL_DIR}/scripts/roon-openhome-env.sh"
        ;;

    *)
        echo "ERROR: Unknown --mode '${INTEGRATION_MODE}'" >&2
        exit 2
        ;;
esac

if [ -d "/usr/local/bin" ] && [ -w "/usr/local/bin" ]; then
    ln -sf "${INSTALL_DIR}/scripts/roon-openhome-ctl.sh" /usr/local/bin/roon-openhome-ctl
    echo "==> Linked CLI helper: /usr/local/bin/roon-openhome-ctl"
fi

echo "==> Installation finished successfully."
