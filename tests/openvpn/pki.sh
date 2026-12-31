#!/bin/sh
# Test certificates: an authority like PIA's (RSA, SHA-512), a server, RSA and EC clients, and an impostor with the same name.
set -e; mkdir -p "$1"; cd "$1"
ca() { openssl req -x509 -newkey rsa:2048 -nodes -sha512 -keyout $1.key -out $1.crt -days 3650 -subj "/C=US/ST=CA/O=Test Internet Access/CN=Test CA" 2>/dev/null; }
leaf() { # name ca keyargs eku cn
  openssl req -new -newkey $3 -nodes -keyout $1.key -out $1.csr -subj "/C=US/ST=CA/O=Test Internet Access/CN=$5" 2>/dev/null
  printf 'basicConstraints=CA:FALSE\nkeyUsage=digitalSignature,keyEncipherment\nextendedKeyUsage=%s\nauthorityKeyIdentifier=keyid\n' $4 > $1.ext
  openssl x509 -req -in $1.csr -CA $2.crt -CAkey $2.key -CAcreateserial -out $1.crt -days 800 -sha512 -extfile $1.ext 2>/dev/null; }
ca ca; ca evil
leaf server ca rsa:2048 serverAuth milano401
leaf fakeserver evil rsa:2048 serverAuth milano401
leaf wrongkind ca rsa:2048 clientAuth milano401
leaf client ca rsa:2048 clientAuth tv
openssl ecparam -name prime256v1 -out ec.pem; leaf ecclient ca ec:ec.pem clientAuth tv-ec
openvpn --genkey tls-auth ta.key; openvpn --genkey tls-crypt-v2-server v2s.key; openvpn --tls-crypt-v2 v2s.key --genkey tls-crypt-v2-client v2c.key
openssl dhparam -dsaparam -out dh.pem 2048 2>/dev/null
