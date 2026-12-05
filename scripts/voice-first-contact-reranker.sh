#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 && $# != 3 ]]; then
    echo "Usage: bash scripts/voice-first-contact-reranker.sh /path/to/llama-server /path/to/Q8_0.gguf [port]" >&2
    exit 2
fi

server=$1
model=$2
port=${3:-8767}
revision=22c9979ce4fbcdc5acdc310c6641c32797eff1aa980b8f7a2db8a8ea23429a48

if [[ ! $port =~ ^[1-9][0-9]{0,4}$ ]] || (( port > 65535 )); then
    echo "The reranker port must be in the range 1 to 65535" >&2
    exit 2
fi
if [[ ! -x $server || ! -r $model ]]; then
    echo "The reranker requires an executable llama-server and readable pinned model" >&2
    exit 1
fi
version=$("$server" --version 2>&1)
if [[ $version != *"(build 11541, commit f2918cabb)"* ]]; then
    echo "The reranker requires llama.cpp b11541 (f2918cabb)" >&2
    exit 1
fi
read -r digest _ <<< "$(sha256sum < "$model")"
if [[ $digest != "$revision" ]]; then
    echo "The reranker model does not match the pinned Q8_0 digest" >&2
    exit 1
fi

# Use one slot to preserve the evaluated singleton computation and avoid co-batching.
# Run as a regular service user with a trusted local executable and immutable model file.
exec "$server" --model "$model" --alias "$revision" --offline --reranking \
    --host 127.0.0.1 --port "$port" --no-ui --log-disable --timeout 6 \
    --ctx-size 8192 --kv-unified --parallel 1 --batch-size 1024 --ubatch-size 1024 \
    --n-gpu-layers 99 --flash-attn auto
