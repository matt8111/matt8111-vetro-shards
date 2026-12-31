#!/bin/sh
# Routes, DNS and firewall for the OpenVPN Shard, all in memory: nothing here survives a restart of the TV.
#   net.sh up     IF ADDR PEER MTU FULL ROUTES DNS KS SERVERS in the environment; safe to repeat
#   net.sh down   removes all of it, also what a crashed run left
#   net.sh ok     exit 0 while the rules are in place
#   net.sh dnsoff the TV's own DNS server again, everything else unchanged
# The layout is wg-quick's, as in Vetro's VPN Shard: the tunnel's routes are in a table of their own, and a rule before it
# lets every specific route of the main table win, so the home network, and Vetro with it, always stays reachable.
PATH=/usr/local/sbin:/usr/sbin:/sbin:${PATH:-/usr/local/bin:/usr/bin:/bin}; export PATH
IF=${IF:-ovpntun}; T=51940; P=30900; C=VETRO_OVPN; N=VETRO_OVPN_DNS; S=VETRO_OVPN_SRC; I=VETRO_OVPN_IN

rules_off() {
  n=0; while ip rule del pref $P 2>/dev/null; do n=$((n+1)); [ $n -gt 40 ] && break; done
  ip rule del pref $((P+1)) 2>/dev/null; ip rule del pref $((P+1)) 2>/dev/null
  ip rule del pref $((P+2)) 2>/dev/null; ip rule del pref $((P+2)) 2>/dev/null
  ip route flush table $T 2>/dev/null
}
# chain CMD TABLE HOOK NAME: takes a chain out of its hook and deletes it
chain_off() { while $1 -t $2 -D $3 -j $4 2>/dev/null; do :; done; $1 -t $2 -F $4 2>/dev/null; $1 -t $2 -X $4 2>/dev/null; }

down() {
  rules_off
  chain_off iptables filter OUTPUT $C; chain_off ip6tables filter OUTPUT $C; chain_off iptables filter INPUT $I
  chain_off iptables nat OUTPUT $N; chain_off iptables nat POSTROUTING $S
  ip link del $IF 2>/dev/null
  ip route flush cache 2>/dev/null
  return 0
}

# block CMD CHAIN ARGS: refuse at once, or drop when the TV's kernel cannot
block() { b=$1; shift; $b -A "$@" -j REJECT 2>/dev/null || $b -A "$@" -j DROP; }

up() {
  set -e
  ip link show $IF >/dev/null
  ip addr flush dev $IF 2>/dev/null || true
  if [ -n "$PEER" ]; then ip addr add "${ADDR%/*}" peer "$PEER" dev $IF; else ip addr add "$ADDR" dev $IF; fi
  ip link set $IF up mtu "$MTU"
  ip link set $IF txqueuelen 1000 2>/dev/null || true
  set +e; rules_off; set -e
  if [ "$FULL" = 1 ]; then ip route add default dev $IF table $T
  else for r in $ROUTES; do ip route add "$r" dev $IF table $T || echo "route $r not added"; done; fi
  # The VPN's own packets go outside the tunnel.
  for s in $SERVERS; do ip rule add to "${s%%:*}/32" table main pref $P; done
  ip rule add table main suppress_prefixlength 0 pref $((P+1))
  ip rule add table $T pref $((P+2))
  set +e

  # Kill switch: nothing leaves outside the tunnel except to the home network and the VPN's servers.
  if [ "$KS" = 1 ]; then
    iptables -N $C 2>/dev/null || iptables -F $C
    iptables -A $C -o lo -j RETURN
    iptables -A $C -o $IF -j RETURN
    for s in $SERVERS; do ip=${s%%:*}; r=${s#*:}; iptables -A $C -p "${r#*:}" -d "$ip" --dport "${r%:*}" -j RETURN; done
    for n in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 169.254.0.0/16 224.0.0.0/4 255.255.255.255/32; do iptables -A $C -d $n -j RETURN; done
    block iptables $C
    iptables -C OUTPUT -j $C 2>/dev/null || iptables -I OUTPUT 1 -j $C || { echo "the kill switch could not be set"; return 1; }
  else chain_off iptables filter OUTPUT $C; fi

  # The tunnel is IPv4 only: IPv6 to the internet is blocked so that nothing goes around it.
  if [ "$FULL" = 1 ]; then
    ip6tables -N $C 2>/dev/null || ip6tables -F $C 2>/dev/null
    ip6tables -A $C -o lo -j RETURN 2>/dev/null; ip6tables -A $C -d fe80::/10 -j RETURN 2>/dev/null; ip6tables -A $C -d ff00::/8 -j RETURN 2>/dev/null; ip6tables -A $C -d fc00::/7 -j RETURN 2>/dev/null
    block ip6tables $C 2>/dev/null
    ip6tables -C OUTPUT -j $C 2>/dev/null || ip6tables -I OUTPUT 1 -j $C 2>/dev/null || { [ -e /proc/net/if_inet6 ] && echo "IPv6 could not be blocked"; }
  fi

  # Others on the VPN cannot open connections to the TV (Vetro's dashboard runs commands as root).
  iptables -N $I 2>/dev/null || iptables -F $I
  if iptables -A $I -i $IF -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN 2>/dev/null || iptables -A $I -i $IF -m state --state ESTABLISHED,RELATED -j RETURN 2>/dev/null; then iptables -A $I -i $IF -j DROP
  else iptables -A $I -i $IF -p tcp --syn -j DROP; fi
  iptables -C INPUT -j $I 2>/dev/null || iptables -I INPUT 1 -j $I || echo "incoming connections from the VPN could not be blocked"

  # DNS goes to the VPN's server, whatever server the TV or an app asks for.
  if [ -n "$DNS" ]; then
    iptables -t nat -N $N 2>/dev/null || iptables -t nat -F $N
    iptables -t nat -A $N -o lo -j RETURN
    for s in $SERVERS; do ip=${s%%:*}; r=${s#*:}; iptables -t nat -A $N -p "${r#*:}" -d "$ip" --dport "${r%:*}" -j RETURN; done
    for p in udp tcp; do iptables -t nat -A $N -p $p --dport 53 -j DNAT --to-destination "$DNS:53"; done
    iptables -t nat -C OUTPUT -j $N 2>/dev/null || iptables -t nat -I OUTPUT 1 -j $N || echo "DNS could not be sent through the VPN"
  else chain_off iptables nat OUTPUT $N; fi
  # A redirected question still carries the TV's home address, which the VPN's server would ignore.
  iptables -t nat -N $S 2>/dev/null || iptables -t nat -F $S
  iptables -t nat -A $S -o $IF ! -s "${ADDR%/*}" -j SNAT --to-source "${ADDR%/*}" 2>/dev/null || iptables -t nat -A $S -o $IF -j MASQUERADE 2>/dev/null
  iptables -t nat -C POSTROUTING -j $S 2>/dev/null || iptables -t nat -I POSTROUTING 1 -j $S
  ip route flush cache 2>/dev/null
  return 0
}

ok() { r=$(ip rule 2>/dev/null); case "$r" in *"$((P+2)):"*) ip link show $IF >/dev/null 2>&1 ;; *) return 1 ;; esac; }

case "$1" in up) up ;; down) down ;; ok) ok ;; dnsoff) chain_off iptables nat OUTPUT $N ;; *) echo "net.sh up | down | ok | dnsoff"; exit 2 ;; esac
