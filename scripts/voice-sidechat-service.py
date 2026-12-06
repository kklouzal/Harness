#!/usr/bin/env python3
"""Serve the evaluated voice admission scores from pinned local models."""

import argparse
import asyncio
from concurrent.futures import ThreadPoolExecutor
import hashlib
import hmac
import importlib.util
import ipaddress
import json
import os
from pathlib import Path
import sys


MODEL_REVISION = "06f691ec63b3a4b6a522116d555156ac81e2e31f"
MODEL_HASHES = {
    "config.json": "2d5f6336d8f712745d038a7915d38f324605da2a83345d9da34ad11ccacc7710",
    "context-int8.onnx": "b1b49b618e5f744727808c8f0bed87f7d185452d4095669bbb6d6f915729afcb",
    "line-int8.onnx": "2214091259048019a78772021cfee849f57c305499db9162e1f70e9d49919635",
    "tokenizer.json": "6c8aaa9a542084f2457eab775d4eeb51f92a70c0fd9de28d5edb0ddec3c08d30",
}
# BSD-2-Clause Pipecat sources at 90dbf0dfacefcd9f5f7778402e4239bc5adcd538.
RUNTIME_HASHES = {
    "pipecat.classifiers.sidechat.conversation": "af6131e8d97d7e197cd5ba676d03abb97a771d2d690a5704119869c837252a3d",
    "pipecat.classifiers.sidechat.model": "58f43c2085024313c10488727879cd3e2d0b5c5961e610a2bf0cc4d7f7e15098",
}
SCORE_PATH = "/v1/voice-admission/score"
FIRST_CONTACT_PATH = "/v1/voice-admission/first-contact"
FIRST_CONTACT_REVISION = "22c9979ce4fbcdc5acdc310c6641c32797eff1aa980b8f7a2db8a8ea23429a48"
FIRST_CONTACT_BUILD = "b11541-f2918cabb"
FIRST_CONTACT_SLOTS = 1
FIRST_CONTACT_QUERY = (
    "The person who finished speaking hands the conversational floor to the named voice agent "
    "and needs the agent to respond."
)
REQUEST_FIELDS = {"agent", "speaker", "utterance", "history", "alone"}
TURN_FIELDS = {"speaker", "text", "role"}
MAX_BODY = 2 * 1024 * 1024
MAX_HISTORY = 8
MAX_NAME = 256
MAX_TEXT = 20_000
MAX_INFERENCE = 2
REQUEST_SECONDS = 0.5
RERANK_SECONDS = 6
LAN_NETWORKS = tuple(map(ipaddress.ip_network, ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7")))


def require_digest(path, expected, label):
    try:
        with path.open("rb") as stream:
            actual = hashlib.file_digest(stream, "sha256").hexdigest()
    except OSError:
        raise ValueError(f"cannot read pinned {label}") from None
    if actual != expected:
        raise ValueError(f"digest mismatch for pinned {label}")


def load_scorer(folder, threads):
    os.environ["ORT_DISABLE_TELEMETRY"] = "1"
    for name, expected in MODEL_HASHES.items():
        require_digest(folder / name, expected, name)
    for name, expected in RUNTIME_HASHES.items():
        spec = importlib.util.find_spec(name)
        if spec is None or spec.origin is None:
            raise ValueError(f"cannot locate pinned {name}")
        require_digest(Path(spec.origin), expected, name)

    from pipecat.classifiers.sidechat.conversation import SidechatAgent, SidechatLine, SidechatTurn
    from pipecat.classifiers.sidechat.model import PipecatSidechatModel

    model = PipecatSidechatModel(folder, precision="int8", threads=threads)

    def score(request):
        agent = SidechatAgent(name=request["agent"])
        line = SidechatLine(
            text=request["utterance"],
            speaker=request["speaker"],
            history=tuple(
                SidechatTurn(text=turn["text"], speaker=turn["speaker"], agent=turn["role"] == "agent")
                for turn in request["history"]
            ),
        )
        # The pinned feature builder does not use the evaluated replay's alone flag.
        probability = model.answer(agent, line).respond
        if not 0 <= probability <= 1:
            raise RuntimeError("invalid model score")
        return round(probability, 6)

    return score


def first_contact_passage(request):
    aliases = {request["speaker"]: "h1"}
    history = []
    # Allocate aliases before retaining the final four turns, as in the evaluated rendering.
    for turn in request["history"]:
        actor = ("Voice agent" if turn["role"] == "agent" else
                 aliases.setdefault(turn["speaker"], f"h{len(aliases) + 1}"))
        text = " ".join(turn["text"].split())[:400]
        history.append(f"{actor}: {text}")
    utterance = " ".join(request["utterance"].split())[:400]
    return "\n".join([
        f"Voice agent: {request['agent']}", f"Current utterance from h1: {utterance}",
        "Earlier utterances, most recent first:", *reversed(history[-4:]),
    ])


class FirstContactReranker:
    def __init__(self, client):
        import httpx

        self.client = client
        self.pre_submit_errors = (httpx.ConnectError, httpx.ConnectTimeout, httpx.PoolTimeout)
        self.pending = set()
        self.available = True

    async def _json(self, method, path, limit, **kwargs):
        settled = False
        try:
            async with asyncio.timeout(RERANK_SECONDS):
                async with self.client.stream(method, path, **kwargs) as response:
                    # The pinned native rerank handler sends headers only after the task settles.
                    settled = True
                    if (response.status_code != 200
                            or response.headers.get("content-encoding", "identity").lower() != "identity"
                            or response.headers.get("content-type", "").split(";", 1)[0].strip() != "application/json"):
                        raise ValueError("invalid first-contact HTTP response")
                    body = bytearray()
                    async for chunk in response.aiter_raw(chunk_size=4096):
                        if len(chunk) > limit - len(body):
                            raise ValueError("first-contact response exceeds its limit")
                        body.extend(chunk)
        except self.pre_submit_errors:
            raise
        except Exception:
            if method == "POST" and not settled:
                # An ambiguous loss after dispatch is not proof of native completion.
                self.available = False
            raise
        return json.loads(body.decode("utf-8"), object_pairs_hook=unique_object)

    async def verify(self):
        props = await self._json("GET", "/props", 64 * 1024)
        if (not isinstance(props, dict) or props.get("model_alias") != FIRST_CONTACT_REVISION
                or props.get("build_info") != FIRST_CONTACT_BUILD
                or type(props.get("total_slots")) is not int or props["total_slots"] != FIRST_CONTACT_SLOTS):
            raise ValueError("first-contact reranker identity or capacity does not match its pin")

    async def _score(self, request):
        # Jina's documents shape runs the same singleton task as texts and exposes the model
        # identity. Do not send a model field, which the native server would echo verbatim.
        response = await self._json("POST", "/v1/rerank", 1024, json={
            "query": FIRST_CONTACT_QUERY,
            "documents": [first_contact_passage(request)],
        })
        if (not isinstance(response, dict) or response.get("model") != FIRST_CONTACT_REVISION
                or response.get("object") != "list"):
            raise ValueError("unexpected first-contact model")
        results = response.get("results")
        if not isinstance(results, list) or len(results) != 1 or not isinstance(results[0], dict):
            raise ValueError("invalid singleton rerank result")
        result = results[0]
        index, value = result.get("index"), result.get("relevance_score")
        if type(index) is not int or index != 0 or type(value) not in (int, float) or not 0 <= value <= 1:
            raise ValueError("invalid rerank score")
        return value

    def submit(self, request):
        if not self.available:
            raise RequestError(503, "model_unavailable")
        if self.pending:
            raise RequestError(503, "busy")
        pending = asyncio.create_task(self._score(request))
        self.pending.add(pending)
        pending.add_done_callback(self.pending.discard)
        return pending

    async def drain(self):
        await asyncio.gather(*self.pending, return_exceptions=True)


def unique_object(pairs):
    fields = dict(pairs)
    if len(fields) != len(pairs):
        raise ValueError("duplicate field")
    return fields


def checked_text(value, limit):
    if not isinstance(value, str) or not 0 < len(value) <= limit or not value.strip():
        raise ValueError("invalid text field")
    # JSON escapes can leave lone UTF-16 surrogates even after decoding UTF-8.
    value.encode("utf-8")


def decode_request(body):
    request = json.loads(body.decode("utf-8"), object_pairs_hook=unique_object)
    if not isinstance(request, dict) or request.keys() != REQUEST_FIELDS:
        raise ValueError("invalid request fields")
    checked_text(request["agent"], MAX_NAME)
    checked_text(request["speaker"], MAX_NAME)
    checked_text(request["utterance"], MAX_TEXT)
    if request["alone"] is not None and type(request["alone"]) is not bool:
        raise ValueError("invalid alone flag")
    history = request["history"]
    if not isinstance(history, list) or len(history) > MAX_HISTORY:
        raise ValueError("invalid history length")
    for turn in history:
        if not isinstance(turn, dict) or turn.keys() != TURN_FIELDS or turn["role"] not in ("human", "agent"):
            raise ValueError("invalid history turn")
        checked_text(turn["speaker"], MAX_NAME)
        checked_text(turn["text"], MAX_TEXT)
    return request


async def reply(send, status, payload, extra=()):
    body = json.dumps(payload, allow_nan=False, separators=(",", ":")).encode("utf-8")
    headers = [
        (b"content-type", b"application/json"),
        (b"content-length", str(len(body)).encode("ascii")),
        (b"cache-control", b"no-store"),
        *extra,
    ]
    await send({"type": "http.response.start", "status": status, "headers": headers})
    await send({"type": "http.response.body", "body": body})


class RequestError(Exception):
    def __init__(self, status, code):
        self.status = status
        self.code = code


async def read_request(receive):
    body = bytearray()
    while True:
        message = await receive()
        if message["type"] == "http.disconnect":
            return None
        if len(message["body"]) > MAX_BODY - len(body):
            raise RequestError(413, "request_too_large")
        body.extend(message["body"])
        if not message.get("more_body", False):
            break
    try:
        return decode_request(body)
    except (ValueError, RecursionError):
        raise RequestError(400, "invalid_request") from None


def build_app(score, authorization, executor, first_contact=None):
    active = 0

    def finished(result, is_first_contact):
        nonlocal active
        # After an ambiguous native loss, retain its slot until the service pair restarts.
        if not is_first_contact or first_contact.available:
            active -= 1
        # A disconnected caller can leave the worker running without an awaiting request.
        if not result.cancelled():
            result.exception()

    async def app(scope, receive, send):
        nonlocal active
        path, method = scope["path"], scope["method"]
        is_first_contact = path == FIRST_CONTACT_PATH and first_contact is not None
        if not is_first_contact and path not in (SCORE_PATH, "/healthz"):
            await reply(send, 404, {"error": "not_found"})
            return
        allowed = "GET" if path == "/healthz" else "POST"
        if method != allowed:
            await reply(send, 405, {"error": "method_not_allowed"}, ((b"allow", allowed.encode("ascii")),))
            return
        if path == "/healthz":
            await reply(send, 200, {"model_revision": MODEL_REVISION})
            return
        headers = scope["headers"]
        if authorization is not None:
            credentials = [value for name, value in headers if name == b"authorization"]
            if len(credentials) != 1 or not hmac.compare_digest(credentials[0], authorization):
                await reply(send, 401, {"error": "unauthorized"}, ((b"www-authenticate", b"Bearer"),))
                return
        media_types = [value.split(b";", 1)[0].strip().lower() for name, value in headers if name == b"content-type"]
        if media_types != [b"application/json"]:
            await reply(send, 415, {"error": "unsupported_media_type"})
            return
        if is_first_contact and not first_contact.available:
            await reply(send, 503, {"error": "model_unavailable"})
            return
        if active >= MAX_INFERENCE or is_first_contact and first_contact.pending:
            await reply(send, 503, {"error": "busy"})
            return

        active += 1
        pending = None
        loop = asyncio.get_running_loop()
        deadline = loop.time() + REQUEST_SECONDS
        try:
            async with asyncio.timeout_at(deadline):
                request = await read_request(receive)
                if request is None:
                    return
                if loop.time() >= deadline:
                    raise TimeoutError()
                pending = (first_contact.submit(request) if is_first_contact else
                           loop.run_in_executor(executor, score, request))
                # Shielding ties the occupied slot to the real local inference or upstream reply.
                pending.add_done_callback(lambda result: finished(result, is_first_contact))
                value = await asyncio.shield(pending)
                if loop.time() >= deadline:
                    raise TimeoutError()
                revision = FIRST_CONTACT_REVISION if is_first_contact else MODEL_REVISION
                status, payload = 200, {"score": value, "model_revision": revision}
        except RequestError as error:
            status, payload = error.status, {"error": error.code}
        except TimeoutError:
            status, payload = 504, {"error": "deadline_exceeded"}
        except Exception as error:
            source = "First-contact" if is_first_contact else "Sidechat"
            print(f"{source} scoring failed ({type(error).__name__})", file=sys.stderr)
            status, payload = 503, {"error": "model_unavailable"}
        finally:
            if pending is None:
                active -= 1
        await reply(send, status, payload)

    return app


async def serve(args, score, authorization, executor):
    import uvicorn

    async def run(first_contact=None):
        config = uvicorn.Config(
            build_app(score, authorization, executor, first_contact),
            host=str(args.host), port=args.port, workers=1, http="h11", loop="asyncio", ws="none",
            lifespan="off", access_log=False, proxy_headers=False, limit_concurrency=32, backlog=32,
            h11_max_incomplete_event_size=16 * 1024, timeout_keep_alive=2, timeout_graceful_shutdown=2,
            ssl_certfile=str(args.tls_cert) if args.tls_cert else None,
            ssl_keyfile=str(args.tls_key) if args.tls_key else None,
        )
        await uvicorn.Server(config).serve()

    if args.first_contact_port is None:
        await run()
        return

    import httpx

    async with httpx.AsyncClient(
            base_url=f"http://127.0.0.1:{args.first_contact_port}", trust_env=False, follow_redirects=False,
            headers={"Accept-Encoding": "identity"}, timeout=httpx.Timeout(None, connect=REQUEST_SECONDS),
            limits=httpx.Limits(max_connections=MAX_INFERENCE, max_keepalive_connections=MAX_INFERENCE),
    ) as client:
        first_contact = FirstContactReranker(client)
        try:
            await first_contact.verify()
        except Exception as error:
            raise SystemExit(f"First-contact startup failed ({type(error).__name__})") from None
        try:
            await run(first_contact)
        finally:
            await first_contact.drain()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", required=True, type=Path, help="Local agent-1x model directory")
    parser.add_argument("--host", default="127.0.0.1", type=ipaddress.ip_address)
    parser.add_argument("--port", default=8766, type=int)
    parser.add_argument("--first-contact-port", type=int, help="Pinned native reranker port on this loopback host")
    parser.add_argument("--threads", default=1, type=int, choices=(1, 2, 4), help="ONNX threads per read")
    parser.add_argument("--tls-cert", type=Path)
    parser.add_argument("--tls-key", type=Path)
    args = parser.parse_args()
    if not args.host.is_loopback and not any(args.host in network for network in LAN_NETWORKS):
        parser.error("host must be a literal loopback or private LAN address")
    if not 0 <= args.port <= 65535:
        parser.error("port must be in the range 0 to 65535")
    if args.first_contact_port is not None and not 1 <= args.first_contact_port <= 65535:
        parser.error("first-contact port must be in the range 1 to 65535")
    if (args.tls_cert is None) != (args.tls_key is None):
        parser.error("TLS requires both the certificate and key")
    token = os.environ.get("HARNESS_SIDECHAT_API_KEY")
    if token is not None and (not 0 < len(token) <= 4096 or any(not 33 <= ord(ch) <= 126 for ch in token)):
        parser.error("HARNESS_SIDECHAT_API_KEY must be nonempty visible ASCII without spaces")
    if not args.host.is_loopback and token is None:
        parser.error("private LAN listeners require HARNESS_SIDECHAT_API_KEY")
    if args.first_contact_port is not None and token is None:
        parser.error("first-contact scoring requires HARNESS_SIDECHAT_API_KEY")
    if not args.host.is_loopback and args.tls_cert is None:
        parser.error("private LAN listeners require TLS")
    authorization = f"Bearer {token}".encode("ascii") if token is not None else None

    try:
        score = load_scorer(args.model, args.threads)
    except ValueError as error:
        parser.exit(1, f"Sidechat startup failed: {error}\n")
    except Exception as error:
        parser.exit(1, f"Sidechat startup failed ({type(error).__name__})\n")
    with ThreadPoolExecutor(max_workers=MAX_INFERENCE, thread_name_prefix="sidechat") as executor:
        asyncio.run(serve(args, score, authorization, executor))


if __name__ == "__main__":
    main()
