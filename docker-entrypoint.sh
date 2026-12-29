#!/bin/sh
# Start Netipam as the unprivileged "app" user. The container starts as root only long enough to hand /data to
# that user (installs created by older images have it owned by root).
set -eu

APP="dotnet Netipam.dll"
uid="${APP_UID:-1654}"

# Already unprivileged (compose "user:" or docker run --user): just run.
[ "$(id -u)" = "0" ] || exec $APP "$@"

# Never continue as root by accident: stop, unless the operator explicitly allows it.
give_up() {
    if [ "${NETIPAM_ALLOW_ROOT:-}" = "1" ]; then
        echo "netipam: WARNING: $1; running as root because NETIPAM_ALLOW_ROOT=1." >&2
        exec $APP
    fi
    echo "netipam: ERROR: $1. See README, 'Container user' (NETIPAM_ALLOW_ROOT=1 runs as root instead)." >&2
    exit 1
}

# mkdir and chmod follow symlinks, so a link planted in /data could point them elsewhere.
[ ! -L /data/keys ] || give_up "/data/keys is a symbolic link"

# chown -h changes a symlink itself, never its target.
{ mkdir -p /data/keys &&
  find /data \( ! -user "$uid" -o ! -group "$uid" \) -exec chown -h "$uid:$uid" {} + &&
  chmod 700 /data/keys; } || give_up "could not give /data to user $uid"

export HOME=/home/app

# The network scanner needs ping. Docker's default network allows unprivileged ping; where it does not
# (for example host networking), keep only the one capability ping needs.
read -r low high < /proc/sys/net/ipv4/ping_group_range || { low=1; high=0; }
if [ "$uid" -lt "$low" ] || [ "$uid" -gt "$high" ]; then
    if setpriv --inh-caps=+net_raw --ambient-caps=+net_raw true 2>/dev/null; then
        exec setpriv --reuid="$uid" --regid="$uid" --clear-groups --inh-caps=+net_raw --ambient-caps=+net_raw \
            --no-new-privs $APP "$@"
    fi
    echo "netipam: WARNING: ping is not permitted for user $uid; network scans may find nothing." >&2
fi
exec setpriv --reuid="$uid" --regid="$uid" --clear-groups --no-new-privs $APP "$@"
