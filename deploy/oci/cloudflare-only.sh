#!/bin/bash
# OCI firewall: the web ports answer Cloudflare only, SSH answers only the addresses you allow.
# Someone who finds this server's address (certificate search engines, scans) then gets no answer
# on 80/443 - www.lonnii.com keeps working because every visitor comes through Cloudflare.
#
#   sudo bash cloudflare-only.sh check                 # what is open now; changes nothing
#   sudo bash cloudflare-only.sh apply <your-ip> [...] # close it down, with a 5-minute safety undo
#   sudo bash cloudflare-only.sh confirm               # keep it (after testing a NEW ssh session)
#   sudo bash cloudflare-only.sh allow-ssh <ip>        # your home address changed: add the new one
#   sudo bash cloudflare-only.sh deny-ssh <ip>         # remove an old address
#   sudo bash cloudflare-only.sh refresh               # re-read Cloudflare's list (safe to run monthly)
#   sudo bash cloudflare-only.sh rollback              # open 22/80/443 to everyone again, as before
#
# Safety: "apply" changes only the running firewall and arms a timer that puts everything back in
# 5 minutes. Open a NEW ssh session and load https://www.lonnii.com; if both work, run "confirm"
# (that makes it permanent). If you are locked out, do nothing: it reopens by itself.
# The AWS server (backups, dashboard) is always allowed on SSH. Your session's own address is added
# automatically. When your home address changes later: ssh through AWS (ssh -J aws oci), or the OCI
# console's Cloud Shell, then run allow-ssh with the new address.
set -euo pipefail

AWS_IP=34.232.44.192
STATE_DIR=/etc/lonnii
SSH_FILE=$STATE_DIR/firewall-ssh-allow
CF_FILE=$STATE_DIR/cloudflare-ips
TIMER=lonnii-fw-rollback
UNDO_SECONDS=300

# Cloudflare's published ranges (https://www.cloudflare.com/ips), used only if they cannot be downloaded.
CF_FALLBACK="173.245.48.0/20 103.21.244.0/22 103.22.200.0/22 103.31.4.0/22 141.101.64.0/18 108.162.192.0/18
190.93.240.0/20 188.114.96.0/20 197.234.240.0/22 198.41.128.0/17 162.158.0.0/15 104.16.0.0/13 104.24.0.0/14
172.64.0.0/13 131.0.72.0/22 2400:cb00::/32 2606:4700::/32 2803:f800::/32 2405:b500::/32 2405:8100::/32
2a06:98c0::/29 2c0f:f248::/32"

step() { echo; echo "==> $*"; }
die() { echo "ERROR: $*" >&2; exit 1; }

[ "$(id -u)" -eq 0 ] || die "Run with sudo."
systemctl is-active --quiet firewalld || die "firewalld is not running."
ZONE=$(firewall-cmd --get-default-zone)

valid_ip() {
  [[ "$1" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}(/[0-9]{1,2})?$ ]] || [[ "$1" =~ ^[0-9a-fA-F:]+(/[0-9]{1,3})?$ && "$1" == *:* ]]
}

family_of() { [[ "$1" == *:* ]] && echo ipv6 || echo ipv4; }

rule_for() { # address port
  echo "rule family=\"$(family_of "$1")\" source address=\"$1\" port port=\"$2\" protocol=\"tcp\" accept"
}

# The address this ssh session comes from (sudo drops SSH_CLIENT, so ask who/ss too).
session_ip() {
  local ip="${SSH_CLIENT:-}"
  ip="${ip%% *}"
  [ -n "$ip" ] || ip=$(who -m 2>/dev/null | sed -n 's/.*(\([0-9a-fA-F.:]*\)).*/\1/p')
  valid_ip "${ip:-x}" && echo "$ip" || true
}

fetch_cloudflare() {
  local v4 v6
  v4=$(curl -fsS --max-time 15 https://www.cloudflare.com/ips-v4 2>/dev/null || true)
  v6=$(curl -fsS --max-time 15 https://www.cloudflare.com/ips-v6 2>/dev/null || true)
  local list
  list=$(printf '%s\n%s\n' "$v4" "$v6" | tr -s ' \r\t' '\n' | grep -E '^[0-9a-fA-F.:]+/[0-9]+$' || true)
  if [ "$(echo "$list" | grep -c '\.' || true)" -lt 10 ]; then
    echo "   (could not download Cloudflare's list: using the built-in copy)" >&2
    list=$(echo "$CF_FALLBACK" | tr -s ' ' '\n' | grep -v '^$')
  fi
  echo "$list" | sort -u
}

# Our accept rules for one port, as firewalld lists them. $1 = port, $2 = "" or --permanent.
our_rules() {
  firewall-cmd $2 --zone="$ZONE" --list-rich-rules 2>/dev/null \
    | grep -E "source address=\"[^\"]+\" port port=\"$1\" protocol=\"tcp\" accept$" || true
}

# Makes the accept rules for a port exactly the given addresses: new ones first, then stale ones
# removed, so there is no moment without them. $1 = port, $2 = "" or --permanent, rest = addresses.
sync_port() {
  local port=$1 mode=$2; shift 2
  local wanted current added=0 removed=0
  wanted=$(for a in "$@"; do rule_for "$a" "$port"; done | sort -u)
  current=$(our_rules "$port" "$mode" | sort -u)
  while IFS= read -r r; do
    [ -n "$r" ] || continue
    firewall-cmd $mode --zone="$ZONE" --add-rich-rule="$r" >/dev/null && added=$((added + 1))
  done < <(comm -13 <(echo "$current") <(echo "$wanted"))
  while IFS= read -r r; do
    [ -n "$r" ] || continue
    firewall-cmd $mode --zone="$ZONE" --remove-rich-rule="$r" >/dev/null && removed=$((removed + 1))
  done < <(comm -23 <(echo "$current") <(echo "$wanted"))
  echo "   port $port ${mode:-(running)}: $(echo "$wanted" | grep -c . || true) allowed (+$added, -$removed)"
}

# Takes away "open to everyone" for 22/80/443 ($1 = "" or --permanent). Rich rules above stay.
close_open_ports() {
  local mode=$1
  for s in http https ssh; do
    firewall-cmd $mode --zone="$ZONE" --query-service=$s >/dev/null 2>&1 && firewall-cmd $mode --zone="$ZONE" --remove-service=$s >/dev/null
  done
  for p in 80/tcp 443/tcp 22/tcp; do
    firewall-cmd $mode --zone="$ZONE" --query-port=$p >/dev/null 2>&1 && firewall-cmd $mode --zone="$ZONE" --remove-port=$p >/dev/null
  done
  true
}

ssh_list() { { echo "$AWS_IP"; [ -f "$SSH_FILE" ] && grep -v '^\s*$' "$SSH_FILE"; } | sort -u; }

apply_rules() { # $1 = "" or --permanent
  mapfile -t CF < "$CF_FILE"
  mapfile -t SSHS < <(ssh_list)
  sync_port 80 "$1" "${CF[@]}"
  sync_port 443 "$1" "${CF[@]}"
  sync_port 22 "$1" "${SSHS[@]}"
  close_open_ports "$1"
}

restart_fail2ban() { systemctl is-active --quiet fail2ban && systemctl restart fail2ban && echo "   fail2ban restarted (its bans come back from its database)" || true; }

show_state() {
  echo "   zone: $ZONE"
  echo "   open to everyone (services): $(firewall-cmd --zone="$ZONE" --list-services)"
  echo "   open to everyone (ports):    $(firewall-cmd --zone="$ZONE" --list-ports)"
  for p in 80 443 22; do
    echo "   port $p limited to: $(our_rules $p "" | grep -c . || true) address(es) running, $(our_rules $p --permanent | grep -c . || true) permanent"
  done
  echo "   SSH allowed from: $(our_rules 22 "" | sed -n 's/.*source address="\([^"]*\)".*/\1/p' | tr '\n' ' ')"
  if systemctl is-active --quiet "$TIMER.timer"; then
    echo "   !! safety undo is ARMED: everything reopens at $(systemctl show "$TIMER.timer" -p NextElapseUSecRealtime --value 2>/dev/null) unless you run: confirm"
  fi
  echo "   listening to the outside:"
  ss -tlnH 2>/dev/null | awk '{print $4}' | grep -vE '^(127\.|\[::1\]|::1)' | sed 's/^/     /' | sort -u || true
}

cmd=${1:-check}
shift || true
mkdir -p "$STATE_DIR"
chmod 700 "$STATE_DIR"

case "$cmd" in
  check)
    step "Firewall now"
    show_state
    echo
    echo "   Reminders: every DNS name pointing at this server must be orange-cloud (proxied) in Cloudflare,"
    echo "   otherwise it stops answering after 'apply'. Nothing else should call this server's IP directly."
    ;;

  apply)
    [ $# -ge 1 ] || die "Give your own public address: sudo bash $0 apply <your-ip>  (find it at https://ifconfig.me)"
    : > "$SSH_FILE.new"
    for ip in "$@" $(session_ip); do
      valid_ip "$ip" || die "Not an address: $ip"
      echo "$ip" >> "$SSH_FILE.new"
    done
    [ -f "$SSH_FILE" ] && cat "$SSH_FILE" >> "$SSH_FILE.new"
    sort -u "$SSH_FILE.new" > "$SSH_FILE"; rm -f "$SSH_FILE.new"; chmod 600 "$SSH_FILE"

    step "Before"
    show_state

    step "Cloudflare's ranges"
    fetch_cloudflare > "$CF_FILE"
    echo "   $(grep -c . "$CF_FILE") ranges"

    step "Safety undo in $((UNDO_SECONDS / 60)) minutes"
    systemctl stop "$TIMER.timer" 2>/dev/null || true
    systemctl reset-failed "$TIMER.service" 2>/dev/null || true
    systemd-run --quiet --unit="$TIMER" --on-active="$UNDO_SECONDS" \
      /bin/bash -c 'firewall-cmd --reload; systemctl is-active --quiet fail2ban && systemctl restart fail2ban; true'
    echo "   armed"

    step "Running firewall: web from Cloudflare only, SSH from $(ssh_list | tr '\n' ' ')"
    apply_rules ""

    step "After"
    show_state
    cat <<EOF

NOW, within $((UNDO_SECONDS / 60)) minutes:
  1. Open a NEW ssh session to this server (keep this one open) - it must connect.
  2. Load https://www.lonnii.com and sign in to the dashboard.
  3. If both work:   sudo bash $0 confirm
If anything fails, do nothing: the firewall goes back to how it was by itself.
EOF
    ;;

  confirm)
    [ -f "$CF_FILE" ] || die "Run apply first."
    step "Making it permanent"
    systemctl stop "$TIMER.timer" 2>/dev/null && echo "   safety undo cancelled" || true
    apply_rules --permanent
    firewall-cmd --reload >/dev/null
    restart_fail2ban
    step "Firewall now"
    show_state
    cat <<'EOF'

Done. Optional second layer, in the OCI console (Networking > Virtual cloud networks > your VCN >
Security Lists > Default): replace the 0.0.0.0/0 rules for 80 and 443 with one rule per Cloudflare
range (the list is in /etc/lonnii/cloudflare-ips), and limit 22 to the same addresses as here.
Keep the console's Cloud Shell in mind: it still reaches the server if SSH is ever closed to you.
Cloudflare's ranges change rarely; a monthly cron keeps them current:
  echo '0 4 1 * * root bash /usr/local/sbin/cloudflare-only.sh refresh >> /var/log/lonnii-firewall.log 2>&1' > /etc/cron.d/lonnii-firewall
  (after: sudo cp cloudflare-only.sh /usr/local/sbin/)
EOF
    ;;

  allow-ssh|deny-ssh)
    [ $# -eq 1 ] && valid_ip "$1" || die "Usage: sudo bash $0 $cmd <ip>"
    touch "$SSH_FILE"; chmod 600 "$SSH_FILE"
    if [ "$cmd" = allow-ssh ]; then
      echo "$1" >> "$SSH_FILE"
    else
      [ "$1" = "$AWS_IP" ] && die "The AWS server must keep SSH (backups)."
      grep -vxF "$1" "$SSH_FILE" > "$SSH_FILE.new" || true; mv "$SSH_FILE.new" "$SSH_FILE"
    fi
    sort -u -o "$SSH_FILE" "$SSH_FILE"
    mapfile -t SSHS < <(ssh_list)
    step "SSH from: ${SSHS[*]}"
    sync_port 22 "" "${SSHS[@]}"
    sync_port 22 --permanent "${SSHS[@]}"
    ;;

  refresh)
    [ -f "$CF_FILE" ] || die "Not applied yet (no $CF_FILE)."
    step "Cloudflare's ranges $(date '+%F %T')"
    fetch_cloudflare > "$CF_FILE.new"
    if cmp -s "$CF_FILE" "$CF_FILE.new"; then echo "   unchanged"; rm -f "$CF_FILE.new"; exit 0; fi
    mv "$CF_FILE.new" "$CF_FILE"
    mapfile -t CF < "$CF_FILE"
    for p in 80 443; do sync_port $p "" "${CF[@]}"; sync_port $p --permanent "${CF[@]}"; done
    ;;

  rollback)
    step "Opening 22/80/443 to everyone again"
    systemctl stop "$TIMER.timer" 2>/dev/null || true
    for mode in --permanent ""; do
      for s in ssh http https; do firewall-cmd $mode --zone="$ZONE" --add-service=$s >/dev/null; done
      for p in 80 443 22; do sync_port $p "$mode"; done
    done
    firewall-cmd --reload >/dev/null
    restart_fail2ban
    show_state
    ;;

  *)
    sed -n '2,20p' "$0"
    exit 1
    ;;
esac
