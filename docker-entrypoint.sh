#!/bin/sh
# Start Netipam as the unprivileged "app" user. The container starts as root only long enough to hand /data to
# that user (installs created by older images have it owned by root).
set -eu

APP="dotnet Netipam.dll"
uid="${APP_UID:-1654}"

# Already unprivileged (compose "user:" or docker run --user): just run.
[ "$(id -u)" = "0" ] || exec $APP "$@"

# chown -h changes a symlink itself, never its target.
if ! { mkdir -p /data/keys &&
       find /data \( ! -user "$uid" -o ! -group "$uid" \) -exec chown -h "$uid:$uid" {} + &&
       chmod 700 /data/keys; }; then
    echo "netipam: WARNING: could not give /data to user $uid; still running as root. See README, 'Container user'." >&2
    exec $APP "$@"
fi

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
