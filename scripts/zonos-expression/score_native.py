#!/usr/bin/env python3
"""Measure a loopback native Score endpoint using exactly the Harness request shape."""

import argparse
import hashlib
import json
import math
from pathlib import Path
from statistics import median
import time
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

BIPOLAR = frozenset(('valence', 'arousal', 'projection', 'pace', 'chatty', 'lively', 'hesitant'))
AXES = BIPOLAR | frozenset(('happy', 'sad', 'calm', 'angry', 'scared', 'confused'))
ORDINALS = tuple(str(index) for index in range(5))
MAX_RESPONSE_BYTES = 64 * 1024
MAX_CONTEXT_CHARACTERS = 600


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f'duplicate JSON key {key!r}')
        result[key] = value
    return result


def is_number(value, low, high):
    return type(value) in (float, int) and math.isfinite(value) and low <= value <= high


def read_manifest(path):
    encoded = path.read_bytes()
    questions = json.loads(encoded, object_pairs_hook=unique_object)
    if not isinstance(questions, dict) or set(questions) != AXES:
        raise ValueError('questions must contain exactly the 13 Zonos axes')
    for axis, question in questions.items():
        if (not isinstance(question, dict) or question.get('type') != 'score'
                or not isinstance(question.get('instructions'), str) or not question['instructions'].strip()
                or not isinstance(question.get('criteria'), list) or len(question['criteria']) != 5
                or not all(isinstance(anchor, str) and anchor.strip() for anchor in question['criteria'])):
            raise ValueError(f'{axis} must have an instruction and five ordered score anchors')
    return questions, hashlib.sha256(encoded).hexdigest()


def read_cases(path):
    seen = set()
    with path.open(encoding='utf-8') as source:
        for line in source:
            row = json.loads(line, object_pairs_hook=unique_object)
            case_id, speech, context = row['id'], row['text'], row.get('context')
            if not isinstance(case_id, str) or not case_id or case_id in seen:
                raise ValueError('each case requires a unique, nonempty string ID')
            if not isinstance(speech, str) or not speech:
                raise ValueError(f'{case_id} has no speech text')
            state = {'speech': speech}
            if context is not None:
                if not isinstance(context, str) or len(context) > MAX_CONTEXT_CHARACTERS:
                    raise ValueError(f'{case_id} context exceeds the Harness limit or is invalid')
                state['message_being_answered'] = context
            seen.add(case_id)
            yield case_id, state


def score(opener, endpoint, model, questions, case, timeout):
    case_id, state = case
    body = {'model': model, 'state': state, 'questions': questions}
    payload = json.dumps(body, ensure_ascii=False, allow_nan=False).encode('utf-8')
    request = Request(endpoint, data=payload, headers={'Content-Type': 'application/json'})
    start = time.perf_counter()
    with opener.open(request, timeout=timeout) as response:
        encoded = response.read(MAX_RESPONSE_BYTES + 1)
    elapsed = (time.perf_counter() - start) * 1000
    if len(encoded) > MAX_RESPONSE_BYTES:
        raise ValueError(f'{case_id} exceeded the Harness response limit')
    envelope = json.loads(encoded, object_pairs_hook=unique_object)
    if not isinstance(envelope, dict) or envelope.get('model') != model:
        raise ValueError(f'{case_id} did not return the requested native model')
    if 'truncated' in envelope and envelope['truncated'] is not False:
        raise ValueError(f'{case_id} did not score the complete state')
    answers = envelope['answers']
    if not isinstance(answers, dict) or set(answers) != AXES:
        raise ValueError(f'{case_id} must return exactly the 13 named answers')
    axes, raw, native_score = {}, {}, {}
    for axis, answer in answers.items():
        if not isinstance(answer, dict):
            raise ValueError(f'{case_id}.{axis} must be a score object')
        number = answer.get('score')
        if answer.get('type') != 'score' or not is_number(number, 0, 4):
            raise ValueError(f'{case_id}.{axis} must return a native Score in [0,4]')
        probabilities = answer.get('probabilities')
        if not isinstance(probabilities, dict) or probabilities.keys() != set(ORDINALS):
            raise ValueError(f'{case_id}.{axis} has no five-level distribution')
        ordered = [probabilities[index] for index in ORDINALS]
        if not all(is_number(value, 0, 1) for value in ordered) or not math.isclose(sum(ordered), 1, abs_tol=.001):
            raise ValueError(f'{case_id}.{axis} returned an invalid distribution')
        axes[axis] = number / 2 - 1 if axis in BIPOLAR else number / 4
        raw[axis], native_score[axis] = ordered, number
    return {'id': case_id, 'axes': axes, 'raw': raw, 'native_score': native_score, 'loopback_ms': elapsed}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--endpoint', required=True, help='native /v1/systemone URL on loopback')
    parser.add_argument('--model', required=True, help='native ID advertised by the selected server')
    parser.add_argument('--manifest', required=True, type=Path)
    parser.add_argument('--input', required=True, type=Path, help='JSONL cases containing id, text and optional context')
    parser.add_argument('--output', required=True, type=Path, help='new destination for raw predictions')
    parser.add_argument('--timeout', type=float, default=22, help='HTTP timeout in seconds')
    parser.add_argument('--warmups', type=int, default=1, help='repeat the first case before timed cases')
    args = parser.parse_args()
    endpoint = urlsplit(args.endpoint)
    if (endpoint.scheme != 'http' or endpoint.hostname not in ('127.0.0.1', '::1', 'localhost')
            or endpoint.path != '/v1/systemone' or any((endpoint.username, endpoint.password, endpoint.query, endpoint.fragment))):
        parser.error('endpoint must be http://<loopback>:<port>/v1/systemone')
    if not math.isfinite(args.timeout) or args.timeout <= 0 or args.warmups < 0:
        parser.error('provide a positive finite timeout and nonnegative warmup count')
    questions, digest = read_manifest(args.manifest)
    cases = list(read_cases(args.input))
    if not cases:
        parser.error('at least one case is required')
    opener = build_opener(ProxyHandler({}), NoRedirect())
    with args.output.open('x', encoding='utf-8') as target:
        warmups = [score(opener, args.endpoint, args.model, questions, cases[0], args.timeout)['loopback_ms']
                   for _ in range(args.warmups)]
        latencies = []
        for case in cases:
            row = score(opener, args.endpoint, args.model, questions, case, args.timeout)
            latencies.append(row['loopback_ms'])
            target.write(json.dumps(row, allow_nan=False) + '\n')
            target.flush()
    latencies.sort()
    print(json.dumps({'manifest_sha256': digest, 'count': len(latencies), 'warmup_ms': warmups,
                      'p50_ms': median(latencies), 'p95_ms': latencies[math.ceil(len(latencies) * .95) - 1],
                      'max_ms': latencies[-1]}))


if __name__ == '__main__':
    main()
