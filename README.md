# roon-openhome

Native **OpenHome (`Playlist:1`) full-track caching integration** for Linux **RoonServer**.

Bypasses RAAT packet streaming for OpenHome renderers (such as **Auralic Aries G1.1 / G2.2 / S1**, Lumin, upmpdcli, and other `av.openhome.org:Playlist:1` devices) so the renderer pulls finite audio files over unthrottled HTTP (`Content-Length` + `Accept-Ranges: bytes`) and uses its full onboard RAM cache and hardware DMA playback — while keeping the unmodified Roon Remote UI, library, queue, cover art, volume/standby control, and lossless signal path.

---

## Architecture

RoonServer (`.NET 10`) already ships the native OpenHome control-point library (`libohNet.so` + `ohNet.net.dll`) and all `CpProxyAvOpenhomeOrg*` proxies inside `Roon.Broker.Core.dll`, but restricts them to Linn devices advertising `"SCD"` (Songcast Direct) on `Product:2`.

`roon-openhome` extends `RoonAppliance` via three clean components:

| Component | Role |
| :--- | :--- |
| **`RoonOpenHome.Runtime`** | Parallel `av.openhome.org:Playlist:1` discovery (supporting `Product:1` and `Product:2/3`), `OpenHomeEndpointIntegration` (`Product:1` standby/source + `Volume:1`), `OpenHomePlaylistZonePlayer` (`ZonePlayer` implementation bypassing RAAT), configurable full-album/playlist queue sync (`PlaylistSynchronizer`), lazy Qobuz/TIDAL `/dev/shm` full-file cache (`CloudTrackCache`), and an unthrottled HTTP/1.1 byte-range server (`AudioMediaHttpServer`). |
| **`RoonOpenHome.Patcher`** | Pure managed `Mono.Cecil` ECMA-335 IL weaver that idempotently injects 9 thin hook calls into `Roon.Broker.Core.dll` (saving `Roon.Broker.Core.dll.roon-openhome.orig` before modifying) with zero JIT/CoreCLR native-memory detour hacks. |
| **`RoonOpenHome.Hook`** | Tiny `.NET` `DOTNET_STARTUP_HOOKS` bootstrapper loaded before `RoonAppliance.Main()` that resolves `RoonOpenHome.Runtime.dll` and automatically re-applies the IL hooks if a Roon Server auto-update replaces `Roon.Broker.Core.dll`. |

### Bit-Perfect Container Delivery & Full-Album RAM Caching
- **Local files (`FLAC`, `WAV`, `AIFF`, `ALAC`, `DSF`, `DFF`):** Zero-copy, unthrottled HTTP/1.1 pass-through with exact `Content-Length` and `206 Partial Content` byte ranges.
- **Cloud tracks (Qobuz / TIDAL):** Configurable via `cloud_delivery_mode`:
  - `cache_proxy` *(default)*: Pre-fetches & stages finite FLAC files in `/dev/shm/roon-openhome-cache` and serves them over LAN HTTP so renderers burst-fill RAM at Gigabit speed without external TLS/CA dependencies.
  - `direct_redirect`: Inserts non-expiring local HTTP URLs into `Playlist:1`, resolves fresh Qobuz/TIDAL CDN URLs lazily on request, and replies `HTTP 302 Found` so the renderer downloads directly from the CDN into its RAM without routing audio bytes through RoonServer.
  - `direct_url`: Inserts the raw signed Qobuz/TIDAL HTTPS CDN URL directly into `Playlist:1` for current/next tracks (matching native Lightning DS behavior with zero redirect hop), falling back to lazy `302` redirect for tracks deeper in long queues so CDN tokens never expire.
- **Full-album queue sync & reconciliation:** Inserts Track 1 and starts playback immediately, uploads upcoming tracks (`2..queue_depth`) directly into `Playlist:1` for multi-track onboard RAM pre-caching, jumps instantaneously via `SeekId` when selecting already-uploaded tracks, and surgically diffs `Zone.Queue.Changed` edits without interrupting the currently playing track.
- **Unmodified Roon Remotes:** OpenHome renderers appear in `Settings → Audio` alongside existing RAAT / Roon Ready endpoints (with configurable suffix `" (OpenHome)"`).

---

## Building

Requires `.NET 10 SDK` and access to a `RoonServer/Appliance` directory (compile-time reference only — no Roon binaries are copied into `dist/`).

```bash
./scripts/build.sh --roon-dir /path/to/RoonServer/Appliance --tarball
```

Offline builds (when `Mono.Cecil.dll` is already available locally):

```bash
./scripts/build.sh \
  --roon-dir /path/to/RoonServer/Appliance \
  --mono-cecil /path/to/Mono.Cecil.dll
```

Output is staged in `dist/roon-openhome/` (and `dist/roon-openhome.tar.gz` with `--tarball`).

---

## Installing on Linux RoonServer

The target RoonServer machine does **not** need a separate `.NET` runtime — the installer uses RoonServer's own bundled `RoonDotnet/dotnet` (RoonServer `2.6x`) or relies on the in-process `RoonOpenHome.Hook.dll` (`DOTNET_STARTUP_HOOKS`) auto-patcher on self-contained RoonServer `2.76+` (`RoonAppliance.exe`).

```bash
sudo ./scripts/install.sh --roon-dir /opt/RoonServer --restart
```

Integration modes (`--mode`):
- **`auto`** *(default)*: Uses `systemd` if `roonserver.service` exists, otherwise `wrapper` (`start.sh`).
- **`systemd`**: Creates `/etc/systemd/system/roonserver.service.d/roon-openhome.conf` exporting `DOTNET_STARTUP_HOOKS` and running `RoonOpenHome.Patcher.dll ensure` in `ExecStartPre`.
- **`wrapper`**: Inserts an idempotent hook block into `RoonServer/start.sh` (for non-systemd Linux, OpenRC, SysV, or Docker containers).
- **`manual`**: Patches `Roon.Broker.Core.dll` and installs `/opt/roon-openhome`; source `/opt/roon-openhome/scripts/roon-openhome-env.sh` from your own launcher.

---

## Configuration (`/etc/roon-openhome/config.json`)

See [config/config.example.json](config/config.example.json). Key options:

| Key | Default | Description |
| :--- | :--- | :--- |
| `enabled` | `true` | Master enable/disable switch (`ROON_OPENHOME_ENABLED`). |
| `queue_depth` | `50` | Number of upcoming album/playlist tracks uploaded to `Playlist:1` (`2..1000`, clamped to renderer `TracksMax`). |
| `http_port` | `0` | Local HTTP media port (`0` = ephemeral). |
| `advertised_host` | `""` | Override server IP advertised to OpenHome renderers (auto-detected from Roon's OpenHome subnet by default). |
| `device_name_suffix` | `" (OpenHome)"` | Suffix appended to discovered OpenHome renderer names in Roon. |
| `prefer_openhome_over_scd` | `false` | If `false`, Linn devices advertising native `"SCD"` stay on stock Roon Songcast Direct. |
| `startup_buffer_allowance_ms` | `1000` | Initial RAM burst-fill grace window before fallback state polling. |
| `cloud_delivery_mode` | `"cache_proxy"` | Cloud (Qobuz/TIDAL) delivery: `cache_proxy`, `direct_redirect` (lazy HTTP 302 to CDN), or `direct_url` (raw CDN URL for active/next + lazy 302 for deeper queue). |
| `cloud_cache_dir` | `"/dev/shm/roon-openhome-cache"` | Staging directory for finite Qobuz/TIDAL track caching (`cache_proxy` mode). |
| `cloud_cache_max_mb` | `1024` | LRU cache budget in MB. |
| `cloud_prefetch_ahead` | `2` | Number of upcoming cloud tracks to pre-fetch into RAM cache. |
| `device_udn_allowlist` / `denylist` | `[]` | Optional UPnP UDN filters. |
| `unicast_discovery_hosts` | `[]` | Optional explicit renderer IPs or `device.xml` URLs for unicast SSDP discovery (useful when multicast SSDP is filtered across VLANs/Wi-Fi). |
| `unicast_arp_discovery` | `true` | Automatically probe local `/proc/net/arp` neighbors with unicast M-SEARCH as a multicast SSDP fallback. |
| `monitoring_mode` | `"always"` | OpenHome status/GENA monitoring mode: `"always"` (full GENA + SOAP fallback watchdog), `"quiet"` (zero `Time:1` traffic during tracks via local progress clock), or `"client_only"` (suspends all OpenHome GENA/SOAP monitoring after all Roon Remotes close and silently re-attaches on reconnect without interrupting playback). |
| `client_idle_suspend_ms` | `5000` | Grace period (ms) with 0 connected Roon Remotes before `"client_only"` mode suspends OpenHome monitoring. |

### CLI Management (`roon-openhome-ctl`)

```bash
roon-openhome-ctl status
roon-openhome-ctl set-queue-depth 50
roon-openhome-ctl set-cloud-mode direct_redirect
roon-openhome-ctl disable
roon-openhome-ctl enable
roon-openhome-ctl repatch
```

---

## Motivation & Disclaimer

### Motivation
This project was created with three goals:
1. **Keep existing OpenHome streamers working at full capability** — enabling full-track HTTP delivery and onboard RAM caching for legacy OpenHome renderers (such as Auralic Aries devices after Auralic ceased operations).
2. **Evaluate technical feasibility** — testing how OpenHome `Playlist:1` queue synchronization and finite-file HTTP streaming integrate alongside Roon's library and UI.
3. **Share a concrete prototype** — providing a working open-source reference that Roon Labs and the audio community can evaluate when considering future multi-protocol endpoint support.

### Disclaimer & Licensing
- **Independent project:** `roon-openhome` is an independent community project and is **not affiliated with, endorsed by, or supported by Roon Labs LLC or Auralic**.
- **Original open-source code only:** All source code in this repository is original and licensed under the **Apache License 2.0** (see `LICENSE` and `THIRD_PARTY_LICENSES.md`). No Roon Labs binaries, SDK files, or proprietary code are included or redistributed; building and running require your own licensed RoonServer installation.
- **Unsupported modification — use at your own risk:** Applying runtime hooks to `Roon.Broker.Core.dll` is unsupported by Roon Labs and falls outside standard Roon Support coverage (and may conflict with Roon's Terms of Use). Always keep backups and revert to an unmodified installation via `uninstall.sh` before contacting official Roon Support.

---

## Uninstalling

Restores the original `Roon.Broker.Core.dll` backup and removes the systemd drop-in / `start.sh` wrapper block:

```bash
sudo /opt/roon-openhome/scripts/uninstall.sh --restart
# Add --purge to also remove /opt/roon-openhome and /etc/roon-openhome/config.json
```
