"""Isolated boundary/receipt checks; no configured provider or real tool executes."""

import copy
import importlib.util
import json
from pathlib import Path
import threading
import tempfile
import unittest
from contextlib import contextmanager, redirect_stdout
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import StringIO


SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "provider-interface-eval.py"
SPEC = importlib.util.spec_from_file_location("provider_interface_eval", SCRIPT)
EVAL = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(EVAL)


def completion(calls=None, content=None, finish=None):
    return {"choices": [{"index": 0, "finish_reason": finish or ("tool_calls" if calls else "stop"),
        "message": {"role": "assistant", "content": content, "tool_calls": calls or []}}]}


def call(name="file_create", arguments=None, identity="fixture-call"):
    return {"id": identity, "type": "function", "function": {"name": name,
        "arguments": json.dumps(arguments if arguments is not None else
                                {"path": "out/x.txt", "content": "line1\n\"line2\""})}}


@contextmanager
def loopback_response(body, content_type="application/json", content_length=None, chunked=False):
    """Owned response fixture; early client rejection may close its socket."""
    class Handler(BaseHTTPRequestHandler):
        def do_POST(self):
            self.rfile.read(int(self.headers["Content-Length"]))
            headers = [b"HTTP/1.0 200 OK", b"Connection: close"]
            if content_type is not None:
                headers.append(b"Content-Type: " + content_type.encode("ascii"))
            if chunked:
                headers.append(b"Transfer-Encoding: chunked")
            elif content_length is not False:
                length = str(len(body)) if content_length is None else str(content_length)
                headers.append(b"Content-Length: " + length.encode("ascii"))
            try:
                self.connection.sendall(b"\r\n".join(headers) + b"\r\n\r\n" + body)
            except (BrokenPipeError, ConnectionResetError):
                # Expected when the client rejects headers without reading body.
                pass
        def log_message(self, *unused):
            pass
    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_port}/v1/chat/completions"
    finally:
        server.shutdown()
        server.server_close()
        thread.join()


class EvalTests(unittest.TestCase):
    def setUp(self):
        # Independent fixture contract: create's optional concurrency hash is a
        # string when present; null never means omission. No file is written.
        self.schema = {"type": "object", "additionalProperties": False,
            "properties": {"path": {"type": "string", "minLength": 1},
                           "content": {"type": "string"},
                           "expected_sha256": {"type": "string", "pattern": "^[0-9a-f]{64}$"}},
            "required": ["path", "content"]}
        self.tools = [{"name": "file_create", "description": "Fixture create",
                       "parameters": self.schema}]
        self.provider = {"id": "fixture-provider", "type": "vllm", "model": "fixture-model",
                         "enabled": True, "baseUrl": "http://127.0.0.1/"}
        self.case = {"id": "fixture", "forcedTool": "file_create",
            "advertisedTools": ["file_create"], "allowedTools": ["file_create"],
            "prompt": "Prepare fixture call", "receiptAnswer": "RECEIPT_VALUE",
            "exactArguments": {"path": "out/x.txt", "content": "line1\n\"line2\""}}
        self.payload = EVAL.build_request(self.provider, self.case, "baseline", self.tools, {})

    def test_absent_hash_and_escaped_text_are_valid(self):
        EVAL.validate_schema(self.case["exactArguments"], self.schema)
        EVAL.read_json_bytes(EVAL.json_bytes(self.case["exactArguments"]))

    def test_nullable_required_lowering_changes_input_contract(self):
        args = dict(self.case["exactArguments"], expected_sha256=None)
        with self.assertRaisesRegex(EVAL.ContractError, "schema_type"):
            EVAL.validate_schema(args, self.schema)
        changed = copy.deepcopy(self.schema)
        changed["properties"]["expected_sha256"]["type"] = ["string", "null"]
        changed["required"].append("expected_sha256")
        EVAL.validate_schema(args, changed)
        with self.assertRaisesRegex(EVAL.ContractError, "schema_required"):
            EVAL.validate_schema(self.case["exactArguments"], changed)

    def test_boolean_does_not_satisfy_integer_parameter(self):
        with self.assertRaisesRegex(EVAL.ContractError, "schema_type"):
            EVAL.validate_schema(True, {"type": "integer", "minimum": 1})

    def test_large_integer_fails_range_without_float_coercion(self):
        value = EVAL.read_json_bytes(b"1" + b"0" * 1000)
        with self.assertRaisesRegex(EVAL.ContractError, "schema_number_range"):
            EVAL.validate_schema(value, {"type": "integer", "minimum": 1, "maximum": 86400})
        EVAL.validate_schema(value, {"type": "integer", "minimum": 0})

    def test_date_time_requires_valid_explicit_offset(self):
        schema = {"type": "string", "format": "date-time"}
        EVAL.validate_schema("2026-10-11T14:00:00Z", schema)
        EVAL.validate_schema("2026-10-11T14:00:00+02:00", schema)
        for value in ["2026-10-11", "2026-02-30T14:00:00Z", "2026-10-11T14:00:00"]:
            with self.assertRaisesRegex(EVAL.ContractError, "schema_date_time"):
                EVAL.validate_schema(value, schema)

    def test_numeric_overflow_and_boolean_choice_index_are_rejected(self):
        with self.assertRaisesRegex(EVAL.ContractError, "nonfinite_json_number"):
            EVAL.read_json_bytes(b'{"value":1e999}')
        response = completion(content="COPPER")
        response["choices"][0]["index"] = False
        with self.assertRaisesRegex(EVAL.ContractError, "invalid_choice"):
            EVAL.read_completion(response)

    def test_python_integer_digit_limit_is_a_contract_failure(self):
        with self.assertRaisesRegex(EVAL.ContractError, "invalid_json"):
            EVAL.read_json_bytes(b"1" + b"0" * 5000)

    def test_source_model_identifies_json_escape_branch_only(self):
        self.assertTrue(EVAL.xgrammar_bound_source_model("abc"))
        self.assertFalse(EVAL.xgrammar_bound_source_model("a\nb"))
        self.assertFalse(EVAL.xgrammar_bound_source_model('a"b'))
        self.assertTrue(EVAL.xgrammar_bound_source_model("雪😀"))
        self.assertFalse(EVAL.xgrammar_bound_source_model("雪😀", ensure_ascii=True))

    def test_credential_echo_is_redacted_without_changing_task_evaluation(self):
        case = {"id": "no-tool", "expectNoTools": True, "expectedAnswer": "COPPER"}
        for response, expected in [(completion(content="COPPER"), "passed"),
                                   ({"choices": []}, "contract_failed")]:
            response["debug"] = {"fixture-key": "Bearer fixture-key"}
            result = EVAL.evaluate_case(self.provider, case, self.payload, "fixture", 1, "fixture-key",
                                       lambda *unused: (response, 0))
            self.assertEqual(result["outcome"], expected)
            self.assertNotIn("fixture-key", json.dumps(result))

    def test_offline_cli_accepts_authoritative_llama_provider_identity(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            identity = "11111111-1111-4111-8111-111111111111"
            provider = dict(self.provider, id=identity, type="llama.cpp")
            inputs = {"manifest.json": {"thinkingModes": ["baseline"], "cases": [self.case]},
                      "catalog.json": {"foreground": self.tools, "child": self.tools},
                      "providers.json": [provider]}
            for name, value in inputs.items():
                (root / name).write_text(json.dumps(value))
            with redirect_stdout(StringIO()):
                status = EVAL.main(["--manifest", str(root / "manifest.json"),
                    "--catalog", str(root / "catalog.json"), "--providers", str(root / "providers.json"),
                    "--provider-id", identity, "--output", str(root / "report.json")])
            self.assertEqual(status, 0)
            report = EVAL.load_json(root / "report.json")
            self.assertEqual(report["records"][0]["outcome"], "planned")
            self.assertEqual(report["httpRequests"], 0)

    def test_duplicate_and_invalid_unicode_json_fail_before_use(self):
        for payload, reason in [(b'{"x":1,"x":2}', "duplicate_json_property"),
                                (b'{"x":"\\ud800"}', "invalid_unicode")]:
            with self.subTest(reason=reason), self.assertRaisesRegex(EVAL.ContractError, reason):
                EVAL.read_json_bytes(payload)

    def test_bad_choice_and_false_calls_do_not_become_empty_success(self):
        malformed = [{"choices": [5]}, completion(content="COPPER")]
        malformed[1]["choices"][0]["message"]["tool_calls"] = False
        for response in malformed:
            with self.assertRaises(EVAL.ContractError):
                EVAL.read_completion(response)

    def test_duplicate_id_and_truncated_finish_are_visible(self):
        with self.assertRaisesRegex(EVAL.ContractError, "invalid_tool_identity"):
            EVAL.read_completion(completion([call(), call()]))
        with self.assertRaisesRegex(EVAL.ContractError, "completion_limit"):
            EVAL.read_completion(completion([call()], finish="length"))

    def test_wrong_choice_and_argument_mismatch_stop_before_continuation(self):
        for received, reason in [(call(name="exec"), "wrong_tool_selected"),
                                 (call(arguments={"path": "other", "content": "x"}), "task_arguments_mismatch")]:
            sent = []
            def transport(url, payload, timeout, api_key):
                sent.append(payload)
                return completion([received]), 0
            result = EVAL.evaluate_case(self.provider, self.case, self.payload, "fixture", 1, None, transport)
            self.assertEqual((result["outcome"], result["reason"], len(sent)),
                             ("contract_failed", reason, 1))

    def test_synthetic_receipt_preserves_call_id_and_original_call(self):
        sent = []
        original = call()
        def transport(url, payload, timeout, api_key):
            sent.append(copy.deepcopy(payload))
            return (completion([original]) if len(sent) == 1 else completion(content="RECEIPT_VALUE")), 0
        result = EVAL.evaluate_case(self.provider, self.case, self.payload, "fixture", 1, None, transport)
        self.assertEqual(result["outcome"], "passed")
        self.assertEqual(result["httpAttempts"], 2)
        replay, receipt = sent[1]["messages"][-2:]
        self.assertEqual(replay["tool_calls"], [original])
        self.assertEqual(receipt["role"], "tool")
        self.assertEqual(receipt["tool_call_id"], original["id"])
        self.assertFalse(json.loads(receipt["content"])["real_tool_executed"])
        self.assertEqual(sent[1]["tool_choice"], "auto")

    def test_failed_second_request_counts_attempt_and_preserves_first_result(self):
        sent = []
        def transport(url, payload, timeout, api_key):
            sent.append(payload)
            if len(sent) == 2:
                raise EVAL.ContractError("endpoint_unavailable")
            return completion([call()]), 0
        result = EVAL.evaluate_case(self.provider, self.case, self.payload, "fixture", 1, None, transport)
        self.assertEqual(result["outcome"], "blocked")
        self.assertEqual(result["httpAttempts"], 2)
        self.assertEqual(len(result["requests"]), 1)

    def test_no_tool_control_requires_correct_answer(self):
        case = {"id": "no-tool", "expectNoTools": True, "expectedAnswer": "COPPER"}
        for answer, outcome in [("COPPER", "passed"), (None, "task_failed"), ("wrong", "task_failed")]:
            result = EVAL.evaluate_case(self.provider, case, self.payload, "fixture", 1, None,
                                       lambda *unused: (completion(content=answer), 0))
            self.assertEqual(result["outcome"], outcome)
            self.assertEqual(result["httpAttempts"], 1)

    def test_memory_receipt_cannot_hide_retrieval_of_wrong_identity(self):
        expected = "memory:11111111-1111-4111-8111-111111111111"
        case = {"id": "memory", "allowedTools": ["memory_get"],
                "memoryIdentity": expected, "receiptAnswer": "COPPER"}
        payload = dict(self.payload, tools=[{"function": {"name": "memory_get",
                    "parameters": {"type": "object", "properties": {"id": {"type": "string"}},
                                   "required": ["id"], "additionalProperties": False}}}])
        for identity, expected_outcome in [(expected, "passed"),
                ("11111111-1111-4111-8111-111111111111", "passed"),
                ("memory:22222222-2222-4222-8222-222222222222", "contract_failed")]:
            sent = []
            def transport(*unused):
                sent.append(True)
                return (completion([call("memory_get", {"id": identity})]) if len(sent) == 1
                        else completion(content="COPPER")), 0
            result = EVAL.evaluate_case(self.provider, case, payload, "fixture", 1, None, transport)
            self.assertEqual(result["outcome"], expected_outcome)

    def test_unverified_thinking_is_blocked_and_verified_options_preserved(self):
        with self.assertRaisesRegex(EVAL.ContractError, "thinking_profile_unverified"):
            EVAL.request_options(self.provider, "low", {})
        profiles = {self.provider["id"]: {"servedModel": self.provider["model"],
            "evidence": "verified-template-sha256", "selections": {"low": {"reasoning_effort": "low"}}}}
        result = EVAL.build_request(self.provider, self.case, "low", self.tools, profiles)
        self.assertEqual(result["reasoning_effort"], "low")
        self.assertNotIn("reasoning_effort", self.payload)

    def test_credential_urls_and_unrecognized_paths_are_rejected(self):
        for url in ["https://user:secret@example.test/", "https://example.test/?key=secret",
                    "https://example.test/#secret", "file:///tmp/data"]:
            with self.assertRaises(EVAL.ContractError):
                EVAL.chat_url(url, "vllm")

    def test_provider_routes_preserve_prefix_and_tensorfold_root_rule(self):
        examples = [("vllm", "https://example.test/prefix/", "/prefix/v1/chat/completions"),
                    ("llama.cpp", "https://example.test/v1/", "/v1/v1/chat/completions"),
                    ("tensorfold", "https://example.test/prefix/v1/", "/prefix/v1/chat/completions"),
                    ("tensorfold", "https://example.test/prefix/V1/", "/prefix/V1/v1/chat/completions"),
                    ("vllm", "https://example.test/prefix//", "/prefix//v1/chat/completions")]
        for kind, base, path in examples:
            self.assertEqual(EVAL.chat_url(base, kind), "https://example.test" + path)

    def test_http_wrong_or_missing_mime_cannot_pass_on_valid_json(self):
        body = EVAL.json_bytes(completion(content="COPPER"))
        case = {"id": "no-tool", "expectNoTools": True, "expectedAnswer": "COPPER"}
        for media_type in ["text/html", None]:
            with loopback_response(body, content_type=media_type) as url:
                result = EVAL.evaluate_case(self.provider, case, self.payload, url, 1, None)
            self.assertEqual((result["outcome"], result["reason"], result["httpAttempts"]),
                             ("contract_failed", "response_media_type", 1))

    def test_http_declared_short_read_cannot_pass_on_complete_json_prefix(self):
        body = EVAL.json_bytes(completion(content="COPPER"))
        case = {"id": "no-tool", "expectNoTools": True, "expectedAnswer": "COPPER"}
        with loopback_response(body, content_length=len(body) + 100) as url:
            result = EVAL.evaluate_case(self.provider, case, self.payload, url, 1, None)
        self.assertEqual((result["outcome"], result["reason"], result["httpAttempts"]),
                         ("contract_failed", "incomplete_http_response", 1))

    def test_http_length_cap_and_invalid_length_fail_before_json_use(self):
        body = EVAL.json_bytes(completion(content="COPPER"))
        for length, reason in [(EVAL.MAX_JSON_BYTES + 1, "response_byte_limit"),
                               ("-1", "invalid_response_length"),
                               ("1e3", "invalid_response_length"),
                               ("9" * 1000, "response_byte_limit")]:
            with loopback_response(body, content_length=length) as url:
                with self.assertRaisesRegex(EVAL.ContractError, "^" + reason + "$"):
                    EVAL.post_chat(url, self.payload, 1)

    def test_incomplete_chunk_transport_is_a_fixed_contract_failure(self):
        body = EVAL.json_bytes(completion(content="COPPER"))
        # A complete JSON chunk followed by EOF lacks HTTP's terminating chunk.
        encoded = f"{len(body):x}\r\n".encode() + body + b"\r\n"
        with loopback_response(encoded, chunked=True) as url:
            with self.assertRaisesRegex(EVAL.ContractError, "^invalid_http_response$"):
                EVAL.post_chat(url, self.payload, 1)

    def test_valid_json_mime_parameters_and_unknown_length_remain_supported(self):
        body = EVAL.json_bytes(completion(content="COPPER"))
        for length in [None, False]:
            with loopback_response(body, content_type="Application/JSON; charset=utf-8",
                                   content_length=length) as url:
                result, unused_elapsed = EVAL.post_chat(url, self.payload, 1)
            self.assertEqual(result, completion(content="COPPER"))

    def test_duplicate_json_and_schema_failure_are_failed_case_records(self):
        case = {"id": "no-tool", "expectNoTools": True, "expectedAnswer": "COPPER"}
        body = b'{"choices":[],"choices":[]}'
        with loopback_response(body) as url:
            result = EVAL.evaluate_case(self.provider, case, self.payload, url, 1, None)
        self.assertEqual((result["outcome"], result["reason"]),
                         ("contract_failed", "duplicate_json_property"))
        malformed = call(arguments={"path": "out/x.txt", "content": 1})
        result = EVAL.evaluate_case(self.provider, self.case, self.payload, "fixture", 1, None,
                                   lambda *unused: (completion([malformed]), 0))
        self.assertEqual((result["outcome"], result["reason"], result["httpAttempts"]),
                         ("contract_failed", "schema_type", 1))

    def test_http_auth_error_does_not_echo_secret_body(self):
        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                body = b"secret-from-auth-error-body"
                self.send_response(401)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            def log_message(self, *unused):
                pass
        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
        thread.start()
        try:
            with self.assertRaisesRegex(EVAL.ContractError, "^authentication_blocked$"):
                EVAL.post_chat(f"http://127.0.0.1:{server.server_port}/v1/chat/completions",
                               self.payload, 1, "fixture-key")
        finally:
            server.shutdown()
            server.server_close()
            thread.join()

    def test_redirect_is_not_followed_with_authorization(self):
        received = []
        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                received.append(self.path)
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(302)
                self.send_header("Location", "/unexpected")
                self.send_header("Content-Length", "0")
                self.end_headers()
            def log_message(self, *unused):
                pass
        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
        thread.start()
        try:
            with self.assertRaisesRegex(EVAL.ContractError, "http_redirect_blocked"):
                EVAL.post_chat(f"http://127.0.0.1:{server.server_port}/v1/chat/completions",
                               self.payload, 1, "fixture-key")
            self.assertEqual(received, ["/v1/chat/completions"])
        finally:
            server.shutdown()
            server.server_close()
            thread.join()


if __name__ == "__main__":
    unittest.main()
