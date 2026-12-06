# Offline group voice admission replay

Run the commands from the repository root using PostgreSQL's `psql` and Python 3.12 or newer. The replay reads one multi-user voice binding, reconstructs a scene for each retained utterance, and compares a local decision model with the recorded admission decision. It uses an offline model checkpoint or a self-hosted decision endpoint on a literal private or loopback address. Live Harness configuration is outside this workflow.

## Freeze the scenes and labels

Schema 52 exports actual admission decisions and any stored Sidechat score. It exposes recorded overlap and original
speech duration when available. Room presence is process-local, so a historical export leaves the room observation
unknown. Keep any pre-migration Audience comparisons as private replay artifacts rather than copying earlier
per-person probabilities into a Sidechat score.


Configure `psql` for the authorized database and specify the owner and binding UUIDs and a UTC interval. The export uses a read-only snapshot. Create the capture outside the checkout with restrictive permissions. Keep each binding in its own scene file so that session counts have a single time line.

```sh
umask 077
replay_dir=$(mktemp -d)
psql -X \
  -v owner_id="$owner_id" -v binding_id="$binding_id" \
  -v start_utc="$range_start" -v end_utc="$range_end" \
  -f scripts/voice-admission-replay.sql > "$replay_dir/scenes.jsonl"
```

Keep only a successful export and record its digest and query inputs privately. It contains transcript text even though speaker identifiers are pseudonyms. The reconstruction uses the current agent name and retained event dispositions and approximates the information available before a historical decision. It excludes revised or deleted messages and withholds the words of replies without confirmed completed playback. The baseline describes what Harness did. It is independent of the intent label.

The retained-scene export groups by binding. It cannot reconstruct the current live policy across route-generation or conversation changes, or recover the exact participant names and audible playback phase at an utterance. Use the recorded decision and score as historical observations. The `reference_only` sidecar preserves the earlier Audience rule's input for independent comparisons, including unconfirmed question text that the current live shortcut rejects.

The replay preserves the original benchmark's playback timing. Since schema 54, the live bridge can identify the exact reply still waiting to send its first audio when it emits an utterance. The live scorer excludes that reply from what the speaker could have heard. Earlier receipts have no such observation, and the historical replay does not apply it.

For a frozen training sample, pass `target_ids` as a PostgreSQL UUID array. This filters target events while retaining their prior conversation history. Verify every selected ID appears in the export. Use complete sessions to measure false wakes per room-hour.

For a speaker-name experiment, add `-v include_display_names=true` and keep a separate scene file. This adds up to 40 code points of the native display name stored with each human utterance. The pseudonymous speaker and addressee identifiers still link turns, even when people have identical names or rename themselves. The export contains participant names and belongs on the private evaluation host.

Use adjudicated labels in a private JSONL file with one object per event ID and a `label` of `respond`, `ignore`, or `unknown`. Use `respond` when the speaker was addressing the agent and expected it to take the next turn. Use `ignore` for human-to-human speech, room chatter, comments about the agent, and remarks that close an exchange. Use `unknown` for genuinely ambiguous turns. Keep the label source and review protocol with the results. An agent reply can be useful context for judging subsequent utterances, but its occurrence cannot establish that the original utterance warranted a reply.

Choose development and holdout windows on whole-session boundaries before scoring or tuning. The reporting tool starts a new session after a gap longer than 20 minutes. The holdout should include sessions with genuine unnamed follow-ups and stretches of ordinary group conversation. Record the full interval and the session hours, including quiet portions of each session. Sparse positives or a single false-wake episode can leave the comparison inconclusive.

## Score and compare

For an already running local System One service, supply its literal LAN endpoint and the exact served model ID. Record the runtime and checkpoint identities in `--identity` for each run. Local Laya scoring instead takes the local checkpoint directory as `--model` and uses `--device` without `--endpoint`.

```sh
python3 scripts/voice-admission-replay.py score \
  --scenes "$replay_dir/scenes.jsonl" --output "$replay_dir/kev.jsonl" \
  --endpoint http://127.0.0.1:8008/v1/systemone --model "$served_model" \
  --identity "$runtime_and_model_revision" \
  --prompt exchange --context 4 --options 3 --order mean --form target-first

python3 scripts/voice-admission-replay.py tune \
  --scenes "$replay_dir/scenes.jsonl" --predictions "$replay_dir/kev.jsonl" \
  --labels "$replay_dir/labels.jsonl" --start "$dev_start" --end "$dev_end" \
  --policy guarded > "$replay_dir/tuning.json"

python3 scripts/voice-admission-replay.py compare \
  --scenes "$replay_dir/scenes.jsonl" --predictions "$replay_dir/kev.jsonl" \
  --labels "$replay_dir/labels.jsonl" --start "$holdout_start" --end "$holdout_end" \
  --policy guarded --threshold "$selected_threshold" > "$replay_dir/holdout.json"
```

The flags above illustrate one candidate. Use development results to choose its prompt, context, option order, policy, and threshold, then freeze them before opening the holdout. An interaction scored with `--order mean` uses both orders. Review the score gap and count the added inference work. `--continuation-seconds` tests a policy that scores follow-ups after confirmed agent playback addressed to the same speaker. Batched local execution or concurrent HTTP tests offline throughput. A live replacement also needs singleton timing under concurrent room traffic with its actual request path, timeout, and failure behavior.

To reproduce the original Sidechat continuation benchmark, install its standalone Python reference and the `agent-1x` int8 checkpoint in the private replay directory. The production server embeds its own CPU scorer. The separate `voice-sidechat-setup.sh` prepares a Pipecat reference HTTP service with a different Python module layout. The following commands use Git, curl and uv from the Harness repository root:

```sh
runtime_revision=d73b0d176a6c953c6762f7705510f2bbaf841cb4
model_revision=06f691ec63b3a4b6a522116d555156ac81e2e31f
sidechat_checkpoint="$replay_dir/agent-1x"
(
  set -eu
  git init -q "$replay_dir/sidechat-runtime"
  git -C "$replay_dir/sidechat-runtime" fetch --depth 1 https://github.com/pipecat-ai/sidechat.git "$runtime_revision"
  git -C "$replay_dir/sidechat-runtime" checkout -q --detach "$runtime_revision"
  uv venv --python 3.12 "$replay_dir/venv"
  uv pip install --python "$replay_dir/venv/bin/python" "$replay_dir/sidechat-runtime" \
    'onnxruntime==1.31.1' 'numpy==2.5.5' 'tokenizers==0.23.1'
  mkdir -p "$sidechat_checkpoint"
  for file in MANIFEST.json config.json tokenizer.json context-int8.onnx line-int8.onnx; do
    curl -fsSL --retry 2 --max-time 180 \
      "https://huggingface.co/pipecat-ai/sidechat/resolve/$model_revision/agent-1x/$file" \
      -o "$sidechat_checkpoint/$file"
  done
)
```

After setup completes successfully, score locally with the same continuation limits used for comparison. The adapter verifies the manifest's file sizes and hashes and selects the CPU provider. The longer solo window applies when none of the last eight utterances came from another human.

```sh
"$replay_dir/venv/bin/python" scripts/voice-admission-replay.py score-sidechat \
  --scenes "$replay_dir/scenes.jsonl" --output "$replay_dir/sidechat.jsonl" \
  --model "$sidechat_checkpoint" --identity "$runtime_revision/$model_revision" \
  --context 8 --threads 1 --continuation-seconds 10 --solo-continuation-seconds 60
```

Compare the number of correct unnamed wakes and false wakes per room-hour at the frozen threshold. Explicit calls bypass the candidate and are excluded from these counts. Report unknown wakes and the session-level paired intervals alongside point results. The historical target for false wakes attributable to unnamed admission was under 0.1 per hour. Consider the uncertainty of both false-wake rates and recall. A confidence interval overlapping zero for the difference leaves parity unresolved.

### Compare with the pre-cutover Audience rule

The default comparison uses the recorded admission decision. For sessions that span changes in admission policy, evaluate the pinned pre-cutover rule at the applicable threshold. Export the reference sidecar from the same retained corpus. Keep it private and use it only with the native rule exporter. It can include reply text that had not finished playing at the time of an utterance.

```sh
psql -X \
  -v owner_id="$owner_id" -v binding_id="$binding_id" \
  -v start_utc="$range_start" -v end_utc="$range_end" -v reference_only=true \
  -f scripts/voice-admission-replay.sql > "$replay_dir/reference.jsonl"

HARNESS_VOICE_REPLAY_SCENES="$replay_dir/scenes.jsonl" \
  HARNESS_VOICE_REPLAY_REFERENCE="$replay_dir/reference.jsonl" \
  HARNESS_VOICE_REPLAY_BASELINE="$replay_dir/audience-current.jsonl" \
  HARNESS_VOICE_REPLAY_THRESHOLD="$audience_threshold" \
  dotnet test --project tests/Harness.Server.Tests -- \
  --filter-method 'Harness.Server.Tests.AudiencePrivateParityTests.ExportVoiceReplayBaseline'
```

The legacy native Audience oracle and its source are in commit `9761417a`. Run the test command from a detached worktree at that commit and use a securely scoped pre-migration export when reproducing historical comparisons. The current exporter reads committed decisions directly.


To evaluate a model-only replacement, use `--policy reference` with this native baseline. It applies the existing crowd, playback, and third-person guards to the candidate and preserves the question shortcut when inference succeeds. Use `--policy reference-first` to evaluate moving that shortcut before inference, including when a continuation limit skips scoring. Use `--policy reference-gates` to measure the candidate with the same guards and without the shortcut. Keep the chosen policy fixed for the holdout.

The preserved shortcut admits at every valid threshold, including 1.0. Tuning reports no feasible threshold if those wakes alone exceed the budget. With `--continuation-seconds`, the window narrows the candidate's score-based admissions and the native shortcut still applies.

### Include the bridge's overlap observation

For a policy that uses overlapping speech, export the flag from the same owner, binding, and UTC interval as the scenes. Keep the sidecar private and verify that its event IDs and timestamps match before comparison.

```sh
psql -X \
  -v owner_id="$owner_id" -v binding_id="$binding_id" \
  -v start_utc="$range_start" -v end_utc="$range_end" \
  -f scripts/voice-admission-overlap.sql > "$replay_dir/speech-activity.jsonl"
```

The flag records whether another allowed speaker was talking when the target utterance ended. Missing telemetry stays `null` and duplicate activity matches cause an export error. `--speech-overlap "$replay_dir/speech-activity.jsonl"` requires complete Boolean evidence for the selected comparison. The bridge captures the flag before transcription. Live Sidechat reads it from the inbound receipt when present, and the activity log is written separately.

## Screen new sessions for adjudication

For a new comparison, send a blind reviewer the union of utterances the baseline or candidate would wake on at the frozen operating point. This covers candidate-only and baseline-only wakes and the agreed wakes needed for absolute false-wake counts. Review the same fixed population and avoid showing the reviewer the candidate, its confidence, or the historical admission outcome. Keep an independently chosen probability sample from utterances both systems would leave alone to estimate shared misses. Record which sampling stratum each label came from, its inclusion probability, and the original number of rows in each stratum.

Unlabelled rows stay unlabelled. An agreement to keep listening does not establish speaker intent. The `compare` command expects labels for every unnamed row in the selected window. A risk-set sample can establish paired differences if every disagreement is reviewed, but an absolute recall estimate from a sample of both-listen rows requires its sampling weights. Use fully labelled sessions for the CLI's recall comparison. Keep unresolved ambiguous labels visible and check whether resolving them either way changes the decision.

A local TensorFold teacher can produce provisional labels to prioritize review. Supply a presampled JSONL of `{id, scene}` records and preserve the manifest from stdout. The teacher sees scene fields and batch-local keys only. Evaluate the teacher on examples with independent labels before relying on it, including identical utterances with different intended listeners and nearby speech during or after an agent reply. Two prompts against the same checkpoint can share the same errors.

```sh
python3 scripts/voice-admission-label.py "$replay_dir/sample.jsonl" "$replay_dir/provisional.jsonl" \
  --endpoint http://192.168.1.50:8888/v1/chat/completions --model gemma4-26b-a4b \
  --rubric recipient --max-rows 64 --batch-size 1 > "$replay_dir/provisional-manifest.json"
```
