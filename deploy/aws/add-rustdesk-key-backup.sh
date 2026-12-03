#!/usr/bin/env bash
# On AWS, as root:  bash /home/bitnami/add-rustdesk-key-backup.sh
# Adds the RustDesk server key to the nightly dashboard backup (/usr/local/sbin/lonnii-dashboard-backup.sh,
# 02:30 UTC, 14 days kept in /var/backups/lonnii-dashboard). Losing that key would mean re-configuring
# every shop's RustDesk. Safe to run twice; keeps a copy of the script as it was.
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run as root (sudo)."; exit 1; }
S=/usr/local/sbin/lonnii-dashboard-backup.sh
[ -f "$S" ] || { echo "$S not found."; exit 1; }
[ -s /var/lib/rustdesk-server/id_ed25519 ] || { echo "RustDesk key not found: run setup-rustdesk.sh first."; exit 1; }

if grep -q rustdesk-key "$S"; then
  echo "Already in the nightly backup."
else
  cp -p "$S" "$S.bak-$(date +%F_%H%M)"
  # Copy the key just after the dashboard's own key; its copies are pruned after 14 days like the rest
  # (a line of its own, so the existing clean-up line is left exactly as it is).
  sed -i '/jwt-private-\$STAMP.pem/a tar -C /var/lib/rustdesk-server -cf "$DIR/rustdesk-key-$STAMP.tar" id_ed25519 id_ed25519.pub' "$S"
  echo "find \"\$DIR\" -name 'rustdesk-key-*.tar' -mtime +14 -delete" >> "$S"
  grep -q 'rustdesk-key-\$STAMP.tar' "$S" && grep -q "name 'rustdesk-key-\*.tar'" "$S" \
    || { echo "Edit did not apply as expected - restoring."; cp -p "$(ls -t "$S".bak-* | head -1)" "$S"; exit 1; }
  bash -n "$S"
  echo "Added. The script now reads:"; cat "$S"
fi

echo
echo "Running it once now to prove it works:"
"$S"
ls -la /var/backups/lonnii-dashboard | grep rustdesk-key | tail -1
