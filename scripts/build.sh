#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

CONFIGURATION="Release"
ROON_APPLIANCE_DIR="${ROON_APPLIANCE_DIR:-}"
MONO_CECIL_PATH="${MONO_CECIL_PATH:-}"
OUT_DIR="${REPO_ROOT}/dist/roon-openhome"
MAKE_TARBALL=0

usage() {
    cat <<EOF
Usage: $(basename "$0") [options]

Builds RoonOpenHome.Runtime, RoonOpenHome.Patcher, and RoonOpenHome.Hook and stages
a clean deployment directory in dist/roon-openhome/ (without any proprietary Roon DLLs).

Options:
  --roon-dir <path>      Path to RoonServer root or RoonServer/Appliance directory
  --config <Debug|Release>  Build configuration (default: Release)
  --mono-cecil <path>    Optional path to local Mono.Cecil.dll for offline builds
  --out <path>           Staging output directory (default: dist/roon-openhome)
  --tarball              Also produce dist/roon-openhome.tar.gz
  -h, --help             Show this help
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --roon-dir)
            ROON_APPLIANCE_DIR="$2"
            shift 2
            ;;
        --config)
            CONFIGURATION="$2"
            shift 2
            ;;
        --mono-cecil)
            MONO_CECIL_PATH="$2"
            shift 2
            ;;
        --out)
            OUT_DIR="$2"
            shift 2
            ;;
        --tarball)
            MAKE_TARBALL=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

# Resolve RoonServer/Appliance directory
if [ -n "$ROON_APPLIANCE_DIR" ] && [ -f "$ROON_APPLIANCE_DIR/Appliance/Roon.Broker.Core.dll" ]; then
    ROON_APPLIANCE_DIR="$ROON_APPLIANCE_DIR/Appliance"
fi

if [ -z "$ROON_APPLIANCE_DIR" ]; then
    for candidate in \
        "/opt/RoonServer/Appliance" \
        "/usr/local/RoonServer/Appliance" \
        "${HOME}/RoonServer/Appliance"; do
        if [ -f "${candidate}/Roon.Broker.Core.dll" ]; then
            ROON_APPLIANCE_DIR="$(cd "${candidate}" && pwd)"
            break
        fi
    done
fi

if [ -z "$ROON_APPLIANCE_DIR" ] || [ ! -f "$ROON_APPLIANCE_DIR/Roon.Broker.Core.dll" ]; then
    echo "ERROR: Could not locate Roon.Broker.Core.dll. Pass --roon-dir /path/to/RoonServer/Appliance." >&2
    exit 1
fi

BUILD_PROPS=("-p:RoonApplianceDir=${ROON_APPLIANCE_DIR}")
if [ -n "$MONO_CECIL_PATH" ]; then
    BUILD_PROPS+=("-p:MonoCecilPath=${MONO_CECIL_PATH}")
fi

echo "==> Building roon-openhome (${CONFIGURATION})"
echo "    RoonApplianceDir: ${ROON_APPLIANCE_DIR}"

dotnet build "${REPO_ROOT}/RoonOpenHome.sln" \
    -c "${CONFIGURATION}" \
    -m:1 \
    -nr:false \
    "${BUILD_PROPS[@]}"

echo "==> Staging distribution in ${OUT_DIR}"
rm -rf "${OUT_DIR}"
mkdir -p "${OUT_DIR}/config" "${OUT_DIR}/scripts/systemd"

RUNTIME_BIN="${REPO_ROOT}/src/RoonOpenHome.Runtime/bin/${CONFIGURATION}/net10.0"
PATCHER_BIN="${REPO_ROOT}/src/RoonOpenHome.Patcher/bin/${CONFIGURATION}/net10.0"
HOOK_BIN="${REPO_ROOT}/src/RoonOpenHome.Hook/bin/${CONFIGURATION}/net10.0"

cp "${RUNTIME_BIN}/RoonOpenHome.Runtime.dll" "${OUT_DIR}/"
cp "${PATCHER_BIN}/RoonOpenHome.Patcher.dll" "${OUT_DIR}/"
cp "${PATCHER_BIN}/RoonOpenHome.Patcher.deps.json" "${OUT_DIR}/"
cp "${PATCHER_BIN}/RoonOpenHome.Patcher.runtimeconfig.json" "${OUT_DIR}/"
cp "${PATCHER_BIN}/Mono.Cecil.dll" "${OUT_DIR}/"
cp "${HOOK_BIN}/RoonOpenHome.Hook.dll" "${OUT_DIR}/"

cp "${REPO_ROOT}/LICENSE" "${OUT_DIR}/"
cp "${REPO_ROOT}/THIRD_PARTY_LICENSES.md" "${OUT_DIR}/"
cp "${REPO_ROOT}/config/config.example.json" "${OUT_DIR}/config/"
cp "${REPO_ROOT}/scripts/install.sh" "${OUT_DIR}/scripts/"
cp "${REPO_ROOT}/scripts/uninstall.sh" "${OUT_DIR}/scripts/"
cp "${REPO_ROOT}/scripts/roon-openhome-ctl.sh" "${OUT_DIR}/scripts/"
cp "${REPO_ROOT}/scripts/roon-openhome-env.sh" "${OUT_DIR}/scripts/"
cp "${REPO_ROOT}/scripts/systemd/roonserver-openhome.conf.template" "${OUT_DIR}/scripts/systemd/"
chmod +x "${OUT_DIR}/scripts/"*.sh

if [ "$MAKE_TARBALL" -eq 1 ]; then
    TARBALL_PATH="$(dirname "${OUT_DIR}")/roon-openhome.tar.gz"
    tar -C "$(dirname "${OUT_DIR}")" -czf "${TARBALL_PATH}" "$(basename "${OUT_DIR}")"
    echo "==> Created tarball: ${TARBALL_PATH}"
fi

echo "==> Build complete:"
ls -lh "${OUT_DIR}"
