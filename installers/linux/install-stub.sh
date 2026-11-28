#!/usr/bin/env bash
set -euo pipefail

APP_NAME="Glacier.Remote"
APP_VERSION="2.0.0"
INSTALL_DIR="${HOME}/.local/share/glacier-remote"
BIN_DIR="${HOME}/.local/bin"
DESKTOP_DIR="${HOME}/.local/share/applications"
SYSTEMD_DIR="${HOME}/.config/systemd/user"
SERVICE_NAME="glacier-remote-host.service"

echo "============================================================"
echo "  ${APP_NAME} v${APP_VERSION} — Linux x64 Installer"
echo "============================================================"

if [[ "${1:-}" == "--uninstall" ]]; then
    echo "[1/4] Stopping and disabling systemd user service..."
    systemctl --user disable --now "${SERVICE_NAME}" 2>/dev/null || true
    rm -f "${SYSTEMD_DIR}/${SERVICE_NAME}"
    systemctl --user daemon-reload 2>/dev/null || true

    echo "[2/4] Removing desktop entry and launcher..."
    rm -f "${DESKTOP_DIR}/glacier-remote.desktop"
    rm -f "${BIN_DIR}/glacier-remote" "${BIN_DIR}/glacier-remote-host"

    echo "[3/4] Removing application files (${INSTALL_DIR})..."
    rm -rf "${INSTALL_DIR}"

    echo "[4/4] Done! ${APP_NAME} has been uninstalled."
    exit 0
fi

# 1. Stop any running host service before upgrading
systemctl --user stop "${SERVICE_NAME}" 2>/dev/null || true
pkill -f "Glacier.Remote.Host" 2>/dev/null || true

# 2. Extract embedded tar.gz payload
echo "[1/5] Extracting ${APP_NAME} self-contained binaries to ${INSTALL_DIR}..."
mkdir -p "${INSTALL_DIR}" "${BIN_DIR}" "${DESKTOP_DIR}" "${SYSTEMD_DIR}"

ARCHIVE_LINE=$(awk '/^__GLACIER_ARCHIVE_BELOW__$/{print NR + 1; exit 0;}' "$0")
tail -n +"${ARCHIVE_LINE}" "$0" | tar -xzf - -C "${INSTALL_DIR}"

chmod +x "${INSTALL_DIR}/Glacier.Remote.Host" "${INSTALL_DIR}/Glacier.Remote.App"
ln -sf "${INSTALL_DIR}/Glacier.Remote.App" "${BIN_DIR}/glacier-remote"
ln -sf "${INSTALL_DIR}/Glacier.Remote.Host" "${BIN_DIR}/glacier-remote-host"

# 3. Create Desktop Application Menu entry & icon
echo "[2/5] Creating desktop application shortcut & icon..."
ICON_DIR="${HOME}/.local/share/icons/hicolor/256x256/apps"
mkdir -p "${ICON_DIR}"
if [[ -f "${INSTALL_DIR}/glacier-remote.png" ]]; then
    cp "${INSTALL_DIR}/glacier-remote.png" "${ICON_DIR}/glacier-remote.png"
    gtk-update-icon-cache -f -t "${HOME}/.local/share/icons/hicolor" 2>/dev/null || true
fi
cat > "${DESKTOP_DIR}/glacier-remote.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Glacier.Remote
Comment=Ultra-Low-Latency LAN Remote Desktop
Exec=${INSTALL_DIR}/Glacier.Remote.App
Icon=glacier-remote
Terminal=false
Categories=Network;RemoteAccess;Utility;
StartupNotify=true
EOF
update-desktop-database "${DESKTOP_DIR}" 2>/dev/null || true

# 4. Install systemd --user service for Glacier.Remote.Host (with 0600 host.psk)
echo "[3/5] Installing systemd user service (${SERVICE_NAME})..."
CONFIG_DIR="${HOME}/.config/Glacier.Remote"
PSK_FILE="${CONFIG_DIR}/host.psk"
mkdir -p "${CONFIG_DIR}"
if [[ ! -s "${PSK_FILE}" ]]; then
    umask 077
    head -c 32 /dev/urandom | base64 | tr -d '=\n' | tr '+/' '-_' > "${PSK_FILE}"
fi
chmod 0600 "${PSK_FILE}"

cat > "${SYSTEMD_DIR}/${SERVICE_NAME}" <<EOF
[Unit]
Description=Glacier.Remote Low-Latency LAN Remote Desktop Host
After=graphical-session.target pipewire.service

[Service]
Type=simple
ExecStart=${INSTALL_DIR}/Glacier.Remote.Host --fps 60 --bitrate 6 --psk-file ${PSK_FILE}
Restart=always
RestartSec=3
Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1

[Install]
WantedBy=default.target
EOF
systemctl --user daemon-reload 2>/dev/null || true
systemctl --user enable --now "${SERVICE_NAME}" 2>/dev/null || true

# 5. Optional root setup for /dev/uinput + firewall ports
echo "[4/5] Configuring /dev/uinput permissions and LAN firewall ports (47890-47892)..."
if command -v sudo >/dev/null 2>&1; then
    echo "      (You may be prompted for sudo password to configure /dev/uinput & firewall)"
    sudo usermod -aG input "${USER}" 2>/dev/null || true
    echo 'KERNEL=="uinput", MODE="0660", GROUP="input"' | sudo tee /etc/udev/rules.d/99-uinput.rules >/dev/null 2>&1 || true
    sudo udevadm control --reload-rules 2>/dev/null || true
    sudo udevadm trigger 2>/dev/null || true
    sudo chgrp input /dev/uinput 2>/dev/null || true
    sudo chmod 0660 /dev/uinput 2>/dev/null || true

    if command -v firewall-cmd >/dev/null 2>&1 && systemctl is-active --quiet firewalld 2>/dev/null; then
        sudo firewall-cmd --add-port=47890/udp --add-port=47891/tcp --add-port=47892/udp --permanent >/dev/null 2>&1 || true
        sudo firewall-cmd --reload >/dev/null 2>&1 || true
    elif command -v ufw >/dev/null 2>&1; then
        sudo ufw allow 47890/udp >/dev/null 2>&1 || true
        sudo ufw allow 47891/tcp >/dev/null 2>&1 || true
        sudo ufw allow 47892/udp >/dev/null 2>&1 || true
    fi
fi

# Save uninstaller script
cat > "${INSTALL_DIR}/uninstall.sh" <<'UNEOF'
#!/usr/bin/env bash
systemctl --user disable --now glacier-remote-host.service 2>/dev/null || true
rm -f "${HOME}/.config/systemd/user/glacier-remote-host.service"
systemctl --user daemon-reload 2>/dev/null || true
rm -f "${HOME}/.local/share/applications/glacier-remote.desktop"
rm -f "${HOME}/.local/bin/glacier-remote" "${HOME}/.local/bin/glacier-remote-host"
rm -rf "${HOME}/.local/share/glacier-remote"
echo "Glacier.Remote uninstalled."
UNEOF
chmod +x "${INSTALL_DIR}/uninstall.sh"

echo "[5/5] Installation complete!"
echo "------------------------------------------------------------"
echo "  App Launcher : Search 'Glacier.Remote' in Applications or run: glacier-remote"
echo "  Host Service : systemctl --user status ${SERVICE_NAME}"
echo "  Uninstall    : ${INSTALL_DIR}/uninstall.sh"
echo "============================================================"
exit 0
__GLACIER_ARCHIVE_BELOW__
