# Image generation

Image generation is an independent provider capability with an optional,
owner-scoped default. It does not replace the conversation's chat model. Native
and OpenAI-compatible chat adapters expose the same `image_generate` tool.

## Viewing and iterative refinement

`image_view` accepts one workspace-relative `path`, including the `workspace_path`
returned by `image_generate`. It returns visual input to the conversation model,
not a caption from another model, and does not attach or publish another image.
Generation receipts explicitly distinguish producing an image from seeing it.
Successful `image_generate` calls show their exact stored image when expanded in
Web Chat. The preview is owner-scoped, uses sanitized attachment bytes, and does
not regenerate, reattach, or send visual input to the model.

```json
{"path":"outbox/<attachment-id>/generated.png"}
```

Supported paths are **Codex and vLLM with an image-capable model**. vLLM requires
version 0.27.1 or newer: Harness measures the same multimodal message projection
through `/tokenize` that it sends for generation. Older versions fail closed.
llama.cpp remains unsupported because its visual accounting path is not verified.
No separate captioning model is used, and base64 text is never substituted for vision.
vLLM receives visual evidence after all sibling tool results. Harness does not impose
a model image-count limit: the live provider's multimodal `/tokenize` validation and
exact context accounting govern admission. Its standard model API does not advertise
configured image limits, so Harness does not infer them from a model name. A rejection
stops generation rather than silently dropping images. Pixels serve only
the next model step; textual receipts and the model's written observations remain.

Static PNG, JPEG and WebP containers are accepted, bounded to 10 MiB, 8192 pixels
per side and 16 megapixels. Animated/unsupported containers and workspace escapes
are rejected. Images are not silently resized or re-encoded; larger files need
an explicitly prepared smaller copy. Container checks are not a full pixel decoder;
the provider remains responsible for decoding. The original workspace file is unchanged.

These are Harness resource-safety limits, not claims about model capability. Visual
HTTP requests and native image frames have a separate 32 MiB transport allowance;
deferred groups reserve 4 MiB for the text envelope, leaving 28 MiB of encoded image
data. Text-only transport limits are unchanged. Model/context limits can be lower.

Only the textual receipt (path, hash, dimensions and retention guidance) is saved
to Harness history. Pixels travel in the live tool response and remain subject to
the provider's live context management; Harness does not re-inject them on replay or
after compaction. Agents should record useful observations immediately and re-view
when needed. A re-view reads the current file and reports its new hash, not an
assumed immutable historical image. Ledger and summarization models never receive
base64 in place of visual evidence. Existing native context usage reporting is
unchanged; no fabricated exact image-token estimate is added.

For iterative refinement: generate → view → critique → adjust prompts → generate.
Stop when the user's criteria are met or explain remaining limitations. Existing
generation delivery is unchanged: intermediate generations still auto-attach to
the next assistant message. Viewing itself does not create duplicate attachments.

The image response uses the pinned Codex 0.149.0 generated protocol's
`inputImage`/`imageUrl` content item. See the official
[dynamic tool lifecycle](https://learn.chatgpt.com/docs/app-server#dynamic-tool-calls-experimental).

## AUTOMATIC1111 setup

Add **AUTOMATIC1111 image generation** in Settings → Providers. For the current
GB10 installation, use `http://192.168.1.50:7860/`. Save the provider and choose
**Set image default**. Configure a timeout that includes backend queue time and
generation, up to the existing maximum of 600 seconds.

The customized A1111 installation must expose
`GET /sdapi/v1/generation/last?settings_only=true`. Generate a successful **txt2img** image in A1111
with the settings you want Harness to reuse, or use **img2img** with one source
image. Each tool call fetches a fresh schema-version-3 snapshot with independent
reusable settings and LoRA selections. Older snapshots require one new A1111
generation; discarded LoRA selections cannot be reconstructed. There is no
cached fallback when settings are missing, malformed, or incomplete. A failed preflight does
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
Unicode scalar values each. Optional `mode` is `txt2img` (default) or `img2img`;
optional `source_image` is a workspace-relative PNG path. The positive
prompt describes what should appear: subject, composition, setting, style, and
lighting. The negative prompt lists unwanted elements or defects; it is not a
second description of the desired scene. Keep both concrete and relevant.

The requested mode, never the last generation's mode, selects the operation.
Img2img requires an explicit `source_image`, not the previous A1111 input:

```json
{"mode":"img2img","source_image":"inputs/source.png","prompt":"Watercolor interpretation of the supplied landscape","negative_prompt":"text, watermark, blur"}
```

Source files are bounded to 6 MiB (8 MiB base64), remain inside the agent's
workspace, and never enter model context as base64. Saved model, VAE, LoRA,
sampler, steps, CFG and compatible extension tuning are reused. Img2img uses the
saved denoising strength, or 0.75 when unavailable in the prior mode. Txt2img
retains denoising only for enabled high-resolution fix. Img2img disables the
txt2img high-resolution pass. Old source images and masks are never borrowed.
Missing previous-task assets do not invalidate the independent tuning snapshot.
Snapshot reads are bounded to 40 MiB; each base64 PNG input to 8 MiB encoded and
all reused inputs to 32 MiB encoded. These are encoded-byte limits: lossless
1024-square images can exceed the former 2 MiB limit after base64 expansion.
Images are not resized or lossily recompressed to fit. Input PNG headers/dimensions are validated
(maximum 16,384 per axis and 64 megapixels); A1111 performs full image decoding.
Missing or malformed explicit source images fail before generation.

Harness does **not** replay inpainting. It removes root mask/inpainting fields,
disables Soft Inpainting, removes masks from enabled ControlNet units, and disables
ControlNet units whose module/model identifies an inpainting mode. The retained
explicit source is processed as ordinary full-image img2img, not masked editing. It does
not silently switch the selected checkpoint to a different model.

Harness requests one image with a random seed and fixed **1024×1024 final output**.
It overrides base and high-resolution prompts, seed/subseed, dimensions, and
batch/iteration counts so inherited settings cannot replace the agent's prompts,
reuse a fixed seed, or enlarge the result. Other compatible generation settings
are inherited. Unsupported scripts, extensions, or missing required inputs must
fail explicitly instead of being silently discarded.

Inherited style names and infotext are removed because they can inject previous
prompts. Validated native LoRA tags captured from effective style-expanded positive
prompts are applied separately to the new positive prompt; descriptive old text
is never reused. Default weights, separate positional TE/UNet weights, and named
`te`, `unet`, and integer `dyn` parameters are supported without rewriting the tag.
Weights must remain finite; unknown/ambiguous parameters fail explicitly.
A snapshot whose old validator discarded its LoRA selection needs a fresh successful
A1111 generation after updating the snapshot service; the missing selection cannot
be recovered from that saved settings record.
High-resolution sampling stays enabled for txt2img when inherited, with its final
size fixed explicitly. Grid returns are disabled. Supported extension arguments
are retained, with seed/sampler/refiner arguments aligned to the effective
request. DemoFusion, Tiled Diffusion region prompts/seeds,
selectable scripts, and unknown always-on scripts are rejected before generation;
txt2img always disables every ControlNet unit, regardless of saved settings.
It omits the img2img-only Soft Inpainting script entirely: sending even a disabled
entry to txt2img causes A1111 to reject the request. Parameterless internal Comments
settings are omitted from API arguments; A1111 runs that script automatically.
Only img2img accepts `source_image`; its enabled non-inpainting ControlNet units
all use that explicit reference. Batch/merge ControlNet modes are unsupported.
txt2img with a supplied source fails instead of ignoring it (use img2img).
Disabled ControlNet units are preserved. GB10's flat ControlNet overrides are
folded into the corresponding units before normalization so they cannot re-enable
inpainting afterward. Support is specific to the inspected
GB10 extensions, not a promise that arbitrary future extensions are replay-safe.

## Image privacy and delivery

HTTP 422 failures include bounded validation field locations when available, never
the provider's echoed input values or arbitrary error messages. Requests are not
automatically retried.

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
