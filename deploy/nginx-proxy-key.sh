#!/bin/sh
# Renders the header NGINX adds to every proxied request (docs/architecture.md#trust-boundaries).
# Runs from the image's /docker-entrypoint.d before NGINX starts; a missing or invalid key stops
# the container. Both proxies use it; each holds only its own key.
#
# HARNESS_PROXY_KEY_VARIABLE  the environment variable holding the key (default HARNESS_PROXY_KEY)
# HARNESS_PROXY_KEY_HEADER    the header it becomes (default X-Harness-Proxy-Key)
# HARNESS_PROXY_KEY_OUTPUT    the rendered file (default /run/harness-proxy-key.conf)
#
# The optional argument replaces the output path (tests only).
set -eu
variable=${HARNESS_PROXY_KEY_VARIABLE:-HARNESS_PROXY_KEY}
header=${HARNESS_PROXY_KEY_HEADER:-X-Harness-Proxy-Key}
output=${1:-${HARNESS_PROXY_KEY_OUTPUT:-/run/harness-proxy-key.conf}}
case $variable in
  '' | [0-9]* | *[!A-Za-z0-9_]*)
    echo "$0: HARNESS_PROXY_KEY_VARIABLE must be an environment variable name." >&2
    exit 1 ;;
esac
case $header in
  '' | *[!A-Za-z0-9-]*)
    echo "$0: HARNESS_PROXY_KEY_HEADER must be a header name." >&2
    exit 1 ;;
esac
# The name is validated above, so this reads exactly one variable.
eval "key=\${$variable:-}"
case $key in
  '' | *[!A-Za-z0-9+/=_-]*)
    echo "$0: $variable must be 32-512 characters of A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'." >&2
    exit 1 ;;
esac
if [ "${#key}" -lt 32 ] || [ "${#key}" -gt 512 ]; then
  echo "$0: $variable must be 32-512 characters of A-Z, a-z, 0-9, '+', '/', '=', '_' or '-'." >&2
  exit 1
fi
umask 077
# The alphabet above admits no quote, '$', ';', backslash or whitespace, so the value is
# literal inside the quoted directive.
printf 'proxy_set_header %s "%s";\n' "$header" "$key" > "$output.new"
mv -f "$output.new" "$output"
