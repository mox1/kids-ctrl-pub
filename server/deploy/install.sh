#!/bin/sh
# Installs the KidsCtrl server on a Linux machine with systemd, from the folder this script is in:
#   program  /opt/kidsctrl                    (kidsctrl-server, libe_sqlite3.so, downloads/)
#   service  kidsctrl-server                  (its own unprivileged account, starts with the machine)
#   data     /var/lib/kidsctrl                (database, keys, certificate: back this folder up)
# Run it again from a newer package to update: the data and an edited service file stay.
#
#   sudo ./install.sh [--port <n>] [--no-start]
#   sudo ./install.sh --uninstall             (removes the program and the service; the data stays)
set -eu

SERVICE=kidsctrl-server
DEST=/opt/kidsctrl
UNIT=/etc/systemd/system/$SERVICE.service
SRC=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
PORT=
START=yes
UNINSTALL=no

while [ $# -gt 0 ]; do
  case "$1" in
    --port) [ $# -ge 2 ] || { echo "--port needs a number." >&2; exit 2; }; PORT=$2; shift ;;
    --no-start) START=no ;;
    --uninstall) UNINSTALL=yes ;;
    -h|--help) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "Unknown argument '$1'. Run with --help." >&2; exit 2 ;;
  esac
  shift
done

fail() { echo "$*" >&2; exit 1; }

[ "$(id -u)" -eq 0 ] || fail "This needs root: sudo $0"
command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ] || fail "This machine doesn't use systemd, so there is nothing to install.
Start the server yourself instead:  $SRC/kidsctrl-server run --data /var/lib/kidsctrl
In a container, use the Dockerfile and docker-compose.yml in this folder (README.md)."

if [ "$UNINSTALL" = yes ]; then
  systemctl disable --now "$SERVICE" 2>/dev/null || true
  rm -f "$UNIT"
  systemctl daemon-reload
  rm -rf "$DEST"
  echo "The KidsCtrl server was removed. Its data is still in /var/lib/private/kidsctrl; delete that folder if you want it gone."
  exit 0
fi

case "$PORT" in
  '') ;;
  *[!0-9]*) fail "--port must be a number from 1 to 65535." ;;
  *) [ "$PORT" -ge 1 ] && [ "$PORT" -le 65535 ] || fail "--port must be a number from 1 to 65535." ;;
esac
[ "$(uname -m)" = x86_64 ] || fail "This package is built for 64-bit Intel/AMD machines (x86_64); this one is $(uname -m)."
for f in kidsctrl-server libe_sqlite3.so kidsctrl-server.service; do
  [ -f "$SRC/$f" ] || fail "$f is missing from $SRC. Unpack the whole package first."
done
# Unpacking on Windows, or with some tools, loses the "program" mark.
chmod 755 "$SRC/kidsctrl-server"
VERSION=$("$SRC/kidsctrl-server" --version) || fail "kidsctrl-server doesn't run on this machine (it needs glibc, OpenSSL 3 and tzdata)."

UPDATE=no
if [ -f "$UNIT" ]; then
  UPDATE=yes
  echo "Updating the installed server to $VERSION..."
  systemctl stop "$SERVICE" 2>/dev/null || true
else
  echo "Installing $VERSION..."
fi

if [ "$SRC" != "$DEST" ]; then
  install -d -m 755 "$DEST"
  install -m 755 "$SRC/kidsctrl-server" "$DEST/kidsctrl-server"
  install -m 644 "$SRC/libe_sqlite3.so" "$DEST/libe_sqlite3.so"
  rm -rf "$DEST/downloads"
  if [ -d "$SRC/downloads" ]; then
    cp -R "$SRC/downloads" "$DEST/downloads"
    chmod -R u=rwX,go=rX "$DEST/downloads"
  fi
  # For removing it later without the package.
  install -m 755 "$SRC/install.sh" "$DEST/install.sh"
fi

if [ "$UPDATE" = yes ]; then
  # The service file may carry your own changes (--cert, --proxy, a port): it stays. The packaged one goes next to it.
  if ! cmp -s "$SRC/kidsctrl-server.service" "$UNIT"; then
    install -m 644 "$SRC/kidsctrl-server.service" "$DEST/kidsctrl-server.service.new"
    echo "Kept your service file $UNIT (this package's is $DEST/kidsctrl-server.service.new)."
  fi
  [ -z "$PORT" ] || echo "--port is only used by a first install: change the port in $UNIT instead."
else
  install -m 644 "$SRC/kidsctrl-server.service" "$UNIT"
  if [ -n "$PORT" ] && [ "$PORT" != 8443 ]; then
    sed -i "s/^\(ExecStart=.*--port \)8443\$/\1$PORT/" "$UNIT"
    # Ports below 1024 need this for an account that isn't root.
    [ "$PORT" -ge 1024 ] || sed -i 's/^# \(AmbientCapabilities=CAP_NET_BIND_SERVICE\)$/\1/' "$UNIT"
  fi
fi
PORT=$(sed -n 's/^ExecStart=.*--port \([0-9][0-9]*\).*/\1/p' "$UNIT" | head -n 1)
PORT=${PORT:-8443}

systemctl daemon-reload
if [ "$START" = no ]; then
  systemctl enable "$SERVICE" >/dev/null 2>&1 || true
  echo "Installed, not started. Start it with: systemctl start $SERVICE"
  exit 0
fi
systemctl enable "$SERVICE" >/dev/null 2>&1 || true
systemctl restart "$SERVICE"

# "active" right after a start says little: give it a few seconds to fail.
i=0
while [ $i -lt 5 ]; do
  sleep 1
  systemctl is-active --quiet "$SERVICE" || break
  i=$((i + 1))
done
if ! systemctl is-active --quiet "$SERVICE"; then
  journalctl -u "$SERVICE" -n 20 --no-pager 2>/dev/null || true
  fail "The server didn't stay running. Its last lines are above (journalctl -u $SERVICE)."
fi

HOST=$(hostname 2>/dev/null || echo this-machine)
cat <<EOF

$VERSION is running as the service "$SERVICE".
  Parent page : https://$HOST:$PORT/   (or this machine's IP address)
  Log         : journalctl -u $SERVICE -f
  Data        : /var/lib/kidsctrl  (back it up)
EOF
if [ "$UPDATE" = no ]; then
  cat <<EOF

Open the parent page now: the first visitor to a new server becomes its administrator.
If this machine has a firewall, allow TCP port $PORT (for example: ufw allow $PORT/tcp).
EOF
fi
