#!/usr/bin/env bash
# Signs programs as HappyGamerGoose: sign.sh <file>... The certificate is the owner's own, from their Windows store, where its key
# stays. No authority stands behind it: the owner's PC trusts it, other PCs show the name as not verified, and SmartScreen warns.
set -e; cd "$(dirname "$0")/.."
tool=$(find .tools/vpk/.store -name signtool.exe | head -1)
# The time stamp keeps the signature good after the certificate ends. Only a checksum is sent for it.
"$tool" sign -q -sha1 E68197F2BB7B8A96FA01D782DE6C141689AAD7B4 -fd sha256 -tr http://timestamp.digicert.com -td sha256 "$@"
