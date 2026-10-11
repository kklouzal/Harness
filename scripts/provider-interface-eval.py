#!/usr/bin/env python3
"""Bounded Chat Completions diagnostics; tool calls receive synthetic receipts only.

Default mode prepares requests without network access. --execute explicitly enables
inference on selected configured HTTP providers. Nothing dispatches shell commands,
edits files through a model tool, schedules jobs, restores GPUs or authenticates Codex.
The compiled Harness catalog, manifest and optional verified control profiles are
inputs, not assumptions about a server's installed model/template/parser.
"""

import argparse
import copy
import datetime
import hashlib
import http.client
import json
import math
import os
from pathlib import Path
import re
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

MAX_JSON_BYTES = 1_048_576
MAX_ARGUMENT_BYTES = 65_536
MAX_CALLS = 8
MAX_PROVIDERS = 3
MAX_CASES = 36
MAX_REQUESTS = 72
OPTION_FIELDS = {"reasoning_effort", "chat_template_kwargs", "thinking_budget",
                 "thinking_budget_tokens", "thinking_token_budget"}


class ContractError(ValueError):
    """A bounded fixed diagnostic, never an echo of provider or credential text."""


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ContractError("duplicate_json_property")
        result[key] = value
    return result


def read_json_bytes(data):
    if len(data) > MAX_JSON_BYTES:
        raise ContractError("json_byte_limit")
    try:
        result = json.loads(data.decode("utf-8"), object_pairs_hook=unique_object,
                            parse_constant=lambda _: (_ for _ in ()).throw(
                                ContractError("nonfinite_json_number")))
    except ContractError:
        raise
    except (UnicodeError, ValueError, RecursionError) as error:
        raise ContractError("invalid_json") from error
    pending = [(result, 0)]
    nodes = 0
    while pending:
        item, depth = pending.pop()
        nodes += 1
        if depth > 32 or nodes > 50_000:
            raise ContractError("json_structure_limit")
        if isinstance(item, dict):
            for key in item:
                try:
                    key.encode("utf-8")
                except UnicodeError as error:
                    raise ContractError("invalid_unicode") from error
            pending.extend((value, depth + 1) for value in item.values())
        elif isinstance(item, list):
            pending.extend((value, depth + 1) for value in item)
        elif isinstance(item, str):
            try:
                item.encode("utf-8")
            except UnicodeError as error:
                raise ContractError("invalid_unicode") from error
        elif type(item) is float and not math.isfinite(item):
            raise ContractError("nonfinite_json_number")
    return result


def load_json(path):
    with Path(path).open("rb") as stream:
        return read_json_bytes(stream.read(MAX_JSON_BYTES + 1))


def json_bytes(value):
    return json.dumps(value, ensure_ascii=False, allow_nan=False,
                      separators=(",", ":")).encode("utf-8")


def digest(value):
    return hashlib.sha256(json_bytes(value)).hexdigest()


def xgrammar_bound_source_model(value, maximum=32, ensure_ascii=False):
    """Model the audited JSON GenerateString branch in xgrammar0.2.4/0.2.7.

    This character predicate is source-derived evidence, not native decoder
    execution. XML top-level strings use another branch and are not covered.
    """
    body = json.dumps(value, ensure_ascii=ensure_ascii)[1:-1]
    return len(body) <= maximum and all(character not in '"\\\r\n' for character in body)


def redact_response(value, secret):
    """Remove a known bearer value from captured response strings and keys."""
    if not secret:
        return value
    if isinstance(value, str):
        return value.replace(secret, "[credential omitted]")
    if isinstance(value, list):
        return [redact_response(item, secret) for item in value]
    if isinstance(value, dict):
        # Key/value pairs avoid silently losing colliding redacted keys.
        if any(secret in key for key in value):
            return {"redactedKeyValuePairs": [[redact_response(key, secret),
                    redact_response(item, secret)] for key, item in value.items()]}
        return {key: redact_response(item, secret) for key, item in value.items()}
    return value


def memory_identity(value):
    """Fixture identity oracle; preserve the readable namespaces in MemoryTools."""
    value = value.strip()
    if ":" in value:
        namespace, value = value.split(":", 1)
        if namespace.strip().lower() not in ("memory", "wiki", "message", "candidate"):
            raise ContractError("task_memory_identity")
        value = value.strip()
    if not re.fullmatch(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", value):
        raise ContractError("task_memory_identity")
    return uuid.UUID(value)


def validate_schema(value, schema, depth=0):
    """Independent validator for the compiled catalog's JSON Schema subset.

    JSON integer tokens stay distinct from booleans and non-integer numeric
    tokens, as Harness's typed parsers require. This does not establish the C#
    parser's contextual prerequisites or UTF-16-specific limits. Defaults are
    never inserted and null is never converted to absence. A new unsupported
    keyword fails visibly.
    """
    if depth > 32:
        raise ContractError("schema_depth_limit")
    supported = {"type", "properties", "required", "additionalProperties", "items",
                 "minItems", "maxItems", "uniqueItems", "minLength", "maxLength",
                 "minimum", "maximum", "enum", "const", "pattern", "format",
                 "anyOf", "oneOf", "allOf", "description", "default"}
    if set(schema) - supported:
        raise ContractError("unsupported_schema_keyword")
    for keyword in ("anyOf", "oneOf", "allOf"):
        if keyword in schema:
            accepted = 0
            for branch in schema[keyword]:
                try:
                    validate_schema(value, branch, depth + 1)
                    accepted += 1
                except ContractError as error:
                    if str(error).startswith("unsupported_"):
                        raise
            if ((keyword == "anyOf" and accepted == 0)
                    or (keyword == "oneOf" and accepted != 1)
                    or (keyword == "allOf" and accepted != len(schema[keyword]))):
                raise ContractError("schema_union")
    types = schema.get("type", [])
    types = [types] if isinstance(types, str) else types
    actual = ("null" if value is None else "boolean" if type(value) is bool
              else "integer" if type(value) is int else "number" if type(value) is float
              else "string" if isinstance(value, str) else "object" if isinstance(value, dict)
              else "array" if isinstance(value, list) else "invalid")
    if types and actual not in types and not (actual == "integer" and "number" in types):
        raise ContractError("schema_type")
    if "enum" in schema and not any(json_bytes(value) == json_bytes(x) for x in schema["enum"]):
        raise ContractError("schema_enum")
    if "const" in schema and json_bytes(value) != json_bytes(schema["const"]):
        raise ContractError("schema_const")
    if isinstance(value, dict):
        properties = schema.get("properties", {})
        if set(schema.get("required", [])) - set(value):
            raise ContractError("schema_required")
        if schema.get("additionalProperties") is False and set(value) - set(properties):
            raise ContractError("schema_additional_property")
        for key, child in value.items():
            if key in properties:
                validate_schema(child, properties[key], depth + 1)
    elif isinstance(value, list):
        if len(value) < schema.get("minItems", 0) or len(value) > schema.get("maxItems", MAX_JSON_BYTES):
            raise ContractError("schema_array_length")
        if schema.get("uniqueItems") and len({json_bytes(x) for x in value}) != len(value):
            raise ContractError("schema_unique_items")
        if "items" in schema:
            for child in value:
                validate_schema(child, schema["items"], depth + 1)
    elif isinstance(value, str):
        if len(value) < schema.get("minLength", 0) or len(value) > schema.get("maxLength", MAX_JSON_BYTES):
            raise ContractError("schema_string_length")
        if "pattern" in schema and not re.search(schema["pattern"], value):
            raise ContractError("schema_pattern")
        if schema.get("format") == "uuid":
            try:
                uuid.UUID(value)
            except ValueError as error:
                raise ContractError("schema_uuid") from error
        elif schema.get("format") == "date-time":
            if not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?(?:[Zz]|[+-][0-9]{2}:[0-9]{2})", value):
                raise ContractError("schema_date_time")
            try:
                datetime.datetime.fromisoformat(value.upper().replace("Z", "+00:00"))
            except ValueError as error:
                raise ContractError("schema_date_time") from error
        elif "format" in schema:
            raise ContractError("unsupported_schema_format")
    elif type(value) in (int, float):
        if ((type(value) is float and not math.isfinite(value))
                or value < schema.get("minimum", -math.inf)
                or value > schema.get("maximum", math.inf)):
            raise ContractError("schema_number_range")


def chat_url(base, provider_type):
    """Match JsonPost over normalized exported bases, including proxy prefixes."""
    parsed = urllib.parse.urlsplit(base.strip())
    if (parsed.scheme not in ("http", "https") or not parsed.hostname
            or parsed.username or parsed.password or parsed.query or parsed.fragment):
        raise ContractError("invalid_provider_url")
    if provider_type not in ("vllm", "tensorfold", "llama.cpp"):
        raise ContractError("unsupported_provider_type")
    path = parsed.path or "/"
    if not path.endswith("/"):
        path += "/"
    if provider_type == "tensorfold":
        path = path.rstrip("/")
        if path.endswith("/v1"):
            path = path[:-3]
        path += "/"
    return urllib.parse.urlunsplit((parsed.scheme, parsed.netloc,
                                   path + "v1/chat/completions", "", ""))


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise ContractError("http_redirect_blocked")


def post_chat(url, payload, timeout, api_key=None):
    body = json_bytes(payload)
    if len(body) > MAX_JSON_BYTES:
        raise ContractError("request_byte_limit")
    headers = {"Content-Type": "application/json"}
    if api_key is not None:
        headers["Authorization"] = "Bearer " + api_key
    request = urllib.request.Request(url, body, headers, method="POST")
    started = time.monotonic()
    try:
        with urllib.request.build_opener(NoRedirect()).open(request, timeout=timeout) as response:
            content_types = response.headers.get_all("Content-Type", [])
            if (len(content_types) != 1
                    or response.headers.get_content_type().lower() != "application/json"):
                raise ContractError("response_media_type")
            lengths = response.headers.get_all("Content-Length", [])
            declared_length = None
            if lengths:
                if len(lengths) != 1 or not re.fullmatch(r"[0-9]+", lengths[0].strip()):
                    raise ContractError("invalid_response_length")
                digits = lengths[0].strip().lstrip("0") or "0"
                if len(digits) > len(str(MAX_JSON_BYTES)):
                    raise ContractError("response_byte_limit")
                declared_length = int(digits)
                if declared_length > MAX_JSON_BYTES:
                    raise ContractError("response_byte_limit")
            data = response.read(MAX_JSON_BYTES + 1)
            if len(data) > MAX_JSON_BYTES:
                raise ContractError("response_byte_limit")
            if declared_length is not None and len(data) != declared_length:
                raise ContractError("incomplete_http_response")
        return read_json_bytes(data), time.monotonic() - started
    except urllib.error.HTTPError as error:
        status = error.code
        error.close()
        raise ContractError("authentication_blocked" if error.code in (401, 403)
                            else "http_status_" + str(status)) from error
    except (urllib.error.URLError, TimeoutError, OSError) as error:
        raise ContractError("endpoint_unavailable") from error
    except http.client.HTTPException as error:
        raise ContractError("invalid_http_response") from error


def read_completion(response):
    choices = response.get("choices") if isinstance(response, dict) else None
    if (not isinstance(choices, list) or len(choices) != 1
            or not isinstance(choices[0], dict) or type(choices[0].get("index")) is not int
            or choices[0]["index"] != 0):
        raise ContractError("invalid_choice")
    choice = choices[0]
    message = choice.get("message")
    if not isinstance(message, dict) or message.get("role") != "assistant":
        raise ContractError("invalid_assistant_role")
    if choice.get("finish_reason") == "length":
        raise ContractError("completion_limit")
    calls = message.get("tool_calls")
    calls = [] if calls is None else calls
    if not isinstance(calls, list) or len(calls) > MAX_CALLS:
        raise ContractError("invalid_tool_calls")
    if choice.get("finish_reason") != ("tool_calls" if calls else "stop"):
        raise ContractError("finish_reason_call_mismatch")
    seen = set()
    for call in calls:
        if not isinstance(call, dict):
            raise ContractError("invalid_tool_call")
        identity = call.get("id")
        function = call.get("function")
        if (not isinstance(identity, str) or not identity.strip() or len(identity) > 200
                or identity in seen or call.get("type") != "function"
                or not isinstance(function, dict)
                or not isinstance(function.get("name"), str)
                or not 1 <= len(function["name"]) <= 100
                or not isinstance(function.get("arguments"), str)):
            raise ContractError("invalid_tool_identity")
        seen.add(identity)
        if len(function["arguments"].encode("utf-8")) > MAX_ARGUMENT_BYTES:
            raise ContractError("argument_byte_limit")
        if not isinstance(read_json_bytes(function["arguments"].encode()), dict):
            raise ContractError("arguments_not_object")
    content = message.get("content")
    if content is not None and not isinstance(content, str):
        raise ContractError("invalid_assistant_content")
    return message, calls


def request_options(provider, mode, profiles):
    if mode == "baseline":
        return {}
    profile = profiles.get(provider["id"])
    if not profile or profile.get("servedModel") != provider["model"] or not profile.get("evidence"):
        raise ContractError("thinking_profile_unverified")
    selection = profile.get("selections", {}).get(mode)
    if not isinstance(selection, dict) or not selection:
        raise ContractError("thinking_mode_unsupported")
    if set(selection) - OPTION_FIELDS:
        raise ContractError("invalid_thinking_options")
    return copy.deepcopy(selection)


def build_request(provider, case, mode, tools, profiles):
    options = request_options(provider, mode, profiles)
    names = case.get("advertisedTools")
    selected = tools if names is None else [tool for tool in tools if tool["name"] in names]
    if names is not None and {tool["name"] for tool in selected} != set(names):
        raise ContractError("manifest_tool_not_advertised")
    definitions = [{"type": "function", "function": {"name": t["name"],
                    "description": t["description"], "parameters": t["parameters"],
                    "strict": True}} for t in selected]
    choice = ({"type": "function", "function": {"name": case["forcedTool"]}}
              if "forcedTool" in case else "auto")
    payload = {"model": provider["model"], "stream": False, "max_tokens": 1024,
               "temperature": 0, "tools": definitions, "tool_choice": choice,
               "messages": [{"role": "system", "content":
                   "This is an isolated interface evaluation. Tools are simulated; never claim real execution. "
                   "After a synthetic tool receipt, answer exactly its oracle_value, with no other text."},
                   {"role": "user", "content": case["prompt"]}]}
    if "forcedTool" in case:
        payload["parallel_tool_calls"] = False
    payload.update(options)
    return payload


def evaluate_case(provider, case, payload, url, timeout, api_key, transport=post_chat):
    record = {"case": case["id"], "choice": "forced" if "forcedTool" in case else "auto",
              "requestHash": digest(payload), "requests": [], "httpAttempts": 0,
              "toolExecution": "synthetic_only"}
    try:
        record["httpAttempts"] += 1
        response, elapsed = transport(url, payload, timeout, api_key)
        record["requests"].append({"response": redact_response(response, api_key),
                                   "seconds": elapsed, "credentialRedactionEnabled": api_key is not None})
        message, calls = read_completion(response)
        record["receivedCallCount"] = len(calls)
        if case.get("expectNoTools"):
            record["outcome"] = "passed" if not calls and (message.get("content") or "").strip() == case["expectedAnswer"] else "task_failed"
            return record
        if not calls:
            raise ContractError("expected_tool_not_selected")
        allowed = set(case["allowedTools"])
        catalog = {tool["function"]["name"]: tool["function"] for tool in payload["tools"]}
        for call in calls:
            name = call["function"]["name"]
            if name not in allowed or name not in catalog:
                raise ContractError("wrong_tool_selected")
            arguments = read_json_bytes(call["function"]["arguments"].encode())
            validate_schema(arguments, catalog[name]["parameters"])
            if "exactArguments" in case and arguments != case["exactArguments"]:
                raise ContractError("task_arguments_mismatch")
            if "memoryIdentity" in case and memory_identity(arguments["id"]) != memory_identity(case["memoryIdentity"]):
                raise ContractError("task_memory_identity")
        if "forcedTool" in case and len(calls) != 1:
            raise ContractError("forced_call_count")
        continued = copy.deepcopy(payload)
        continued["tool_choice"] = "auto"
        continued["messages"].append(message)
        for call in calls:
            continued["messages"].append({"role": "tool", "tool_call_id": call["id"],
                "content": json.dumps({"synthetic": True, "real_tool_executed": False,
                    "oracle_value": case["receiptAnswer"]}, ensure_ascii=False)})
        record["continuationHash"] = digest(continued)
        record["httpAttempts"] += 1
        response, elapsed = transport(url, continued, timeout, api_key)
        record["requests"].append({"response": redact_response(response, api_key),
                                   "seconds": elapsed, "credentialRedactionEnabled": api_key is not None})
        final, later_calls = read_completion(response)
        record["outcome"] = "passed" if not later_calls and (final.get("content") or "").strip() == case["receiptAnswer"] else "continuation_failed"
    except ContractError as error:
        record["outcome"] = "blocked" if str(error) in ("authentication_blocked", "endpoint_unavailable") else "contract_failed"
        record["reason"] = str(error)
    return record


def atomic_json(path, value):
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=target.name + ".", dir=target.parent)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(json_bytes(value) + b"\n")
        os.replace(temporary, target)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", required=True)
    parser.add_argument("--catalog", required=True)
    parser.add_argument("--providers")
    parser.add_argument("--schema-fixtures-only", action="store_true",
                        help="Run independent argument/absence/null fixtures without network")
    parser.add_argument("--profiles", help="Verified per-provider controls; no guessed thinking modes")
    parser.add_argument("--provider-id", action="append", default=[])
    parser.add_argument("--authorization-env", action="append", default=[], metavar="PROVIDER_ID=ENV_NAME")
    parser.add_argument("--output", required=True)
    parser.add_argument("--timeout", type=float, default=30,
                        help="Diagnostic socket inactivity timeout, seconds (1..60); not a total wall-clock guarantee")
    parser.add_argument("--execute", action="store_true", help="Enable selected HTTP inference; all tools remain simulated")
    args = parser.parse_args(argv)
    if not 1 <= args.timeout <= 60:
        parser.error("timeout must be1..60 seconds")
    manifest, catalog = map(load_json, (args.manifest, args.catalog))
    if args.schema_fixtures_only:
        if args.execute:
            parser.error("schema fixtures never enable inference")
        tools = {tool["name"]: tool for tool in catalog["foreground"]}
        results = []
        for fixture in manifest["schemaFixtures"]:
            accepted, reason = True, None
            try:
                validate_schema(fixture["arguments"], tools[fixture["tool"]]["parameters"])
            except ContractError as error:
                accepted, reason = False, str(error)
            results.append({"tool": fixture["tool"], "accepted": accepted, "reason": reason,
                            "expectedAccepted": fixture["accepted"],
                            "passed": accepted == fixture["accepted"]})
        report = {"schemaVersion": 1, "mode": "schema_fixtures_only",
                  "catalogAssemblyHash": catalog.get("assemblySha256"),
                  "catalogHash": digest(catalog), "manifestHash": digest(manifest),
                  "httpRequests": 0, "realToolsExecuted": 0, "fixtures": results,
                  "xgrammarSourceModel": [{"value": value,
                      "jsonDecodedValueValid": True,
                      "boundedJsonBranchAccepts": xgrammar_bound_source_model(value),
                      "nativeDecoderExecuted": False} for value in ["abc", "a\nb", 'a"b', "雪😀"]],
                  "coverage": "Independent catalog argument oracle; not a native decoder or C# tool execution."}
        atomic_json(args.output, report)
        print(json.dumps({"output": args.output, "passed": sum(r["passed"] for r in results),
                          "total": len(results), "httpRequests": 0}))
        return 0 if all(result["passed"] for result in results) else 1
    if not args.providers:
        parser.error("provider diagnostics require --providers")
    providers = load_json(args.providers)
    profiles = load_json(args.profiles) if args.profiles else {}
    selected = [provider for provider in providers if provider["id"] in args.provider_id]
    if not selected or len(selected) > MAX_PROVIDERS or len(selected) != len(set(args.provider_id)):
        parser.error("select1..3 distinct configured provider IDs")
    cases, modes = manifest["cases"], manifest["thinkingModes"]
    if len(cases) * len(modes) * len(selected) > MAX_CASES:
        parser.error("manifest exceeds36 bounded cases")
    authorization = {}
    for declaration in args.authorization_env:
        identity, separator, environment = declaration.partition("=")
        if not separator or identity not in args.provider_id or not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", environment):
            parser.error("authorization must name a selected provider and environment variable")
        if identity in authorization:
            parser.error("duplicate authorization mapping")
        authorization[identity] = environment
    report = {"schemaVersion": 1, "mode": "execute_synthetic_tools" if args.execute else "offline_plan",
              "catalogAssemblyHash": catalog.get("assemblySha256"), "catalogHash": digest(catalog),
              "manifestHash": digest(manifest), "socketInactivityTimeoutSeconds": args.timeout,
              "profilesHash": digest(profiles),
              "limits": {"cases": MAX_CASES, "requests": MAX_REQUESTS, "callsPerResponse": MAX_CALLS},
              "realToolsExecuted": 0, "records": [], "coverage":
                  "Direct HTTP protocol diagnostics, not a production Harness run, GPU performance proof or native Codex evaluation."}
    sent = 0
    for provider in selected:
        for mode in modes:
            for case in cases:
                record = {"providerId": provider["id"], "providerType": provider["type"], "model": provider["model"],
                          "thinkingMode": mode, "case": case["id"]}
                try:
                    if not provider["enabled"]:
                        raise ContractError("provider_disabled")
                    if provider["type"] == "codex":
                        raise ContractError("native_codex_adapter_and_verified_auth_required")
                    if provider["type"] not in ("vllm", "tensorfold", "llama.cpp"):
                        raise ContractError("unsupported_provider_type")
                    url = chat_url(provider["baseUrl"], provider["type"])
                    record["requestEndpoint"] = url
                    payload = build_request(provider, case, mode, catalog[case.get("role", "foreground")], profiles)
                    key_environment = authorization.get(provider["id"])
                    key = os.environ.get(key_environment) if key_environment else None
                    if key_environment and not key:
                        raise ContractError("authorization_environment_missing")
                    if key and ("\r" in key or "\n" in key):
                        raise ContractError("invalid_authorization_value")
                    record["authorizationProvided"] = key is not None
                    record["request"] = payload
                    if not args.execute:
                        record["outcome"] = "planned"
                    elif sent + 2 > MAX_REQUESTS:
                        raise ContractError("request_budget_exhausted")
                    else:
                        outcome = evaluate_case(provider, case, payload, url, args.timeout, key)
                        record.update(outcome)
                        sent += outcome["httpAttempts"]
                except ContractError as error:
                    record.update(outcome="blocked", reason=str(error))
                report["records"].append(record)
                # Atomic checkpoints make interruption and endpoint loss diagnosable.
                report["httpRequests"] = sent
                atomic_json(args.output, report)
    summary = {outcome: sum(record["outcome"] == outcome for record in report["records"])
               for outcome in sorted({record["outcome"] for record in report["records"]})}
    print(json.dumps({"output": args.output, "outcomes": summary, "httpRequests": sent,
                      "realToolsExecuted": 0}))
    return 1 if any(record["outcome"] in ("contract_failed", "task_failed", "continuation_failed")
                    for record in report["records"]) else 2 if "blocked" in summary else 0


if __name__ == "__main__":
    raise SystemExit(main())
