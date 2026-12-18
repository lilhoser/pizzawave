#!/usr/bin/env bash
# =============================================================================
# Trunk Recorder + callstream Setup & Audit Script (Ubuntu 24.04)
#
# Always run with sudo for build, service, clean operations.
# --status can be run without sudo for partial results.
#
# Required for --service or full setup: --config <path-to-your-config.json>
# --clean now wipes /etc/trunk-recorder (including config.json)
#
# Usage examples:
# ./setup_trunk_recorder.sh --stage-pro ~/new-pro-build
# sudo ./setup_trunk_recorder.sh --config ~/myconfig.json
# sudo ./setup_trunk_recorder.sh --clean
# sudo ./setup_trunk_recorder.sh --clean --config ~/fresh.json --build --service
# sudo ./setup_trunk_recorder.sh --status
# =============================================================================
set -euo pipefail

# ────────────────────────────────────────────────────────────────────────────
# CONSTANTS - Defined FIRST to satisfy set -u
# ────────────────────────────────────────────────────────────────────────────
USER_NAME="trunk-recorder"
ETC_TR_DIR="/etc/trunk-recorder"
CONFIG_PATH="${ETC_TR_DIR}/config.json"
TALKGROUPS_PATH="${ETC_TR_DIR}/talkgroups.csv"
SERVICE_PATH="/etc/systemd/system/trunk-recorder.service"
VAR_LIB="/var/lib/trunk-recorder"
VAR_LOG="/var/log/trunk-recorder"
PLUGIN_DIR_NAME="callstream"
PLUGIN_SO="/usr/local/lib/trunk-recorder/lib${PLUGIN_DIR_NAME}.so"
BINARY="/usr/local/bin/trunk-recorder"
SCRIPT_SELF_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
NATIVE_PREPARE_SCRIPT="$SCRIPT_SELF_DIR/prepare_trunk_recorder_source.sh"
NATIVE_LOCK_FILE="$SCRIPT_SELF_DIR/native-dependencies.lock"

# Pro is a standalone staging operation. Keep dependency installation, service
# setup and classic binaries entirely out of this path.
if [[ "${1:-}" == --stage-pro ]]; then
    if [[ $# -ne 2 || -z "${2:-}" || "$2" == -* ]]; then
        echo "Usage: $0 --stage-pro NEW_DIRECTORY" >&2
        exit 2
    fi
    parent="$(cd -- "$(dirname -- "$2")" && pwd -P)"
    destination="$parent/$(basename -- "$2")"
    if [[ -e "$destination" || -L "$destination" ]]; then
        echo "Error: Pro staging destination already exists: $destination" >&2
        exit 1
    fi

    work="$(mktemp -d "$parent/.stage-pro.XXXXXXXX")"
    trap 'rm -rf -- "$work"' EXIT
    prepare=(bash "$NATIVE_PREPARE_SCRIPT" --edition pro --source-root "$work/src")
    "${prepare[@]}"
    source_dir="$("${prepare[@]}" --print-source-dir)"
    adapter="$(dirname "$source_dir")/callstream/pro"
    (
        cd "$adapter"
        test -f test_callstream.py
        python3 -B -m unittest discover -p 'test_*.py'
    )
    (
        cd "$source_dir"
        export CARGO_TARGET_DIR="$source_dir/target"
        (cd web && npm ci && npm run wasm && npm run build)
        # The fork's npm wasm script invokes Cargo without --locked.
        git diff --quiet HEAD -- Cargo.lock web/package-lock.json || {
            echo "Error: Pro build changed locked dependencies." >&2
            exit 1
        }
        cargo test --locked --profile dist -p trunk-core --lib
        cargo build --locked --profile dist -p trunk-pro
    )

    stage="$work/stage"
    install -d -m 0755 "$stage"
    install -m 0755 "$source_dir/target/dist/trunk-pro" "$adapter/callstream.py" "$stage/"
    install -m 0644 "$adapter/callstream_archive.py" "$adapter/requirements-archive.txt" \
        "$source_dir/pizzawave-native-source-provenance.json" "$stage/"
    (cd "$stage" && sha256sum -- * > SHA256SUMS && sha256sum -c SHA256SUMS)
    mv -Tn -- "$stage" "$destination"
    if [[ -e "$stage" ]]; then
        echo "Error: Pro staging destination appeared during the build: $destination" >&2
        exit 1
    fi
    echo "Pro artifacts staged at $destination. No service or configuration changed."
    exit 0
fi

# Detect real user's home (works with sudo)
if [ -n "${SUDO_USER:-}" ]; then
    REAL_USER="$SUDO_USER"
    REAL_HOME=$(getent passwd "$SUDO_USER" | cut -d: -f6 || echo "/home/$SUDO_USER")
else
    REAL_USER="$(whoami)"
    REAL_HOME="$HOME"
fi

SOURCE_ROOT="${REAL_HOME}/tr5/pizzawave-native-sources"
SOURCE_DIR="${REAL_HOME}/tr5/trunk-recorder"
BUILD_ROOT="${REAL_HOME}/tr5/pizzawave-native-builds"
BUILD_DIR="${REAL_HOME}/tr5/trunk-build"

# TMUX live logs viewer
TMUX_SCRIPT="/usr/local/bin/trunklogs.sh"
TMUX_SESSION_NAME="trunklogs"
PROFILE_FILE="${REAL_HOME}/.profile"
TR_HEALTH_SCRIPT="/usr/local/bin/tr_health_collect.sh"
TR_HEALTH_SERVICE="/etc/systemd/system/tr-health-collector.service"
TR_HEALTH_TIMER="/etc/systemd/system/tr-health-collector.timer"
TR_HEALTH_DIR="/var/lib/pizzawave/tr-health"

# ────────────────────────────────────────────────────────────────────────────
# Functions
# ────────────────────────────────────────────────────────────────────────────
run_status_audit() {
    echo "┌──────────────────────────────────────────────────────────────┐"
    echo "│ Trunk Recorder Installation Audit                            │"
    echo "└──────────────────────────────────────────────────────────────┘"
    echo "Real user home detected: $REAL_HOME"
    echo
    echo "→ System user:"
    if id "$USER_NAME" &>/dev/null; then
        getent passwd "$USER_NAME" | awk -F: '{printf " OK - Exists: %s (UID %s, Home: %s, Shell: %s)\n", $1, $3, $6, $7}'
    else
        echo " MISSING - User '$USER_NAME' does not exist"
    fi
    echo -e "\n→ Key directories:"
    for d in "$VAR_LIB" "$VAR_LOG" "$VAR_LIB/recordings" "$VAR_LIB/tmp"; do
        if [[ -d "$d" ]]; then
            ls -ld "$d" | awk '{printf " OK - %s (owner: %s, perms: %s)\n", $9, $3, $1}'
        else
            echo " MISSING - $d"
        fi
    done
    echo -e "\n→ /etc/trunk-recorder directory:"
    if [[ -d "$ETC_TR_DIR" ]]; then
        echo " OK - Exists"
        ls -l "$ETC_TR_DIR" 2>/dev/null | head -n 5 || echo " (contents listed above)"
    else
        echo " MISSING - $ETC_TR_DIR"
    fi
    echo -e "\n→ Config file:"
    if [[ -f "$CONFIG_PATH" ]]; then
        ls -l "$CONFIG_PATH" | awk '{printf " OK - Exists (owner: %s, perms: %s, size: %s bytes)\n", $3, $1, $5}'
    else
        echo " MISSING - $CONFIG_PATH"
    fi
    echo -e "\n→ Talkgroups file:"
    if [[ -f "$TALKGROUPS_PATH" ]]; then
        ls -l "$TALKGROUPS_PATH" | awk '{printf " OK - Exists (owner: %s, perms: %s, size: %s bytes)\n", $3, $1, $5}'
    else
        echo " MISSING - $TALKGROUPS_PATH"
    fi
    echo -e "\n→ Binary & plugin:"
    for f in "$BINARY" "$PLUGIN_SO"; do
        if [[ -f "$f" ]]; then
            ls -l "$f" | awk '{printf " OK - %s (size: %s bytes, modified: %s %s)\n", $9, $5, $6, $7}'
        else
            echo " MISSING - $f"
        fi
    done
    echo -e "\nâ†’ Native build provenance:"
    for f in "$BINARY.provenance.json" "$PLUGIN_SO.provenance.json"; do
        if [[ -f "$f" ]]; then
            echo " OK - $f"
            cat "$f"
        else
            echo " MISSING - $f"
        fi
    done
    echo -e "\n→ Source & build directories:"
    for d in "$SOURCE_DIR" "$BUILD_DIR" "$SOURCE_ROOT" "$BUILD_ROOT"; do
        if [[ -d "$d" ]]; then
            echo " OK - $d exists"
            if [[ -d "$SOURCE_DIR/user_plugins/$PLUGIN_DIR_NAME" ]]; then
                echo " → callstream plugin present in user_plugins/"
            fi
        else
            echo " MISSING - $d"
        fi
    done
    echo -e "\n→ Systemd service:"
    if [[ -f "$SERVICE_PATH" ]]; then
        echo " OK - Exists"
        systemctl is-enabled trunk-recorder.service &>/dev/null && echo " Enabled" || echo " NOT enabled"
        systemctl is-active trunk-recorder.service &>/dev/null && echo " ACTIVE" || echo " INACTIVE/FAILED"
    else
        echo " MISSING - $SERVICE_PATH"
    fi
    echo -e "\n→ TR health collector:"
    if [[ -f "$TR_HEALTH_SCRIPT" ]]; then
        ls -l "$TR_HEALTH_SCRIPT" | awk '{printf " OK - Script exists (%s bytes)\n", $5}'
    else
        echo " MISSING - $TR_HEALTH_SCRIPT"
    fi
    if [[ -f "$TR_HEALTH_TIMER" ]]; then
        systemctl is-enabled tr-health-collector.timer &>/dev/null && echo " Timer enabled" || echo " Timer NOT enabled"
        systemctl is-active tr-health-collector.timer &>/dev/null && echo " Timer active" || echo " Timer inactive"
    else
        echo " MISSING - $TR_HEALTH_TIMER"
    fi
    if [[ -f "$TR_HEALTH_DIR/summary_5m.csv" ]]; then
        ls -l "$TR_HEALTH_DIR/summary_5m.csv" | awk '{printf " OK - Summary file exists (%s bytes)\n", $5}'
    else
        echo " INFO - No summary file yet ($TR_HEALTH_DIR/summary_5m.csv)"
    fi
	echo -e "\n→ SDR device access for user:"
	if id "$USER_NAME" &>/dev/null; then
		if groups "$USER_NAME" | grep -q plugdev; then
			echo " OK - $USER_NAME is in plugdev group (required for most USB SDRs)"
		else
			echo " WARNING - $USER_NAME is NOT in plugdev group → USB SDR access may fail (permission denied)"
			echo "   Fix: sudo usermod -aG plugdev $USER_NAME  (then restart service)"
		fi
	else
		echo " MISSING - User '$USER_NAME' does not exist"
	fi
    echo -e "\n→ Recent logs (last 20 lines):"
    journalctl -u trunk-recorder -n 20 --no-pager 2>/dev/null || echo " (no logs or service not present)"
    echo -e "\n→ Live tmux log viewer (trunklogs):"
    if tmux has-session -t "$TMUX_SESSION_NAME" 2>/dev/null; then
        echo " OK - tmux session '$TMUX_SESSION_NAME' is running"
        tmux list-sessions | grep "$TMUX_SESSION_NAME" || true
    else
        echo " MISSING - tmux session '$TMUX_SESSION_NAME' not found"
    fi
    echo "→ Helper script:"
    if [[ -f "$TMUX_SCRIPT" ]]; then
        ls -l "$TMUX_SCRIPT" | awk '{printf " OK - Exists (%s %s)\n", $5, $6}'
    else
        echo " MISSING - $TMUX_SCRIPT"
    fi
    echo "→ Crontab @reboot entry:"
    if crontab -u "$REAL_USER" -l 2>/dev/null | grep -q "trunklogs.sh"; then
        echo " OK - @reboot entry present"
    else
        echo " MISSING - no @reboot entry for trunklogs.sh"
    fi
    echo
    echo "Audit complete."
}

print_usage() {
    cat << EOF
Usage: sudo $0 [OPTIONS] --config <path-to-config.json>
Required when using --service or full setup:
  --config PATH               Path to your config.json
  --talkgroups-file PATH      Path to your talkgroups.csv (or equivalent)
Options:
  --clean                     Wipe service, /var folders, /etc/trunk-recorder (prompts)
  --build                     Build and install the pinned classic pair
  --stage-pro NEW_DIRECTORY   Standalone Pro build without sudo or installation
  --service                   Create user, dirs, copy config, create systemd service
  --dry-run                   Setup but DO NOT start/enable service
  --status                    Audit current installation (read-only)
No flags + --config = safe full setup (--build + --service)
EOF
    exit 1
}

# Parse flags
DO_CLEAN=0
DO_BUILD=0
DO_SERVICE=0
DRY_RUN=0
DO_STATUS=0
CONFIG_SOURCE=""
TALKGROUPS_SOURCE=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --clean) DO_CLEAN=1 ;;
        --build) DO_BUILD=1 ;;
        --service) DO_SERVICE=1 ;;
        --dry-run) DRY_RUN=1 ;;
        --status) DO_STATUS=1 ;;
        --talkgroups-file)
            shift
            TALKGROUPS_SOURCE="$1"
            ;;
        --config)
            shift
            CONFIG_SOURCE="$1"
            ;;
        *) print_usage ;;
    esac
    shift
done

# Default: full safe setup if --config given but no action flags
if [[ $DO_CLEAN -eq 0 && $DO_BUILD -eq 0 && $DO_SERVICE -eq 0 && $DO_STATUS -eq 0 && -n "$CONFIG_SOURCE" ]]; then
    DO_BUILD=1
    DO_SERVICE=1
fi

# Config and talkgroups are service inputs. A build-only action deliberately
# does not touch the current service configuration.
if [[ $DO_SERVICE -eq 1 ]]; then
    if [[ -z "$CONFIG_SOURCE" || ! -f "$CONFIG_SOURCE" ]]; then
        echo "Error: --config <path> is required and must exist."
        print_usage
    fi
    if [[ -z "$TALKGROUPS_SOURCE" || ! -f "$TALKGROUPS_SOURCE" ]]; then
        echo "Error: --talkgroups-file <path> is required and must exist."
        print_usage
    fi
fi

# Root check (allow --status without sudo)
if [[ $EUID -ne 0 && $DO_STATUS -eq 0 ]]; then
    echo "This script must be run with sudo (except --status)."
    exit 1
fi

# ────────────────────────────────────────────────────────────────────────────
# STATUS AUDIT
# ────────────────────────────────────────────────────────────────────────────
if [[ $DO_STATUS -eq 1 ]]; then
    run_status_audit
    exit 0
fi

# ────────────────────────────────────────────────────────────────────────────
# CLEANUP
# ────────────────────────────────────────────────────────────────────────────
if [[ $DO_CLEAN -eq 1 ]]; then
    echo
    echo "!!! WARNING: --clean selected !!!"
    echo "This will DELETE:"
    echo " - systemd service"
    echo " - TR health collector timer/service"
    echo " - $VAR_LIB (recordings, tmp)"
    echo " - $VAR_LOG"
    echo " - $ETC_TR_DIR (config + files)"
    echo " - $TR_HEALTH_DIR (flat-file health metrics)"
    echo
    read -p "Type YES (uppercase) to continue: " confirm
    if [[ "$confirm" != "YES" ]]; then
        echo "Aborted."
        exit 0
    fi

    systemctl stop trunk-recorder.service 2>/dev/null || true
    systemctl disable trunk-recorder.service 2>/dev/null || true
    systemctl stop tr-health-collector.timer 2>/dev/null || true
    systemctl disable tr-health-collector.timer 2>/dev/null || true
    rm -f "$SERVICE_PATH"
    rm -f "$TR_HEALTH_SERVICE" "$TR_HEALTH_TIMER" "$TR_HEALTH_SCRIPT"
    rm -rf "$VAR_LIB" "$VAR_LOG" "$ETC_TR_DIR"
    rm -rf "$TR_HEALTH_DIR"
    systemctl daemon-reload

    echo "Cleaning tmux live log viewer..."
    tmux kill-session -t "$TMUX_SESSION_NAME" 2>/dev/null || true
    rm -f "$TMUX_SCRIPT"

    # Remove crontab entry
    (crontab -u "$REAL_USER" -l 2>/dev/null | grep -v "trunklogs.sh" || true) | crontab -u "$REAL_USER" -

    echo "Cleanup complete."
fi

# ────────────────────────────────────────────────────────────────────────────
# BUILD PHASE
# ────────────────────────────────────────────────────────────────────────────
if [[ $DO_BUILD -eq 1 ]]; then
    echo "=== Installing dependencies ==="
    apt update -qq
    apt install -y --no-install-recommends \
        build-essential cmake git pkg-config \
        libboost-all-dev libssl-dev libcurl4-openssl-dev libsndfile1-dev \
        gnuradio gnuradio-dev gr-osmosdr \
        libhackrf-dev librtlsdr-dev libairspy-dev libbladerf-dev libuhd-dev \
        portaudio19-dev tmux

    echo "=== Preparing pinned Trunk Recorder + callstream source ==="
    if [[ ! -x "$NATIVE_PREPARE_SCRIPT" || ! -f "$NATIVE_LOCK_FILE" ]]; then
        echo "Error: pinned native dependency helper or lock file is missing from $SCRIPT_SELF_DIR"
        exit 1
    fi
    SOURCE_DIR="$("$NATIVE_PREPARE_SCRIPT" --source-root "$SOURCE_ROOT" --print-source-dir)"
    "$NATIVE_PREPARE_SCRIPT" --source-root "$SOURCE_ROOT"

    echo "=== Building ==="
    mkdir -p "$BUILD_ROOT"
    BUILD_DIR="$(mktemp -d "$BUILD_ROOT/build.XXXXXXXX")"
    cleanup_build_dir() {
        rm -rf -- "$BUILD_DIR"
    }
    trap cleanup_build_dir EXIT
    cd "$BUILD_DIR"
    cmake -DBUILD_TESTING=ON "$SOURCE_DIR"
    make -j"$(nproc)"
    ctest --output-on-failure
    make install
    ldconfig

    if [[ ! -x "$BINARY" || ! -f "$PLUGIN_SO" ]]; then
        echo "Error: build completed without the expected trunk-recorder binary and callstream plugin."
        exit 1
    fi
    # shellcheck source=native-dependencies.lock
    source "$NATIVE_LOCK_FILE"
    PROVENANCE_TMP="$(mktemp)"
    cat > "$PROVENANCE_TMP" << EOF
{
  "schemaVersion": 1,
  "installedAtUtc": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "trunkRecorder": {
    "repository": "$TRUNK_RECORDER_REPOSITORY",
    "commit": "$TRUNK_RECORDER_COMMIT",
    "patch": "$TRUNK_RECORDER_PATCH",
    "patchSha256": "$TRUNK_RECORDER_PATCH_SHA256",
    "binarySha256": "$(sha256sum "$BINARY" | awk '{print $1}')"
  },
  "callstream": {
    "repository": "$CALLSTREAM_REPOSITORY",
    "commit": "$CALLSTREAM_COMMIT",
    "patch": null,
    "patchSha256": null,
    "binarySha256": "$(sha256sum "$PLUGIN_SO" | awk '{print $1}')"
  }
}
EOF
    install -m 0644 "$PROVENANCE_TMP" "$BINARY.provenance.json"
    install -m 0644 "$PROVENANCE_TMP" "$PLUGIN_SO.provenance.json"
    rm -f "$PROVENANCE_TMP"
    echo "Build complete. Installed provenance: $BINARY.provenance.json and $PLUGIN_SO.provenance.json"
fi

# ────────────────────────────────────────────────────────────────────────────
# SERVICE SETUP + TMUX LOG VIEWER
# ────────────────────────────────────────────────────────────────────────────
if [[ $DO_SERVICE -eq 1 ]]; then
    echo "=== Ensuring trunk-recorder user and home ==="
    mkdir -p /var/lib/trunk-recorder/home

    if ! id "$USER_NAME" &>/dev/null; then
        adduser --system --group --home /var/lib/trunk-recorder/home "$USER_NAME"
    else
        usermod -d /var/lib/trunk-recorder/home "$USER_NAME"
    fi

    echo "=== Ensuring trunk-recorder has SDR device access (plugdev group) ==="
    if ! groups "$USER_NAME" | grep -q plugdev; then
        usermod -aG plugdev "$USER_NAME"
        echo " → Added $USER_NAME to plugdev group"
    else
        echo " → $USER_NAME already in plugdev group"
    fi

    chown -R "$USER_NAME:$USER_NAME" /var/lib/trunk-recorder/home
    chmod 700 /var/lib/trunk-recorder/home

    echo "=== Preparing directories ==="
    mkdir -p "$ETC_TR_DIR" "$VAR_LIB"/{recordings,tmp} "$VAR_LOG"
    mkdir -p "$TR_HEALTH_DIR"
    chown -R "$USER_NAME:$USER_NAME" "$VAR_LIB" "$VAR_LOG" "$ETC_TR_DIR"
    chown -R "$USER_NAME:$USER_NAME" "$TR_HEALTH_DIR"
    # Directories need execute bit for traversal/creation; files should stay non-executable.
    find "$VAR_LIB" "$VAR_LOG" -type d -exec chmod 755 {} \;
    find "$VAR_LIB" "$VAR_LOG" -type f -exec chmod 644 {} \;
    chmod 755 "$TR_HEALTH_DIR"

    echo "=== Installing TR health collector ==="
    if [[ -f "$SCRIPT_SELF_DIR/tr_health_collect.sh" ]]; then
        cp -f "$SCRIPT_SELF_DIR/tr_health_collect.sh" "$TR_HEALTH_SCRIPT"
    else
        echo "WARNING: tr_health_collect.sh not found in $SCRIPT_SELF_DIR; installing inline fallback"
        cat > "$TR_HEALTH_SCRIPT" << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
WINDOW_MINUTES="${1:-5}"
SERVICE_NAME="${TR_SERVICE_NAME:-trunk-recorder}"
OUT_DIR="${TR_HEALTH_DIR:-/var/lib/pizzawave/tr-health}"
SUMMARY_CSV="${OUT_DIR}/summary_5m.csv"
mkdir -p "$OUT_DIR"
end_iso="$(date '+%Y-%m-%d %H:%M:%S')"
start_iso="$(date -d "${WINDOW_MINUTES} minutes ago" '+%Y-%m-%d %H:%M:%S')"
tmp_log="$(mktemp)"
trap 'rm -f "$tmp_log"' EXIT
journalctl -u "$SERVICE_NAME" --since "$start_iso" --until "$end_iso" --no-pager > "$tmp_log" || true
if [[ ! -f "$SUMMARY_CSV" ]]; then
  echo "ts_start,ts_end,scope,decode_lines,decode0,decode0_pct,avg_decode_rate,max_decode_rate,retunes,calls_started,calls_concluded,update_not_grant,no_tx_recorded,sample_stops,unable_source,tuningerr_samples,tuningerr_avg_abs_hz,tuningerr_max_abs_hz" > "$SUMMARY_CSV"
fi
echo "$start_iso,$end_iso,global,0,0,0.00,0.00,0,0,0,0,0,0,0,0,0,0.00,0" >> "$SUMMARY_CSV"
chmod 644 "$SUMMARY_CSV" || true
EOF
    fi
    chmod 755 "$TR_HEALTH_SCRIPT"

    cat > "$TR_HEALTH_SERVICE" << EOF
[Unit]
Description=Collect Trunk Recorder health metrics into flat files
After=trunk-recorder.service

[Service]
Type=oneshot
ExecStart=$TR_HEALTH_SCRIPT 5
EOF

    cat > "$TR_HEALTH_TIMER" << EOF
[Unit]
Description=Run Trunk Recorder health collector every 5 minutes

[Timer]
OnBootSec=2min
OnUnitActiveSec=5min
AccuracySec=30s
Persistent=true
Unit=tr-health-collector.service

[Install]
WantedBy=timers.target
EOF

    echo "=== Copying config ==="
    rm -f "$CONFIG_PATH"
    cp -v --preserve=mode,timestamps "$CONFIG_SOURCE" "$CONFIG_PATH"
    chown "$USER_NAME:$USER_NAME" "$CONFIG_PATH"
    chmod 640 "$CONFIG_PATH"

    echo "=== Copying talkgroups ==="
    rm -f "$TALKGROUPS_PATH"
    cp -v --preserve=mode,timestamps "$TALKGROUPS_SOURCE" "$TALKGROUPS_PATH"
    chown "$USER_NAME:$USER_NAME" "$TALKGROUPS_PATH"
    chmod 640 "$TALKGROUPS_PATH"

    echo "=== Creating systemd service ==="
    cat > "$SERVICE_PATH" << EOF
[Unit]
Description=Trunk Recorder - Trunked Radio Call Recording Daemon
After=network.target network-online.target sound.target

[Service]
Type=simple
User=$USER_NAME
Group=$USER_NAME
ExecStart=$BINARY --config=$CONFIG_PATH
WorkingDirectory=$VAR_LIB
Restart=always
RestartSec=10
UMask=022
StandardOutput=journal
StandardError=journal

[Install]
WantedBy=multi-user.target
EOF

    systemctl daemon-reload

    if [[ $DRY_RUN -eq 1 ]]; then
        echo "=== DRY-RUN MODE ==="
        echo "Service file created — not started/enabled."
        echo "Test: sudo -u $USER_NAME $BINARY --config=$CONFIG_PATH"
        echo "Enable: sudo systemctl enable --now trunk-recorder.service"
        echo "Enable health collector: sudo systemctl enable --now tr-health-collector.timer"
    else
        systemctl enable trunk-recorder.service
        systemctl start trunk-recorder.service
        systemctl enable tr-health-collector.timer
        systemctl start tr-health-collector.timer
        echo "Service enabled and started."
        sleep 8
    fi

    # ───────────────────────────────────────────────────────────────
    # LIVE TMUX LOG VIEWER SETUP
    # ───────────────────────────────────────────────────────────────
    echo "=== Setting up live tmux log viewer (trunklogs) ==="

    cat > "$TMUX_SCRIPT" << 'EOF'
#!/usr/bin/env bash
# /usr/local/bin/trunklogs.sh — (re)start trunklogs tmux session

SESSION="trunklogs"

tmux has-session -t "$SESSION" 2>/dev/null && tmux kill-session -t "$SESSION"

tmux new-session -d -s "$SESSION" \
    "journalctl -u trunk-recorder -f --output=short-iso --no-hostname"

tmux set-option -t "$SESSION" history-limit 50000
tmux set-option -t "$SESSION" status on
tmux set-option -t "$SESSION" status-right "#(date +%H:%M) | trunk-recorder logs"

echo "trunklogs session (re)started at $(date)"
EOF

    chmod +x "$TMUX_SCRIPT"

    # Idempotent crontab
    (crontab -u "$REAL_USER" -l 2>/dev/null | grep -v "trunklogs.sh" || true; \
     echo "@reboot   $TMUX_SCRIPT") | crontab -u "$REAL_USER" -

    # ───────────────────────────────────────────────────────────────
    # GNOME Startup Applications entry for persistent graphical tmux logs
    # (opens gnome-terminal with trunklogs on desktop login / reboot)
    # ───────────────────────────────────────────────────────────────
    echo "=== Adding persistent GNOME autostart entry for live logs viewer ==="

    AUTOSTART_DIR="${REAL_HOME}/.config/autostart"
    AUTOSTART_FILE="${AUTOSTART_DIR}/trunklogs-viewer.desktop"

    mkdir -p "$AUTOSTART_DIR"
    chown "$REAL_USER:$REAL_USER" "$AUTOSTART_DIR" 2>/dev/null || true

    cat > "$AUTOSTART_FILE" << EOF
[Desktop Entry]
Type=Application
Name=Trunk Recorder Live Logs
Comment=Auto-open tmux session with trunk-recorder journalctl output
Exec=gnome-terminal --title="Trunk Recorder • Live Logs" --geometry=132x48 -- tmux attach-session -t trunklogs
Icon=utilities-terminal
Terminal=false
Categories=Utility;
StartupNotify=false
X-GNOME-Autostart-enabled=true
EOF

    chown "$REAL_USER:$REAL_USER" "$AUTOSTART_FILE" 2>/dev/null || true
    chmod 644 "$AUTOSTART_FILE" 2>/dev/null || true

    if [[ -f "$AUTOSTART_FILE" ]]; then
        echo " → Created/updated autostart entry: $AUTOSTART_FILE"
        echo "   → Will open graphical terminal on next GNOME login (after reboot or logout/login)"
    else
        echo " → Failed to create autostart .desktop file (check permissions on $REAL_HOME/.config)"
    fi
    
    # Start it now
    "$TMUX_SCRIPT" || echo "Warning: tmux start failed (may need reboot if no session manager)"

    # ───────────────────────────────────────────────────────────────
    # Graphical attach attempt (if desktop session active)
    # ───────────────────────────────────────────────────────────────
    if command -v gnome-terminal >/dev/null 2>&1 && [[ -n "${DISPLAY:-}" ]]; then
        echo "=== Launching gnome-terminal with live logs ==="
        gnome-terminal \
            --title="Trunk Recorder • Live Logs" \
            --geometry=132x48 \
            -- tmux attach -t trunklogs 2>/dev/null || \
        gnome-terminal \
            --title="Trunk Recorder Logs" \
            -- bash -c 'echo "tmux session \"trunklogs\" not found yet."; echo "Should start on reboot."; echo; journalctl -u trunk-recorder -n 15 --no-pager; read -p "Press Enter..."'
    fi

    if [[ $DRY_RUN -ne 1 ]]; then
        echo
        echo "══════════════════════════════════════════════════════════════"
        echo " Post-install status check"
        echo "══════════════════════════════════════════════════════════════"
        run_status_audit
    fi
fi

echo
echo "=== Script finished ==="
if [[ $DRY_RUN -eq 1 ]]; then
    echo "Dry-run complete — service prepared but not active."
else
    echo "Check: sudo systemctl status trunk-recorder"
fi

echo "Run tmux attach -t trunklogs to see trunk-recorder live output"
