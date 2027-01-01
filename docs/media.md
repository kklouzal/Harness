# Attachments, speech and visual media

## Four different operations

Uploading or attaching a file, generating media, displaying its saved web preview, and supplying media to the model are distinct. A filename/metadata receipt does not establish visual or audio understanding. Web expansion must not regenerate, retransmit to a model, or substitute a later workspace file for the recorded snapshot.

`attach_file` snapshots one regular relative workspace file into the bounded attachment pipeline and associates it with the next assistant message. Generated images, videos and `tts` use that delivery path automatically; do not attach their result a second time. User uploads remain staged until admitted with a turn. Ownership, aggregate limits, MIME/container validation and immutable hashes apply before use.

Staging has one seam on the web, [`AttachmentStaging`](../src/Harness.Server/AttachmentStaging.cs): uploads, [files attached again](#attach-a-file-again), [attached MCP resources](mcp.md#resources) and the media an [MCP prompt](mcp.md#prompts) returns are staged there under the same per-turn limits ([Model limits](#model-limits): 6 files and 512 MiB in all, counting everything staged on the web in the conversation, with 256 MiB for each model media file and 25 MiB for any other), the same MIME classification and the same managed-copy publication; an operation that fails after staging (a refused command admission, a partly staged resource) retires what it staged. On a channel, a prompt's media are staged under the inbound event like its downloaded files; while its event remains, a channel's file (not yet admitted, or detached by an edit) never appears among the web's staged files, counts against their limit, or can be attached or deleted there, and a channel turn admits only its own event's files. A channel file whose event is gone is managed like an upload.

Managed-copy publication distinguishes a failed database COMMIT from a missing
acknowledgement. Harness checks the exact owned immutable attachment/source/tool
receipt behind the publisher's existing row lock before deciding whether it
committed. Confirmed publication keeps the copy and returns its original receipt;
confirmed rollback removes only that owned copy. Unavailable or conflicting proof
retains the exact GUID copy and reports its attachment ID/path rather than deleting
possibly committed data or repeating generation. An upload may return503 with
`publicationUnconfirmed`/`publicationConfirmed` and the retained identity. Reconcile
that exact attachment before retrying. Rowless retained copies are explicit partial
workspace artifacts, not silently reclaimed by staged-row retention. Cleanup faults
remain actionable and preserve the primary error; no rollback is claimed if unlink
failed. Invalid Unicode/NUL filenames are rejected before filesystem or database use.

### Attach a file again

What a conversation shows can go into the next message without an upload: the files of a message, a generated picture, video or clip, what `media_view` and the captures recorded, also in a shown subagent and in older parts of the history. In the browser it is dragged into the conversation, or attached with **Attach** beside **Download**, or **Attach to message** in the viewer and below viewed media and clips; links and text dragged in the page are not taken. While a sent or queued message is edited it is refused, as an upload is. A subagent takes no messages, so its files go to the message for the main agent.

`POST /api/conversations/{id}/attachments/copy` ([`AttachmentCopies`](../src/Harness.Server/AttachmentCopies.cs)) names the file by its attachment or its tool call; any file of the account will do. The conversation gets an attachment of its own, staged like an upload with the same limits, name and type, and a copy in its workspace for the agent. The bytes of a message's file are kept once in the database (`message_attachments.content_of`, as for a [branch](context.md#branch)): they stay as long as one of the files that need them does, whichever is deleted first. A recorded view (`tool_media_previews`) is copied. The same file attached twice is two files.

### Retiring staged copies

Deleting an eligible staged attachment first atomically records its exact managed
copy ownership and removes the staged database row. No file is unlinked until
COMMIT is confirmed, including exact-receipt reconciliation after a lost response.
Delivered attachments and ordinary user files are not retired by this operation.

Physical cleanup atomically captures the old managed name into the service-private
`Workspaces:RootPath/.harness-retirements/<attachment-id>/<filename>` directory,
outside every agent workspace. The directory must be service-owned mode0700.
Capture is a rename, which never crosses a mount, so a copy in a remote project's
worktree (the share is mounted at the project directory) is captured on the share
instead, in `users/<owner>/projects/<project>/worktrees/.harness-retirements/<attachment-id>/<filename>`:
a sibling of every worktree, beside the file tools' publication staging, that no
sandbox policy grants. A share's modes and owners are the mount's, so that
directory's are not checked. While the share is offline such a copy waits, as an
uncaptured one does; so does a captured worktree copy once its worktree is gone,
since only the worktree's project leads to that quarantine. Capture never overwrites or follows a symlink and has no
cross-filesystem copying fallback. Where the filesystem refuses `RENAME_NOREPLACE` (an NFS
share) it is a plain rename after the quarantine entry is observed absent: no sandbox writes
the quarantine, and only this capture creates that entry, under the journal's row lock. The original's directory and its quarantine are
opened, and their mount checked, before the capture intent below is recorded, so a
failure there leaves nothing that blocks a later attempt. A new file subsequently
created at the original name is never recaptured.
Captured bytes must match the saved length/hash and be a regular file before
unlinking; changed/nonregular copies remain inspectable, not silently discarded.
Hash reads are bounded to the recorded length plus one overflow witness; short or
extra bytes fail, never clip. Private-name ownership does not make an inode
immutable against a preexisting hard link or open writer. Validation describes
the observed bytes, not an atomic freeze of independent writers or secure erasure.
Before the first public-name move or absence observation, the service commits a
unique capture intent. Only that confirmed operation may act on the original name
once. After a crash or lost response, an existing private copy can prove capture;
an unresolved intent without a private copy is blocked as `capture_unconfirmed`,
not permission to act on a potentially replaced original name. The one exception
is an intent whose move provably never happened, which its owner releases under
the journal's row lock so a later automatic attempt can capture again: no rename
was issued, or the rename failed with an errno that normally means the kernel
or the share's server refused it (EIO or ESTALE, for example, but never a
transport timeout; EIO can still follow a performed request, so the observations
decide) and, after asking the share's server for fresh attributes, the quarantine
holds nothing and the original's path still names the entry it named just before,
with the same device, inode, size and modification and change times. Both
observations are required because neither alone sees a move on every share: an
NFSv4.2 client may answer the quarantine lookup from its own cache, and Samba
leaves the reported change time alone on a rename. Capture ownership
is durably recorded before any private unlink.

A DELETE returning503 with `stagedRetired:true` and `cleanupPending:true` has
already removed the staged receipt, but physical ownership remains in the durable
retirement journal. `workspacePath`, `quarantinePath`, attachment ID and safe
`errorCode` identify the exact retained artifact. `retirementUnconfirmed:true`
instead means the database outcome could not be established; no blind unlink or
automatic DELETE replay is authorized. Refresh reads before deciding what to do.

The service retries transient physical failures with backoff, at most eight
automatic attempts; changed copies and exhausted work remain blocked. A service
operator should inspect/preserve the exact private artifact before correcting a
permission problem or deliberately removing that captured copy. Then the owner
can explicitly repeat DELETE for the same conversation/attachment ID to reconcile
it. This does not reset automatic attempts, bypass byte checks, repeat inference,
or remove a recreated original. The private directory is not an agent tool path;
operator inspection uses its exact server-side path. Do not modify a private copy
while its cleanup is running. Retirement ownership survives account/agent/user
deletion; parent deletion is not proof that filesystem cleanup finished.
[Deleting an account](accounts.md#deletion) captures and retires its copies before
their rows go; a receipt whose copy could not be proved exact stays open, and
nobody can use that former owner's authenticated DELETE. An operator with access
to the server's storage and database must inspect/preserve its exact private
artifact and reconcile the journal there. Valid private
cleanup still proceeds automatically; blocked ownership is not silently erased or
automatically confirmed merely because the owner was deleted.

For an unconfirmed capture, first inspect/preserve both reported paths. If the
intended original still exists, an operator can safely move that exact retained
copy into the private destination without overwriting anything, then request
ordinary same-ID reconciliation. If both paths have been deliberately resolved
and are absent, explicitly use DELETE with `?confirmMissingCopies=true`. This
strict boolean defaultsfalse and applies only to an already-retired owned receipt;
it never moves/deletes files or bypasses hashing. Files, directories and symlinks
are presence, not absence; a present copy returns `copies_present`, and unknown IO
cannot confirm absence. The acknowledgement records the observed absence; a new
original path created later is outside retirement ownership and remains untouched.

Completed retirement receipts retain acknowledgement evidence for120days before
bounded metadata pruning. Unconfirmed publication artifacts without a canonical
staged row are not automatically adopted into this separate retirement journal.
Channel provenance follows the active attachment contract: deleting the source
account/event can leave the native attachment ID while clearing its event link.
That opaque ID is preserved in retirement, bounded to1–500 characters; it is not
discarded or interpreted as a current account. Tool provenance cannot coexist
with a channel event or retained native attachment ID.

## `media_view`

`media_view` shows the model a workspace image, video or sound file. It replaces the public `image_view`/`video_view` names; historical receipts remain history, not live aliases.

```json
{"path":"artifacts/preview.png"}
```

`path` is relative to the agent workspace root (absolute paths are rejected at parsing), names one file per call, and is the `workspace_path` returned by an [image tool](#image-generation) or an earlier view. View several files with several calls in the same turn. A missing file is reported with the path it looked for. The path can also name a video. Detection uses file bytes, not an extension or model-supplied MIME hint. Unsupported modality is rejected before expensive full reads or provider calls, with `model_lacks_modality`, since compression cannot help. A server that does not state whether its model takes sound is asked with the file itself; if it refuses that and a second of silence too, the call fails with `model_lacks_modality`, and for ten minutes further sound for that model is refused before it is read. No captioning model, frame-image fallback or automatic attachment is added. A file over the current model's limit is compressed if the result is still usable, and otherwise refused loudly: see [Model limits](#model-limits).

| Provider path | Images | Video |
|---|---|---|
| Pinned Codex tool protocol | Supported with a vision-capable model | Not supported by that protocol. |
| Supported vLLM multimodal path | Requires an image-capable model and matching tokenizer | Requires a video-capable model and matching tokenizer. |
| TensorFold CUDA with the owned counting launcher | Requires a vision-enabled model and matching native exact preparation | Requires a video-capable model and matching native exact preparation. |
| llama.cpp adapter | Requires a loaded projector (`/props` `modalities.vision: true`) and the server's chat token counter | Requires `modalities.video: true` and the same counter. |

For llama.cpp, Harness counts a prompt that holds an image or video with the server's own `POST /v1/chat/completions/input_tokens`, given the same messages, tools and thinking selection as generation, so media tokens count toward context exactly as the model will see them. A server that does not state a modality, or has no such counter (an older build), has no media path: `media_view` reports `model_lacks_modality`. Harness checks the counter once with a short text prompt when it reads the server's capabilities, except while the server sleeps (`/props` `is_sleeping`), because counting would load its model again; when that check gets no answer, the modality the server states is used, and the count before generation still has to succeed. Media the server cannot decode fails the turn; it is not treated as a provider outage. Raw audio input is not supported on llama.cpp.

The vLLM integration targets its supported multimodal contract, originally documented for 0.27.1+. Actual endpoint/model compatibility still requires validation; no arbitrary future version is presumed equivalent. Tokenization and generation receive the same captured bytes/projection, but backend preprocessing settings can change independently. Frame sampling does not establish that every frame was examined, and this tool does not enable audio-in-video understanding.

### Bounds and lifetime

Limits follow the model: see [Model limits](#model-limits). Sound is uncompressed PCM or float WAV, which reaches the model unchanged, or Ogg Opus/Vorbis (what `generate_audio` stores), which is decoded to WAV first; the receipt then has `converted_from`. Static PNG/JPEG/WebP images are at most 8,192 pixels per side and 16 megapixels. MP4/Matroska/WebM video requires one video stream (an attached cover picture is ignored, not counted as video), positive known duration at most 120 seconds, at most 4,096 per side and 8 megapixels. Compression fixes dimensions over these limits, because downscaling does not lose a file's meaning; it never trims a video that is too long. Animated/unsupported images, cover-image-only or audio-only video do not qualify.

Images are inspected without a subprocess. Video uses an exact private byte snapshot and installed `ffprobe`, with a ten-second deadline, forced demuxer, disabled network protocols and bounded output; cleanup follows cancellation/termination. Container checks are not full decoding or a provider memory guarantee. Nothing is resized or truncated silently: a compressed copy says so in its receipt.

Visual requests share a **60 MiB** allowance at the default limit: the 32 MiB conversation request limit for text and 28 MiB for encoded media per deferred group. Above the default, the encoded allowance is what one file at the provider's limit needs. Base64 needs `4 × ceil(raw_bytes / 3)` characters plus the data URL prefix. The file limit is independent: a file below it may still exceed encoded-group or serialized-request admission, and must be prepared smaller explicitly. One exception keeps a video usable: when a video fits but its decoded audio track would take the group over 28 MiB, the video alone is supplied and the receipt says explicitly that the audio was omitted for the budget (`media_input_admission.status` `audio_omitted_over_budget`). No implicit truncation/resizing or automatic retransmission occurs. Normal text rules still apply. The model’s typed pixels/video live separately from the canonical textual receipt and are released after their supported consumption boundary. Existing maintenance preserves pending media; historical projection does not reread mutable files automatically.

### Model limits

Each provider and model has a limit per modality:

```
effective_limit = min(adapter/model limit, operator override, deployment ceiling)
```

- **Adapter/model limit:** what the adapter or model reports next to its modalities (`HarnessProviderModelSupport.MediaLimits`, `ProviderModel.MediaLimits`). No adapter declares one yet.
- **Operator override:** the provider configuration field `mediaLimitBytes`, for a local server whose capacity only its operator knows. It is part of the provider's configuration, so changing it starts a new continuation.
- **Default when nothing is known:** 25 MiB, which is about the most a file may be for its receipt to say it was within the limit. What one request can actually carry at that limit is less: its encoded allowance stays 28 MiB, which base64 fills at about 22 MiB. A file between those is compressed like one over the limit: the composer says so, and so does its receipt. A limit above 25 MiB has an allowance sized to it, so this applies to the default only. No adapter declares a limit yet, so this is what every model gets until an operator sets `mediaLimitBytes`.
- **Deployment ceiling:** 119 MiB for what reaches a model, since every adapter writes a data URL as one JSON string and the .NET writer refuses a longer one. Harness accepts, stores and compresses files up to 256 MiB, so a larger file is usable when it compresses to the limit.

What may be stored is decided by the file's content, not its declared type or name. Model media is what a model can be sent as it is: PNG, JPEG, WebP, MP4, Matroska, WebM and WAV, up to the ceiling. Everything else keeps the 25 MiB file limit: Ogg sound, which `media_view` decodes, and PDF and other documents, GIF, MP3 and QuickTime, which never reach a model as media. A turn carries at most 6 files and 512 MiB. An upload answers `413` with `media_over_ceiling` or `file_too_large`, and `503` with `media_busy` when the server already holds its bounded amount of media in memory (see [the API](api.md)). The same limits apply to [MCP](mcp.md#resources) resources and prompts, and channel inbound media.

The limit is checked when media is about to be sent, because the selection can change after a file is staged. Media reaches a model only through a tool result, so a limit is never checked against a user turn.

**Compression.** A file over the limit is compressed if the result is still usable, and otherwise refused:

| Kind | What compression may do | Usable floor | Never |
| --- | --- | --- | --- |
| Image | Re-encode, then downscale | Longest side at least 1,024 pixels, or the source's if smaller | Upscale, crop |
| Video | Lower bitrate, then resolution and frame rate | Shortest side at least 480 pixels and at least 5 fps, or the source's if lower | Trim |
| WAV, or Ogg decoded to WAV | Downmix, resample | Mono 16 kHz PCM | Trim |

Ogg sound always takes this path, since models take only WAV: it is decoded at its own rate and channels, and reduced only when that WAV is over the limit. It runs in the execution container under the launcher's media root: a per-job directory outside every agent root, with Landlock limited to it and read-only tools, no `/proc`, network denied, `-protocol_whitelist file`, and bounded address space and file size. The execution container accepts only numbers and fixed names, so a job can name no path. One job runs at a time across the server, with at most 3 attempts and a 120-second deadline, cancelled with its run. The `tool-progress` event reports each attempt. The output must pass the same inspection, fit the limit and meet the floors, or it is not used.

The stored file does not change. The copy lives in `Workspaces:RootPath/.harness-media/derived/`, keyed by the file's digest and the limit, and is verified again on every use. A receipt with `compressed: true` states the original and sent sizes and dimensions. If no attempt is usable, or the deadline passes, the tool fails with `media_unusable_after_compression`, naming the file, the limit and the floor. A failed or unsettled job takes this path, never the stop-the-run path of an agent command's uncertain settlement. Compression does not apply to desktop frames: `desktop_act` coordinates come only from `desktop_view`, which is fitted at capture.

`MediaRetentionService` sweeps derived copies after 7 days and under a 2 GiB quota, oldest first, and abandoned job and transfer directories after a day, each account's tree on its own: one account's storage failure is logged and the sweep goes on to the others, and device captures (below) expire for every account whatever it found.

### Device captures

`desktop_view`, `desktop_act` and `desktop_record` store their files under the conversation's root at `.harness/device-output/<execution>/`, and supply them through the same media path and budget. `media_view` can reopen them. A frame is captured no larger than the model's provider passes on unchanged (`ImagePixelLimits`; Claude Code declares it by model), because the model gives coordinates in the picture it sees; the first look at a screen may take two captures, since its shape is not known before. `capture_after` shows the display that was acted on. These files and their previews expire after `deviceCaptureRetentionDays` (7 by default), and an expired preview shows as unavailable. Diagnostics never contain screen content. `recording.start` sets `byte_cap = min(256 MiB, effective video limit)`; if the model has no video path, the recording is still allowed up to the default limit, the receipt says the model cannot view it, and no frames are extracted. A screen larger than 1920x1080 is recorded scaled down to fit that. `desktop_record` `inspect` never fetches: once a recording has ended its receipt says to call `stop`, which saves the file here and removes it from the device; from then on both actions return the same `workspace_path` for the rest of the run.

### Saved previews

A file above 25 MiB is viewed normally, but its receipt says no preview was saved (`preview_saved: false`) and the UI says none is available while the file stays reachable through the workspace, because that table's 25 MiB check stays.

A successful call atomically saves a bounded `tool_media_previews` snapshot with its result. Expansion lazily loads owner-scoped metadata and original bytes, with range/download support, no-store responses and checked MIME. The snapshot is not an assistant attachment, channel delivery, summary input or another source of model pixels. Calls predating snapshot storage show unavailable rather than the current file. Database storage grows with retained snapshots; conversation/tool deletion follows its existing ownership rules.

## Image generation

Select an explicit **AUTOMATIC1111 image-generation default**. This adapter requires the customized `GET /sdapi/v1/generation/last?settings_only=true` endpoint with its version-3 reusable-settings snapshot; a stock server without that extension is not sufficient. Use a real recent successful backend generation to establish the intended compatible settings. There is no cached fallback when required settings are missing or malformed.

| Tool | Makes | Arguments |
|---|---|---|
| `image_generate` | A picture from text | `prompt`, `negative_prompt`; `size`: `square` (1024 × 1024, the default), `portrait` (832 × 1216) or `landscape` (1216 × 832) |
| `image_edit` | A repainted picture: all of it, or one part | `source_image`, `prompt`, `negative_prompt`; `strength`; `areas` or `mask_image`; `invert_mask` |
| `image_upscale` | The same picture, 2 to 4 times as large | `source_image`; `scale` (default 2); `kind`: `photo` (default) or `drawing` |

```json
{"prompt":"Watercolor landscape with a mountain lake at sunrise","negative_prompt":"text, watermark, blur"}
{"source_image":"out/room.png","prompt":"a glass vase with yellow tulips on a wooden table","negative_prompt":"blur","areas":[{"left":35,"top":25,"right":72,"bottom":80}]}
{"source_image":"out/room.png","scale":4}
```

Both prompts are required, nonblank and at most 4,000 Unicode scalar values. A source or mask is a workspace-relative PNG, JPEG or WebP file of at most 12 MiB, 16 megapixels and 8,192 pixels per side; it is checked before the provider is asked for anything, and its EXIF orientation is respected. The file itself is never changed, and transparency is lost. Each result is a new attachment.

**Editing a whole picture** (`image_edit` without a mask) starts from the source and moves away from it by `strength`: 0.3 retouches, 0.6 (the default) changes style and details, 0.8 keeps little more than the layout. The result has the source's aspect ratio at about one megapixel, which the models are trained on; `image_upscale` enlarges it afterwards. The source may be at most four times as long as wide.

**Editing a part** (inpainting) repaints what `areas` names, up to 16 rectangles in percent of the picture's width and height from its top left corner, or what is white in `mask_image`, a picture of the source's size. `invert_mask` repaints everything else instead, such as the background. The part is painted at the model's full resolution with 64 pixels of its surroundings and set back into the picture, which keeps its size and every other pixel; 8 pixels of blur hide the seam. `strength` defaults to 1, new content: lower values keep the shape of what the part shows now and only restyle it. The prompt describes what the part shows afterwards; to remove something, it describes what is behind it. A mask that leaves nothing to repaint is refused. To extend a picture beyond its edges, enlarge its canvas first (ImageMagick `convert in.png -gravity center -extent 1600x1000 out.png`) and then repaint the new border.

**Upscaling** uses the server's `extra-single-image` endpoint with an ESRGAN upscaler from its list, the anime variant for drawings. The result is at most 16 megapixels and 8,192 pixels per side; the server rounds each side down to a multiple of 8.

An edit or upscale counts against the server's [media budget](api.md) while it runs. A call that gets no turn within 30 seconds fails with `media_busy` before the provider is asked, and can be retried.

Each of these calls, and `video_generate`, can be started or moved [in the background](execution.md#starting-a-call-in-the-background); its file then comes with the reply that follows its notice ([Files made in the background](execution.md#files-made-in-the-background)).

Saved checkpoint, VAE, LoRA, sampler and tuning are reused where compatible, but prompts, seed, canvas, batch counts and inherited prompt-bearing styles are controlled, so prior task text cannot replace the new request. Captured validated LoRA syntax is handled separately from descriptive old prompts. Unsupported scripts/extensions and ambiguous settings fail rather than being silently discarded. The last backend task's source and mask are never reused.

The server records every generation as its last one, Harness's own included, and an edit runs without the high-resolution pass and some units of the saved settings. Harness therefore draws the seed and the variation seed itself and remembers which settings its last 64 runs started from: when the server's last generation is one of them, the next call uses those settings again, and only a generation of yours changes them, also one that reuses a seed of Harness's. This memory is lost when Harness restarts: the first call after that takes the last generation as it is, so complete one of your own if a setting is missing.

ControlNet units apply only to edits of a whole picture, which they guide by the source; generation from text and edits of a part disable them, because a guide of the old content would keep the shape of what is replaced. Enabled ControlNet inpainting units and Soft Inpainting are always disabled. ControlNet batch/merge modes and unsupported regional/script behavior are rejected. The concrete normalizer remains the authority for extension-specific compatibility; the guide is not a promise about arbitrary plugins.

Harness sanitizes the returned copy before workspace/attachment persistence without recompressing pixels. Metadata, profiles/comments and trailing data are filtered under the container contract; visible text or information in pixels cannot be erased by metadata filtering. A1111’s own saved original is not rewritten. Returned data is bounded and validated, and the result records path, attachment ID, type, size, hash and dimensions—not base64 in transcript text.

A failure names its cause in the tool result, and the configuration ones say what an Administrator can check: no enabled default ("Configure an enabled image-generation default provider in Settings first"); `404` from the snapshot route (no successful generation yet, a stock server without the customized endpoint, or a wrong base URL); `401`/`403` (the provider's credential); a server that was never reached (the connection failed, its host name did not resolve, or TLS failed: nothing was generated); a stored credential that cannot be decrypted (nothing was sent); and the provider's request timeout, after which the server may still finish the image. Settings → Providers shows the provider as reachable when its checkpoint list (`GET /sdapi/v1/sd-models`, two seconds) answers, which a stock server's does too, so only a generation proves the customized endpoint. When it is unavailable the page says why: the address was not reached (host name, connection, TLS), no answer in time, `401`/`403` (the credential), `404` (no A1111 API at the address: the Base URL, or a server started without `--api`), a `5xx` (the server runs but answers with an error; its model may not be loaded), an answer that is not a checkpoint list (another kind of server), or a stored credential that cannot be read.

The settings snapshot is backend-wide, not per conversation. Another successful generation can change it between calls. Snapshot fetch and generation share a deadline but no global atomic lock. Requests are not automatically retried, and Harness does not call a global interrupt that could cancel another user’s work. After an ambiguous timeout/cancellation, inspect the backend before retrying.

## Video generation

`video_generate` makes a short MP4 video with sound that begins with a given picture. It uses the **AUTOMATIC1111 image-generation default**, without a setting of its own: the server needs the customized `/sdapi/v1/video/*` routes with at least one video model installed. A server without them keeps making pictures as before, and the tool then answers that this server cannot make videos. The tool is always offered, so the tool list does not depend on the server.

| Argument | Meaning |
|---|---|
| `start_image` | Required. The first frame: a workspace picture under the same limits as `image_edit`'s source. The video has its shape. For a video from words alone, the agent makes this picture with `image_generate` first. |
| `prompt` | Required, at most 4,000 characters. What happens: movement of the subject and of the camera. |
| `sound` | What is heard, spoken words included, at most 1,000 characters. Without it the model chooses what fits. |
| `end_image` | The picture the video ends with. |
| `duration_seconds` | The server model's own default (usually 5) when omitted. |
| `size` | `small`, `medium` (default) or `large`: the smallest size the server lists for the model, its default size (the middle one where the default is the largest), and the largest. For `ltx-2.5` 0.4, 1.05 and 1.64 megapixels, for `minimax-h3` 0.4, 0.65 and 1.05. |
| `quality` | `fast` (default) or `best`. It chooses the model where none is named, and that model's slower mode where it has one. |
| `model` | Only when the user wants a certain one. Without it `fast` takes `ltx-2.5` and `best` takes `minimax-h3`, or the first installed model where that one is missing: on the server this was measured on, the same clip took about 45 seconds with the first and almost 5 minutes with the second. |

```json
{"start_image":"out/harbour.png","prompt":"The boat leaves the harbour, the camera follows slowly","sound":"Gulls, a quiet engine","background":true,"yield":true}
```

Harness asks the server once per call what its models can do and checks the length against it; an unknown model name is answered with the list and its limits. The server makes one thing at a time, pictures included, so a video can wait before it is made, and takes from under a minute to over ten minutes. The running call shows the server's phase and step. The result records path, attachment ID, size and hash, and under `generation` the width, height, length, frame rate, seed, model and quality mode. `media_view` opens the result, for a model that accepts video, within that model's [limits](#model-limits). The web plays it at the call and in the reply; channels deliver it as any other attachment, within their size limit.

There is no fixed time limit for a video that makes progress. Harness gives up, and cancels the video on the server, when nothing at all has changed there for 20 minutes, when the server has not answered for 5 minutes, or after 6 hours. Stop during the call, a cancelled job and a failed call also cancel the video on the server, so it does not keep the GPU busy. A request to make a video is never repeated: if its answer is lost, Harness finds the video by its seed and cancels it, and a call that is stopped before the answer still waits a few seconds for it, to cancel the video it names. A server that restarts forgets its videos; the call then ends with that reason and can be made again. If Harness itself restarts, the call ends as interrupted; after a hard stop the server may still finish a video that nobody collects.

The file is read only when the server calls it finished, must be an MP4 of at most 256 MiB, and is read again up to twice when the connection breaks. The server writes the whole request into the file's metadata, prompt included; Harness empties that metadata before it stores the file, and leaves picture and sound as they are. A failure carries the server's own reason where it gives one.

## Generated audio

`generate_audio` makes music or a sound effect with the instance's [music or sound-effect default](providers.md#stable-audio), and the clip plays where the agent called the tool: after what it wrote or said before the call and before what comes after it, in the web, a Cloak text channel and a Cloak voice channel alike. It is offered only while one of those defaults is configured and enabled, after the other tools, so conversations without one keep their tool list and continuation fingerprints unchanged.

```json
{"prompt":"Upbeat chiptune jingle, 140 BPM, square lead and arpeggios","kind":"music","duration_seconds":12}
```

`prompt` (1–2,000 Unicode scalar values), `kind` (`music` or `sound_effect`) and `duration_seconds` are required: music is 1–380 s and a sound effect 1–30 s. `source`, `strength`, `section_start` and `section_end` make the clip from existing audio ([Audio sources](#audio-sources)). `seed` (0–2,147,483,647) reproduces an earlier result with the same prompt; without it the server picks one, and the receipt reports it when the server does. For music only, `negative_prompt` lists sounds to avoid and needs `guidance` above 1 (1–8, default 1, the model's recommended value), the servers' own rule. The description puts precision first. It offers a sound only when the person asks to hear one, or when a scene or game the agent is running reaches one: music (including a fanfare or lullaby), humming or whistling, a beat, ambience, a sound effect or imitation, with examples ("it's too quiet in here, put something on", "what does X sound like?", "set the scene", the bard picks up her lute). Everything words can do stays words: jokes, puns, stories, poems, tributes, praise, speech, recommendations, describing a sound, figures of speech. When in doubt, the agent uses words. The description says the clip plays exactly where the call sits, in chat and voice, so the agent writes up to the moment, calls the tool where the sound belongs and carries on, never announcing, pointing to or describing it. It keeps the limits, the no-lyrics note, that generation takes seconds to minutes, and that cancelled work may still run on the server. The receipt repeats it: `delivery` is `here`, and `playback` says "It has just played for the listener, right after what you wrote before this call (you have not heard it). They already have that text: write only what comes next, as if the sound just happened; never refer to, announce or describe it."

Measured on a Gemma model served on an NVIDIA GB10 (`gemma4-26b-a4b`, thinking off, the real 39-tool Cloak voice catalog, 12 subtle cues and 22 near misses including 4 held-out figures of speech, two repetitions):

| | Cues called | Near misses called | Follow-ups announcing the clip |
|---|---|---|---|
| this wording | 8/24 | 2/44 | 0/8 |
| the previous wording | 12/24 | 2/44 | 10/12 |

Both near misses were "sing the praises of my new coffee maker", which every wording tried also turned into music; the owner accepts a song there, and accepts the one comic drum roll before a joke seen with thinking on. Fewer cues is the accepted cost of not sounding off unasked.

The clip is stored as **Ogg Opus at 128 kb/s** (`music.ogg` or `sound-effect.ogg`, `audio/ogg`), at most 10 MiB. The servers return WAV (Medium writes 44.1 kHz stereo float32, 21 MB a minute; 380 s is 134 MB, over every attachment limit), and the server image already has ffmpeg. Measured on a 60 s clip of real Medium output (one thread, three runs each): Opus 128 kb/s 0.86 MB in 0.53–0.54 s, Opus 96 kb/s 0.62 MB in 0.49–0.51 s, FLAC 7.4 MB in 0.13 s, MP3 192 kb/s 1.44 MB in 0.71–0.74 s. FLAC would keep the samples but a long track would not fit a Cloak attachment; Opus at 128 kb/s keeps 380 s near 6 MB at a cost far below the generation itself. The receipt records the attachment, kind, measured duration and seed, never the audio.

A failure says what happened and whether anything may still run on the server: no enabled default for the kind, a base URL that is not the type's Gradio server (checked before anything is queued; Settings → Providers shows such a provider as unavailable and says which server the address is, see [Stable Audio](providers.md#stable-audio)), `401`/`403` (credential) or `404` (base URL), an unreachable server, a full queue, the server's own refusal (quoted as data), the provider timeout, or a clip that is not the requested length.

Like every tool's file, the clip is published on the agent's next message, the text written after the call; each surface presents it at the call instead:

- **Web.** The transcript shows a player right after the call (outside its collapsible tool group, `GET /api/tool-executions/{id}/audio`), between the text before and after it. Attachments carry `sourceToolExecutionId`, so the message the clip is published on leaves it out; when the window no longer holds the call, the clip shows on that message. When the transcript saw the call finish within the last 30 seconds (a live run, not a reconnect's snapshot of a call that finished while the page was away) while the page is visible, the clip starts by itself; clips whose calls finish while an earlier clip plays wait for it to end, so they play one after another, as in voice. A browser that refuses autoplay before any user gesture leaves the visible player. History never plays by itself.
- **Cloak text.** The clip leads the message it is published on: the bridge sends it first, as its own message, then the text ([Cloak](channels.md#generated-audio)).
- **Cloak voice.** The reply is spoken while it is written, and each clip plays when its call has finished, between the speech before and after it ([Incremental speech](channels.md#incremental-speech)); a reply delivered after its run ended speaks from the text that leads up to the first clip ([Cloak voice](channels.md#generated-audio)).

### Audio sources

`source` makes the clip from existing audio instead of from nothing ("make a new version of that track", "turn my humming into an orchestra", "a lo-fi version of this link", "a remix of the song that just played"). It is one string, in one of four forms:

| `source` | What it is | Where it comes from |
|---|---|---|
| `last_clip` | The newest clip `generate_audio` made in this conversation ("a new version of that track"). | Its stored copy in the workspace. Accepted but not named in the tool's description: naming it there (round 46) made gemma4 garble "play this link" into a textual, uncalled `cloak_music` call, so the description keeps its earlier wording until the tool-tuning campaign revisits it. |
| a workspace path, such as `.harness/outbox/<id>/music.ogg` | Any file in the agent's workspace with audio ffmpeg can read: a clip `generate_audio` made earlier (its receipt's `workspace_path`), a user's upload or a channel's file (the turn's `[Harness attachments]` list gives its workspace path), a `tts` file, a video (its first audio stream), or a file the agent made. | Copied from the workspace (the same path rules as `attach_file`), at most 256 MiB. A bare file name that is not at the workspace's root names the conversation's newest attachment of that name. |
| an `http://` or `https://` link | A YouTube or YouTube Music link, accepted exactly when Cloak's [`/play`](channels.md#voice-music) would play it: a video link is that video, a playlist link without one is its first song. | `audio-source.mjs` beside the bridge, run as its own process: it uses `/play`'s own link rule (`playLinkVideo`, `youtubeLink`) and downloader (`createYtDlpDownloader`), so the same limits apply (no live streams, at most 2 hours and 96 MiB, 10 minutes) and a change to what `/play` accepts changes this too. It does not need a Cloak account. |
| `played`, `played:N` | The song the bot is playing or just played in this conversation's voice room (`played:2` is the one before it, up to `played:10`). | The bridge remembers the last 10 tracks that started playing (metadata only: video id, title, length, requester, room; in memory, lost on restart; the files themselves are deleted after play, as before). Harness asks the bridge for track N of those that played in a room this conversation is bound to, then downloads that video again by its id with `audio-source.mjs`. `cloak_music` `status` lists them as `recently_played`, numbered as `played:N`, with the requester shown under the same rule as the queue's. |

`played` needs a conversation bound to an enabled Cloak voice channel and an active Administrator owner, as the Cloak tools do; the bot need not still be in the room. Nothing outside the conversation's own rooms is reachable. Speech in the voice room is not a source: a speaker's audio is not retained ([Live voice context](channels.md#live-voice-context)); the owner removed a `speech:NAME` form on 2026-11-17 because the music provider keeps uploads for about a day.

How the clip uses the source:

- **Variation** (the default): the whole clip is the source remade in the prompt's style. `strength` (0–1, default 0.65, the server's) is how far it moves from the source: lower keeps more. The source must be at least `duration_seconds` long (within 0.1 s); a longer source is cut to that length from its start.
- **Section**: `section_start` and `section_end` (`0 <= start < end <= duration_seconds`; `section_end` defaults to `duration_seconds` when only `section_start` is given, while `section_end` alone is refused) regenerate only that part and keep the source elsewhere; a section that runs past the source's end extends it, so "make it 20 s longer" on a 20 s clip is `duration_seconds` 40 and `section_start` 20 (`section_end` 40 is implied). The source must reach `section_start`, and, when the section ends before the clip does, the clip's end. `strength` does not apply. Measured on a Stable Audio 3 Medium server (2026-11-16, seed 7): a section in the middle of a 10 s source (4–7 s) and an extension of a 10 s source cut from a longer track (10–20 s) came out at the track's level (RMS 3,778 and 3,378 against 3,640 for the original's own 10–20 s); but extending a whole 6 s generated clip, whose last second fades out (RMS 462), continued that fade as near-silence (RMS 3–7 for 6–10 s, 146 when the section started at 4 s). The model continues what it hears at the boundary, so extending a clip that ends in a fade gives quiet audio; a variation, or a new clip, suits "make it longer" for such a clip better.

Invalid combinations are refused before anything is fetched: `strength` or a section without `source`, `section_end` without `section_start`, both `strength` and a section, a section outside the clip. A source that is too short is refused after decoding, with the length it has and what would fit ("The source is only 6 s long: ask for duration_seconds 6 or less, or keep it and continue it from section_start 6."). Every source failure ends "No audio was generated." and nothing reaches the provider: a missing or unreadable file, a file without audio, a link `/play` would refuse, a failed or too-long download (yt-dlp's reason, bounded), no voice binding, nothing played yet. A source works only with a Stable Audio music provider; a sound-effect provider refuses one ([Stable Audio](providers.md#stable-audio)).

Every source is decoded by ffmpeg to the 44.1 kHz stereo 16-bit WAV the servers take, cut to `duration_seconds` (at most 67 MB), held in Harness's memory (read from ffmpeg's standard output) and uploaded from there ([Stable Audio](providers.md#stable-audio)); the provider keeps its copy of the upload under its own policy (Gradio's default deletes uploads once they are a day old). A workspace file's copy or a download is decoded from a private directory under the server's temporary directory (memory-backed in the deployment), with only ffmpeg's `file` protocol allowed (so a playlist or reference file cannot make it open anything else), and that directory is deleted as soon as the source is decoded or has failed. At most two sources are resolved at once, and a decode has 2 minutes. The receipt's `generation` adds `mode` (`variation` with `strength`, or `section` with `section_start` and `section_end`) and `source`: its `kind` (`last_clip`, `file`, `link`, or `played`), the `reference` as given, the `workspace_path` a `last_clip` or bare file name resolved to, what was learnt about it (a link's or played track's `title` and `url`, a played track's `requested_by` under the queue's rule) and `seconds_used`. Never audio.

## Speech

Speech-to-text and text-to-speech have independent explicit defaults. The supported OpenAI-compatible adapters use bounded transcription multipart input and bounded WAV synthesis, with provider-neutral stream contracts. A compatible local endpoint can supply them; Core does not need a vendor-specific branch.

The base URL is the server's address without `/v1`: Harness posts to `{base}/v1/audio/transcriptions` (multipart `file`, `model`, `response_format=json` and an optional `language`) and `{base}/v1/audio/speech` (`model`, `input`, `voice`, `response_format=wav`). Text-to-speech also needs a **Default voice** (at most 500 characters). Limits: 25 MiB of audio either way, 4,096 characters of text per synthesis, a 64 KiB transcription response, and a reply that must be a complete WAV. Neither type has a model list. Their health check, which Settings → Providers shows as the provider's status (`GET /api/providers/{id}/status`), is one `GET {base}/v1/models` with the provider's credential and a deadline of 3 s (the provider's request timeout when shorter). The OpenAI speech API has no health route and many speech servers have no model list, so an HTTP answer below 500 counts as reachable, `404` included; unavailable, with the reason, is a server that cannot be reached (the name did not resolve, the connection or TLS failed), no answer in time, a stored credential that cannot be read, `401`/`403` (the credential is refused) and any `5xx` (the server is responding with an error; the status is named). It therefore catches a wrong host, port or credential, not a wrong path prefix, model or voice: those show at the first use. A failed health check pauses nothing and opens no [provider outage](providers.md#provider-outages). A failure at use says which provider (speech-to-text or text-to-speech), the HTTP status, and for `401`/`403` (credential), `404` (base URL), an unreachable server or a request timeout what an Administrator can check; with no enabled default it says to set one in Settings → Providers.

For the configured Chatterbox provider, enable **Remove asterisks from speech text**
(`configuration.removeAsterisks: true`) if it reads `*` aloud. This optional strict
Boolean defaults to absent/false and does not select a provider or voice. It removes
every ASCII `*` from the outgoing request only, including asterisks in code or math;
all other characters and whitespace are retained. For example, `*in a low tone* Hello`
becomes `in a low tone Hello`. Words and native bracketed cues such as `[laugh]` and
`[chuckle]` are not interpreted, mapped, or removed. This setting does not infer tone
or promise a model's audible behavior. The original message/tool input stays intact.
If removing asterisks leaves only whitespace or no text, synthesis fails before HTTP.

The `tts` tool creates a normal attachment from bounded generated audio. Channel voice additionally applies speaker authorization, utterance limits and playback-state rules described in [Channels](channels.md#voice), and synthesizes a reply sentence by sentence while it is written ([Incremental speech](channels.md#incremental-speech)): one request per segment, segments sized by the reply's measured synthesis rate and made two ahead of playback. Successful synthesis is not proof that a remote room heard the complete response; room changes or interrupted playback can remain indeterminate. Transcriptions and synthesis text use validated Unicode/persistence boundaries.

Audio media types and filenames must be valid before constructing a provider request. Duplicate
transcription text/language fields and invalid recognized metadata fail explicitly; missing, null
or blank optional language is unknown. Image prompts likewise retain valid Unicode scalars;
invalid text is rejected before serialization rather than changed into replacement characters.

## Verification

Use `npm --prefix web run test:media` with installed web/browser-runtime dependencies, FFmpeg and Chromium. It tests the actual preview component through a temporary Vite server and mocked owner-scoped media endpoints; external origins are blocked. `HARNESS_TEST_CHROMIUM_EXECUTABLE` selects an already installed compatible browser. The test does not install dependencies, contact a model or prove the model’s temporal understanding.

## Implementation reference

[`MediaViewTool.cs`](../src/Harness.Server/MediaViewTool.cs); [`ToolMediaPreviews.cs`](../src/Harness.Server/ToolMediaPreviews.cs); [`VideoMediaReader.cs`](../src/Harness.Server/VideoMediaReader.cs); [`AttachmentEndpoints.cs`](../src/Harness.Server/AttachmentEndpoints.cs); [`AttachmentStaging.cs`](../src/Harness.Server/AttachmentStaging.cs); [`ManagedAttachmentRetirement.cs`](../src/Harness.Server/ManagedAttachmentRetirement.cs); [`Automatic1111ProviderAdapter.cs`](../src/Harness.Server/Automatic1111ProviderAdapter.cs); [`ProviderImageGeneration.cs`](../src/Harness.Server/ProviderImageGeneration.cs); [`VideoGenerateTool.cs`](../src/Harness.Server/VideoGenerateTool.cs); [`ProviderVideoGeneration.cs`](../src/Harness.Server/ProviderVideoGeneration.cs); [`Automatic1111Video.cs`](../src/Harness.Server/Automatic1111Video.cs); [`ProviderAudioGeneration.cs`](../src/Harness.Server/ProviderAudioGeneration.cs); [`StableAudioProviderAdapter.cs`](../src/Harness.Server/StableAudioProviderAdapter.cs); [`OpenAiSpeechProviderAdapters.cs`](../src/Harness.Server/OpenAiSpeechProviderAdapters.cs); [`GenerationProviderFailures.cs`](../src/Harness.Server/GenerationProviderFailures.cs).

[Documentation index](README.md) · [Project README](../README.md)
