# Local Kev expression benchmark

The tested checkpoint is [Kev 0.8B](https://huggingface.co/jaredpalmer/kev-0.8b/tree/9a45d25eb2ab761841196625383fa1dff0e56c1e) on the pinned [Qwen3.5-0.8B base](https://huggingface.co/Qwen/Qwen3.5-0.8B-Base/tree/dc7cdfe2ee4154fa7e30f5b51ca41bfa40174e68). Use the [native Kev source revision](https://github.com/jaredpalmer/kev/tree/0588f85f17efe63b02b759afce26e2a40e5fad52). The launcher verifies the checkpoint hashes, scoped source checkout and tested package versions. It starts the upstream server on loopback over HTTP and leaves the native `/v1/systemone` request and response unchanged.

The recorded run used x86-64 Linux, Python 3.12.13 and CUDA 12.8 wheels. Provision the packages checked in `serve_kev.py` in an isolated environment with the upstream serving dependencies. Fetch the base into a Hugging Face cache and download the adapter to its own directory. The launcher stays offline at runtime. The launcher uses the published calibration, enables fused kernels, and disables CUDA graphs and prefix caching. It preserves a configured `KEV_API_KEY` and sets the model options independently of inherited `KEV_*` settings.

```bash
git clone https://github.com/jaredpalmer/kev.git "$KEV_CHECKOUT"
git -C "$KEV_CHECKOUT" checkout --detach 0588f85f17efe63b02b759afce26e2a40e5fad52
hf download Qwen/Qwen3.5-0.8B-Base \
  --revision dc7cdfe2ee4154fa7e30f5b51ca41bfa40174e68 --cache-dir "$HF_CACHE"
hf download jaredpalmer/kev-0.8b \
  --revision 9a45d25eb2ab761841196625383fa1dff0e56c1e --local-dir "$KEV_ADAPTER"
python scripts/zonos-expression/serve_kev.py \
  --checkout "$KEV_CHECKOUT" --adapter "$KEV_ADAPTER" --hub-cache "$HF_CACHE" \
  --triton-cache "$TRITON_CACHE" --port 46125
```

For a separate native timing check, run from the Harness checkout while the service is idle. The first request warms the input shape. The subsequent JSONL output records the exact returned scores, distributions, normalized axes and wall time. It uses the repository's application manifest and passes only `speech` and `message_being_answered` from each case. The cold or busy app path needs its own measurement.

```bash
python scripts/zonos-expression/score_native.py \
  --endpoint http://127.0.0.1:46125/v1/systemone --model kev-latest \
  --manifest src/Harness.Server/VoiceExpressionQuestions.json \
  --input scripts/zonos-expression/dev.jsonl --output /tmp/kev-expression-dev.jsonl
```

Set `Channels:VoiceExpression:Endpoint` and `Channels:VoiceExpression:Model` to those endpoint and model values for the Harness integration. Calibration belongs in `Channels:VoiceExpression:Calibration`, where it maps the continuous scores after the model responds.

## Verified warm Kev configuration

Use the pinned native CUDA runtime and checkpoint with the embedded
`src/Harness.Server/VoiceExpressionQuestions.json`. The development-derived
`kev-canonical-calibration.json` records the calibration and the question manifest
digest. Map its gain, biasMix, deadzone, and neutral fields into
`Channels:VoiceExpression:Calibration` for the app.

The tested client configuration used a 1000 ms expression deadline. The opt-in
application benchmark exercised one and two concurrent decisions with the real
Zonos speech request, fresh delivery contexts, and a fake player. Two slots let
both replies obtain expression without an app queue. Set
`Channels:VoiceExpression:MaxConcurrentDecisions=2` only for a backend sized
and tested for overlapping requests. The default stays at one for other models.

The paired benchmark estimates first sound from the delivered PCM waveform and
the outbox worker timing. It does not reproduce bridge transmission, audio
device buffering, GPU tenant contention, or cold scorer startup.

## Jev-Style 2B-v4 evaluation

Set `Channels:VoiceExpression:Variant=jev2` and point the decision endpoint to
the native `/v1/systemone` route serving the Jev-Style 2B-v4 checkpoint
`c9504148dae7f7a43d67a5782f12a015a4b4022c`. The variant requests
`jev-style-2b-decision-v4` and uses the embedded Jev2 questions and matching
calibration. Harness makes one decision per spoken reply. The resulting
continuous strengths apply to the reply's existing synthesis chunks.

Jev2 evaluates all 13 questions. For signed controls, level 2 is neutral and
the two levels on either side support opposing directions. For a named
emotion, level 0 is neutral and the other four levels support applying it.
A control qualifies when its calibrated strength has magnitude above 0.10
and more than half of the ordinal probability mass supports its direction.
Harness sends the strongest qualifying control at its calibrated strength.
Directional support breaks ties, followed by the fixed order of the axes.
When none qualifies, the provider uses its ordinary delivery. An approved
quiet-output choice takes precedence and sends only the gain adjustment.

The selector currently sends at most one named control. Before adding a
partner, compare it with the same primary strength on the same voice, text
and seed. In Claudia listening comparisons, adding `happy` to positive
`arousal` made celebration sound overdone; the listener judged slower pace alone and slower
pace plus `calm` similarly patient, but heard degraded, noisier audio with
the extra `calm` control.

For offline expression-only scoring, run the native scoring command above with the Jev2
model ID, endpoint, and `src/Harness.Server/VoiceExpressionJev2Questions.json` manifest.
Retain its reported manifest digest alongside the JSONL. To evaluate the sparse
control the returned probabilities support for each synthetic development case, run
`python scripts/zonos-expression/evaluate.py --jev2-native jev2=/tmp/jev2-expression-dev.jsonl`.
The evaluator reads all five probabilities per control and applies the embedded
calibration before grading. The latency report counts native requests over one second.
Actual deliveries also depend on the application deadline and available decision slots.
Use `--prediction` for files that already contain the final control values. In the opt-in application benchmark, synthetic trial
records include the bounded raw decision JSON as `nativeDecisionBase64` so its
ordinal evidence can be replayed without another model call.

The evaluation launcher checks the model files and installed packages before
starting the native BF16 CUDA server on loopback. Provision an isolated Python
environment with the versions in `serve_jev2.py` and fetch the pinned snapshot.
Use the untouched snapshot and trusted package installs. The launcher checks the
manifest and every listed runtime file. The package checks and native server
use Python isolation, which ignores
`PYTHONPATH` and user-site packages.
CUDA graphs are off in the measured configuration.

```bash
hf download chaoliangUNSW/Jev-Style-2B-Decision-v4 \
  --revision c9504148dae7f7a43d67a5782f12a015a4b4022c --local-dir "$JEV2_MODEL_DIR"
python -I scripts/zonos-expression/serve_jev2.py \
  --model-dir "$JEV2_MODEL_DIR" --triton-cache "$JEV2_TRITON_CACHE" --port 46126
```

Both FLA 0.6.0 packages can be present in this environment to use the tested
fused Gated DeltaNet path. Keep the Triton cache across restarts. The launcher
loads the model and makes one synthetic decision on its native worker using
the embedded Harness questions before opening the loopback listener. Startup
includes this warmup. A later request shape can still require kernel
compilation. Harness uses the voice profile when a decision misses its deadline.

### Quiet output level

On an evaluation provider that advertises `output_gain` in `/openapi.json`,
enable its **Zonos quiet output gain** option and start the Jev2 launcher with
`--warmup-output-gain`. This warms the additional request shape on the same
worker before binding. With an admitted source message, the reply decision
can lower the level when the source explicitly asks for quieter speech or a
whisper. Harness uses a linear gain of 0.5 for that action and applies it to
each of the reply's existing chunks. The provider scales the synthesized
audio before encoding, and its codec context still uses the generated speech.

Harness checks `X-Output-Gain` for each requested gain. Playback uses the
valid returned audio if the acknowledgement is missing or mismatched. The
delivery activity records the number of unacknowledged chunks.
