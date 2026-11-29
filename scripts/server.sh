#!/usr/bin/env bash
# One-step RO3Emu server on Linux from source: checks the .NET SDK, exports the game data from a copy of the client
# (first run only), builds the server and runs it, in this terminal or as a systemd service. Players join from Windows
# with RO3Emu.exe join <address>. Without building anything: the release's RO3Emu-server-linux-x64.tar.gz has its own
# server.sh (tools/release/server.sh).
#
# usage: scripts/server.sh [--client DIR] [--host ADDRESS] [--gm ACCOUNT] [--voice-port PORT] [--panel-port PORT | --no-panel] [--no-icons] [--service] [--reexport] [--allow-root]
#   --client DIR    the client folder copied from Windows (at least its ro3_Data/StreamingAssets); first run only
#   --host ADDRESS  the address players connect to (default: this machine's first address)
#   --gm ACCOUNT    an account that gets GM commands in game (repeatable)
#   --voice-port PORT  turn on party voice chat on this TCP port, for example 33101 (off by default)
#   --panel-port PORT  the web panel for players and admins on this TCP port (default 5381); --no-panel: none
#   --no-icons      no pictures for the web panel (decoded from the client; 120 MB)
#   --service       install and start a systemd service (needs sudo) instead of running in this terminal
#   --reexport      export the game data again (after a client update)
#   --allow-root    run as root anyway (a hole in the server would then own the whole machine)
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")/.." # the repository (this script lives in scripts/)
root=$(pwd)

client=""; host=""; voice=""; panel=5381; service=0; reexport=0; allow_root=0; gms=(); icons=()
while [ $# -gt 0 ]; do
  case "$1" in
    --client) client="$2"; shift 2 ;;
    --host) host="$2"; shift 2 ;;
    --gm) gms+=("$2"); shift 2 ;;
    --voice-port)
      [[ "$2" =~ ^[0-9]+$ ]] && [ "$2" -gt 0 ] && [ "$2" -lt 65536 ] || { echo "--voice-port needs a port number"; exit 1; }
      voice="$2"; shift 2 ;;
    --panel-port)
      [[ "$2" =~ ^[0-9]+$ ]] && [ "$2" -gt 0 ] && [ "$2" -lt 65536 ] || { echo "--panel-port needs a port number"; exit 1; }
      panel="$2"; shift 2 ;;
    --no-panel) panel=0; shift ;;
    --no-icons) icons=(--no-icons); shift ;;
    --service) service=1; shift ;;
    --reexport) reexport=1; shift ;;
    --allow-root) allow_root=1; shift ;;
    -h|--help) sed -n '2,16p' "$0"; exit 0 ;;
    *) echo "unknown option $1 (see scripts/server.sh --help)"; exit 1 ;;
  esac
done

step() { printf '\n== %s\n' "$1"; }
fail() { printf '\n%s\n' "$1" >&2; exit 1; }
ask() { local answer; read -r -p "$1 [Y/n] " answer; [[ ! "$answer" =~ ^[nN] ]]; }

if [ "$(id -u)" = 0 ] && [ "$allow_root" != 1 ]; then
  fail "Do not run the server as root: a hole in it would then own the whole machine. Run scripts/server.sh as an ordinary user (with --service it asks sudo only to install the unit), or pass --allow-root."
fi

# 1. Tools: the .NET SDK that global.json pins (11.0.1xx) to build, and the ASP.NET Core 10 runtime the server targets
#    to run it, both into ~/.dotnet with Microsoft's install script. The data export is C# too.
step 'Checking the tools'
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$PATH:$DOTNET_ROOT"
if ! dotnet --version >/dev/null 2>&1 || ! dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft\.AspNetCore\.App 10\.'; then
  echo '  .NET 11 SDK and .NET 10 runtime: missing'
  ask '  Install the .NET 11 SDK and the ASP.NET Core 10 runtime into ~/.dotnet now?' || fail 'Install the .NET 11 SDK (https://dotnet.microsoft.com/download/dotnet/11.0) and the ASP.NET Core 10 runtime (https://dotnet.microsoft.com/download/dotnet/10.0), then run this again.'
  curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
  bash /tmp/dotnet-install.sh --jsonfile global.json --install-dir "$DOTNET_ROOT"
  bash /tmp/dotnet-install.sh --runtime aspnetcore --channel 10.0 --install-dir "$DOTNET_ROOT"
fi
echo '  .NET 11 SDK and .NET 10 runtime: ok'

# 2. Game data, exported once from the client.
if [ "$reexport" = 1 ] || [ ! -f data/config/MapResource.json ] || [ ! -f data/msgtable.tsv ]; then
  step 'Exporting the game data from the client (first run only, takes a few minutes)'
  if [ -z "$client" ]; then
    echo '  Copy the game folder from Windows to this machine first (at least its ro3_Data/StreamingAssets folder).'
    read -r -p '  Path of the copied game folder: ' client
  fi
  [ -d "$client/ro3_Data/StreamingAssets/Recovery/LuaPayload" ] || fail "No ro3_Data/StreamingAssets/Recovery/LuaPayload in '$client'. Copy the whole game folder and pass it with --client."
  client=$(readlink -f "$client")
  dotnet run --project src/Ro3Emu.Setup -c Release -- export "$client" "$root/data" --home "$root" "${icons[@]}"
  [ -f data/config/MapResource.json ] || fail 'The export did not produce data/config. Check that the folder is a complete Ragnarok 3 PC client.'
fi

# 3. Build.
step 'Building the server'
dotnet publish src/Ro3Emu.Server -c Release -o server-bin -v q -nologo -clp:ErrorsOnly

# 4. Settings: the address players reach, GM accounts, open content and the battle pass.
if [ -z "$host" ]; then
  host=$(hostname -I 2>/dev/null | awk '{print $1}')
  [ -n "$host" ] || host=127.0.0.1
fi
case "$host" in
  127.*|10.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*)
    echo "  Note: $host is a local network address. Players outside your network need your public address: --host <public IP>." ;;
esac
settings=(
  "ASPNETCORE_ENVIRONMENT=Production"
  "Ro3Emu__PublicHost=$host"
  "Ro3Emu__OpenContent__Enabled=true"
  "Ro3Emu__Pass__Play=true"
  "Ro3Emu__Pass__FreePremium=true"
)
for i in "${!gms[@]}"; do settings+=("Ro3Emu__GmAccounts__$i=${gms[$i]}"); done
[ -z "$voice" ] || settings+=("Ro3Emu__Voice__Port=$voice")
if [ "$panel" = 0 ]; then settings+=("Ro3Emu__Panel__Enabled=false"); else settings+=("Ro3Emu__Panel__Port=$panel"); fi
[ ${#gms[@]} -gt 0 ] || echo '  No --gm account: nobody has GM commands in game.'

ports_note() {
  if [ -n "$voice" ]; then
    echo "Open TCP ports 5380, 20000, 33100 and $voice (voice) for players (firewall, and port forwarding behind a router)."
  else
    echo "Open TCP ports 5380, 20000 and 33100 for players (firewall, and port forwarding behind a router)."
  fi
  if command -v ufw >/dev/null && sudo -n ufw status 2>/dev/null | grep -q 'Status: active'; then
    echo "  ufw: sudo ufw allow 5380/tcp && sudo ufw allow 20000/tcp && sudo ufw allow 33100/tcp${voice:+ && sudo ufw allow $voice/tcp}"
  fi
  echo "Players: RO3Emu.exe join $host"
  [ "$panel" = 0 ] || echo "Web panel: http://$host:$panel (open TCP $panel too, or put it behind https: docs/guide/panel.md)"
}

# 5. Run: as a service, or in this terminal (Ctrl+C stops it).
if [ "$service" = 1 ]; then
  step 'Installing the systemd service ro3emu'
  unit=/etc/systemd/system/ro3emu.service
  {
    echo '[Unit]'
    echo 'Description=RO3Emu server'
    echo 'After=network.target'
    echo
    echo '[Service]'
    echo "User=$(id -un)"
    echo "WorkingDirectory=$root"
    echo "ExecStart=$root/server-bin/Ro3Emu.Server --Ro3Emu:PreloadGameData=true"
    for s in "${settings[@]}"; do echo "Environment=$s"; done
    echo "Environment=DOTNET_ROOT=$DOTNET_ROOT"
    echo 'Restart=always'
    # A shutdown planned on the web panel exits 0 and stays down; its restart exits 75 and comes back.
    echo 'RestartPreventExitStatus=0'
    # A stop logs every online character out first (Ro3Emu:ShutdownDrainSeconds, 120 by default, plus 30 s for the
    # database); systemd would otherwise kill it after 90 s and lose the logouts still running.
    echo 'TimeoutStopSec=180'
    # The server writes only below the repository (data, logs, its build); the rest of the system is read-only to it.
    # The single-file build unpacks below it too, not into ~/.net, which ProtectHome makes read-only.
    echo "Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=$root/.net"
    echo 'NoNewPrivileges=yes'
    echo 'ProtectSystem=strict'
    echo 'ProtectHome=read-only'
    echo 'PrivateTmp=yes'
    echo "ReadWritePaths=$root"
    echo
    echo '[Install]'
    echo 'WantedBy=multi-user.target'
  } | sudo tee "$unit" >/dev/null
  sudo systemctl daemon-reload
  sudo systemctl enable --now ro3emu
  sudo systemctl restart ro3emu
  echo "Running. Logs: journalctl -u ro3emu -f   Stop: sudo systemctl stop ro3emu"
  ports_note
else
  step "Starting the server on $host (Ctrl+C stops it)"
  ports_note
  exec env "${settings[@]}" ./server-bin/Ro3Emu.Server --Ro3Emu:PreloadGameData=true
fi
