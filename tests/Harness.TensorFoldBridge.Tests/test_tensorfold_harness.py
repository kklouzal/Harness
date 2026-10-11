"""CPU boundary/preparation tests; fingerprint cases use Jinja2, without TensorFold or GPU."""
from __future__ import annotations

import http.client
import hashlib
import importlib.util
import json
from pathlib import Path
import sys
import threading
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "tensorfold_harness.py"
SPEC = importlib.util.spec_from_file_location("tensorfold_harness", SCRIPT)
bridge = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(bridge)


class RequestError(Exception):
    pass


class CapacityError(RequestError):
    pass


class FakeTokenizer:
    def decode(self, tokens, *, skip_special_tokens):
        assert skip_special_tokens is False
        return "".join(chr(token) for token in tokens)


class FakeApp:
    """Independent small contract oracle: characters are tokens, image adds 8."""
    def __init__(self):
        self.model_ids = ["model", "alias"]
        self.thinking_budget = 0
        self.effective_context_window = 32
        self.tok = FakeTokenizer()
        self.vision = object()
        self.engine = SimpleNamespace(generate=self._must_not_generate)
        self.template = SimpleNamespace(efforts=frozenset({"low", "medium", "xhigh"}))
        self.default_thinking = True
        self.reasoning_effort = None
        self.prepared_calls = 0

    @staticmethod
    def _must_not_generate(*args, constraint=None, **kwargs):
        raise AssertionError("token counting generated tokens")

    def _check_fields(self, body):
        return "messages must be a list" if not isinstance(body.get("messages"), list) else None

    def _context_limit(self):
        return self.effective_context_window

    def _record_prepare(self):
        self.prepared_calls += 1

    def _prepare(self, body, chat):
        assert chat is True
        self._record_prepare()
        text = "<assistant>" + body["messages"][0]["content"]
        if body.get("chat_template_kwargs", {}).get("enable_thinking", True):
            text += "<think>"
        if body.get("tools"):
            text += "<tool>" + body["tools"][0]["function"]["name"]
        if body.get("image_fixture"):
            text += "I" * 8
            if self._context_limit() is not None and len(text) >= self._context_limit():
                raise RequestError("image prompt exceeds context")
        return SimpleNamespace(prompt=list(map(ord, text)))

    def prepare(self, body, chat):
        prepared = self._prepare(body, chat)
        if len(prepared.prompt) >= self.effective_context_window:
            raise RequestError("context length exceeded")
        return prepared


def body(text="Hi", **fields):
    return {"model": "model", "messages": [{"role": "user", "content": text}], **fields}


class PreparationTests(unittest.TestCase):
    def test_matches_independent_native_prompt_oracle(self):
        app = FakeApp()
        request = body("Hi", return_tokens=True, return_prompt=True)
        result = bridge.count_request(app, request, RequestError)
        expected = "<assistant>Hi<think>"
        self.assertEqual(result["count"], len(expected))
        self.assertEqual(result["tokens"], list(map(ord, expected)))
        self.assertEqual(result["prompt"], expected)
        self.assertEqual(result["tokens"], app.prepare(request, True).prompt)
        self.assertEqual(result["context_length"], 32)

    def test_overcapacity_text_and_images_count_without_mutation(self):
        for images in (False, True):
            app = FakeApp()
            request = body("X" * 40, image_fixture=images)
            with self.assertRaises(RequestError):
                app.prepare(request, True)
            result = bridge.count_request(app, request, RequestError)
            self.assertEqual(result["count"], 58 + (8 if images else 0))
            self.assertEqual(app._context_limit(), 32)
            self.assertNotIn("tokens", result)
            self.assertNotIn("prompt", result)

    def test_tools_thinking_and_alias_are_preserved(self):
        app = FakeApp()
        request = body(tools=[{"type": "function", "function": {"name": "private"}}],
                       chat_template_kwargs={"enable_thinking": False})
        request["model"] = "alias"
        result = bridge.count_request(app, request, RequestError)
        self.assertEqual(result["count"], len("<assistant>Hi<tool>private"))

    def test_boundary_validation_and_bounded_inspection(self):
        for request in (None, [], body(return_tokens=1), body(return_prompt="false"),
                        {"model": "unknown", "messages": []}, {"model": "model", "messages": "wrong"}):
            with self.assertRaises(RequestError):
                bridge.count_request(FakeApp(), request, RequestError)
        request = body("X" * bridge.MAX_RETURN_TOKENS, return_tokens=True)
        with self.assertRaisesRegex(RequestError, "inspection is limited"):
            bridge.count_request(FakeApp(), request, RequestError)
        request["return_tokens"] = False
        self.assertGreater(bridge.count_request(FakeApp(), request, RequestError)["count"], bridge.MAX_RETURN_TOKENS)

    def test_gate_exhaustion_and_cancellation_release_resources(self):
        gate = bridge.PreparationGate()
        for _ in range(16):
            self.assertTrue(gate._waiters.acquire(False))
        with self.assertRaises(CapacityError):
            with gate.enter(lambda: False, CapacityError, RuntimeError):
                self.fail("full queue admitted work")
        for _ in range(16):
            gate._waiters.release()
        with self.assertRaises(RuntimeError):
            with gate.enter(lambda: True, CapacityError, RuntimeError):
                self.fail("cancelled operation admitted work")
        with self.assertRaisesRegex(ValueError, "fixture"):
            with gate.enter(lambda: False, CapacityError, RuntimeError):
                raise ValueError("fixture")
        with gate.enter(lambda: False, CapacityError, RuntimeError):
            pass


class CapabilityMetadataTests(unittest.TestCase):
    def setUp(self):
        self.spec_patch = patch.object(bridge.importlib.util, "find_spec", return_value=None)
        self.spec_patch.start()
        self.addCleanup(self.spec_patch.stop)

    def template_app(self, source, *, separate_file=True):
        from jinja2.sandbox import ImmutableSandboxedEnvironment
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        app = FakeApp()
        app.model_dir = Path(temporary.name)
        (app.model_dir / "tokenizer_config.json").write_text(json.dumps({"chat_template": source}))
        if separate_file:
            (app.model_dir / "chat_template.jinja").write_text(source)
        environment = ImmutableSandboxedEnvironment(trim_blocks=True, lstrip_blocks=True)
        app.template.template = environment.from_string(source)
        return app

    def test_reports_canonical_efforts_and_explicit_effort_defaults_only(self):
        app = FakeApp()
        app.template.efforts = frozenset({"xhigh", "none", "low", "medium"})
        app.reasoning_effort = "high"
        calls = []
        def heard_effort(explicit, default, levels):
            calls.append((explicit, default, levels))
            return "xhigh"
        with patch.dict(sys.modules, {
            "tensorfold.server.request_options": SimpleNamespace(heard_effort=heard_effort),
        }):
            capabilities, fingerprint, provenance = bridge.capability_metadata(app)
        self.assertEqual(calls, [(None, "high", app.template.efforts)])
        self.assertEqual(capabilities["reasoning_efforts"], ["low", "medium", "xhigh"])
        self.assertEqual(capabilities["default_reasoning_effort"], "xhigh")
        self.assertNotIn("thinking_control", capabilities)
        self.assertNotIn("default_thinking", capabilities)
        self.assertIsNone(fingerprint)
        for field in ("reasoning_replay_field", "preserve_reasoning", "reasoning_with_tools"):
            self.assertNotIn(field, capabilities)
        self.assertEqual(provenance["server_version"], "0.6.1")

    def test_unknown_efforts_and_template_defaults_are_not_invented(self):
        app = FakeApp()
        del app.template.efforts
        capabilities, _, _ = bridge.capability_metadata(app)
        self.assertNotIn("reasoning_efforts", capabilities)
        self.assertNotIn("thinking_control", capabilities)
        self.assertNotIn("default_thinking", capabilities)
        self.assertNotIn("default_reasoning_effort", capabilities)
        app.template.efforts = frozenset()
        capabilities, _, _ = bridge.capability_metadata(app)
        self.assertEqual(capabilities["reasoning_efforts"], [])
        self.assertNotIn("default_reasoning_effort", capabilities)
        self.assertNotIn("thinking_control", capabilities)
        self.assertNotIn("default_thinking", capabilities)

    def test_always_thinking_and_alternative_keyword_shapes_do_not_advertise_a_toggle(self):
        # These are synthetic counterexamples to keyword-forwarding inference,
        # not model weights or a promise about every publisher template.
        for shape, source, levels in (
            ("gpt-oss-always-thinking-shape", "assistant:<think>{{ reasoning_effort }}", {"low", "medium", "high"}),
            ("deepseek-thinking-keyword-shape", "assistant:{% if thinking %}<think>{% endif %}", set()),
        ):
            with self.subTest(shape=shape):
                app = self.template_app(source)
                app.template.efforts = frozenset(levels)
                capabilities, fingerprint, _ = bridge.capability_metadata(app)
                self.assertIsNotNone(fingerprint)
                self.assertEqual(capabilities["reasoning_efforts"], sorted(levels))
                self.assertNotIn("thinking_control", capabilities)
                self.assertNotIn("default_thinking", capabilities)

    def test_effective_template_file_takes_precedence_and_exact_source_is_hashed(self):
        source = "  café {{ messages }}\n"
        app = self.template_app(source)
        (app.model_dir / "tokenizer_config.json").write_text(json.dumps({"chat_template": "different"}))
        _, fingerprint, provenance = bridge.capability_metadata(app)
        self.assertEqual(fingerprint, hashlib.sha256(source.encode("utf-8")).hexdigest())
        self.assertEqual(provenance["template_source"], "chat_template.jinja")
        self.assertEqual(provenance["template_identity"], "equivalent_active_compilation")

    def test_config_template_is_hashed_when_no_separate_template_exists(self):
        source = "{{ messages }} café"
        app = self.template_app(source, separate_file=False)
        _, fingerprint, provenance = bridge.capability_metadata(app)
        self.assertEqual(fingerprint, hashlib.sha256(source.encode("utf-8")).hexdigest())
        self.assertEqual(provenance["template_source"], "tokenizer_config.chat_template")

    def test_changed_or_invalid_source_is_not_claimed_as_active(self):
        for source in ("changed {{ messages }}", "{% if"):
            app = self.template_app("active {{ messages }}")
            (app.model_dir / "chat_template.jinja").write_text(source)
            capabilities, fingerprint, provenance = bridge.capability_metadata(app)
            self.assertIsNone(fingerprint)
            self.assertNotIn("template_identity", provenance)
            self.assertEqual(capabilities["reasoning_efforts"], ["low", "medium", "xhigh"])

    def test_changed_block_is_rejected_even_when_root_code_is_unchanged(self):
        active_source = "{% block result %}active{% endblock %}"
        replacement = "{% block result %}changed{% endblock %}"
        app = self.template_app(active_source)
        candidate = app.template.template.environment.from_string(replacement)
        self.assertEqual(candidate.root_render_func.__code__, app.template.template.root_render_func.__code__)
        (app.model_dir / "chat_template.jinja").write_text(replacement)
        self.assertIsNone(bridge.capability_metadata(app)[1])

    def test_changed_generated_global_or_default_binding_is_not_equivalent(self):
        app = self.template_app("{{ messages }}")
        root = app.template.template.root_render_func
        self.assertIn("str", root.__code__.co_names)
        root.__globals__["str"] = lambda _value: "changed"
        self.assertIsNone(bridge.capability_metadata(app)[1])
        app = self.template_app("{{ messages }}")
        root = app.template.template.root_render_func
        root.__defaults__ = (*root.__defaults__[:-1], object())
        self.assertIsNone(bridge.capability_metadata(app)[1])

    def test_tokenizer_fingerprint_uses_loaded_serialization_not_mutable_file(self):
        app = self.template_app("{{ messages }}")
        app.tok.to_str = lambda: '{"loaded":"tokenizer"}'
        (app.model_dir / "tokenizer.json").write_text('{"changed":"file"}')
        _, _, provenance = bridge.capability_metadata(app)
        self.assertEqual(provenance["tokenizer_sha256"], hashlib.sha256(
            b'{"loaded":"tokenizer"}').hexdigest())
        self.assertEqual(provenance["tokenizer_identity"], "runtime_serialization")

    def test_loaded_code_provenance_distinguishes_implementations_and_omits_unknown_code(self):
        app = FakeApp()
        initial = bridge.capability_metadata(app)[2]
        self.assertEqual(initial["code_identity"], "python_runtime_bytecode")
        self.assertEqual(initial["python_version"], sys.version.split()[0])
        for field in ("server_prepare_sha256", "server_check_fields_sha256", "engine_generate_sha256"):
            self.assertRegex(initial[field], "^[0-9a-f]{64}$")
        app.engine.generate = lambda *_args, constraint=None, **_kwargs: None
        changed = bridge.capability_metadata(app)[2]
        self.assertNotEqual(initial["engine_generate_sha256"], changed["engine_generate_sha256"])
        self.assertEqual(initial["server_prepare_sha256"], changed["server_prepare_sha256"])
        app.engine.generate = len
        self.assertNotIn("engine_generate_sha256", bridge.capability_metadata(app)[2])


class HttpTests(unittest.TestCase):
    def setUp(self):
        class NativeHandler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *_args):
                pass

            def _json(self, status, payload):
                raw = json.dumps(payload).encode()
                self.send_response(status)
                self.send_header("Content-Length", str(len(raw)))
                if self.close_connection:
                    self.send_header("Connection", "close")
                self.end_headers()
                self.wfile.write(raw)

            def do_POST(self):
                self._json(200, {"native": self.path})

        cancelled = type("RequestCancelled", (Exception,), {})
        modules = {
            "tensorfold.server.cancellation": SimpleNamespace(RequestCancelled=cancelled,
                                                               socket_cancellation=lambda _connection: SimpleNamespace(cancelled=False)),
            "tensorfold.server.errors": SimpleNamespace(RequestError=RequestError, CapacityError=CapacityError,
                                                         error_body=lambda error: {"message": str(error)}),
        }
        self.module_patch = patch.dict(sys.modules, modules)
        self.module_patch.start()
        self.app = FakeApp()
        from jinja2.sandbox import ImmutableSandboxedEnvironment
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.app.model_dir = Path(temporary.name)
        self.template_source = "{{ messages }}"
        (self.app.model_dir / "chat_template.jinja").write_text(self.template_source)
        self.app.template.template = ImmutableSandboxedEnvironment().from_string(self.template_source)
        with patch.object(bridge.importlib.util, "find_spec", return_value=None):
            handler = bridge.make_handler_factory(lambda _app: NativeHandler)(self.app)
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        self.thread = threading.Thread(target=self.server.serve_forever)
        self.thread.start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)
        self.assertFalse(self.thread.is_alive())
        self.module_patch.stop()

    def request(self, path, payload, headers=None):
        connection = http.client.HTTPConnection(*self.server.server_address, timeout=2)
        try:
            connection.request("POST", path, payload, headers or {})
            response = connection.getresponse()
            return response.status, json.loads(response.read())
        finally:
            connection.close()

    def test_count_route_caps_and_native_passthrough(self):
        status, result = self.request("/v1/tokenize?probe=1", json.dumps(body()))
        self.assertEqual(status, 200)
        self.assertEqual(result["count"], 20)
        self.assertEqual(result["capabilities"], {
            "structured_output": False, "vision": True, "video": False,
            "reasoning_efforts": ["low", "medium", "xhigh"],
        })
        self.assertEqual(result["provenance"]["server_version"], "0.6.1")
        self.assertEqual(result["chat_template_sha256"], hashlib.sha256(
            self.template_source.encode("utf-8")).hexdigest())
        self.assertEqual(result["provenance"]["template_identity"], "equivalent_active_compilation")
        self.assertEqual(self.request("/v1/chat/completions", "{}"), (200, {"native": "/v1/chat/completions"}))

    def test_metadata_retains_initialized_template_identity_after_file_changes(self):
        (self.app.model_dir / "chat_template.jinja").write_text("changed {{ messages }}")
        status, result = self.request("/v1/tokenize", json.dumps(body()))
        self.assertEqual(status, 200)
        self.assertEqual(result["chat_template_sha256"], hashlib.sha256(
            self.template_source.encode("utf-8")).hexdigest())
        self.assertEqual(result["capabilities"]["reasoning_efforts"], ["low", "medium", "xhigh"])

    def test_bad_body_limit_json_and_model_fail_without_counting(self):
        for payload in ("[]", "{", '{"model":"model","messages":[],"temperature":NaN}', json.dumps(body(model="other"))):
            status, result = self.request("/v1/tokenize", payload)
            self.assertEqual(status, 400, result)
        status, _ = self.request("/v1/tokenize", "", {"Content-Length": str(bridge.MAX_BODY_BYTES + 1)})
        self.assertEqual(status, 400)
        self.assertEqual(self.app.prepared_calls, 0)


if __name__ == "__main__":
    unittest.main()
