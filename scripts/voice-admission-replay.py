#!/usr/bin/env python3
"""Replay private, ordered voice admission scenes against a self-hosted decision model."""

import argparse
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from functools import partial
import hashlib
import http.client
import ipaddress
from itertools import batched, groupby
import json
import math
import os
from pathlib import Path
import random
import statistics
import tempfile
import time
from urllib.parse import urlsplit


SCORING_INSTRUCTIONS = {
    "address": "Who is the current speaker addressing in the current utterance?",
    "reply": "Does the current speaker expect the voice agent to answer now? "
             "A follow-up in an ongoing exchange with the agent can be addressed to it without its name.",
    "exchange": "Identify which conversation the current utterance continues. "
                "Use the speaker and their most recent exchange. A remark about the agent, "
                "a question to the room, or an exchange between humans should not wake the agent.",
}

OPTION_TEXT = {
    "respond": "The speaker addresses the agent and a reply from it is expected.",
    "ignore": "The speaker is talking to someone else, addressing the room, or making a remark without inviting an agent reply.",
    "unknown": "There is insufficient evidence to decide who the speaker is addressing or whether a reply is expected.",
}

LOCAL_NETWORKS = tuple(map(ipaddress.ip_network, (
    "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128", "fc00::/7",
)))


def json_lines(path):
    with Path(path).open(encoding="utf-8") as stream:
        for number, line in enumerate(stream, 1):
            try:
                row = json.loads(line)
                if not isinstance(row, dict):
                    raise ValueError
            except ValueError:
                raise ValueError(f"{Path(path).name} line {number} must be a JSON object") from None
            yield row


def digest(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def timestamp(value):
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if result.utcoffset() is None:
        raise ValueError("timestamps must include an offset")
    return result


def in_window(row, args):
    at = timestamp(row["at"])
    return (args.start is None or args.start <= at) and (args.end is None or at < args.end)


def choice(prompt, option_count, reverse):
    options = list(zip("ABC"[:option_count], OPTION_TEXT.values()))
    if reverse:
        options.reverse()
    return {"gate": {"type": "choice", "instructions": SCORING_INSTRUCTIONS[prompt], "criteria": dict(options)}}


def state_for(scene, context, form):
    # Only conversational input crosses the model boundary. The observed decision, gold label and
    # database identity stay with the replay. The current utterance is distinct from the history.
    state = {key: scene[key] for key in ("agent", "speaker", "utterance")}
    state["utterance"] = " ".join(state["utterance"].split())[:400]
    history = []
    for line in scene["history"][-context:] if context else []:
        entry = {"speaker": line["speaker"], "text": " ".join(line["text"].split())[:400]}
        entry["seconds_ago"] = line["seconds_ago"]
        if "addressed_to" in line:
            entry["addressed_to"] = line["addressed_to"]
        history.append(entry)
    state["history"] = history
    if playback := scene.get("playback"):
        state["playback"] = {key: playback[key] for key in
                             ("state", "started_seconds_ago", "ended_seconds_ago", "addressed_to") if key in playback}
    if room := scene.get("room"):
        state["room"] = {key: room[key] for key in
                         ("roster_source", "present_count", "active_speakers", "crowded") if key in room}
    if form in {"dialogue", "target-first"}:
        target_line = f"Current utterance from {state['speaker']}: {state['utterance']}"
        lines = [f"Voice agent: {state['agent']}"]
        if form == "target-first":
            lines.append(target_line)
        if state.get("playback"):
            lines.append(f"Agent playback: {state['playback']['state']}")
        if form == "target-first" and history:
            lines.append("Earlier utterances, most recent first:")
        for entry in reversed(history) if form == "target-first" else history:
            target = entry.get("addressed_to")
            speaker = f"{entry['speaker']} to {target}" if target else entry["speaker"]
            lines.append(f"{entry['seconds_ago']} seconds earlier, {speaker}: {entry['text']}")
        if form == "dialogue":
            lines.append(target_line)
        return "\n".join(lines)
    return json.dumps(state, ensure_ascii=False, separators=(",", ":"))


def local_endpoint(url):
    endpoint = urlsplit(url)
    if endpoint.scheme not in {"http", "https"} or endpoint.username or endpoint.password or endpoint.query or endpoint.fragment:
        raise ValueError("endpoint must be a plain HTTP(S) URL for a local System One service")
    address = ipaddress.ip_address(endpoint.hostname)
    if not any(address in network for network in LOCAL_NETWORKS):
        raise ValueError("endpoint must use a literal loopback or private LAN address")
    return endpoint


def system_one(args):
    endpoint = local_endpoint(args.endpoint)
    connection_type = http.client.HTTPSConnection if endpoint.scheme == "https" else http.client.HTTPConnection
    headers = {"Content-Type": "application/json"}
    if key := os.environ.get("VOICE_ADMISSION_MODEL_API_KEY"):
        headers["Authorization"] = f"Bearer {key}"

    def predict(state, questions):
        body = json.dumps({"model": args.model, "state": state, "questions": questions}).encode()
        connection = connection_type(endpoint.hostname, endpoint.port, timeout=args.timeout)
        try:
            connection.request("POST", endpoint.path or "/v1/systemone", body, headers)
            with connection.getresponse() as response:
                data = response.read(65537)
                if response.status != 200 or len(data) > 65536:
                    raise ValueError(f"local model invalid response, HTTP {response.status}")
            return json.loads(data)
        finally:
            connection.close()

    return predict


def laya(args):
    # The explicit local checkpoint selects the encoder runtime rather than Laya's default model.
    from laya import Agent

    agent = Agent(str(Path(args.model).resolve(strict=True)), device=args.device, backend="eager")
    if agent.device.type != args.device.split(":")[0]:
        raise RuntimeError(f"Laya loaded on {agent.device}, expected {args.device}")
    if args.batch_size > 1:
        return agent.predict_batch
    return lambda states, questions: [agent.predict(states[0], questions)]


def probability(answer, questions):
    values = answer["answers"]["gate"]["probabilities"]
    if set(values) != set(questions["gate"]["criteria"]):
        raise ValueError("decision response returned unexpected choices")
    if any(type(value) not in (int, float) or not 0 <= value <= 1 for value in values.values()):
        raise ValueError("decision response returned invalid probabilities")
    if not math.isclose(sum(values.values()), 1, abs_tol=0.002):
        raise ValueError("decision response probabilities do not sum to one")
    return values["A"]


def request_score(predict, questions, state):
    try:
        return probability(predict(state, questions), questions)
    except (OSError, http.client.HTTPException, KeyError, TypeError, ValueError, RuntimeError) as error:
        return type(error).__name__


def native_scores(predict, questions, states):
    try:
        values = [probability(answer, questions) for answer in predict(states, questions)]
        if len(values) != len(states):
            raise ValueError("incorrect number of batch answers")
        return values
    except (KeyError, TypeError, ValueError, RuntimeError) as error:
        return [type(error).__name__] * len(states)


def combine_orders(values):
    for value in values:
        if isinstance(value, str):
            return {"error": value}
    return {"score": statistics.mean(values), "order_gap": max(values) - min(values)}


def score(args):
    if args.output.exists():
        raise FileExistsError("prediction destination already exists")
    source_hash = digest(args.scenes)
    model = system_one(args) if args.endpoint else laya(args)
    orders = {"forward": [False], "reverse": [True], "mean": [False, True]}
    prompts = [choice(args.prompt, args.options, reverse) for reverse in orders[args.order]]
    metadata = {"source_sha256": source_hash, "candidate": args.identity, "prompt": args.prompt,
                "context": args.context, "options": args.options, "order": args.order, "form": args.form,
                "batch_size": args.batch_size, "scorer_sha256": digest(__file__)}
    counted = errors = 0
    eligible = (row for row in json_lines(args.scenes) if in_window(row, args))
    with (ThreadPoolExecutor(max_workers=args.batch_size) as pool,
          tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=args.output.parent, delete=False) as output):
        temporary = Path(output.name)
        try:
            print(json.dumps({"metadata": metadata}), file=output)
            for batch in batched(eligible, args.batch_size):
                states = [state_for(row["scene"], args.context, args.form) for row in batch]
                started = time.perf_counter()
                if args.endpoint:
                    by_prompt = [list(pool.map(partial(request_score, model, questions), states)) for questions in prompts]
                else:
                    by_prompt = [native_scores(model, questions, states) for questions in prompts]
                results = [combine_orders(values) for values in zip(*by_prompt)]
                elapsed_ms = 1000 * (time.perf_counter() - started)
                for row, result in zip(batch, results):
                    latency = elapsed_ms if args.batch_size == 1 else None
                    print(json.dumps({"id": row["id"], "latency_ms": latency, **result}), file=output)
                    errors += "error" in result
                counted += len(batch)
                if errors == counted and counted >= 3:
                    raise RuntimeError(f"local model failed all initial decisions ({results[-1]['error']})")
            if not counted:
                raise ValueError("selected window contains no unnamed events")
            if digest(args.scenes) != source_hash:
                raise ValueError("replay scenes changed while scoring")
            output.close()
            os.link(temporary, args.output)
        finally:
            temporary.unlink(missing_ok=True)
    print(json.dumps({"scored": counted - errors, "errors": errors}))


def unique_rows(rows):
    result = {}
    for row in rows:
        key = row["id"]
        if key in result:
            raise ValueError("duplicate event ID")
        result[key] = row
    return result


def counts_at(rows, threshold):
    counts = [0, 0, 0, 0, 0, 0, 0]
    for row, expected, score_value in rows:
        baseline = row["baseline"] == "respond"
        challenger = score_value is not None and score_value >= threshold
        if expected == "respond":
            counts[0] += baseline
            counts[1] += challenger
            counts[2] += 1
        elif expected == "ignore":
            counts[3] += baseline
            counts[4] += challenger
        elif expected == "unknown":
            counts[5] += baseline
            counts[6] += challenger
        else:
            raise ValueError("invalid reference label")
    return counts


def paired_interval(sessions):
    if len(sessions) < 2:
        return None
    has_recall_variation = sum(positive > 0 for _, _, positive, _, _, _ in sessions) >= 2
    has_wake_difference = any(base != candidate for _, _, _, base, candidate, _ in sessions)
    if not has_recall_variation and not has_wake_difference:
        return None
    resampler = random.Random(42)
    recall_deltas, wake_deltas = [], []
    for _ in range(4000):
        base_hit, new_hit, positive, base_wake, new_wake, hours = map(sum, zip(*resampler.choices(sessions, k=len(sessions))))
        if positive and has_recall_variation:
            recall_deltas.append((new_hit - base_hit) / positive)
        if hours and has_wake_difference:
            wake_deltas.append((new_wake - base_wake) / hours)

    def central_interval(values):
        if not values:
            return None
        return [statistics.quantiles(values, n=40, method="inclusive")[index] for index in (0, 38)]

    return {"recall_delta_95": central_interval(recall_deltas), "false_wakes_per_hour_delta_95": central_interval(wake_deltas)}


def read_evaluation(args):
    predictions = json_lines(args.predictions)
    metadata = next(predictions)["metadata"]
    if metadata["source_sha256"] != digest(args.scenes):
        raise ValueError("predictions were made on a different scene file")
    scores = unique_rows(predictions)
    labels = unique_rows(json_lines(args.labels))
    all_rows = sorted(unique_rows(json_lines(args.scenes)).values(), key=lambda row: (timestamp(row["at"]), row["id"]))
    rows = [row for row in all_rows if in_window(row, args)]
    if not rows:
        raise ValueError("selected window contains no events")
    for before, after in zip(all_rows, all_rows[1:]):
        if in_window(before, args) != in_window(after, args) and (timestamp(after["at"]) - timestamp(before["at"])).total_seconds() <= 1200:
            raise ValueError("a replay window boundary splits a voice session")
    if args.baseline:
        reference = unique_rows(json_lines(args.baseline))
        for row in rows:
            baseline = reference[row["id"]]
            row.update(baseline=baseline["baseline"], reason=baseline["reason"])
        metadata["baseline_sha256"] = digest(args.baseline)
    sessions = defaultdict(list)
    session = 0
    for row in rows:
        at = timestamp(row["at"])
        if sessions[session] and (at - timestamp(sessions[session][-1]["at"])).total_seconds() > 1200:
            session += 1
        sessions[session].append(row)
    return metadata, sessions.values(), scores, labels


def permitted_score(row, result, args):
    scene = row["scene"]
    playback = scene.get("playback") or {}
    if args.policy == "guarded":
        if (scene.get("room") or {}).get("crowded"):
            return None
        if playback.get("state") == "in_progress_or_unconfirmed":
            return None
    if args.continuation_seconds is not None:
        elapsed = playback.get("ended_seconds_ago")
        if (playback.get("state") != "completed" or playback.get("addressed_to") != scene["speaker"]
                or elapsed is None or not 0 <= elapsed <= args.continuation_seconds):
            return None
    return result.get("score")


def evaluate_sessions(sessions, scores, labels, args):
    for group in sessions:
        eligible = []
        for row in group:
            if row["reason"] == "call":
                continue
            result = scores[row["id"]]
            expected = labels[row["id"]]["label"]
            eligible.append((row, expected, permitted_score(row, result, args)))
        hours = (timestamp(group[-1]["at"]) - timestamp(group[0]["at"])).total_seconds() / 3600
        yield eligible, hours


def tune(args):
    metadata, sessions, scores, labels = read_evaluation(args)
    rows = []
    hours = 0
    for eligible, duration in evaluate_sessions(sessions, scores, labels, args):
        rows.extend(eligible)
        hours += duration
    _, _, positive, baseline_false, _, _, _ = counts_at(rows, 1)
    if not positive or not hours:
        raise ValueError("threshold selection requires labelled unnamed positives and session hours")
    ordered = sorted((value, label) for _, label, value in rows if value is not None)
    hits = false_wakes = uncertain = 0
    best = None
    highest = ordered[-1][0] if ordered else 0
    if highest < 1:
        best = (0, 0, math.nextafter(highest, 1.0))
    for threshold, group in groupby(reversed(ordered), key=lambda item: item[0]):
        if threshold <= 0:
            break
        for _, label in group:
            hits += label == "respond"
            false_wakes += label == "ignore"
            uncertain += label == "unknown"
        worst_wakes = false_wakes + uncertain
        if worst_wakes > baseline_false or worst_wakes / hours >= args.false_wakes_per_hour:
            break
        candidate = (hits, -worst_wakes, threshold)
        if best is None or candidate > best:
            best = candidate
    print(json.dumps({"metadata": metadata, "policy": args.policy, "continuation_seconds": args.continuation_seconds, "hours": hours,
                      "unnamed_positives": positive, "baseline_false_wakes": baseline_false,
                      "selected_threshold": best[2] if best else None,
                      "candidate_hits": best[0] if best else None}, indent=2))


def compare(args):
    metadata, sessions, scores, labels = read_evaluation(args)
    latencies, gaps = [], []
    observed = []
    baseline_unknown = candidate_unknown = errors = 0
    for eligible, hours in evaluate_sessions(sessions, scores, labels, args):
        for row, _, _ in eligible:
            result = scores[row["id"]]
            errors += "error" in result
            if result["latency_ms"] is not None:
                latencies.append(result["latency_ms"])
            if "order_gap" in result:
                gaps.append(result["order_gap"])
        base_hit, new_hit, positive, base_wake, new_wake, base_unknown, new_unknown = counts_at(eligible, args.threshold)
        baseline_unknown += base_unknown
        candidate_unknown += new_unknown
        observed.append((base_hit, new_hit, positive, base_wake, new_wake, hours))

    base_hit, new_hit, positive, base_wake, new_wake, hours = map(sum, zip(*observed))
    print(json.dumps({
        "sessions": len(observed), "hours": hours, "unnamed_positives": positive,
        "sessions_with_unnamed_positives": sum(item[2] > 0 for item in observed),
        "baseline": {"hits": base_hit, "false_wakes": base_wake, "false_wakes_per_hour": base_wake / hours if hours else None},
        "candidate": {"hits": new_hit, "false_wakes": new_wake, "false_wakes_per_hour": new_wake / hours if hours else None},
        "wakes_with_unknown_label": {"baseline": baseline_unknown, "candidate": candidate_unknown},
        "prediction_errors": errors, "threshold": args.threshold, "policy": args.policy,
        "continuation_seconds": args.continuation_seconds,
        "latency_ms_p50": statistics.median(latencies) if latencies else None,
        "latency_ms_p95": statistics.quantiles(latencies, n=20, method="inclusive")[-1] if len(latencies) > 1 else None,
        "choice_order_mean_probability_gap": statistics.mean(gaps) if gaps else None,
        "paired_session_bootstrap": paired_interval(observed), "metadata": metadata,
    }, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subcommands = parser.add_subparsers(dest="command", required=True)
    scoring = subcommands.add_parser("score")
    scoring.add_argument("--output", type=Path, required=True)
    scoring.add_argument("--model", required=True, help="Served model ID or local Laya checkpoint directory")
    scoring.add_argument("--identity", required=True, help="Pinned runtime and model revision for provenance")
    scoring.add_argument("--endpoint", help="Private System One URL. Omit for local Laya inference.")
    scoring.add_argument("--device", default="cpu", help="Device for local Laya inference")
    scoring.add_argument("--timeout", type=float, default=5.0, help="Socket timeout in seconds for a local HTTP request")
    scoring.add_argument("--prompt", choices=SCORING_INSTRUCTIONS, default="reply")
    scoring.add_argument("--context", type=int, choices=(0, 4, 8), default=4)
    scoring.add_argument("--options", type=int, choices=(2, 3), default=2)
    scoring.add_argument("--order", choices=("forward", "reverse", "mean"), default="forward")
    scoring.add_argument("--form", choices=("dialogue", "target-first", "json"), default="target-first")
    scoring.add_argument("--batch-size", type=int, default=1, help="Local Laya batch size or concurrent HTTP requests")
    tuning = subcommands.add_parser("tune", help="Select a threshold on a labelled development window")
    tuning.add_argument("--false-wakes-per-hour", type=float, default=0.1)
    comparison = subcommands.add_parser("compare")
    comparison.add_argument("--threshold", type=float, required=True)
    for command in (tuning, comparison):
        command.add_argument("--predictions", type=Path, required=True)
        command.add_argument("--labels", type=Path, required=True)
        command.add_argument("--baseline", type=Path, help="Optional current Audience rule replay for the same events")
        command.add_argument("--policy", choices=("guarded", "score"), default="guarded")
        command.add_argument("--continuation-seconds", type=int, choices=(10, 30, 120),
                             help="Evaluate only follow-ups to agent playback addressed to the speaker")
    for command in (scoring, tuning, comparison):
        command.add_argument("--scenes", type=Path, required=True)
        command.add_argument("--start", type=timestamp)
        command.add_argument("--end", type=timestamp)
    args = parser.parse_args()
    if args.start is not None and args.end is not None and args.start >= args.end:
        parser.error("--start must be before --end")
    if args.command == "score":
        if not math.isfinite(args.timeout) or args.timeout <= 0:
            parser.error("timeout must be finite and positive")
        if not 1 <= args.batch_size <= (16 if args.endpoint else 64):
            parser.error("batch size must be 1–64 for local Laya and 1–16 for HTTP scoring")
        score(args)
    elif args.command == "tune":
        if args.start is None or args.end is None:
            parser.error("tuning requires an explicit development window")
        if not math.isfinite(args.false_wakes_per_hour) or args.false_wakes_per_hour <= 0:
            parser.error("false-wake budget must be finite and positive")
        tune(args)
    else:
        if not 0 < args.threshold <= 1:
            parser.error("threshold must be greater than zero and at most one")
        compare(args)


if __name__ == "__main__":
    main()
