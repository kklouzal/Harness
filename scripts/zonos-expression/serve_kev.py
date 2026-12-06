#!/usr/bin/env python3
"""Serve the tested Kev 0.8B release as its native CUDA System One API on loopback."""

import argparse
import hashlib
from importlib.metadata import version
import os
from pathlib import Path
import subprocess
import sys

RUNTIME_REVISION = '0588f85f17efe63b02b759afce26e2a40e5fad52'
BASE_REVISION = 'dc7cdfe2ee4154fa7e30f5b51ca41bfa40174e68'
ADAPTER_FILES = {
    'adapter_config.json': '748acb2cda88454cb1ba69d745ba336f3fcb5486eac349e90960c8b8d8d3e854',
    'adapter_model.safetensors': '9b908623acb162118575f4e7a94524f9c139c335be4bfb74d6cfceca01e1885a',
    'head.pt': 'f400bd12802b2b105ae45d6b03774a158a3db4fccff42413734ddca2e5c920b6',
    'tokenizer.json': '06b9509352d2af50381ab2247e083b80d32d5c0aba91c272ca9ff729b6a0e523',
    'tokenizer_config.json': '8671bed7c852ce9e661be94f179a7b4ffd091c2a65aea0363e5501c20318ee45',
    'training_config.json': '3ec3d92146248265652d4387f8eb65ee8defaed4dd9173b049e7b5193045ece6',
}
BASE_FILES = {
    'config.json': 'b90b86f35c8e6925ef74ee04d0e758f0a845c83a42089ad82bbaa948de9b4204',
    'model.safetensors-00001-of-00001.safetensors': 'c2b1e5a17d9c1e27685d92ed9b382911ebb99955ecd89052d1721241adfbab6c',
    'model.safetensors.index.json': 'ce9a885efdf27d3664fdef5d512ad365216f1074051ef840c7cd8e5431495d0a',
    'tokenizer.json': 'fe000e3ed39ed12b8d2481d527d44f93c65d37e87645d2dcc80d1bf9d50d2927',
    'tokenizer_config.json': 'e611fbccc7c29ef3b1cafb1cb7ea548d189968632901d678fd62be68c47885de',
}
PINNED_PACKAGES = {
    'torch': '2.8.0+cu128',
    'transformers': '5.20.2',
    'fla-core': '0.5.2',
    'flash-linear-attention': '0.5.2',
    'triton': '3.7.1',
    'huggingface-hub': '2.3.0',
    'tokenizers': '0.23.3',
    'peft': '0.21.0',
    'accelerate': '1.15.0',
    'fastapi': '0.162.0',
    'uvicorn': '0.54.0',
}


def verify_files(directory, fingerprints):
    for name, expected in fingerprints.items():
        with (directory / name).open('rb') as asset:
            actual = hashlib.file_digest(asset, 'sha256').hexdigest()
        if actual != expected:
            raise SystemExit(f'{directory / name} does not match the pinned release SHA-256')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--checkout', required=True, type=Path, help='pinned native Kev source checkout')
    parser.add_argument('--adapter', required=True, type=Path, help='pinned Kev 0.8B adapter directory')
    parser.add_argument('--hub-cache', required=True, type=Path, help='Hugging Face cache containing the pinned Qwen base')
    parser.add_argument('--triton-cache', required=True, type=Path, help='writable local kernel cache')
    parser.add_argument('--port', required=True, type=int)
    parser.add_argument('--verify-only', action='store_true', help='check dependencies and weights without starting CUDA')
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error('port must be in [1,65535]')
    checkout = args.checkout.resolve(strict=True)
    adapter = args.adapter.resolve(strict=True)
    cache = args.hub_cache.resolve(strict=True)
    git = ['git', '-C', str(checkout)]
    revision = subprocess.check_output([*git, 'rev-parse', 'HEAD'], text=True).strip()
    if revision != RUNTIME_REVISION or subprocess.run([*git, 'status', '--porcelain', '--', 'kev'],
                                                        check=True, capture_output=True).stdout:
        raise SystemExit('use the clean pinned Kev runtime checkout')
    for package, expected in PINNED_PACKAGES.items():
        actual = version(package)
        if actual != expected:
            raise SystemExit(f'{package} must be {expected} for the tested runtime, found {actual}')
    base = cache / 'models--Qwen--Qwen3.5-0.8B-Base' / 'snapshots' / BASE_REVISION
    verify_files(adapter, ADAPTER_FILES)
    verify_files(base, BASE_FILES)
    if args.verify_only:
        return
    triton_cache = args.triton_cache.resolve()
    triton_cache.mkdir(parents=True, exist_ok=True)
    inherited_python_path = os.environ.get('PYTHONPATH')
    # The pinned runtime reads model, calibration and input policy from KEV_* overrides.
    # Keep the operator's authentication setting while reproducing the tested model settings.
    inherited = {key: value for key, value in os.environ.items() if not key.startswith('KEV_') or key == 'KEV_API_KEY'}
    env = dict(inherited, PYTHONPATH=os.pathsep.join(filter(None, (str(checkout), inherited_python_path))),
               HF_HUB_CACHE=str(cache), HF_HUB_OFFLINE='1', TRANSFORMERS_OFFLINE='1', HF_HUB_DISABLE_TELEMETRY='1',
               OMP_NUM_THREADS='2', MKL_NUM_THREADS='2', TOKENIZERS_PARALLELISM='false', TRITON_CACHE_DIR=str(triton_cache),
               KEV_FUSED='1', KEV_CUDA_GRAPHS='0', KEV_PREFIX_CACHE='0')
    command = [sys.executable, '-P', '-u', '-m', 'kev.serve', '--run', str(adapter), '--fallback', str(adapter),
               '--host', '127.0.0.1', '--port', str(args.port), '--device', 'cuda']
    os.execve(sys.executable, command, env)


if __name__ == '__main__':
    main()
