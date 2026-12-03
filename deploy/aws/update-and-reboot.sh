#!/usr/bin/env bash
# On AWS (Lightsail), as root, in two goes:
#   sudo bash /tmp/update-and-reboot.sh           # before: backup, updates, then reboot in 1 minute
#   sudo bash /tmp/update-and-reboot.sh --check   # after (log in again ~2 min later): everything back?
#
# Why: unattended-upgrades installs security fixes every day, but a new kernel only runs after a
# restart, and this server had not restarted in 303 days (running 6.1.0-42 with 6.1.0-57 installed).
# The dashboard login is down for about a minute while it restarts; the dashboard pages that come
# from OCI are not affected.
set -euo pipefail
[ "$(id -u)" -eq 0 ] || { echo "Run with sudo."; exit 1; }

STATE=/root/pre-reboot-services.txt
# Services this server must run. bitnami.nginx serves the dashboard; the rest are ours or the OS's.
MUST=(bitnami.nginx lonnii-dashboard-auth postgresql@16-main fail2ban cron ssh unattended-upgrades)

ok() { printf '  OK    %s\n' "$*"; }
bad() { printf '  FAIL  %s\n' "$*"; FAILED=1; }
FAILED=0

if [ "${1:-}" = "--check" ]; then
  echo "== After the restart"
  newest=$(ls /boot/vmlinuz-* | sed 's|/boot/vmlinuz-||' | sort -V | tail -1)
  [ "$(uname -r)" = "$newest" ] && ok "kernel $(uname -r) (newest installed)" || bad "kernel $(uname -r), newest installed is $newest"
  [ -f /var/run/reboot-required ] && bad "Debian still asks for a reboot" || ok "no reboot pending"

  for s in "${MUST[@]}"; do
    systemctl is-active --quiet "$s" && ok "$s active" || bad "$s NOT active (journalctl -u $s -n 50)"
  done
  if [ -f "$STATE" ]; then
    missing=$(comm -23 <(sort "$STATE") <(systemctl list-units --type=service --state=running --no-legend | awk '{print $1}' | sort) || true)
    [ -z "$missing" ] && ok "every service running before the restart is running again" \
      || { echo "  WARN  running before, not now: $missing"; }
  fi

  site=$(curl -sk -o /dev/null -w '%{http_code}' --max-time 10 https://localhost/ || echo 000)
  [ "$site" = "200" ] && ok "dashboard site answers 200" || bad "dashboard site answers $site"
  auth=$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 http://127.0.0.1:4100/dashboard-admin/me || echo 000)
  [ "$auth" != "000" ] && ok "dashboard login service answers ($auth without a session is normal)" || bad "dashboard login service not answering"
  sudo -u postgres psql -tAc 'select 1' >/dev/null 2>&1 && ok "PostgreSQL answers" || bad "PostgreSQL not answering"

  echo
  [ "$FAILED" = 0 ] && echo "All good. Log in to the dashboard once to be sure." || echo "Something is wrong: see the FAIL lines above."
  exit "$FAILED"
fi

echo "== Before the restart"
df -h / | tail -1 | awk '{print "  disk / used " $5}'
systemctl list-units --type=service --state=running --no-legend | awk '{print $1}' > "$STATE"
echo "  saved the running services to $STATE"

# A fresh copy of the dashboard's database first, whatever happens next.
if [ -x /usr/local/sbin/lonnii-dashboard-backup.sh ]; then
  if /usr/local/sbin/lonnii-dashboard-backup.sh; then ok "dashboard backup made"
  else echo "  FAIL  dashboard backup failed - nothing changed, NOT rebooting."; exit 1; fi
else
  echo "  WARN  /usr/local/sbin/lonnii-dashboard-backup.sh not found - last nightly backup:"
  ls -t /var/backups/lonnii-dashboard | head -1
fi

echo "== Updates"
apt-get update -qq
# The security fix and PostgreSQL's minor update. salt-minion is left alone: a major version of a
# management agent nothing here uses. Everything else is already current.
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --only-upgrade \
  -o Dpkg::Options::=--force-confold \
  libheif1 libpq5 postgresql-16 postgresql-client-16 postgresql-common postgresql-client-common
systemctl is-active --quiet postgresql@16-main && ok "PostgreSQL running after its update" \
  || { bad "PostgreSQL not running after the update - NOT rebooting. Check: journalctl -u postgresql@16-main -n 50"; exit 1; }

echo
echo "Restarting in 1 minute (cancel with: sudo shutdown -c)."
echo "Then log in again and run:  sudo bash /tmp/update-and-reboot.sh --check"
shutdown -r +1 "Lonnii: restart for security updates (back in ~1 minute)"
