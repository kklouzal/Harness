#!/bin/sh
# Keeps NGINX's TLS files current from the kubelet-refreshed Secret and trust bundle
# (docs/companion.md#certificate-pickup). Runs from the image's /docker-entrypoint.d: renders the
# listener's configuration once before NGINX starts, then checks every HARNESS_TLS_WATCH_SECONDS
# and reloads on a change. A reload leaves established WebSockets on old workers, so no worker
# shutdown timeout is set anywhere: one would drop sockets and cancel device jobs.
#
# Before a certificate exists the TLS port rejects handshakes and the Pod stays healthy. A bad
# bundle or certificate never takes the replica down: nginx -t fails, the previous files return,
# the old configuration keeps serving, and this logs the failure. Readiness does not depend on it.
#
# HARNESS_TLS_SOURCE_DIR   tls.crt and tls.key from the leaf's Secret
# HARNESS_TLS_BUNDLE_DIR   cross-certificates.pem and client-roots.pem from harness-trust-bundle
# HARNESS_TLS_OUTPUT_DIR   memory-backed directory NGINX reads
# HARNESS_TLS_CLIENT_AUTH  1 requests optional client certificates, which needs client-roots.pem
# HARNESS_NGINX_CONF       the main configuration this NGINX runs with
set -u
source_dir=${HARNESS_TLS_SOURCE_DIR:-/var/run/harness-tls-source}
bundle_dir=${HARNESS_TLS_BUNDLE_DIR:-/var/run/harness-trust-bundle}
output_dir=${HARNESS_TLS_OUTPUT_DIR:-/run/harness-tls}
client_auth=${HARNESS_TLS_CLIENT_AUTH:-0}
nginx_conf=${HARNESS_NGINX_CONF:-/etc/nginx/nginx.conf}
interval=${HARNESS_TLS_WATCH_SECONDS:-60}
nginx_command=${HARNESS_NGINX_COMMAND:-nginx}
active="$output_dir/tls-active.conf"
next="$output_dir/.next"
previous="$output_dir/.previous"
files='tls-active.conf server-chain.pem server.key client-roots.pem'

log() { printf '%s\n' "harness-tls-watcher: $*" >&2; }

check_config() {
  output=$("$nginx_command" -c "$nginx_conf" -t 2>&1)
  status=$?
  if [ "$status" -ne 0 ]; then log "$output"; fi
  return "$status"
}

input_digest() {
  for file in "$source_dir/tls.crt" "$source_dir/tls.key" "$bundle_dir/cross-certificates.pem" "$bundle_dir/client-roots.pem"; do
    printf '%s\n' "$file"
    if [ -r "$file" ]; then cat "$file"; fi
  done | sha256sum | cut -d' ' -f1
}

have_certificate() {
  [ -s "$source_dir/tls.crt" ] && [ -s "$source_dir/tls.key" ] || return 1
  if [ "$client_auth" = 1 ]; then [ -s "$bundle_dir/client-roots.pem" ] || return 1; fi
  return 0
}

reset_next() {
  rm -rf "${next:?}"
  mkdir -p "$next"
}

write_reject() {
  reset_next
  printf 'ssl_reject_handshake on;\n' > "$next/tls-active.conf"
}

write_certificates() {
  reset_next
  cat "$source_dir/tls.crt" > "$next/server-chain.pem" || return 1
  # The leaf, then any cross-certificates, so a client trusting only the old root can build a path.
  if [ -s "$bundle_dir/cross-certificates.pem" ]; then
    # Certificates must start on their own line whatever the previous file ended with.
    printf '\n' >> "$next/server-chain.pem"
    cat "$bundle_dir/cross-certificates.pem" >> "$next/server-chain.pem" || return 1
  fi
  (umask 077; cat "$source_dir/tls.key" > "$next/server.key") || return 1
  {
    printf 'ssl_certificate %s/server-chain.pem;\n' "$output_dir"
    printf 'ssl_certificate_key %s/server.key;\n' "$output_dir"
    if [ "$client_auth" = 1 ]; then
      cat "$bundle_dir/client-roots.pem" > "$next/client-roots.pem" || return 1
      printf 'ssl_client_certificate %s/client-roots.pem;\n' "$output_dir"
      printf 'ssl_verify_client optional;\n'
      printf 'ssl_verify_depth 2;\n'
    fi
  } > "$next/tls-active.conf"
}

# Moves the staged files into place, tests them, and restores the previous files on failure.
swap_in() {
  rm -rf "${previous:?}"
  mkdir -p "$previous"
  for file in $files; do
    if [ -e "$output_dir/$file" ]; then mv -f "$output_dir/$file" "$previous/$file"; fi
    if [ -e "$next/$file" ]; then mv -f "$next/$file" "$output_dir/$file"; fi
  done
  if check_config; then return 0; fi
  for file in $files; do
    rm -f "${output_dir:?}/${file:?}"
    if [ -e "$previous/$file" ]; then mv -f "$previous/$file" "$output_dir/$file"; fi
  done
  return 1
}

render() {
  if have_certificate; then
    write_certificates || { log "could not read the certificate inputs"; return 1; }
  else
    write_reject
  fi
  swap_in
}

reload() {
  output=$("$nginx_command" -c "$nginx_conf" -s reload 2>&1)
  status=$?
  if [ "$status" -ne 0 ]; then log "reload failed: $output"; fi
  return "$status"
}

mkdir -p "$output_dir"
digest=$(input_digest)
if ! render; then
  # Come up rejecting handshakes rather than not at all, and check again: while a machine starts, nginx -t
  # often fails because cluster DNS does not know the upstream yet, with a good certificate.
  log "the configuration did not pass; rejecting TLS handshakes until the next check"
  digest=
  write_reject
  for file in $files; do rm -f "${output_dir:?}/${file:?}"; done
  mv -f "$next/tls-active.conf" "$active"
fi

(
  while :; do
    sleep "$interval"
    current=$(input_digest)
    if [ "$current" = "$digest" ]; then continue; fi
    if render; then
      if reload; then
        digest=$current
        log "loaded changed certificate inputs"
      fi
    else
      # The inputs need not be at fault (cluster DNS may be away), so they are tried again at every check.
      log "changed certificate inputs failed nginx -t; the previous configuration keeps serving until the next check"
    fi
  done
) < /dev/null &
