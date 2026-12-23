#!/usr/bin/env bash
# Source this file before launching RoonServer on non-systemd Linux systems, containers, or custom init scripts:
#   source /opt/roon-openhome/scripts/roon-openhome-env.sh
#   exec /opt/RoonServer/start.sh

ROON_OPENHOME_DIR="${ROON_OPENHOME_DIR:-/opt/roon-openhome}"
ROON_OPENHOME_CONFIG="${ROON_OPENHOME_CONFIG:-/etc/roon-openhome/config.json}"

export ROON_OPENHOME_DIR
export ROON_OPENHOME_CONFIG

if [ -f "${ROON_OPENHOME_DIR}/RoonOpenHome.Hook.dll" ]; then
    case ":${DOTNET_STARTUP_HOOKS:-}:" in
        *":${ROON_OPENHOME_DIR}/RoonOpenHome.Hook.dll:"*) ;;
        "::") export DOTNET_STARTUP_HOOKS="${ROON_OPENHOME_DIR}/RoonOpenHome.Hook.dll" ;;
        *)    export DOTNET_STARTUP_HOOKS="${DOTNET_STARTUP_HOOKS}:${ROON_OPENHOME_DIR}/RoonOpenHome.Hook.dll" ;;
    esac
fi
