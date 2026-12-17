#!/bin/sh
# Generates the TEST-ONLY keys and certificates of the fiscal-cz conformance material.
# Run it only to replace the committed files, and then regenerate the vectors (node conformance/fiscal-cz/tools/generate-vectors.mjs).
# Every key made here is committed on purpose and protects nothing. None of it is, or is derived from, a real or shared certificate.
set -eu
cd "$(dirname "$0")"
umask 077
ca() { # name subject [issuer-name] [not_before] [not_after] [ca-flag]
  name=$1; subj=$2; issuer=${3:-}; nb=${4:-20260101000000Z}; na=${5:-20460101000000Z}; isca=${6:-yes}
  openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$name.key.pem" 2>/dev/null
  if [ "$isca" = yes ]; then ext="basicConstraints=critical,CA:TRUE
keyUsage=critical,keyCertSign,cRLSign"; else ext="basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature"; fi
  printf '%s\n' "$ext" > "$name.ext"
  if [ -z "$issuer" ]; then
    openssl req -new -x509 -key "$name.key.pem" -subj "$subj" -not_before "$nb" -not_after "$na" -extensions v3_ca -config /dev/stdin -out "$name.cert.pem" <<CFG
[req]
distinguished_name=dn
[dn]
[v3_ca]
basicConstraints=critical,CA:TRUE
keyUsage=critical,keyCertSign,cRLSign
CFG
  else
    openssl req -new -key "$name.key.pem" -subj "$subj" -out "$name.csr"
    openssl x509 -req -in "$name.csr" -CA "$issuer.cert.pem" -CAkey "$issuer.key.pem" -set_serial "0x$(openssl rand -hex 8)" -not_before "$nb" -not_after "$na" -extfile "$name.ext" -out "$name.cert.pem" 2>/dev/null
    rm "$name.csr"
  fi
  rm "$name.ext"
}
ca test-root     "/CN=EOLENT TEST ONLY Root CA (conformance, not real)"
ca test-rogue-root "/CN=EOLENT TEST ONLY Rogue Root CA (conformance, not real)"
ca test-intermediate "/CN=EOLENT TEST ONLY Intermediate CA (conformance, not real)" test-root 20260101000000Z 20400101000000Z yes
# Taxpayer certificates: valid 366 days, as the real ones are.
ca taxpayer "/CN=CZ99999990" test-root 20261201000000Z 20271202000000Z no
ca taxpayer-wrong-cn "/CN=CZ88888880" test-root 20261201000000Z 20271202000000Z no
ca taxpayer-expired "/CN=CZ99999990" test-root 20250101000000Z 20260102000000Z no
# Signers of acknowledgements.
ca authority-signer "/CN=EOLENT TEST ONLY Authority Signer" test-intermediate 20260101000000Z 20360101000000Z no
ca authority-signer-wrong-subject "/CN=EOLENT TEST ONLY Some Other Signer" test-intermediate 20260101000000Z 20360101000000Z no
ca authority-signer-rogue "/CN=EOLENT TEST ONLY Authority Signer" test-rogue-root 20260101000000Z 20360101000000Z no
ca authority-signer-expired "/CN=EOLENT TEST ONLY Authority Signer" test-intermediate 20250101000000Z 20260102000000Z no
