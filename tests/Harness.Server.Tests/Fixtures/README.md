# Native video fixtures

Synthetic, silent FFmpeg test sources; no third-party media. Created with FFmpeg
8.0.1. Tests run the installed ffprobe against these committed containers.
From the repository root, reproduce in an empty temporary directory and compare
metadata (container encoder metadata may differ across FFmpeg builds):

```bash
ffmpeg -nostdin -v error -f lavfi -i testsrc2=size=64x48:rate=4:duration=1 -an -c:v libx264 -threads 1 -pix_fmt yuv420p video-view.mp4
ffmpeg -nostdin -v error -f lavfi -i testsrc2=size=64x48:rate=4:duration=1 -an -c:v libvpx-vp9 -threads 1 video-view.webm
ffmpeg -nostdin -v error -f lavfi -i anullsrc=r=8000:cl=mono -t 0.25 -c:a aac video-view.audio.mp4
ffmpeg -nostdin -v error -i video-view.mp4 -map 0:v -map 0:v -c copy video-view.multiple.mp4
ffmpeg -nostdin -v error -f lavfi -i color=size=64x48:rate=1:duration=121 -an -c:v libx264 -threads 1 video-view.long.mp4
ffmpeg -nostdin -v error -f lavfi -i color=red:size=16x16 -frames:v 1 cover.png
ffmpeg -nostdin -v error -i video-view.mp4 -i cover.png -map 0 -map 1 -c copy -disposition:v:1 attached_pic -fflags +bitexact -flags:v +bitexact -map_metadata -1 video-view.cover.mp4
```

## Google Gemma 4 template

`gemma4-google-4d7ae498.jinja` retains the exact official
`google/gemma-4-26B-A4B-it` template at revision
`4d7ae4984b7db7de8f8457170b3f1a419ee76d52`, SHA256
`ae53464bf3be25802b3a5b37def7fd89667067d7577049b3b2d74c4d8de4c6d4`.
The pinned Hugging Face tree identifies its Git blob as
`4741bf6e4132ba23a5537f9d6e74e9a6d613d7cd`; the fixture matches that blob.
This is immutable test input for the exact model-profile identity, not a runtime
template override. Preserve its bytes, including whitespace, when copying it.

`gemma4-harness-20261119.jinja` is GB10's production template since 2026-11-19, the
derived copy at TensorFold `6fde81066fbc216f6876cf77fed6078f4d7670f8`
(`deploy/gb10/gemma4-chat-template-harness-20261119.jinja`), SHA256
`c59098e2887e6739a3a64aa74fd2dd5e2e98ab3fbf27937a34e0421f2f4fed33`. Same rule: copy bytes exactly.
`gemma4-harness-20261119-t4.jinja` is the same with T4 (thinking on opens the thought channel after a user turn),
TensorFold `d393266eed97d67c47d9d98967279f63597ea9d8`, SHA256
`c9bfe97c9d9e90beef33adfeaea4b38ec7e6b0410c3427cca6f82874fe950539`; GB10's template since 2026-11-19 (second swap).
`gemma4-harness-20261208-t4.jinja` adds T5 (returned reasoning renders as generated, without a newline before the
channel close), TensorFold `22061d6a05c49bff4c86787beb2747f3da7cb503`, SHA256
`6e40d0624f96f98cb45c18322ff0c352a4f11d8457d38a50e098e8a8ecf723c1`. Same rule: copy bytes exactly.

## Project-check outputs

`project-checks/` holds unmodified output of the real tools, captured on 2026-10-28 from
synthetic fixtures seeded with known problems (no project or private data), for the parser
tests (`LanguagePackCheckOutputsTests`). Paths are the fixture roots used at capture time:

| File | Tool and command (working directory) |
|---|---|
| `clang-tidy.txt` | clang-tidy 23.1.4 (PyPI wheel) `-p . --quiet --checks=<the c-cpp pack defaults> ./main.c` (`/tmp/pcfx/c`) |
| `clang-tidy-build-directory.txt` | clang-tidy 23.1.4 (PyPI wheel) `-p <scratch>/compile-database --quiet --checks=<the c-cpp pack defaults> ./src/x.cpp` (the root; the database entry compiles `../src/x.cpp` with `-I../include` in `<root>/build`, so every path is printed relative to `build/`) |
| `cargo.jsonl`, `cargo-error.jsonl` | cargo/clippy 1.97.1 `clippy --message-format=json --all-targets --offline` (`/tmp/pcfx/rs`; the error run with a type error added) |
| `go-vet.stdout`, `go-vet.stderr` | go 1.27.3 (exec image) `go vet -json ./...`, standard output and standard error (`/src`) |
| `staticcheck.jsonl` | staticcheck 2026.2.2 `-f json ./...` (`/src`) |
| `ruff.json` | ruff 0.17.3 `check --output-format json --no-cache .` (`/tmp/pcfx/py`) |
| `eslint.json`, `eslint-fatal.json` | eslint 10.13.0 `-f json .` and `-f json src/broken.js src/main.js` with a syntax error (`/tmp/pcfx/eslint`) |
| `shellcheck.json` | ShellCheck 0.11.0 `-f json1 ./run.sh` (`/tmp/pcfx/sh`) |
| `tsc.txt` | TypeScript 7.0.2 native `tsc -p . --noEmit --pretty false` (`/tmp/pcfx/ts`) |

`fake-check.mjs` is the deterministic project-check fixture of the runtime tests.
