#!/bin/sh
# What the Code Lab's sandboxes need from this machine. systemd runs it before each start of kidsctrl-codelab.service.
# - The cgroup /kidsctrl-codelab, with the controllers that limit each sandbox's memory, processor and processes.
# - The firewall of the install sandboxes (mode install: pip gets packages from PyPI). codelab.py makes a network
#   namespace with a veth pair (kcveth0 on this side, 172.16.0.1/30) for each install. These rules give it NAT to the
#   internet, but no private or local address, and no way in to this machine. The other sandboxes have no network.
set -eu
echo "+cpu +memory +pids" > /sys/fs/cgroup/cgroup.subtree_control
mkdir -p /sys/fs/cgroup/kidsctrl-codelab
echo "+cpu +memory +pids" > /sys/fs/cgroup/kidsctrl-codelab/cgroup.subtree_control

VETH=kcveth0
sysctl -qw net.ipv4.ip_forward=1
iptables -t nat -C POSTROUTING -s 172.16.0.2 -j MASQUERADE 2>/dev/null ||
  iptables -t nat -A POSTROUTING -s 172.16.0.2 -j MASQUERADE
iptables -N KC-LAB 2>/dev/null || iptables -F KC-LAB
iptables -A KC-LAB -o "$VETH" -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
iptables -A KC-LAB -o "$VETH" -j DROP
# The tunnel to KidsCtrl, the provider's network and its metadata service are all in these ranges.
for net in 0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 192.168.0.0/16 224.0.0.0/3; do
  iptables -A KC-LAB -i "$VETH" -d "$net" -j DROP
done
iptables -A KC-LAB -i "$VETH" -j ACCEPT
iptables -C FORWARD -j KC-LAB 2>/dev/null || iptables -I FORWARD -j KC-LAB
iptables -C INPUT -i "$VETH" -j DROP 2>/dev/null || iptables -I INPUT -i "$VETH" -j DROP
