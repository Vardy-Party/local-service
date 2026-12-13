#!/usr/bin/env bash
set -euo pipefail

SERVICE_LABEL="com.vardyparty.localservice"
# Resolve to an absolute, symlink-free path: the unit/plist is read later from
# another working directory. `cd && pwd -P` works on macOS bash 3.2 (no realpath).
if [[ $# -ge 1 ]]; then
  if [[ ! -d "$1" ]]; then
    echo "Publish directory not found: $1" >&2
    exit 1
  fi
  PUBLISH_DIR="$(CDPATH= cd -- "$1" && pwd -P)"
else
  PUBLISH_DIR="$(CDPATH= cd -- "$(dirname "$0")/../VardyParty.LocalService/bin/Release/net11.0/publish" && pwd -P)"
fi

DLL_PATH="$PUBLISH_DIR/VardyParty.LocalService.dll"
APPHOST_PATH="$PUBLISH_DIR/VardyParty.LocalService"
PLIST_PATH="/Library/LaunchDaemons/${SERVICE_LABEL}.plist"

RUNTIMECONFIG_PATH="$PUBLISH_DIR/VardyParty.LocalService.runtimeconfig.json"

# XML-escape a value for a plist <string> (& first, then < > " ').
# sed rather than ${v//x/y}: bash 5.2 treats & in the replacement as the match.
plist_escape() {
  printf '%s' "$1" | sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g' \
    -e 's/"/\&quot;/g' -e "s/'/\\&apos;/g"
}

# A self-contained publish (the release tarballs) bundles the runtime: its
# runtimeconfig.json lists "includedFrameworks" and libcoreclr.dylib sits next
# to the dll. Only then start the native apphost, which needs no .NET install.
# A framework-dependent publish (plain `dotnet publish -c Release`) also has an
# apphost, but that one has to locate a shared runtime, which often fails under a
# service manager when dotnet lives somewhere non-standard; run `dotnet <dll>`.
SELF_CONTAINED=false
if [[ -f "$PUBLISH_DIR/libcoreclr.dylib" ]] || { [[ -f "$RUNTIMECONFIG_PATH" ]] && grep -q '"includedFrameworks"' "$RUNTIMECONFIG_PATH"; }; then
  SELF_CONTAINED=true
fi

if [[ "$SELF_CONTAINED" == true ]]; then
  if [[ ! -x "$APPHOST_PATH" ]]; then
    echo "Self-contained publish in $PUBLISH_DIR but $APPHOST_PATH is missing or not executable"
    echo "If it exists, run: chmod +x \"$APPHOST_PATH\""
    exit 1
  fi
  PROGRAM_ARGS="    <string>$(plist_escape "$APPHOST_PATH")</string>"
elif [[ -f "$DLL_PATH" ]]; then
  DOTNET_PATH="$(command -v dotnet || true)"
  if [[ -z "$DOTNET_PATH" ]]; then
    echo "dotnet not found in PATH (needed for the framework-dependent publish in $PUBLISH_DIR)"
    exit 1
  fi
  # A relative PATH entry makes `command -v` return a relative path; the service
  # manager would resolve that against its own directory, so make it absolute.
  if [[ "$DOTNET_PATH" != /* ]]; then
    DOTNET_PATH="$(CDPATH= cd -- "$(dirname "$DOTNET_PATH")" && pwd -P)/$(basename "$DOTNET_PATH")"
  fi
  PROGRAM_ARGS="    <string>$(plist_escape "$DOTNET_PATH")</string>
    <string>$(plist_escape "$DLL_PATH")</string>"
else
  echo "Could not find a self-contained publish or $DLL_PATH in $PUBLISH_DIR"
  echo "Publish first: dotnet publish ../VardyParty.LocalService/VardyParty.LocalService.csproj -c Release"
  exit 1
fi

# Must match VpnProfileAccess.ServiceAccountName. Chrome runs as this account,
# not as root. The profile directory is mode 0700 so the installing user cannot read it.
SERVICE_USER="vardyparty"
SERVICE_GROUP="vardyparty"
PROFILE_DIR="/var/lib/vardyparty-local-service"
KEY_DIR="/var/lib/vardyparty-local-service-key"
LOG_DIR="/var/log/vardyparty-local-service"

next_system_uid() {
  dscl . -list /Users UniqueID | awk '{print $2}' | sort -n | awk '
    $1 >= 450 && $1 < 500 { last = $1 }
    END { if (last == "") print 450; else print last + 1 }
  '
}

if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
  SERVICE_UID="$(next_system_uid)"
  if [[ "$SERVICE_UID" -ge 500 ]]; then
    echo "No free system uid in 450-499 for ${SERVICE_USER}." >&2
    exit 1
  fi
  if ! dscl . -read "/Groups/${SERVICE_GROUP}" >/dev/null 2>&1; then
    sudo dscl . -create "/Groups/${SERVICE_GROUP}"
    sudo dscl . -create "/Groups/${SERVICE_GROUP}" PrimaryGroupID "$SERVICE_UID"
    sudo dscl . -create "/Groups/${SERVICE_GROUP}" RealName "VardyParty Local Service"
    sudo dscl . -create "/Groups/${SERVICE_GROUP}" Password "*"
  fi
  SERVICE_GID="$(dscl . -read "/Groups/${SERVICE_GROUP}" PrimaryGroupID | awk '{print $2}')"
  sudo dscl . -create "/Users/${SERVICE_USER}"
  sudo dscl . -create "/Users/${SERVICE_USER}" UserShell /usr/bin/false
  sudo dscl . -create "/Users/${SERVICE_USER}" RealName "VardyParty Local Service"
  sudo dscl . -create "/Users/${SERVICE_USER}" UniqueID "$SERVICE_UID"
  sudo dscl . -create "/Users/${SERVICE_USER}" PrimaryGroupID "$SERVICE_GID"
  sudo dscl . -create "/Users/${SERVICE_USER}" NFSHomeDirectory "$PROFILE_DIR"
  sudo dscl . -create "/Users/${SERVICE_USER}" IsHidden 1
fi

sudo mkdir -p "$PROFILE_DIR" "$KEY_DIR" "$LOG_DIR" "$(dirname "$PLIST_PATH")"
sudo chown "${SERVICE_USER}:${SERVICE_GROUP}" "$PROFILE_DIR" "$KEY_DIR" "$LOG_DIR"
sudo chmod 0700 "$PROFILE_DIR" "$KEY_DIR"
sudo chmod 0750 "$LOG_DIR"
sudo touch "$LOG_DIR/out.log" "$LOG_DIR/err.log"
sudo chown "${SERVICE_USER}:${SERVICE_GROUP}" "$LOG_DIR/out.log" "$LOG_DIR/err.log"
sudo chmod 0640 "$LOG_DIR/out.log" "$LOG_DIR/err.log"

if [[ "$SELF_CONTAINED" == true ]]; then
  if ! sudo -u "$SERVICE_USER" test -x "$APPHOST_PATH"; then
    echo "The service account ${SERVICE_USER} cannot execute $APPHOST_PATH." >&2
    echo "Move the publish out of a private home directory so every parent is traversable." >&2
    exit 1
  fi
elif ! sudo -u "$SERVICE_USER" test -r "$DLL_PATH" || ! sudo -u "$SERVICE_USER" test -x "$DOTNET_PATH"; then
  echo "The service account ${SERVICE_USER} cannot read $DLL_PATH or execute $DOTNET_PATH." >&2
  echo "Move the publish out of a private home directory so every parent is traversable." >&2
  exit 1
fi

sudo tee "$PLIST_PATH" >/dev/null <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>$(plist_escape "$SERVICE_LABEL")</string>
  <key>UserName</key>
  <string>$(plist_escape "$SERVICE_USER")</string>
  <key>GroupName</key>
  <string>$(plist_escape "$SERVICE_GROUP")</string>
  <key>ProgramArguments</key>
  <array>
$PROGRAM_ARGS
  </array>
  <key>WorkingDirectory</key>
  <string>$(plist_escape "$PUBLISH_DIR")</string>
  <key>RunAtLoad</key>
  <true/>
  <key>KeepAlive</key>
  <true/>
  <key>StandardOutPath</key>
  <string>$(plist_escape "$LOG_DIR/out.log")</string>
  <key>StandardErrorPath</key>
  <string>$(plist_escape "$LOG_DIR/err.log")</string>
</dict>
</plist>
EOF

sudo chown root:wheel "$PLIST_PATH"
sudo chmod 644 "$PLIST_PATH"

# Remove the per-user agent only after the service account and sealed directories exist.
OLD_AGENT="$HOME/Library/LaunchAgents/${SERVICE_LABEL}.plist"
if [[ -f "$OLD_AGENT" ]]; then
  launchctl bootout "gui/$(id -u)/$SERVICE_LABEL" >/dev/null 2>&1 || true
  rm -f "$OLD_AGENT"
fi

sudo launchctl bootout "system/$SERVICE_LABEL" >/dev/null 2>&1 || true
sudo launchctl bootstrap system "$PLIST_PATH"
sudo launchctl enable "system/$SERVICE_LABEL"
sudo launchctl kickstart -k "system/$SERVICE_LABEL"

echo "Installed and started launchd daemon '$SERVICE_LABEL'"
sudo launchctl print "system/$SERVICE_LABEL" | head -n 30
