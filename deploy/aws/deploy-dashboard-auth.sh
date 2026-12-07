#!/usr/bin/env bash
# On AWS:  sudo bash /tmp/deploy-dashboard-auth.sh
# Replaces the dashboard login service's code with /tmp/dashboard-auth.tgz (made in WSL, see below),
# creates its settings table the first time (Paramètres > Sécurité), restarts it and checks it answers.
# Keeps a dated copy of the current code and puts it back if the new one does not come up.
#
# In WSL, from ~/Authentication/dashboard-auth:
#   tar -czf /tmp/dashboard-auth.tgz src package.json package-lock.json deploy/auth-settings.sql
#   scp /tmp/dashboard-auth.tgz deploy-dashboard-auth.sh aws:/tmp/
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo."; exit 1; }

PKG=/tmp/dashboard-auth.tgz
APP=/opt/lonnii-dashboard-auth
SERVICE=lonnii-dashboard-auth
BAK="$APP.bak-$(date +%F_%H%M)"
step() { echo; echo "==> $*"; }

[ -f "$PKG" ] || { echo "Missing $PKG"; exit 1; }
tar -tzf "$PKG" src/server.js >/dev/null 2>&1 || { echo "$PKG has no src/server.js"; exit 1; }

step "Backup to $BAK"
cp -a "$APP" "$BAK"

step "Unpack"
WORK=$(mktemp -d)
tar -xzf "$PKG" -C "$WORK"
rm -rf "$APP/src"
cp -a "$WORK/src" "$APP/src"
cp "$WORK/package.json" "$WORK/package-lock.json" "$APP/" 2>/dev/null || true

step "Settings table (once; harmless when it exists)"
cp "$WORK/deploy/auth-settings.sql" /tmp/auth-settings.sql
chmod 644 /tmp/auth-settings.sql
sudo -u postgres psql -d lonnii_dashboard -v ON_ERROR_STOP=1 -q -f /tmp/auth-settings.sql
rm -rf "$WORK" /tmp/auth-settings.sql

# Same owner and rights as the code it replaces (the service reads it as dashauth).
chown -R --reference="$BAK/src" "$APP/src"
chmod -R --reference="$BAK/src" "$APP/src"
find "$APP/src" -type f -exec chmod a-x {} +

step "Dependencies (only if package.json changed)"
if ! cmp -s "$APP/package.json" "$BAK/package.json"; then
  (cd "$APP" && npm ci --omit=dev --no-audit --no-fund)
else
  echo "   unchanged"
fi

step "Restart"
systemctl restart "$SERVICE"
for i in $(seq 1 15); do
  sleep 1
  code=$(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:4100/dashboard-auth/health || true)
  [ "$code" = 200 ] && break
done

if [ "${code:-}" != 200 ]; then
  echo "New version does not answer (health $code) - putting the old one back"
  journalctl -u "$SERVICE" -n 30 --no-pager || true
  rm -rf "$APP"; cp -a "$BAK" "$APP"
  systemctl restart "$SERVICE"
  exit 1
fi

echo "   health 200"
echo "   security settings: $(curl -s -o /dev/null -w '%{http_code}' http://127.0.0.1:4100/dashboard-admin/admins/security-settings) (expect 401 without a login)"
echo
echo "Done. Older copies: ls -d $APP.bak-*  (remove by hand when no longer wanted)"
