#!/bin/sh
# Installs or updates the KidsCtrl Code Lab server on this machine: sudo sh install.sh
# Debian 12 or later (also Ubuntu 24.04 or later), x86-64 or arm64. No KVM needed: gVisor runs on its systrap platform.
# Run it again after you change this folder: it keeps the token, the settings and the installed packages, and gets
# the newest gVisor.
set -eu
cd "$(dirname "$0")"
[ "$(id -u)" = 0 ] || { echo "Run this as root: sudo sh install.sh"; exit 1; }
[ -f /sys/fs/cgroup/cgroup.controllers ] || { echo "This machine has no cgroup v2, which the sandboxes' limits need."; exit 1; }

APP=/opt/kidsctrl-codelab
DATA=/var/lib/kidsctrl-codelab
ENV=/etc/kidsctrl-codelab.env

echo "== Packages"
apt-get update -q
DEBIAN_FRONTEND=noninteractive apt-get install -y -q curl ca-certificates gnupg python3 iproute2 iptables \
  debootstrap debian-archive-keyring

echo "== gVisor (runsc, from gVisor's apt repository)"
curl -fsSL https://gvisor.dev/archive.key | gpg --dearmor --yes -o /usr/share/keyrings/gvisor-archive-keyring.gpg
echo "deb [arch=$(dpkg --print-architecture) signed-by=/usr/share/keyrings/gvisor-archive-keyring.gpg] https://storage.googleapis.com/gvisor/releases release main" \
  > /etc/apt/sources.list.d/gvisor.list
apt-get update -q
DEBIAN_FRONTEND=noninteractive apt-get install -y -q runsc
runsc --version | head -1

echo "== The service's files"
install -d -m 755 "$APP"
install -m 644 codelab.py kc-run.py test.py "$APP"/
install -m 755 host-setup.sh "$APP"/
install -d -m 750 "$DATA"
install -d -m 755 "$DATA/packages"

echo "== The sandboxes' root file system (Debian 13 with Python 3.13)"
tree=$DATA/rootfs
if [ ! -x "$tree/usr/bin/python3" ]; then
  rm -rf "$tree"
  debootstrap --variant=minbase --include=python3,python3-pip,ca-certificates \
    --keyring=/usr/share/keyrings/debian-archive-keyring.gpg trixie "$tree" http://deb.debian.org/debian
  rm -rf "$tree"/var/cache/apt/archives/*.deb "$tree"/var/lib/apt/lists/*
fi
# pip installs only with --target into /packages, which Debian's lock on the system's Python would refuse.
rm -f "$tree"/usr/lib/python3*/EXTERNALLY-MANAGED
rm -f "$tree/etc/resolv.conf"
printf 'nameserver 1.1.1.1\nnameserver 8.8.8.8\n' > "$tree/etc/resolv.conf"
install -d "$tree/kc" "$tree/packages" "$tree/tmp"
install -m 644 kc-run.py "$tree/kc/kc-run.py"

if [ ! -f "$ENV" ]; then
  echo "== Settings ($ENV)"
  # Programs at once: what the memory holds next to the system, at least 1.
  mem=$(awk '/MemTotal/ { print int($2 / 1024) }' /proc/meminfo)
  runs=$(( (mem - 300) / 300 ))
  [ "$runs" -ge 1 ] || runs=1
  umask 077
  cat > "$ENV" <<EOF
# The KidsCtrl server's --code-lab URL holds this token: http://kidsctrl:<token>@<this machine>:8000
CODELAB_TOKEN=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
# The address to listen on. 127.0.0.1 suits a tunnel that ends on this machine (SSH, cloudflared). For WireGuard or
# Tailscale, use this machine's address on the tunnel, for example 100.101.102.103:8000. Never a public address:
# the token and the programs cross the tunnel as plain HTTP.
CODELAB_LISTEN=127.0.0.1:8000
# Programs at once, and the memory of each one's sandbox in MB.
CODELAB_MAX_RUNS=$runs
CODELAB_MEMORY_MB=256
EOF
  umask 022
fi

echo "== The service"
install -m 644 kidsctrl-codelab.service /etc/systemd/system/
systemctl daemon-reload
systemctl enable -q kidsctrl-codelab
systemctl restart kidsctrl-codelab
sleep 2
if ! systemctl is-active -q kidsctrl-codelab; then
  journalctl -u kidsctrl-codelab -n 30 --no-pager
  exit 1
fi

echo "== Checks with real sandboxes"
python3 "$APP/test.py" --live

. "$ENV"
echo
echo "The Code Lab server listens on $CODELAB_LISTEN. On the KidsCtrl server, set:"
echo "  KIDSCTRL_CODE_LAB=http://kidsctrl:$CODELAB_TOKEN@<this machine's address on the tunnel>:${CODELAB_LISTEN##*:}"
