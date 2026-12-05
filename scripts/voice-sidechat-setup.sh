#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 1 ]]; then
    echo "Usage: bash scripts/voice-sidechat-setup.sh /path/to/new-sidechat-directory" >&2
    exit 2
fi

umask 077
mkdir -- "$1"
directory=$(cd -- "$1" && pwd)
scripts=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
runtime="$directory/runtime/pipecat/classifiers/sidechat"
model="$directory/model"
pipecat_revision=90dbf0dfacefcd9f5f7778402e4239bc5adcd538
weights_revision=06f691ec63b3a4b6a522116d555156ac81e2e31f
pipecat_source="https://raw.githubusercontent.com/pipecat-ai/pipecat/$pipecat_revision"
weights_source="https://huggingface.co/pipecat-ai/sidechat/resolve/$weights_revision"

mkdir -p -- "$runtime" "$model"
"${HARNESS_SIDECHAT_PYTHON:-python3.12}" -m venv "$directory/venv"
"$directory/venv/bin/python" -m pip install --disable-pip-version-check --only-binary=:all: --no-deps -r /dev/stdin <<'REQUIREMENTS'
anyio==4.16.0
certifi==2026.11.20
click==8.5.1
filelock==4.3.3
flatbuffers==25.12.19
fsspec==2026.9.0
h11==0.16.0
hf-xet==1.8.0
httpcore==1.0.9
httpx==0.29.0
huggingface-hub==1.33.0
idna==3.21
loguru==0.7.3
numpy==2.5.5
onnxruntime==1.31.1
packaging==26.4
protobuf==7.36.2
PyYAML==6.0.4
tokenizers==0.23.1
tqdm==4.70.1
typing-extensions==4.16.0
uvicorn==0.55.0
REQUIREMENTS
"$directory/venv/bin/python" -m pip check

download() {
    curl --fail --silent --show-error --location --retry 2 --connect-timeout 10 --max-time 180 \
        --output "$2" "$1"
}

# The service checks these local copies against independent SHA-256 pins on startup.
download "$pipecat_source/LICENSE" "$directory/runtime/LICENSE"
for file in conversation.py model.py; do
    download "$pipecat_source/src/pipecat/classifiers/sidechat/$file" "$runtime/$file"
done
download "$weights_source/README.md" "$model/README.md"
for file in config.json tokenizer.json context-int8.onnx line-int8.onnx; do
    download "$weights_source/agent-1x/$file" "$model/$file"
done

printf 'Run locally with PYTHONPATH=%q HF_HUB_OFFLINE=1 %q %q --model %q\n' \
    "$directory/runtime" "$directory/venv/bin/python" "$scripts/voice-sidechat-service.py" "$model"
