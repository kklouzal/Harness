"""Boundary and preparation-policy tests; no TensorFold dependency or GPU needed."""
from __future__ import annotations

import http.client
import importlib.util
import json
from pathlib import Path
import sys
import threading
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
        self.assertEqual(result["capabilities"], {"structured_output": False, "vision": True, "video": False})
        self.assertEqual(self.request("/v1/chat/completions", "{}"), (200, {"native": "/v1/chat/completions"}))

    def test_bad_body_limit_json_and_model_fail_without_counting(self):
        for payload in ("[]", "{", '{"model":"model","messages":[],"temperature":NaN}', json.dumps(body(model="other"))):
            status, result = self.request("/v1/tokenize", payload)
            self.assertEqual(status, 400, result)
        status, _ = self.request("/v1/tokenize", "", {"Content-Length": str(bridge.MAX_BODY_BYTES + 1)})
        self.assertEqual(status, 400)
        self.assertEqual(self.app.prepared_calls, 0)


if __name__ == "__main__":
    unittest.main()
