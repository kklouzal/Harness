#!/usr/bin/env python3
"""Compare native-axis predictions against an authored synthetic delivery rubric."""

import argparse
from collections import Counter, defaultdict
import hashlib
import json
import math
from pathlib import Path
import re
import statistics

HERE = Path(__file__).resolve().parent


def unique_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON key {key!r}")
        result[key] = value
    return result


def read_jsonl(path):
    with path.open(encoding="utf-8") as file:
        for line_number, line in enumerate(file, 1):
            try:
                row = json.loads(line, object_pairs_hook=unique_keys)
                if not isinstance(row, dict):
                    raise ValueError("row must be an object")
                yield row
            except ValueError as error:
                raise ValueError(f"{path.name}:{line_number}: {error}") from error


def by_id(path):
    rows = {}
    for row in read_jsonl(path):
        key = row.get("id")
        if not isinstance(key, str) or not key or key in rows:
            raise ValueError(f"{path.name} requires nonempty, unique string IDs")
        rows[key] = row
    if not rows:
        raise ValueError(f"{path.name} contains no rows")
    return rows


def bounded(value, limits):
    return type(value) in (int, float) and math.isfinite(value) and limits[0] <= value <= limits[1]


def satisfies(values, constraints):
    return all(bounds[0] <= values[axis] <= bounds[1] for axis, bounds in constraints.items())


def require_same_ids(left, right, name):
    if set(left) != set(right):
        missing = sorted(set(left) - set(right))
        additional = sorted(set(right) - set(left))
        raise ValueError(f"{name} has missing IDs {missing} and extra IDs {additional}")


def validate_candidates(predictions, manifest, limits, name):
    require_same_ids(manifest, predictions, name)
    for key, row in predictions.items():
        values = row.get("axes")
        if not isinstance(values, dict) or set(values) != set(limits):
            raise ValueError(f"{name} {key} must contain exactly the 13 named axes")
        bad = [axis for axis, bounds in limits.items() if not bounded(values[axis], bounds)]
        if bad:
            raise ValueError(f"{name} {key} has invalid values for {bad}")
        if "loopback_ms" in row and not bounded(row["loopback_ms"], (0, math.inf)):
            raise ValueError(f"{name} {key} has an invalid loopback_ms")
    if 0 < sum("loopback_ms" in row for row in predictions.values()) < len(manifest):
        raise ValueError(f"{name} mixes missing and present latency observations")


def sparse_jev2_predictions(rows, limits):
    """Project score_native.py output into the sparse controls before applying the delivery rubric."""
    resources = HERE.parents[1] / "src" / "Harness.Server"
    with (resources / "VoiceExpressionJev2Calibration.json").open(encoding="utf-8") as file:
        calibration = json.load(file, object_pairs_hook=unique_keys)
    questions = (resources / "VoiceExpressionJev2Questions.json").read_bytes()
    if hashlib.sha256(questions).hexdigest() != calibration["questionsSha256"]:
        raise ValueError("The Jev2 calibration and question manifest differ")
    order = list(json.loads(questions, object_pairs_hook=unique_keys))
    for key, row in rows.items():
        scores, distributions = row.get("native_score"), row.get("raw")
        if (not isinstance(scores, dict) or set(scores) != set(order)
                or not isinstance(distributions, dict) or set(distributions) != set(order)):
            raise ValueError(f"{key} requires native scores and distributions for every named axis")
        emitted = dict.fromkeys(order, 0.0)
        candidates = []
        for axis in order:
            score, masses = scores[axis], distributions[axis]
            if (not bounded(score, (0, 4)) or not isinstance(masses, list) or len(masses) != 5
                    or any(not bounded(mass, (0, 1)) for mass in masses)):
                raise ValueError(f"{key} {axis} has malformed native evidence")
            total = sum(masses)
            if (abs(total - 1) > 0.000250000001
                    or abs(sum(level * mass for level, mass in enumerate(masses)) - score) > 0.000550000001):
                raise ValueError(f"{key} {axis} has inconsistent ordinal probabilities")
            signed = limits[axis][0] < 0
            normalized = score / 2 - 1 if signed else score / 4
            bias = calibration["biasMix"] * calibration["neutral"][axis]
            delta = normalized - bias
            relative = 0.0
            if delta > 0:
                relative = delta / (1 - bias)
            elif signed and delta < 0:
                relative = delta / (1 + bias)
            distance = max(0, abs(relative) - calibration["deadzone"]) / (1 - calibration["deadzone"])
            strength = math.copysign(min(1, distance * calibration["gain"]), relative)
            neutral_level = 2 if signed else 0
            support = sum(mass for level, mass in enumerate(masses) if (level - neutral_level) * strength > 0) / total
            if abs(strength) > 0.10 and support > 0.5:
                candidates.append((axis, strength, support))
        if candidates:
            axis, strength, _ = max(candidates, key=lambda candidate: (abs(candidate[1]), candidate[2]))
            emitted[axis] = strength
        row["axes"] = emitted


LEXICAL_RULES = (
    (re.compile(r"\b(?:sorry for your loss|my condolences|deepest sympathy)\b", re.I),
     {"calm": .22, "arousal": -.21, "pace": -.15, "sad": .15, "projection": -.18}),
    (re.compile(r"\b(?:congratulations|well done|great news)\b", re.I),
     {"happy": .28, "valence": .30, "lively": .18}),
    (re.compile(r"\b(?:immediate danger|get back now|stop right now)\b", re.I),
     {"arousal": .30, "projection": .27, "pace": .18, "hesitant": -.18}),
    (re.compile(r"\b(?:take your time|no rush|one step at a time)\b", re.I),
     {"calm": .29, "arousal": -.22, "pace": -.19}),
)


def baselines(manifest, limits):
    yield "no_expression", {
        key: {"axes": dict.fromkeys(limits, 0)} for key in manifest
    }
    lexical = {}
    for key, row in manifest.items():
        active = [controls for pattern, controls in LEXICAL_RULES if pattern.search(row["text"])]
        values = dict.fromkeys(limits, 0)
        if len(active) == 1:
            values.update(active[0])
        lexical[key] = {"axes": values}
    yield "reply_only_lexical", lexical


def evaluate(rows, labels, pairs, rubric):
    profile_metrics = defaultdict(Counter)
    acceptable = preferred = contradictions = cap_upper_bound_exceeds = active = 0
    axis_misses = Counter()
    profile_failures = {}
    wrong_combinations = Counter()
    timings = []
    axis_values = defaultdict(set)
    for key, row in rows.items():
        values = row["axes"]
        style = labels[key]["style"]
        profile = rubric["profiles"][style]
        minimum = rubric["default_expect"] | profile["expect"]
        failed = [axis for axis, bounds in minimum.items() if not bounded(values[axis], bounds)]
        wrong = [rule for rule, joint in profile["reject"].items() if satisfies(values, joint)]
        fits = not (failed or wrong)
        top_fit = fits and satisfies(values, profile["prefer"])
        acceptable += fits
        preferred += top_fit
        contradictions += bool(wrong)
        active += any(values.values())
        for axis, value in values.items():
            axis_values[axis].add(value)
        axis_misses.update(failed)
        wrong_combinations.update(wrong)
        profile_metrics[style].update({"rows": 1, "acceptable": int(fits), "preferred": int(top_fit)})
        if not fits:
            profile_failures[key] = {"axes": failed, "joint_conflicts": wrong}

        norm_upper_bound = sum(
            abs(value) * rubric["full_strength_norms"][axis][value > 0]
            for axis, value in values.items()
        )
        cap_upper_bound_exceeds += norm_upper_bound > rubric["combined_norm_cap"]
        if "loopback_ms" in row:
            timings.append(row["loopback_ms"])

    passed_pairs = []
    failed_pairs = []
    for pair in pairs:
        axis = pair["axis"]
        difference = rows[pair["first"]]["axes"][axis] - rows[pair["second"]]["axes"][axis]
        target = passed_pairs if difference >= pair["margin"] else failed_pairs
        target.append({"pair": pair["id"], "axis": axis, "difference": difference, "margin": pair["margin"]})

    metrics = {
        "cases": len(rows),
        "active_cases": active,
        "acceptable": acceptable,
        "preferred": preferred,
        "joint_conflict_cases": contradictions,
        "axes_outside_acceptable_range": dict(axis_misses.most_common()),
        "joint_conflicts": wrong_combinations,
        "by_style": profile_metrics,
        "failures": profile_failures,
        "contrast_pairs_passed": len(passed_pairs),
        "contrast_pairs_total": len(pairs),
        "contrast_failures": failed_pairs,
        "varied_axes": [axis for axis, values in axis_values.items() if len(values) > 1],
        "axes_using_both_signs": [
            axis for axis, values in axis_values.items() if min(values) < 0 < max(values)
        ],
        "unipolar_axes_activated": [
            axis for axis, values in axis_values.items()
            if rubric["axis_limits"][axis][0] == 0 and max(values) > 0
        ],
        "linear_norm_bound_exceeds_provider_cap": cap_upper_bound_exceeds,
    }
    if timings:
        ordered = sorted(timings)
        metrics["loopback_latency_ms"] = {
            "measurements": len(ordered),
            "median": statistics.median(ordered),
            "p95_nearest_rank": ordered[math.ceil(.95 * len(ordered)) - 1],
            "over_1000ms": sum(value > 1000 for value in ordered),
            "max": ordered[-1],
        }
    return metrics


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, default=HERE / "dev.jsonl")
    parser.add_argument("--labels", type=Path, default=HERE / "dev-labels.jsonl")
    parser.add_argument("--contrasts", type=Path, default=HERE / "dev-contrasts.jsonl")
    parser.add_argument("--prediction", action="append", default=[], metavar="NAME=JSONL")
    parser.add_argument("--jev2-native", action="append", default=[], metavar="NAME=JSONL",
                        help="Evaluate sparse expression from score_native.py Jev2 scores and posterior distributions")
    args = parser.parse_args()
    with (HERE / "rubrics.json").open(encoding="utf-8") as file:
        rubric = json.load(file, object_pairs_hook=unique_keys)
    limits = rubric["axis_limits"]
    manifest = by_id(args.input)
    labels = by_id(args.labels)
    pairs = list(by_id(args.contrasts).values())
    require_same_ids(manifest, labels, "label manifest")
    splits = {row["split"] for row in manifest.values()}
    if len(splits) != 1 or not splits <= {"dev", "holdout"}:
        raise ValueError("evaluate exactly one split per invocation")
    for key, row in manifest.items():
        if not all(isinstance(row.get(field), str) and row[field] for field in ("text", "context", "family")):
            raise ValueError(f"{key} must supply nonempty text, context and family")
        if labels[key]["style"] not in rubric["profiles"]:
            raise ValueError(f"{key} has an unknown delivery rubric")

    for pair in pairs:
        left, right = manifest[pair["first"]], manifest[pair["second"]]
        if (left["family"] != right["family"] or left["text"] != right["text"] or left["context"] == right["context"]
                or pair["axis"] not in limits or not bounded(pair["margin"], (0, 1)) or pair["margin"] == 0):
            raise ValueError(f"{pair['id']} is not a valid same-text contextual contrast")

    report = {}
    for name, predictions in baselines(manifest, limits):
        report[name] = evaluate(predictions, labels, pairs, rubric)
    sources = [(spec, False) for spec in args.prediction] + [(spec, True) for spec in args.jev2_native]
    for spec, project_jev2 in sources:
        name, equals, location = spec.partition("=")
        if not equals or not name or not location or name in report:
            raise ValueError("Each prediction input must provide one unique NAME=JSONL")
        predictions = by_id(Path(location))
        if project_jev2:
            sparse_jev2_predictions(predictions, limits)
        validate_candidates(predictions, manifest, limits, name)
        report[name] = evaluate(predictions, labels, pairs, rubric)

    baseline_failures = set(report["no_expression"]["failures"])
    for policy in report.values():
        failures = set(policy["failures"])
        policy["paired_vs_no_expression"] = {
            "rescued": len(baseline_failures - failures),
            "regressed": len(failures - baseline_failures),
            "shared_misses": len(failures & baseline_failures),
        }
    print(json.dumps({"schema_version": 1, "split": splits.pop(), "policies": report}, indent=2))


if __name__ == "__main__":
    main()
