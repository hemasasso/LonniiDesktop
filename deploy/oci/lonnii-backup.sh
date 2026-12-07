#!/usr/bin/env bash
# Nightly backup of the live database and the licence server's secret key. Run by cron as root.
#
#   * database: pg_dump (custom format) as the read-only role `backup_ro`, which can read everything and write
#     nothing. The dump is checked with pg_restore --list, so a failed login can never leave an empty file that
#     looks like a backup.
#   * /var/lib/lonnii-api/jwt.key: the key every backup token is derived from. Without it, no shop's cloud
#     backup can be authorised again. Tiny.
#   * /etc/lonnii-licence-signing.key: signs every shop's licence. Without it, no licence can be renewed.
#   * old copies beyond KEEP_DAYS are deleted.
#   * QUICK=1 (the extra runs every 3 hours, see /etc/cron.d/lonnii-backup): database only, no keys (they do
#     not change). Those daytime dumps are kept QUICK_KEEP_DAYS (2); the 02:15 one stays KEEP_DAYS. At worst a
#     few hours of client data are lost instead of a day, and AWS copies each dump half an hour later.
#
# The customers' CLOUD BACKUPS (/var/lib/lonnii-api/backups) are not copied here: they are themselves backups
# and will grow. They are covered by the Oracle boot-volume backup policy instead.
#
# These copies live on the SAME disk as the database: they protect against a mistake, not against losing the
# server. Keep the Oracle boot-volume backup policy on, and pull a copy to another machine now and then.
set -euo pipefail
umask 077

DB="${LIVE_DB:-lonnii_DaB_43}"
DB_USER="${BACKUP_DB_USER:-backup_ro}"
DEST="${BACKUP_DIR:-/var/backups/lonnii}"
KEEP_DAYS="${KEEP_DAYS:-14}"
QUICK="${QUICK:-0}"
QUICK_KEEP_DAYS="${QUICK_KEEP_DAYS:-2}"
NIGHTLY_HHMM="${NIGHTLY_HHMM:-0215}"
PG="${PG_BIN:-/usr/pgsql-16/bin}"
DATA_DIR="${API_DATA_DIR:-/var/lib/lonnii-api}"
LICENCE_KEY="${LICENCE_KEY:-/etc/lonnii-licence-signing.key}"
STAMP="$(date +%F-%H%M)"

log() { echo "$(date '+%F %T') $*"; }
trap 'log "BACKUP FAILED (line $LINENO)"' ERR

[ "$(id -u)" -eq 0 ] || { echo "Run as root."; exit 1; }
[ -f /root/.pgpass ] || { echo "/root/.pgpass is missing (see docs/oci-deployment.md)."; exit 1; }

mkdir -p "$DEST"
chmod 700 "$DEST"

log "database dump of $DB as $DB_USER"
partial="$DEST/.db-$STAMP.dump.partial"
PGPASSFILE=/root/.pgpass "$PG/pg_dump" -h localhost -U "$DB_USER" -Fc -f "$partial" "$DB"
"$PG/pg_restore" --list "$partial" > /dev/null
mv "$partial" "$DEST/db-$STAMP.dump"

# For the dashboard's Paramètres > Santé: when the last good dump was made, and when AWS last took its copy
# (status left by deploy/aws/lonnii-oci-mirror.sh). Only the stamps' dates are read by the API.
install -d -m 755 -o lonnii -g lonnii "$DATA_DIR/status" 2>/dev/null || mkdir -p "$DATA_DIR/status"
touch "$DATA_DIR/status/db-backup.stamp"
[ -f /var/lib/lonnii-mirror/aws-status ] && touch -r /var/lib/lonnii-mirror/aws-status "$DATA_DIR/status/aws-copy.stamp"

if [ "$QUICK" = 1 ]; then
  find "$DEST" -maxdepth 1 -type f -name 'db-*.dump' ! -name "db-*-$NIGHTLY_HHMM.dump" -mtime +"$QUICK_KEEP_DAYS" -delete
  log "done (quick): latest dump $(du -h "$DEST/db-$STAMP.dump" | cut -f1)"
  exit 0
fi

if [ -f "$DATA_DIR/jwt.key" ]; then
  log "licence server key"
  # Not `cp -p`: that keeps the original's owner and mode, which made the copy readable by everyone.
  install -m 600 -o root -g root "$DATA_DIR/jwt.key" "$DEST/jwt-$STAMP.key"
else
  log "WARNING: $DATA_DIR/jwt.key not found"
fi

# The key every shop's licence is signed with (see LicenceToken). Lost, no shop can be given a
# renewed licence again - so it is kept with the others.
if [ -f "$LICENCE_KEY" ]; then
  log "licence signing key"
  install -m 600 -o root -g root "$LICENCE_KEY" "$DEST/licence-signing-$STAMP.key"
else
  log "WARNING: $LICENCE_KEY not found"
fi

log "removing copies older than $KEEP_DAYS days"
find "$DEST" -maxdepth 1 -type f \( -name "db-*-$NIGHTLY_HHMM.dump" -o -name 'jwt-*.key' -o -name 'licence-signing-*.key' \) -mtime +"$KEEP_DAYS" -delete

log "done: $(find "$DEST" -maxdepth 1 -type f | wc -l) files, $(du -sh "$DEST" | cut -f1) in $DEST; latest dump $(du -h "$DEST/db-$STAMP.dump" | cut -f1)"
