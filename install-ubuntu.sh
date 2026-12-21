#!/usr/bin/env bash
# jellys-sync installer for bare-metal Jellyfin on Ubuntu/Debian (official Jellyfin apt packages).
# Safe to re-run for updates. Run with --help for options.
set -euo pipefail

cd "$(dirname "$(readlink -f "$0")")"
SRC_DIR="$PWD"
PROJECT="Jellyfin.Plugin.JellysSync"

JF_DATA="${JF_DATA:-/var/lib/jellyfin}"
JF_CONFIG="${JF_CONFIG:-/etc/jellyfin}"
JF_LOGS="${JF_LOGS:-/var/log/jellyfin}"
JF_USER="${JF_USER:-jellyfin}"
JF_SERVICE="${JF_SERVICE:-jellyfin}"
DOTNET_DIR="/opt/jellys-sync/dotnet"

JELLYFIN_VERSION=""
DEBUG_LOG=1
PUBLIC_URL=""
SERVER_NAME=""
UNINSTALL=0
RESTART=1

usage() {
  cat <<EOF
Usage: sudo ./install-ubuntu.sh [options]

Builds jellys-sync against your installed Jellyfin, installs it, turns on debug logging for it,
restarts Jellyfin and checks that the plugin loaded.

Options:
  --public-url URL        Set this server's public HTTPS address (what friends' servers use).
  --server-name NAME      Name your friends see for this server.
  --jellyfin-version VER  Build against this Jellyfin version (default: detected, e.g. 12.4.0).
  --no-debug-log          Leave Jellyfin's logging settings alone.
  --no-restart            Install only; restart Jellyfin yourself.
  --uninstall             Remove the plugin (keeps its settings and imported titles).
  -h, --help              This help.

Environment overrides: JF_DATA ($JF_DATA), JF_CONFIG ($JF_CONFIG), JF_LOGS ($JF_LOGS),
JF_USER ($JF_USER), JF_SERVICE ($JF_SERVICE).
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --public-url) PUBLIC_URL="${2:?}"; shift 2 ;;
    --server-name) SERVER_NAME="${2:?}"; shift 2 ;;
    --jellyfin-version) JELLYFIN_VERSION="${2:?}"; shift 2 ;;
    --no-debug-log) DEBUG_LOG=0; shift ;;
    --no-restart) RESTART=0; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage; exit 1 ;;
  esac
done

# Private scratch folder: running as root, fixed names in /tmp could be pre-created as links by another
# local account and make this script overwrite files of its choosing.
WORK=$(mktemp -d /tmp/jellys-sync.XXXXXXXX)
trap 'rm -rf "$WORK"' EXIT

step() { printf '\n\033[1;36m==> %s\033[0m\n' "$*"; }
ok()   { printf '    \033[32m✓\033[0m %s\n' "$*"; }
warn() { printf '    \033[33m!\033[0m %s\n' "$*"; }
die()  { printf '\n\033[31mError:\033[0m %s\n' "$*" >&2; exit 1; }

[[ $EUID -eq 0 ]] || die "Run as root: sudo $0 $*"
[[ -d "$JF_DATA" ]] || die "Jellyfin data folder $JF_DATA not found. Set JF_DATA=... if it lives elsewhere."

VERSION=$(grep -oP '(?<=<AssemblyVersion>)[^<]+' "$PROJECT/$PROJECT.csproj")
PLUGINS_DIR="$JF_DATA/plugins"
INSTALL_DIR="$PLUGINS_DIR/jellys-sync_$VERSION"
CONFIG_XML="$PLUGINS_DIR/configurations/$PROJECT.xml"

if [[ $UNINSTALL -eq 1 ]]; then
  step "Removing jellys-sync"
  rm -rf "$PLUGINS_DIR"/jellys-sync_*
  ok "Plugin removed. Settings kept in $CONFIG_XML; imported titles kept in $JF_DATA/jellys-sync."
  [[ $RESTART -eq 1 ]] && systemctl restart "$JF_SERVICE" && ok "Jellyfin restarted"
  exit 0
fi

echo "jellys-sync $VERSION installer"

# ---------------------------------------------------------------- Jellyfin version
step "Detecting Jellyfin"
if [[ -z "$JELLYFIN_VERSION" ]]; then
  raw=$(dpkg-query -W -f='${Version}' jellyfin-server 2>/dev/null || true)
  [[ -n "$raw" ]] || die "jellyfin-server package not found. Pass --jellyfin-version 12.4.0 if Jellyfin was installed another way."
  JELLYFIN_VERSION=$(echo "$raw" | sed -E 's/^[0-9]+://; s/[+~-].*$//')
  [[ "$JELLYFIN_VERSION" =~ ^[0-9]+\.[0-9]+$ ]] && JELLYFIN_VERSION="$JELLYFIN_VERSION.0"
fi
MAJOR=${JELLYFIN_VERSION%%.*}
if [[ "$MAJOR" -ge 12 ]]; then TFM=net10.0; SDK_CHANNEL=10.0
elif [[ "$JELLYFIN_VERSION" == 10.11.* ]]; then TFM=net9.0; SDK_CHANNEL=9.0
else die "Jellyfin $JELLYFIN_VERSION is too old; jellys-sync needs 10.11 or 12.x."
fi
ok "Jellyfin $JELLYFIN_VERSION → building for $TFM"
systemctl list-unit-files "$JF_SERVICE.service" >/dev/null 2>&1 || warn "No systemd unit '$JF_SERVICE'; set JF_SERVICE=... or restart Jellyfin yourself."

# ---------------------------------------------------------------- .NET SDK
step "Finding a .NET $SDK_CHANNEL SDK"
DOTNET=""
for cand in "$(command -v dotnet 2>/dev/null || true)" "$DOTNET_DIR/dotnet" /opt/jellydub/dotnet/dotnet /usr/share/dotnet/dotnet /usr/lib/dotnet/dotnet; do
  [[ -n "$cand" && -x "$cand" ]] || continue
  if "$cand" --list-sdks 2>/dev/null | grep -q "^${SDK_CHANNEL%.0}\."; then DOTNET="$cand"; break; fi
done
if [[ -z "$DOTNET" ]]; then
  warn "None found; installing the .NET $SDK_CHANNEL SDK into $DOTNET_DIR (only used for building)"
  apt-get install -y -qq curl ca-certificates libicu-dev >/dev/null || true
  mkdir -p "$DOTNET_DIR"
  curl -fsSL --proto '=https' --tlsv1.2 https://dot.net/v1/dotnet-install.sh -o "$WORK/dotnet-install.sh"
  bash "$WORK/dotnet-install.sh" --channel "$SDK_CHANNEL" --install-dir "$DOTNET_DIR" >/dev/null
  DOTNET="$DOTNET_DIR/dotnet"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
ok "Using $DOTNET ($("$DOTNET" --version))"

# ---------------------------------------------------------------- Build
step "Building jellys-sync $VERSION"
rm -rf "$SRC_DIR/dist"
if ! "$DOTNET" publish "$PROJECT/$PROJECT.csproj" -c Release -o "$SRC_DIR/dist" \
      -p:JellyfinVersion="$JELLYFIN_VERSION" -p:JellyfinTfm="$TFM" -nologo -v quiet > "$WORK/build.log" 2>&1; then
  cp "$WORK/build.log" "$SRC_DIR/build.log"
  grep -E "error|Error" "$SRC_DIR/build.log" | sort -u | head -30 >&2 || true
  die "Build failed. Full output: $SRC_DIR/build.log"
fi
[[ -f "$SRC_DIR/dist/$PROJECT.dll" ]] || die "Build produced no $PROJECT.dll"
ok "Built dist/$PROJECT.dll"

# ---------------------------------------------------------------- Install
step "Installing into $INSTALL_DIR"
for old in "$PLUGINS_DIR"/jellys-sync_*; do
  [[ -d "$old" && "$old" != "$INSTALL_DIR" ]] && rm -rf "$old" && ok "Removed old $(basename "$old")"
done
mkdir -p "$INSTALL_DIR"
install -m 0644 "$SRC_DIR/dist/$PROJECT.dll" "$INSTALL_DIR/"
chown -R "$JF_USER:$JF_USER" "$INSTALL_DIR"
mkdir -p "$JF_DATA/jellys-sync/movies" "$JF_DATA/jellys-sync/shows"
chown -R "$JF_USER:$JF_USER" "$JF_DATA/jellys-sync"
# Linked titles' .strm files hold per-title link keys: keep them away from other local accounts.
chmod 750 "$JF_DATA/jellys-sync"
ok "Installed"

step "Locking down files"
SECRETS_DIR="$JF_DATA/jellys-sync-secrets"
if [[ -d "$SECRETS_DIR" ]]; then
  chown -R "$JF_USER:$JF_USER" "$SECRETS_DIR"
  chmod 700 "$SECRETS_DIR"
  chmod 600 "$SECRETS_DIR"/* 2>/dev/null || true
  ok "Secrets folder $SECRETS_DIR: owner only (700/600)"
else
  ok "Secrets folder will be created by the plugin on first start (owner only)"
fi
if [[ -f "$CONFIG_XML" ]]; then
  chown "$JF_USER:$JF_USER" "$CONFIG_XML"
  chmod 600 "$CONFIG_XML"
  ok "Settings file $CONFIG_XML: owner only (600)"
fi

# ---------------------------------------------------------------- Debug logging
if [[ $DEBUG_LOG -eq 1 ]]; then
  step "Turning on debug logging for jellys-sync"
  LOGCFG="$JF_CONFIG/logging.json"
  if [[ -f "$LOGCFG" ]]; then
    cp -n "$LOGCFG" "$LOGCFG.before-jellys-sync" || true
    python3 - "$LOGCFG" <<'PY'
import json, sys
path = sys.argv[1]
with open(path) as f:
    cfg = json.load(f)
level = cfg.setdefault("Serilog", {}).setdefault("MinimumLevel", {})
if isinstance(level, str):
    level = cfg["Serilog"]["MinimumLevel"] = {"Default": level}
level.setdefault("Default", "Information")
level.setdefault("Override", {})["Jellyfin.Plugin.JellysSync"] = "Debug"
with open(path, "w") as f:
    json.dump(cfg, f, indent=2)
PY
    ok "Jellyfin.Plugin.JellysSync → Debug in $LOGCFG (backup: logging.json.before-jellys-sync)"
  else
    warn "$LOGCFG not found; set the log level by hand (see README → Logs)"
  fi
fi

# ---------------------------------------------------------------- Clock check (signatures allow ±5 minutes)
step "Checking the clock"
if command -v timedatectl >/dev/null && [[ "$(timedatectl show -p NTPSynchronized --value 2>/dev/null)" == "yes" ]]; then
  ok "Clock is synchronised"
else
  warn "Clock sync not confirmed. Linked servers reject requests whose clocks differ by more than 5 minutes: sudo timedatectl set-ntp true"
fi

# ---------------------------------------------------------------- Restart and verify
if [[ $RESTART -eq 0 ]]; then
  echo; ok "Done. Restart Jellyfin to load jellys-sync $VERSION."; exit 0
fi

wait_for_config() {
  for _ in $(seq 1 90); do [[ -f "$JF_DATA/jellys-sync-secrets/identity.json" && -f "$CONFIG_XML" ]] && grep -q "<PublicKey>.\+</PublicKey>" "$CONFIG_XML" && return 0; sleep 1; done
  return 1
}

step "Restarting Jellyfin"
START_TIME=$(date '+%Y-%m-%d %H:%M:%S')
systemctl restart "$JF_SERVICE"
if wait_for_config; then
  ok "jellys-sync loaded and created its identity"
  chmod 600 "$CONFIG_XML" 2>/dev/null || true
  if grep -q "<PrivateKey>.\+</PrivateKey>" "$CONFIG_XML"; then
    warn "The settings file still holds a private key; it should have moved to $JF_DATA/jellys-sync-secrets"
  else
    ok "Private key is in $JF_DATA/jellys-sync-secrets (not in the plugin settings)"
  fi
else
  warn "jellys-sync's settings file didn't appear within 90 s"
fi

if [[ -n "$PUBLIC_URL" || -n "$SERVER_NAME" ]]; then
  step "Writing public URL / server name"
  systemctl stop "$JF_SERVICE"
  python3 - "$CONFIG_XML" "$PUBLIC_URL" "$SERVER_NAME" <<'PY'
import sys, xml.etree.ElementTree as ET
path, url, name = sys.argv[1:4]
tree = ET.parse(path)
root = tree.getroot()
def put(tag, value):
    if not value:
        return
    el = root.find(tag)
    if el is None:
        el = ET.SubElement(root, tag)
    el.text = value.rstrip("/") if tag == "PublicUrl" else value
put("PublicUrl", url)
put("ServerName", name)
tree.write(path, encoding="utf-8", xml_declaration=True)
PY
  chown "$JF_USER:$JF_USER" "$CONFIG_XML"
  systemctl start "$JF_SERVICE"
  ok "Saved${PUBLIC_URL:+ public URL $PUBLIC_URL}${SERVER_NAME:+, name $SERVER_NAME}"
  sleep 5
fi

step "Checking the log"
sleep 3
LOG=$(ls -t "$JF_LOGS"/log_*.log 2>/dev/null | head -1 || true)
if [[ -n "$LOG" ]]; then
  if grep -a "jellys-sync" "$LOG" | grep -qi "loaded plugin"; then
    ok "Jellyfin reports: $(grep -a -i 'loaded plugin' "$LOG" | grep -a 'jellys-sync' | tail -1 | sed 's/.*\] //')"
  else
    warn "No 'Loaded plugin: jellys-sync' line yet in $LOG"
  fi
  if awk -v t="$START_TIME" '$0 >= "["t' "$LOG" | grep -a -E "\[(ERR|FTL)\].*(JellysSync|jellys-sync)" | tail -5 | grep -q .; then
    warn "Errors mentioning jellys-sync since the restart:"
    awk -v t="$START_TIME" '$0 >= "["t' "$LOG" | grep -a -E "\[(ERR|FTL)\].*(JellysSync|jellys-sync)" | tail -5 | sed 's/^/      /'
  fi
else
  warn "No log files in $JF_LOGS"
fi

FP=$(python3 - "$CONFIG_XML" <<'PY' 2>/dev/null || true
import sys, base64, hashlib, xml.etree.ElementTree as ET
key = ET.parse(sys.argv[1]).getroot().findtext("PublicKey") or ""
h = hashlib.sha256(base64.b64decode(key)).hexdigest().upper()[:24]
print("-".join(h[i:i+4] for i in range(0, 24, 4)))
PY
)

cat <<EOF

$(printf '\033[1;32m')jellys-sync $VERSION is installed.$(printf '\033[0m')
  Settings:      Dashboard → Plugins → jellys-sync
  Fingerprint:   ${FP:-(see the settings page)}
  Live log:      sudo tail -f \$(ls -t $JF_LOGS/log_*.log | head -1) | grep -a JellysSync
  To link:       both of you install 1.1; the one receiving clicks "Accept link requests for 10 minutes",
                 the other sends a link request; compare fingerprints before accepting.
EOF
