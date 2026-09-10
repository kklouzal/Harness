# Attachments, speech and visual media

## Four different operations

Uploading or attaching a file, generating media, displaying its saved web preview, and supplying media to the model are distinct. A filename/metadata receipt does not establish visual or audio understanding. Web expansion must not regenerate, retransmit to a model, or substitute a later workspace file for the recorded snapshot.

`attach_file` snapshots one regular relative workspace file into the bounded attachment pipeline and associates it with the next assistant message. Generated images and `tts` use that delivery path automatically; do not attach their result a second time. User uploads remain staged until admitted with a turn. Ownership, aggregate limits, MIME/container validation and immutable hashes apply before use.

## `media_view`

`media_view` is the advertised workspace image/video viewing tool. It replaces the public `image_view`/`video_view` names; historical receipts remain history, not live aliases.

```json
{"path":"artifacts/preview.png"}
```

The path can also name a video. Detection uses file bytes, not an extension or model-supplied MIME hint. Unsupported modality is rejected before expensive full reads or provider calls. No captioning model, frame-image fallback, transcoding or automatic attachment is added.

| Provider path | Images | Video |
|---|---|---|
| Pinned Codex tool protocol | Supported with a vision-capable model | Not supported by that protocol. |
| Supported vLLM multimodal path | Requires an image-capable model and matching tokenizer | Requires a video-capable model and matching tokenizer. |
| llama.cpp adapter | Visual accounting unverified; not admitted as a supported path | Unsupported. |

The vLLM integration targets its supported multimodal contract, originally documented for 0.27.1+. Actual endpoint/model compatibility still requires validation; no arbitrary future version is presumed equivalent. Tokenization and generation receive the same captured bytes/projection, but backend preprocessing settings can change independently. Frame sampling does not establish that every frame was examined, and this tool does not enable audio-in-video understanding.

### Bounds and lifetime

All inputs are at most **10 MiB**. Static PNG/JPEG/WebP images are at most 8,192 pixels per side and 16 megapixels. MP4/Matroska/WebM video requires one video stream, positive known duration at most 120 seconds, at most 4,096 per side and 8 megapixels. Animated/unsupported images, cover-image-only or audio-only video do not qualify.

Images are inspected without a subprocess. Video uses an exact private byte snapshot and installed `ffprobe`, with a ten-second deadline, forced demuxer, disabled network protocols and bounded output; cleanup follows cancellation/termination. Container checks are not full decoding or a provider memory guarantee. Prepare smaller inputs explicitly rather than expecting silent resizing/truncation.

Visual requests share the **32 MiB** allowance: 4 MiB reserved for text and 28 MiB for encoded media per deferred group. Normal text rules still apply. The model’s typed pixels/video live separately from the canonical textual receipt and are released after their supported consumption boundary. Existing maintenance preserves pending media; historical projection does not reread mutable files automatically.

### Saved previews

A successful call atomically saves a bounded `tool_media_previews` snapshot with its result. Expansion lazily loads owner-scoped metadata and original bytes, with range/download support, no-store responses and checked MIME. The snapshot is not an assistant attachment, channel delivery, summary input or another source of model pixels. Calls predating snapshot storage show unavailable rather than the current file. Database storage grows with retained snapshots; conversation/tool deletion follows its existing ownership rules.

## Image generation

Select an explicit **AUTOMATIC1111 image-generation default**. This adapter requires the customized `GET /sdapi/v1/generation/last?settings_only=true` endpoint with its version-3 reusable-settings snapshot; a stock server without that extension is not sufficient. Use a real recent successful backend generation to establish the intended compatible settings. There is no cached fallback when required settings are missing or malformed.

```json
{"prompt":"Watercolor landscape with a mountain lake at sunrise","negative_prompt":"text, watermark, blur"}
```

Both prompts are required, nonblank and at most 4,000 Unicode scalar values. `mode` defaults to `txt2img`; `img2img` requires an explicit workspace-relative PNG `source_image`. Do not borrow the last backend task’s source/mask. A source is at most 6 MiB raw/8 MiB base64; the snapshot and inherited-input budgets are checked separately. Invalid input fails before generation.

The requested output is one random-seed **1024 × 1024** image. Saved checkpoint/VAE/LoRA/sampler/tuning is reused where compatible, but prompts, seed, canvas, batch counts and inherited prompt-bearing styles are controlled so prior task text cannot replace the new request. Captured validated LoRA syntax is handled separately from descriptive old prompts. Unsupported scripts/extensions and ambiguous settings fail rather than being silently discarded.

Inpainting is not replayed: root masks and enabled inpainting paths are removed/disabled. Txt2img disables ControlNet units; supported non-inpainting img2img units use the explicit source. ControlNet batch/merge modes and unsupported regional/script behavior are rejected. Txt2img and img2img have distinct high-resolution/denoising rules. The concrete normalizer remains the authority for extension-specific compatibility; the guide is not a promise about arbitrary plugins.

Harness sanitizes the returned copy before workspace/attachment persistence without recompressing pixels. Metadata, profiles/comments and trailing data are filtered under the container contract; visible text or information in pixels cannot be erased by metadata filtering. A1111’s own saved original is not rewritten. Returned data is bounded and validated, and the result records path, attachment ID, type, size, hash and dimensions—not base64 in transcript text.

The settings snapshot is backend-wide, not per conversation. Another successful generation can change it between calls. Snapshot fetch and generation share a deadline but no global atomic lock. Requests are not automatically retried, and Harness does not call a global interrupt that could cancel another user’s work. After an ambiguous timeout/cancellation, inspect the backend before retrying.

## Speech

Speech-to-text and text-to-speech have independent explicit defaults. The supported OpenAI-compatible adapters use bounded transcription multipart input and bounded WAV synthesis, with provider-neutral stream contracts. A compatible local endpoint can supply them; Core does not need a vendor-specific branch.

The `tts` tool creates a normal attachment from bounded generated audio. Channel voice additionally applies speaker authorization, utterance limits and playback-state rules described in [Channels](channels.md#voice). Successful synthesis is not proof that a remote room heard the complete response; room changes or interrupted playback can remain indeterminate. Transcriptions and synthesis text use validated Unicode/persistence boundaries.

## Verification

Use `npm --prefix web run test:media` with installed web/browser-runtime dependencies, FFmpeg and Chromium. It tests the actual preview component through a temporary Vite server and mocked owner-scoped media endpoints; external origins are blocked. `HARNESS_TEST_CHROMIUM_EXECUTABLE` selects an already installed compatible browser. The test does not install dependencies, contact a model or prove the model’s temporal understanding.

## Implementation reference

[`MediaViewTool.cs`](../src/Harness.Server/MediaViewTool.cs); [`ToolMediaPreviews.cs`](../src/Harness.Server/ToolMediaPreviews.cs); [`VideoMediaReader.cs`](../src/Harness.Server/VideoMediaReader.cs); [`AttachmentEndpoints.cs`](../src/Harness.Server/AttachmentEndpoints.cs); [`Automatic1111ProviderAdapter.cs`](../src/Harness.Server/Automatic1111ProviderAdapter.cs); [`ProviderImageGeneration.cs`](../src/Harness.Server/ProviderImageGeneration.cs); [`OpenAiSpeechProviderAdapters.cs`](../src/Harness.Server/OpenAiSpeechProviderAdapters.cs).

[Documentation index](README.md) · [Project README](../README.md)
