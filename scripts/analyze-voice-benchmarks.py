#!/usr/bin/env python3
"""Validate paired voice evidence and report uncertainty without an equivalence claim."""
import argparse
from collections import Counter
import csv
import hashlib
import json
import math
from pathlib import Path
import random
import statistics

METRICS = (
    "p50Milliseconds", "p95Milliseconds", "p99Milliseconds", "maximumMilliseconds",
    "elapsedMilliseconds", "allocatedBytes", "p50ActualOfferLatencyMilliseconds",
    "p95ActualOfferLatencyMilliseconds", "p99ActualOfferLatencyMilliseconds",
    "p99OfferLatenessMilliseconds",
)


def percentile(sorted_values, probability):
    return sorted_values[max(0, min(len(sorted_values) - 1, math.ceil(probability * len(sorted_values)) - 1))]


def interval(values, draws, seed):
    rng = random.Random(seed)
    n = len(values)
    medians = sorted(statistics.median(rng.choices(values, k=n)) for _ in range(draws))
    return [percentile(medians, .025), percentile(medians, .975)]


def sign_test(values):
    # Exact two-sided paired sign test; zero differences are retained in the
    # raw records but do not carry sign evidence. This is a separate diagnostic
    # from the paired bootstrap interval, not an equivalence test.
    nonzero = [value for value in values if value != 0]
    if not nonzero:
        return 1.0
    n = len(nonzero)
    smaller = min(sum(value < 0 for value in nonzero), sum(value > 0 for value in nonzero))
    return min(1.0, 2 * sum(math.comb(n, i) for i in range(smaller + 1)) / (2 ** n))


def holm_adjust(pvalues):
    ordered = sorted(pvalues.items(), key=lambda item: item[1])
    running = 0.0
    adjusted = {}
    for rank, (key, value) in enumerate(ordered):
        running = max(running, min(1.0, (len(ordered) - rank) * value))
        adjusted[key] = running
    return adjusted


def compare(metric, baseline, candidate, draws, seed):
    differences = [right - left for left, right in zip(baseline, candidate)]
    ci = interval(differences, draws, seed)
    # C# samples use Stopwatch.GetElapsedTime(...).TotalMilliseconds, whose
    # TimeSpan representation has100ns ticks. This is an instrument-error
    # bound, not an admissibility/equivalence margin or a rounded-away gain.
    clock_bound = .0002 if metric.endswith("Milliseconds") else 0.0
    clock_ci = [ci[0] - clock_bound, ci[1] + clock_bound]
    ratio = None
    ratio_ci = None
    if all(value > 0 for value in baseline) and all(value > 0 for value in candidate):
        logs = [math.log(right / left) for left, right in zip(baseline, candidate)]
        ratio = math.exp(statistics.median(logs))
        ratio_ci = [math.exp(value) for value in interval(logs, draws, seed ^ 0x564F494345)]
    return {
        "metric": metric,
        "baselineMedian": statistics.median(baseline),
        "candidateMedian": statistics.median(candidate),
        "pairedMedianDifference": statistics.median(differences),
        "pairedDifferenceCi95": ci,
        "pairedDifferenceClockBoundCi95": clock_ci,
        "comparisonClockBoundMilliseconds": clock_bound,
        "pairedMedianRatio": ratio,
        "pairedRatioCi95": ratio_ci,
        "smallerPairs": sum(value < 0 for value in differences),
        "largerPairs": sum(value > 0 for value in differences),
        "equalPairs": sum(value == 0 for value in differences),
        "exactSignP": sign_test(differences),
        "ciDirection": "smaller" if clock_ci[1] < 0 else "larger" if clock_ci[0] > 0 else "inconclusive",
        "rawPairs": [{"baseline": left, "candidate": right, "difference": right - left}
                     for left, right in zip(baseline, candidate)],
    }


def validate_region(region):
    samples = region["operations"]
    outcomes = dict(Counter(sample["outcome"] for sample in samples))
    if region["offered"] != len(samples) or region["outcomes"] != outcomes:
        raise ValueError(f"Outcome accounting mismatch: {region['name']}")
    if region["planned"] != region["offered"] or region["completed"] != region["offered"]:
        raise ValueError(f"A planned workload was not fully completed: {region['name']}")
    if region["rejected"] or region["timedOut"]:
        raise ValueError(f"A controlled admissible workload rejected/timed out: {region['name']}")
    if len(region["outputDigest"]) != 64:
        raise ValueError(f"Missing semantic digest: {region['name']}")
    for sample in samples:
        for field in ("plannedDueMilliseconds", "offeredMilliseconds", "offerLatenessMilliseconds",
                      "startedMilliseconds", "completedMilliseconds", "latencyMilliseconds",
                      "actualOfferLatencyMilliseconds"):
            if not math.isfinite(sample[field]):
                raise ValueError(f"Non-finite timing in {region['name']}")


def expected_names(suite):
    names = set()
    if suite in ("context", "all"):
        names.update(f"context/{history}/{users}/{pattern}" for history in (0, 2000, 100000)
                     for users in (1, 8, 64) for pattern in ("ordered", "overlap", "expiry-churn")
                     if pattern != "overlap" or users != 1)
    if suite in ("ingress", "all"):
        names.update(f"ingress/{history}/{users}" for history in (0, 2000, 100000) for users in (1, 8, 64))
    if suite in ("inbox", "all"):
        names.update(f"inbox-query/{accounts}/{regime}" for accounts in (1, 4, 16)
                     for regime in ("empty", "due", "future-active"))
        names.update(f"inbox-wake/{accounts}" for accounts in (1, 4, 16))
    if not names:
        raise ValueError("Unknown declared suite.")
    return names


def self_test():
    if sign_test([0] * 12) != 1.0 or sign_test([1] * 12) != 2 / 4096:
        raise AssertionError("Paired-sign evidence composition failed its exact known cases.")
    check = compare("p50Milliseconds", [2.0] * 12, [1.0] * 12, 2000, 78123)
    if check["pairedDifferenceCi95"] != [-1.0, -1.0] or check["ciDirection"] != "smaller":
        raise AssertionError("Bootstrap composition failed its constant paired-difference case.")


def validate(directory, diagnostic):
    manifest = json.loads((directory / "runs.json").read_text())
    if bool(manifest["diagnostic"]) != diagnostic:
        raise ValueError("Diagnostic evidence must be explicitly distinguished from a comparison.")
    pairs = manifest["pairs"]
    if not diagnostic and pairs < 12:
        raise ValueError("The predeclared comparison requires at least12 paired independent processes.")
    if manifest["cpuLimit"] != 2 or manifest["memoryLimitBytes"] != 2 * 1024 ** 3:
        raise ValueError("The declared execution limits do not match the required region.")
    if len(manifest["runs"]) != pairs * 2:
        raise ValueError("Incomplete process set.")
    data = {}
    inputs = {}
    runtime = set()
    app_hashes = {"baseline": set(), "candidate": set()}
    exe_hashes = {"baseline": set(), "candidate": set()}
    for index, item in enumerate(manifest["runs"]):
        pair = index // 2 + 1
        expected = ("baseline", "candidate") if pair % 2 else ("candidate", "baseline")
        variant = expected[index % 2]
        if item["pair"] != pair or item["variant"] != variant or item["exitCode"] != 0:
            raise ValueError("Run order, identity or exit status differs from the declared AB/BA comparison.")
        path = directory / item["report"]
        raw = path.read_bytes()
        inputs[path.name] = hashlib.sha256(raw).hexdigest()
        report = json.loads(raw)
        if report["variant"] != variant or report["pair"] != pair or report["suite"] != manifest["suite"] or report["error"] is not None:
            raise ValueError(f"Failed or mismatched report: {path.name}")
        if report["logicalProcessors"] != 2 or not report["serverGc"]:
            raise ValueError(f"Unqualified runtime region: {path.name}")
        if not 0 < report["gcTotalAvailableMemoryBytes"] <= manifest["memoryLimitBytes"]:
            raise ValueError(f"Unqualified managed-memory region: {path.name}")
        runtime.add((report["runtime"], report["operatingSystem"], report["architecture"],
                     report["logicalProcessors"], report["serverGc"], report["gcLatencyMode"],
                     report["gcTotalAvailableMemoryBytes"], report["stopwatchFrequency"]))
        app_hashes[variant].add(report["assemblySha256"])
        exe_hashes[variant].add(item["assemblySha256"])
        regions = {region["name"]: region for region in report["regions"]}
        if len(regions) != len(report["regions"]):
            raise ValueError("Duplicate region name.")
        for region in regions.values():
            validate_region(region)
        data[(pair, variant)] = regions
    if len(runtime) != 1 or any(len(values) != 1 for values in (*app_hashes.values(), *exe_hashes.values())):
        raise ValueError("Runtime or artifact drift within a comparison.")
    names = expected_names(manifest["suite"])
    for pair in range(1, pairs + 1):
        left, right = data[(pair, "baseline")], data[(pair, "candidate")]
        if set(left) != names or set(right) != names:
            raise ValueError("Region coverage changed across variants/pairs.")
        for name in names:
            if left[name]["outputDigest"] != right[name]["outputDigest"]:
                raise ValueError(f"Content/identity/ordering/retention mismatch: pair{pair} {name}")
            for field in ("retainedHistory", "activeUsers", "historicalSpeakers", "planned", "offered", "completed", "rejected", "timedOut", "outcomes"):
                if left[name][field] != right[name][field]:
                    raise ValueError(f"Workload/outcome mismatch: pair{pair} {name} {field}")
    return manifest, data, sorted(names), inputs, sorted(runtime), app_hashes, exe_hashes


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--bootstrap-samples", type=int, default=20000)
    parser.add_argument("--diagnostic", action="store_true")
    args = parser.parse_args()
    self_test()
    if args.output.exists() or args.bootstrap_samples < 2000:
        raise ValueError("Use a new output directory and at least2000 bootstrap samples.")
    manifest, data, names, inputs, runtime, app_hashes, exe_hashes = validate(args.input.resolve(), args.diagnostic)
    result = {
        "schema": 1, "status": "diagnostic-only" if args.diagnostic else "paired-comparison",
        "pairs": manifest["pairs"], "regions": len(names), "runtime": runtime,
        "imageId": manifest["imageId"], "cpuLimit": manifest["cpuLimit"], "memoryLimitBytes": manifest["memoryLimitBytes"],
        "inputSha256": inputs, "appAssemblySha256": {key: sorted(value) for key, value in app_hashes.items()},
        "benchmarkAssemblySha256": {key: sorted(value) for key, value in exe_hashes.items()},
        "allSemanticDigestsMatched": True, "allOffersAccounted": True,
        "method": {"pairedBootstrapSamples": args.bootstrap_samples,
                   "seed": "SHA256(region+metric), fixed before inspecting results",
                   "interval": "95% percentile of paired median differences; ratio uses paired log ratios",
                   "clockBound": "Timing difference CI additionally expands by200ns for two100ns TimeSpan representations; no semantic equivalence margin.",
                   "primaryMultipleComparison": "Holm exact two-sided sign tests across regional headline p50 family",
                   "interpretation": "All other metric intervals are descriptive; neither non-significance nor overlapping CI proves equivalence.",
                   "scope": "Controlled local processing/query/wake boundaries, not actual receiver audibility or real STT/model/TTS latency."},
        "comparisons": [],
    }
    if not args.diagnostic:
        for name in names:
            comparisons = {}
            for metric in METRICS:
                baseline = [data[(pair, "baseline")][name][metric] for pair in range(1, manifest["pairs"] + 1)]
                candidate = [data[(pair, "candidate")][name][metric] for pair in range(1, manifest["pairs"] + 1)]
                seed = int.from_bytes(hashlib.sha256((name + "/" + metric).encode()).digest()[:8], "big")
                comparisons[metric] = compare(metric, baseline, candidate, args.bootstrap_samples, seed)
            result["comparisons"].append({"region": name,
                "scope": "controlled integrated boundary" if name.startswith(("ingress/", "inbox-wake/")) else "component diagnostic",
                "metrics": comparisons})
        adjusted = holm_adjust({item["region"]: item["metrics"]["p50Milliseconds"]["exactSignP"] for item in result["comparisons"]})
        for item in result["comparisons"]:
            headline = item["metrics"]["p50Milliseconds"]
            headline["holmSignP"] = adjusted[item["region"]]
            item["headlineEvidence"] = (headline["ciDirection"] if headline["holmSignP"] <= .05 else "inconclusive")
    args.output.mkdir(parents=True)
    (args.output / "analysis.json").write_text(json.dumps(result, indent=2) + "\n")
    with (args.output / "regional-summary.csv").open("w", newline="") as file:
        writer = csv.writer(file)
        writer.writerow(("region", "scope", "baseline_p50_ms", "candidate_p50_ms", "paired_difference_ms", "ci95_low_ms", "ci95_high_ms", "headline_evidence", "paired_ratio", "ratio_ci95_low", "ratio_ci95_high", "baseline_p99_ms", "candidate_p99_ms"))
        for item in result["comparisons"]:
            metric = item["metrics"]["p50Milliseconds"]
            writer.writerow((item["region"], item["scope"], metric["baselineMedian"], metric["candidateMedian"],
                             metric["pairedMedianDifference"], *metric["pairedDifferenceClockBoundCi95"], item["headlineEvidence"],
                             metric["pairedMedianRatio"], *(metric["pairedRatioCi95"] or (None, None)),
                             item["metrics"]["p99Milliseconds"]["baselineMedian"], item["metrics"]["p99Milliseconds"]["candidateMedian"]))
    lines = ["# Paired voice boundary comparison", "", f"Pairs: {manifest['pairs']}; matched regions: {len(names)}. All semantic digests and offered/outcome counts match.",
             "", "The headline is the declared boundary's p50. Intervals remain regional; there is no fitted equivalence margin. Tail/resource counters diagnose the complete design and do not independently establish whole voice superiority.", ""]
    if args.diagnostic:
        lines += ["Diagnostic smoke only; no performance selection or equivalence conclusion."]
    else:
        lines += ["| Region | Baseline p50 ms | Candidate p50 ms | Paired delta 95% CI + clock bound ms | Headline evidence |", "|---|---:|---:|---|---|"]
        for item in result["comparisons"]:
            m = item["metrics"]["p50Milliseconds"]
            lines.append(f"| {item['region']} | {m['baselineMedian']:.6f} | {m['candidateMedian']:.6f} | [{m['pairedDifferenceClockBoundCi95'][0]:.6f}, {m['pairedDifferenceClockBoundCi95'][1]:.6f}] | {item['headlineEvidence']} |")
        lines += ["", "`smaller`/`larger` requires the regional95% paired interval direction and family-adjusted sign evidence. `inconclusive` is not equivalence. Full raw pairs, ratios, tails and allocations remain in analysis.json; no results were excluded.",
                  "", "These fixtures do not measure actual receiver audibility, external model/speech service latency, warning/status writes under an active native account, or hosted worker concurrency (unmeasured in this comparison)."]
    (args.output / "analysis.md").write_text("\n".join(lines) + "\n")
    print(f"Validated {manifest['pairs']} pairs / {len(names)} regions; {result['status']}.")


if __name__ == "__main__":
    main()
