# OpenVPN

OpenVPN on the TV from an ordinary `.ovpn` file: Private Internet Access, any other provider, or a server of your own.

## Use

1. **Vetro Shards → Install from a file** (needs Developer mode), then switch the Shard on. The first start takes about 15 seconds.
2. Open the **OpenVPN** tab, load the `.ovpn` file, enter the VPN user name and password if it needs them, and **Save profile**.
3. Turn on **VPN on**. Vetro's own VPN Shard must be off: only one VPN can run at a time.

| Switch | Default | |
|---|---|---|
| Kill switch | on | once connected, nothing leaves outside the VPN if it drops. The home network, Vetro included, keeps working. Until the first connection after the TV starts, and when a start fails, the normal connection is used |
| Keep connected | on | connects again after a restart of the TV, a crash or a drop. A refused login is never retried |
| Use my home DNS | on | the TV keeps asking the DNS server it has, so AdGuard or Pi-hole keeps blocking. Off: port 53 goes to the VPN's DNS |
| Tell me on the TV | on | see below |

## The message on the TV

When the VPN has been gone for 10 seconds, a message appears in the top right corner over whatever is on, and **stays until
you press OK or Return** on the remote (or click it). While it is there it takes those two keys, and only those. If the VPN
comes back first, the message says so, and for how long it was off. If you had dismissed it, "connected again" shows for 12
seconds. With the picture off it waits until the picture is on. It moves a few pixels every minute, to be kind to an OLED panel.

A dead connection is noticed after about 30 seconds without any answer (PIA answers at least every 10).

## What works

UDP and TCP; AES-128/192/256 in GCM or CBC with SHA-1 to SHA-512; user name and password, client certificates (RSA, ECDSA);
`tls-auth`, `tls-crypt`, `tls-crypt-v2`; several `remote` lines; key renewal; compression framing without compression; full tunnel
or only the server's own network, as the server says. Checked on the server's certificate: the file's `<ca>` only,
`remote-cert-tls`, `verify-x509-name`, `peer-fingerprint`.

Not supported, and said so when you save the file: `dev tap`, `secret`, `fragment`, proxies, `scramble`, PKCS#12, keys with a
password, one-time codes, servers that really compress. IPv4 only: IPv6 to the internet is blocked while a full tunnel is on.
Scripts named in a file are never run.

## What it is

The VPN program is a small OpenVPN client written for this Shard in C#, not the official OpenVPN program: that is a native
program, which this TV's firmware refuses because Samsung did not sign it. It runs with the TV's own `/usr/bin/dotnet`, like
Vetro's launcher, and uses the TV's own TLS and encryption libraries. It is inside the bundle (`program.b64`, checked against
`program.sha256`): nothing is downloaded. The routing layout follows Vetro's VPN Shard by piecifra (MIT).

- **Files:** `/opt/vetro-openvpn` (root only): program, scripts, settings, profiles, logins, log. `/dev/shm/vetro-openvpn.d`: state,
  in memory. **Delete everything** in the tab removes profiles, logins and settings; removing the Shard leaves the folder.
- **Changes on the TV, all in memory:** interface `ovpntun`, `ip rule` 30900 to 30902, table 51940, iptables chains `VETRO_OVPN*`.
  Connections from the VPN to the TV are refused. Turning the VPN off removes all of it; so does `sh /opt/vetro-openvpn/net.sh down`.
- **Network:** the servers in the file, and `https://1.1.1.1/cdn-cgi/trace` for the public address shown in the tab.
