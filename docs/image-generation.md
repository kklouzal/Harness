# Image generation

Image generation is an independent provider capability with an optional,
owner-scoped default. It does not replace the conversation's chat model. Native
and OpenAI-compatible chat adapters expose the same `image_generate` tool.

## AUTOMATIC1111 setup

Add **AUTOMATIC1111 image generation** in Settings → Providers. For the current
GB10 installation, use `http://192.168.1.50:7860/`. Save the provider and choose
**Set image default**. Configure a timeout that includes backend queue time and
generation, up to the existing maximum of 600 seconds.

The customized A1111 installation must expose
`GET /sdapi/v1/generation/last`. Generate a successful **txt2img** image in A1111
with the settings you want Harness to reuse, or use **img2img** with one source
image. Each tool call fetches a fresh schema-version-2 snapshot (legacy version-1
txt2img remains supported); there is no cached or default-settings fallback when
the snapshot is missing, malformed, or non-replayable. A failed preflight does
not initiate generation.

Checkpoint and generation settings come from that snapshot, not editable Harness
model/settings fields. The provider's internal model ID is `last-generation`.
Editing an older provider normalizes that ID and removes obsolete manual
generation settings when saved. Health/catalog checks do not generate images.

The image default is optional, with no chat-provider fallback. Clear or reassign
its default role before disabling or removing the provider. API equivalents:
`PUT /api/providers/default-image-generation/{providerId}` and
`DELETE /api/providers/default-image-generation`.

## Agent tool

The canonical name is `image_generate`, not `image_create`. Its shared tool
description directs agents to use it for image-generation requests instead of
scripts or direct provider API calls, unless the user explicitly requests those.
Both chat tool schemas and native dynamic-tool registration use this catalog.
An enabled provider must also be selected as the image-generation default.

```json
{"prompt":"Watercolor painting of a mountain lake at sunrise, wide composition, soft golden light","negative_prompt":"text, watermark, blur, distorted perspective"}
```

Both `prompt` and `negative_prompt` are required, nonblank, and limited to 4,000
Unicode scalar values each. No other tool arguments are accepted. The positive
prompt describes what should appear: subject, composition, setting, style, and
lighting. The negative prompt lists unwanted elements or defects; it is not a
second description of the desired scene. Keep both concrete and relevant.

The snapshot selects txt2img or img2img automatically; agents do not supply a mode
or image data. Img2img reuses the retained source image and denoising strength.
Snapshot reads are bounded to 40 MiB; each base64 PNG input to 8 MiB encoded and
all reused inputs to 32 MiB encoded. These are encoded-byte limits: lossless
1024-square images can exceed the former 2 MiB limit after base64 expansion.
Images are not resized or lossily recompressed to fit. Input PNG headers/dimensions are validated
(maximum 16,384 per axis and 64 megapixels); A1111 performs full image decoding.
Missing, malformed, or multiple img2img source images fail before generation.

Harness does **not** replay inpainting. It removes root mask/inpainting fields,
disables Soft Inpainting, removes masks from enabled ControlNet units, and disables
ControlNet units whose module/model identifies an inpainting mode. The retained
source is processed as ordinary full-image img2img, not masked editing. It does
not silently switch the selected checkpoint to a different model.

Harness requests one image with a random seed and fixed **1024×1024 final output**.
It overrides base and high-resolution prompts, seed/subseed, dimensions, and
batch/iteration counts so inherited settings cannot replace the agent's prompts,
reuse a fixed seed, or enlarge the result. Other compatible generation settings
are inherited. Unsupported scripts, extensions, or missing required inputs must
fail explicitly instead of being silently discarded.

Inherited style names and infotext are removed because they can inject previous
prompts. High-resolution sampling stays enabled when inherited, with its final
size fixed explicitly. Grid returns are disabled. Supported extension arguments
are retained, with seed/sampler/refiner arguments aligned to the effective
request. DemoFusion, Tiled Diffusion region prompts/seeds,
selectable scripts, and unknown always-on scripts are rejected before generation;
enabled non-inpainting ControlNet units require retained base64 PNG inputs;
disabled ControlNet units are preserved. GB10's flat ControlNet overrides are
folded into the corresponding units before normalization so they cannot re-enable
inpainting afterward. Support is specific to the inspected
GB10 extensions, not a promise that arbitrary future extensions are replay-safe.

## Image privacy and delivery

A1111 is asked to save the original image on its side (`save_images: true`), using
its own configured metadata behavior. Harness sanitizes its returned copy
**before workspace or attachment persistence**, so web previews, downloads, and
channel deliveries all receive the sanitized bytes. It never edits the original
saved by A1111.

PNG, JPEG, and WebP containers are filtered without recompressing pixel data.
Descriptive metadata, embedded generation parameters, EXIF/XMP, color profiles,
comments, and trailing data are removed. The sanitizer validates container
structure and 1024×1024 dimensions and rejects unsupported or malformed images;
it is not a full image decoder. It does not remove visible text/watermarks or
information encoded into pixels. Removing color profiles can affect color-managed
display. Provider image data is limited to 10 MiB before sanitization.

The compact tool result contains the sanitized attachment's workspace path, ID,
media type, byte length, SHA-256, dimensions, and generated seed when available.
Image bytes, base64, and raw generation metadata are not copied into conversation
text. The image attaches to the next assistant message through the same
web/channel delivery used by `attach_file` and `tts`; do not attach it again.

## Shared-backend behavior

The snapshot is A1111-wide, not conversation-specific. Another user's successful
generation—or a successful Harness generation—changes the baseline for the next
call. Snapshot retrieval and generation are separate requests, not an atomic
backend lock. Required checkpoint identities are checked before generation to
avoid A1111's silent fallback to another checkpoint.
Explicitly named VAEs are also checked against the live catalog and selected
ahead of per-checkpoint VAE preferences. A1111 command-line overrides (such as
a forced VAE path) remain backend-owned and cannot be overridden by this API.
The legacy high-resolution size compatibility option is disabled for the request
so it cannot rewrite the fixed canvas.

Preflight and generation share one timeout. There are no automatic retries: a
timeout, connection failure, or tool cancellation may leave generation running
remotely. A1111's interrupt endpoint affects its global active job, so Harness
does not call it and cannot promise compute cancellation. Inspect the backend
before retrying ambiguous failures. No global options update is performed;
request-local overrides are restored after generation.
