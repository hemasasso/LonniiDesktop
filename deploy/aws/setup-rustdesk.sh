#!/usr/bin/env bash
# On AWS (Lightsail), as root:  sudo bash /tmp/setup-rustdesk.sh assistance.lonnii.com
#
# Installs the RustDesk server (hbbs = ID server, hbbr = relay) for Lonnii's remote assistance, so
# support sessions go through our own server - no per-user fees, no third party in the middle.
# Safe to run again: it upgrades the programs and never touches the existing key.
#
# What it does:
#   - downloads RustDesk server 1.1.16 from GitHub and checks its SHA-256 (refuses anything else)
#   - runs hbbs and hbbr as an unprivileged "rustdesk" user under systemd, locked down
#   - "-k _": only clients configured with OUR public key may use the server (nobody else's free relay)
#   - keeps a root-only copy of the key pair in /root/rustdesk-key-backup
#   - opens nothing in the Lightsail firewall: that is done in the Lightsail console (printed at the end)
# What it never does: record sessions. RustDesk records only if the person controlling turns it on
# in their own client.
#
# The argument is the address shops will use. Point a DNS-only (grey cloud) A record at this
# server's IP for it; the IP itself works too.
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo."; exit 1; }

HOST="${1:-}"
[ -n "$HOST" ] || { echo "Usage: sudo bash $0 <address shops use, e.g. assistance.lonnii.com>"; exit 1; }
[[ "$HOST" =~ ^[A-Za-z0-9.-]+$ ]] || { echo "Address looks wrong: $HOST"; exit 1; }

VERSION=1.1.16
ZIP=rustdesk-server-linux-amd64.zip
SHA256=0565c41affe6c3f409b0bddfaf5a24ccbf3f64f5f8e3fec250b69a0d5f6bdbcf
URL="https://github.com/rustdesk/rustdesk-server/releases/download/$VERSION/$ZIP"

APP=/opt/rustdesk-server
DATA=/var/lib/rustdesk-server
KEYBAK=/root/rustdesk-key-backup

[ "$(uname -m)" = "x86_64" ] || { echo "This script is for x86_64; this machine is $(uname -m)."; exit 1; }

# Nothing else may already be on these ports.
for p in 21115 21116 21117; do
  if ss -ltnH "sport = :$p" | grep -q . && ! systemctl is-active --quiet rustdesk-hbbs rustdesk-hbbr; then
    echo "Port $p is already in use:"; ss -ltnp "sport = :$p"; exit 1
  fi
done

echo "== Download RustDesk server $VERSION"
WORK=$(mktemp -d); trap 'rm -rf "$WORK"' EXIT
curl -fsSL --retry 3 -o "$WORK/$ZIP" "$URL"
echo "$SHA256  $WORK/$ZIP" | sha256sum -c --quiet - || { echo "Checksum mismatch: download refused."; exit 1; }
if command -v unzip >/dev/null; then
  unzip -q "$WORK/$ZIP" -d "$WORK/x"
else
  python3 -c "import sys,zipfile; zipfile.ZipFile(sys.argv[1]).extractall(sys.argv[2])" "$WORK/$ZIP" "$WORK/x"
fi
HBBS=$(find "$WORK/x" -type f -name hbbs | head -1)
HBBR=$(find "$WORK/x" -type f -name hbbr | head -1)
[ -n "$HBBS" ] && [ -n "$HBBR" ] || { echo "hbbs/hbbr not found in the archive."; exit 1; }

echo "== Install"
id rustdesk >/dev/null 2>&1 || useradd --system --home-dir "$DATA" --shell /usr/sbin/nologin rustdesk
install -d -m 755 -o root -g root "$APP"
install -d -m 700 -o rustdesk -g rustdesk "$DATA"
systemctl stop rustdesk-hbbr rustdesk-hbbs 2>/dev/null || true
install -m 755 -o root -g root "$HBBS" "$APP/hbbs"
install -m 755 -o root -g root "$HBBR" "$APP/hbbr"
echo "$VERSION" > "$APP/VERSION"

# Shared lock-down for both services: own user, read-only system, only its data folder writable.
HARDEN='User=rustdesk
Group=rustdesk
WorkingDirectory='"$DATA"'
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
PrivateDevices=true
ProtectKernelTunables=true
ProtectKernelModules=true
ProtectControlGroups=true
RestrictSUIDSGID=true
LockPersonality=true
ReadWritePaths='"$DATA"'
MemoryMax=300M
LimitNOFILE=65536
Restart=always
RestartSec=5'

cat > /etc/systemd/system/rustdesk-hbbs.service <<EOF
[Unit]
Description=RustDesk ID server (Lonnii remote assistance)
After=network-online.target
Wants=network-online.target

[Service]
ExecStart=$APP/hbbs -r $HOST:21117 -k _
$HARDEN

[Install]
WantedBy=multi-user.target
EOF

cat > /etc/systemd/system/rustdesk-hbbr.service <<EOF
[Unit]
Description=RustDesk relay server (Lonnii remote assistance)
After=network-online.target rustdesk-hbbs.service
Wants=network-online.target

[Service]
ExecStart=$APP/hbbr -k _
$HARDEN

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload

echo "== Start"
# hbbs creates the key pair (id_ed25519 / id_ed25519.pub) on its first start; hbbr then reads the same one.
systemctl enable --now rustdesk-hbbs
for _ in $(seq 1 20); do [ -s "$DATA/id_ed25519.pub" ] && break; sleep 1; done
[ -s "$DATA/id_ed25519.pub" ] || { echo "hbbs did not create its key:"; journalctl -u rustdesk-hbbs -n 30 --no-pager; exit 1; }
chmod 600 "$DATA/id_ed25519"
systemctl enable --now rustdesk-hbbr
sleep 2

# Losing the key would force re-configuring every shop's RustDesk: keep a root-only copy.
install -d -m 700 "$KEYBAK"
cp -p "$DATA/id_ed25519" "$DATA/id_ed25519.pub" "$KEYBAK/"
chmod 600 "$KEYBAK"/*

# A host firewall, if this machine runs one (Lightsail usually relies on its console firewall).
if command -v ufw >/dev/null && ufw status | grep -q "Status: active"; then
  ufw allow 21115:21117/tcp >/dev/null && ufw allow 21116/udp >/dev/null && echo "ufw: 21115-21117/tcp and 21116/udp allowed"
fi

echo
echo "== Check"
for s in rustdesk-hbbs rustdesk-hbbr; do printf '  %-14s %s\n' "$s" "$(systemctl is-active $s)"; done
ss -ltnup | grep -E ':(2111[5-7])\b' | awk '{print "  listening", $1, $5}' || true
echo
echo "Public key (goes into Lonnii's RustDesk settings - it is public, not a secret):"
echo "  $(cat "$DATA/id_ed25519.pub")"
echo "ID server / relay address: $HOST   (relay: $HOST:21117)"
echo "Key pair copy: $KEYBAK (root only). Add it to the nightly AWS backup."
echo
echo "LAST STEP - Lightsail console > this instance > Networking > IPv4 firewall > Add rule:"
echo "  Custom  TCP  21115-21117"
echo "  Custom  UDP  21116"
echo "Leave 21118-21119 closed (they are only for RustDesk's web client, unused here)."
