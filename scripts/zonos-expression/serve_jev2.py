#!/usr/bin/env python3
"""Serve the pinned Jev-Style 2B-v4 release with its native API on CUDA loopback."""

import argparse
import hashlib
from importlib.metadata import PackageNotFoundError, version
import json
import logging
import math
import os
from pathlib import Path
import sys
import time

REVISION = "c9504148dae7f7a43d67a5782f12a015a4b4022c"
MODEL = "jev-style-2b-decision-v4"
MANIFEST_SHA256 = "67b06d6328029ee5b9850fdf18c6d7d24b12720714bd5234010c8f6fd485bb38"
MANIFEST_BYTES = 6675
QUESTIONS = Path(__file__).resolve().parents[2] / "src/Harness.Server/VoiceExpressionJev2Questions.json"
QUESTIONS_SHA256 = "fc0fcdd3d65f11eba608e19a1c56e46609a039b60b5fb8bdeed9e26a0c2b76d8"
QUESTIONS_BYTES = 10246
PINNED_PACKAGES = {
    "jev-style": "0.6.3",
    "torch": "2.14.1+cu130",
    "torchvision": "0.29.1+cu130",
    "transformers": "5.17.0",
    "tokenizers": "0.23.3",
    "triton": "3.8.0",
    "fastapi": "0.162.0",
    "uvicorn": "0.54.0",
}
FLA_PACKAGES = {"flash-linear-attention": "0.6.0", "fla-core": "0.6.0", "einops": "0.8.2"}


def installed(package):
    try:
        return version(package)
    except PackageNotFoundError:
        return None


def verify_environment():
    with_fla = any(installed(package) is not None for package in ("flash-linear-attention", "fla-core"))
    expected = PINNED_PACKAGES | (FLA_PACKAGES if with_fla else {})
    for package, required in expected.items():
        found = installed(package)
        if found != required:
            raise SystemExit(f"{package} must be {required} for the tested Jev2 runtime, found {found or 'missing'}")
    return with_fla


def verify_checkpoint(directory):
    with (directory / "manifest.json").open("rb") as manifest:
        contents = manifest.read(MANIFEST_BYTES + 1)
    if len(contents) != MANIFEST_BYTES or hashlib.sha256(contents).hexdigest() != MANIFEST_SHA256:
        raise SystemExit(f"Jev2 checkpoint manifest does not match release {REVISION}")
    for name, artifact in json.loads(contents)["files"].items():
        # Match the publisher's integrity scope for runnable artifacts.
        if name in {"README.md", "eval_results.json"} or name.startswith(("assets/", "figures/", "validation/")):
            continue
        with (directory / name).open("rb") as file:
            if hashlib.file_digest(file, "sha256").hexdigest() != artifact["sha256"]:
                raise SystemExit(f"Jev2 checkpoint file {name} does not match release {REVISION}")


def load_warmup_questions():
    with QUESTIONS.open("rb") as artifact:
        contents = artifact.read(QUESTIONS_BYTES + 1)
    if len(contents) != QUESTIONS_BYTES or hashlib.sha256(contents).hexdigest() != QUESTIONS_SHA256:
        raise SystemExit("Warmup questions do not match the pinned Harness Jev2 selector.")
    return json.loads(contents)


def serve(model_dir, port, questions):
    from jev_style.server import build_app
    import uvicorn

    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(name)s: %(message)s")
    app = build_app("torch", release="2b-v4", model_dir=str(model_dir), device="cuda", dtype="bfloat16", cuda_graphs=False)
    adapter = app.state.adapter
    try:
        if adapter.model_id != MODEL or adapter.backend != "torch-cuda":
            raise RuntimeError("Jev2 did not load the pinned model on the CUDA backend.")
        start = time.monotonic()
        # Use the released request path and the same model worker before listening.
        response = adapter.systemone({
            "model": MODEL,
            "state": {
                "speech": "Please put the schedule on the front table.",
                "message_being_answered": "Nova, Where should I leave the printed schedule?",
            },
            "questions": questions,
        })
        answers = response.get("answers")
        if (response.get("model") != MODEL or not isinstance(answers, dict) or answers.keys() != questions.keys()
                or any(not isinstance(answer, dict) or answer.get("type") != "score"
                       or type(value := answer.get("score")) not in (int, float)
                       or not math.isfinite(value) or not 0 <= value <= 4 for answer in answers.values())):
            raise RuntimeError("Jev2 warmup did not return the pinned decision score shape.")
        print(f"Jev2 warmup finished in {time.monotonic() - start:.2f}s. Starting listener on 127.0.0.1:{port}.", flush=True)
        uvicorn.run(app, host="127.0.0.1", port=port, workers=1, log_level="warning")
    finally:
        adapter.worker.shutdown()


def main():
    # Check packages in the same interpreter scope used by the native server.
    if not sys.flags.isolated:
        os.execv(sys.executable, [sys.executable, "-I", __file__, *sys.argv[1:]])
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model-dir", required=True, type=Path, help="local copy of the pinned Jev2 checkpoint")
    parser.add_argument("--triton-cache", required=True, type=Path, help="writable local kernel cache")
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--verify-only", action="store_true", help="check the artifacts and packages without CUDA")
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error("port must be in [1,65535]")

    model_dir = args.model_dir.resolve(strict=True)
    with_fla = verify_environment()
    verify_checkpoint(model_dir)
    questions = load_warmup_questions()
    if args.verify_only:
        packages = "pinned FLA 0.6.0 packages installed" if with_fla else "FLA packages absent"
        print(f"Verified Jev2 {REVISION} runtime files and package versions ({packages}).")
        return

    cache = args.triton_cache.resolve()
    cache.mkdir(parents=True, exist_ok=True)
    os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", HF_HUB_DISABLE_TELEMETRY="1",
                      OMP_NUM_THREADS="2", MKL_NUM_THREADS="2", TOKENIZERS_PARALLELISM="false", TRITON_CACHE_DIR=str(cache))
    sys.dont_write_bytecode = True
    serve(model_dir, args.port, questions)


if __name__ == "__main__":
    main()
