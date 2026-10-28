#!/bin/sh
# Renders the header NGINX adds to every proxied /api request (deploy/nginx.conf), from
# HARNESS_PROXY_KEY: the server's ApiAccess:ProxyKey (docs/architecture.md#trust-boundaries).
# Runs from the image's /docker-entrypoint.d before NGINX starts; a missing or invalid key
# stops the container. The optional argument replaces the output path (tests only).
set -eu
output=${1:-/run/harness-proxy-key.conf}
key=${HARNESS_PROXY_KEY:-}
case $key in
  '' | *[!A-Za-z0-9+/=_-]*)
    echo "$0: HARNESS_PROXY_KEY must be 32-512 characters of A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'." >&2
    exit 1 ;;
esac
if [ "${#key}" -lt 32 ] || [ "${#key}" -gt 512 ]; then
  echo "$0: HARNESS_PROXY_KEY must be 32-512 characters of A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'." >&2
  exit 1
fi
umask 077
# The alphabet above admits no quote, '$', ';', backslash or whitespace, so the value is
# literal inside the quoted directive.
printf 'proxy_set_header X-Harness-Proxy-Key "%s";\n' "$key" > "$output.new"
mv -f "$output.new" "$output"
