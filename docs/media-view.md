# Viewing workspace media

`media_view` is the single native viewing tool for workspace images and videos:

```json
{"path":"inbox/clip.mp4"}
```

Pass `image_generate`'s `workspace_path` to inspect a generated image. No MIME
argument is needed: Harness detects the container from file contents, not the
extension. Unknown formats fail locally without provider requests. There is no
captioning model, frame-image fallback, attachment or automatic conversion.

## Provider routing

| Provider | Images | Native video |
| --- | --- | --- |
| Codex | Supported with a vision model | Unsupported by the pinned tool protocol |
| vLLM 0.27.1+ | Requires an image-capable model | Requires a video-capable model |
| llama.cpp | Visual context accounting is unverified | Unsupported |

A provider with no supported visual path is rejected before opening the file.
Otherwise Harness reads a small signature from one workspace file handle and
checks the detected modality before allocating a full snapshot, inspecting
pixels/video metadata, encoding bytes or making provider requests. Unsupported
video on an image-only provider fails explicitly. Container validation follows:
an MP4 containing only audio is not a supported video.

The provider APIs still need typed media. Codex receives the pinned native
`inputImage`/`imageUrl` tool output; vLLM receives `image_url` or `video_url`
content with the original bytes as a data URL, after all sibling tool results.
Harness performs no extra model-discovery call. vLLM gets the identical media
bytes and message projection for `/tokenize` and generation; its real multimodal
admission checks model support and context capacity. Older tokenizers fail closed.
See the [vLLM 0.27.1 multimodal contract](https://docs.vllm.ai/en/v0.27.1/features/multimodal_inputs/).

Combining tool declarations reduces recurring prompt overhead; it does not
reduce the model's media-processing cost. Provider/model video preprocessing may
sample frames, so native video does not guarantee every frame is examined.
Harness preserves the provider's sampling policy and does not enable
`use_audio_in_video` or claim audio understanding. Audio is another modality,
but it needs its own verified provider and context-accounting contract before
this tool can support it. No generic plugin/registry machinery is added here.

Tokenization and generation preprocess independently. Operator changes to
provider processing settings between calls can affect accounting. Live model
behavior must be verified for the selected deployment; automated transport tests
use mocked model responses and do not certify temporal understanding.

## Admission and lifetime

All files are bounded to **10 MiB**. Existing workspace escape/symlink rejection
applies. The same completed byte snapshot feeds inspection, hashing and provider
submission; a detected container-type change while reading is rejected.

| Media | Supported containers | Additional limits |
| --- | --- | --- |
| Image | Static PNG, JPEG, WebP | 8192 pixels per side; 16 megapixels |
| Video | MP4, Matroska/WebM | One video stream; known positive duration up to 120 seconds; 4096 per side; 8 megapixels |

Animated/unsupported images and cover-image-only video streams are rejected.
Images are inspected directly without a subprocess or temporary file. Video uses
a private temporary snapshot and the server's installed `ffprobe`, with a
10-second deadline, forced demuxer, network protocols disabled and bounded output.
Cancellation terminates and joins the probe before temporary snapshot cleanup.
Original workspace files remain unchanged. Prepare smaller/shorter inputs
explicitly; Harness never silently truncates, resizes or re-encodes media.

Container checks are not a full pixel/frame decoder or a provider memory
guarantee. The provider owns decoding, configured modality limits and visual
context admission. Harness does not invent image-count or model token limits.
Video duration/resolution checks use container metadata.

Images and videos share the existing **32 MiB visual request** allowance,
including 4 MiB reserved for text and 28 MiB of encoded media per deferred group.
Text-only limits remain unchanged. Lower provider limits can still reject input.

Only a compact textual receipt (path, type, dimensions, size, hash, video duration
and interpretation/retention guidance) enters the model transcript. Model media inputs live
separately, survive context maintenance until consumed by the next model step,
and are then released. Summaries and ledger observers receive receipts, not
base64. Record observations immediately; call `media_view` again when needed.
Replay does not automatically reread a potentially changed file.

`media_view` replaces the advertised `image_view` and `video_view` tools.
Historical names and receipts remain unchanged and replayable. The existing
catalog fingerprint refreshes native continuation/tool registration when the
catalog changes. New calls must use `media_view`; no aliases are needed.

The server container already supplies FFmpeg/ffprobe and temporary storage.
Local video tests require `ffprobe` on PATH; synthetic fixtures include their
reproduction commands in the test fixture README.

## Expanded tool previews

Expanding a successful `media_view` bubble loads its saved image or a video
player with controls. The preview uses the exact validated bytes supplied by
that tool call, even if the workspace file is later edited or deleted. A download
link returns those original bytes when a browser cannot decode the format/codec.
Nothing is transcoded, regenerated, or resent to a provider when expanding.

A bounded `tool_media_previews` row is committed atomically with tool success.
This UI snapshot is separate from transient model input and is never selected
for transcript replay, summarization, compaction or ledger observation. It does
not become a message attachment or channel delivery. Snapshots are retained with
tool history and cascade on tool/conversation deletion; they contribute to total
database storage. Each is at most the existing 10 MiB input limit.

The UI requests small metadata only when expanded, then loads media through an
owner-scoped endpoint with range support. Collapsing cancels pending metadata
work and unmounts media. Endpoints use private/no-store responses, checked MIME
types and `nosniff`. Old successful calls made before snapshots were saved show
an unavailable state; Harness never substitutes the current workspace file.

Endpoints: `GET /api/tool-executions/{id}/media` for metadata,
`GET /api/tool-executions/{id}/media/content` for inline bytes, and
`GET /api/tool-executions/{id}/media/content?download=true` for download.
The startup migration creates the new one-to-one preview table idempotently.

## Browser preview regression check

Run `npm --prefix web run test:media` from the repository root. This uses the
existing installed dependencies in `web` and `src/Harness.BrowserRuntime`, FFmpeg
on PATH, and Playwright's installed Chromium. If using another compatible local
Chromium executable, set `HARNESS_TEST_CHROMIUM_EXECUTABLE` to its path. The check
does not install browsers or dependencies.

It serves the actual React component through a temporary local Vite server, mocks
preview endpoints, and checks lazy loading, image/video decoding, unavailable
snapshots, download fallback, and request cancellation on collapse and tool
switch. Requests to external origins are blocked; no provider is contacted.
Temporary HTML, browser, and server are cleaned up on success or failure.
