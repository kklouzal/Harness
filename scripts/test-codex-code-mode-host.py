#!/usr/bin/env python3
"""Exercise pinned Codex 0.149.0 host IPC and a real JS dynamic-tool callback.

Python 3.11+. No model calls, credentials, or workspace files. Pass a direct host
command, or `docker run --rm -i --network none --entrypoint
/usr/local/bin/codex-code-mode-host IMAGE`. Overall deadline: 20 seconds.
Verifies success and failure callback delivery, not provider/model tool selection.
Wire contract: openai/codex rust-v0.149.0 code-mode-protocol/src/host.
"""
import asyncio
from contextlib import suppress
import json
import struct
import sys


async def smoke(command):
    process = await asyncio.create_subprocess_exec(
        *command, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE
    )

    async def send(message):
        data = json.dumps(message, separators=(",", ":")).encode()
        process.stdin.write(struct.pack("<I", len(data)) + data)
        await process.stdin.drain()

    async def receive():
        size = struct.unpack("<I", await process.stdout.readexactly(4))[0]
        if size > 1024 * 1024:
            raise RuntimeError("Unexpectedly large host frame")
        return json.loads(await process.stdout.readexactly(size))

    def require(condition, message):
        if not condition:
            raise RuntimeError(message)

    async def run():
        await send({"type": "connection/hello", "supportedVersions": [1],
                    "requiredCapabilities": [], "optionalCapabilities": []})
        hello = await receive()
        require(hello.get("type") == "connection/ready" and hello.get("selectedVersion") == 1,
                "Host did not negotiate protocol V1")
        await send({"type": "operation/request", "id": 1,
                    "request": {"method": "session/open", "sessionId": "harness-smoke"}})
        opened = await receive()
        require(opened.get("result", {}).get("value", {}).get("type") == "session/ready",
                "Host did not open a session")
        callbacks = 0
        failure_reason = "harness-smoke-invalid: value is unsupported; retry with a supported value."
        tool_failure = {"status": "error", "reason": "harness-smoke-invalid: value is unsupported",
                        "correctiveAction": "Retry with a supported value."}
        # A successful IPC delivery can carry a failed tool receipt; a delegate
        # transport error instead rejects the JS call. Neither simulates the
        # separate app-server DynamicToolCallResponse.success flag.
        cases = [(2, "smoke-success"), (3, "smoke-tool-failure"), (4, "smoke-delegate-error")]
        for operation_id, case in cases:
            await send({"type": "operation/request", "id": operation_id, "request": {
                "method": "session/execute", "sessionId": "harness-smoke", "request": {
                    "tool_call_id": case, "source": 'text(await tools.harness_smoke({value: "sentinel"}));',
                    "yield_time_ms": 10000, "max_output_tokens": 100,
                    "enabled_tools": [{"name": "harness_smoke", "tool_name": {
                        "name": "harness_smoke", "namespace": None}, "description": "Echo smoke sentinel",
                        "kind": "function", "input_schema": {"type": "object", "properties": {
                            "value": {"type": "string"}}, "required": ["value"], "additionalProperties": False},
                        "output_schema": None}]}}})
            case_callbacks = 0
            while True:
                message = await receive()
                if message["type"] == "delegate/request":
                    request = message["request"]
                    require(request["type"] == "tool/invoke", "Unexpected delegate request")
                    invocation = request["invocation"]
                    require(invocation["tool_name"]["name"] == "harness_smoke",
                            "Wrong dynamic tool invoked")
                    require(invocation["input"] == {"value": "sentinel"}, "Wrong callback arguments")
                    callbacks += 1
                    case_callbacks += 1
                    require(case_callbacks == 1, "Duplicate dynamic tool callback")
                    callback_value = tool_failure if case == "smoke-tool-failure" else "harness-smoke-ok"
                    callback_result = ({"status": "error", "message": failure_reason}
                                       if case == "smoke-delegate-error" else {
                                           "status": "ok", "value": {"type": "tool/result", "result": callback_value}})
                    await send({"type": "delegate/response", "id": message["id"], "result": callback_result})
                elif message["type"] == "execute/initialResponse":
                    result = message.get("result", {}).get("value", {}).get("Result", {})
                    require(case_callbacks == 1, "Host did not invoke the dynamic callback")
                    if case == "smoke-delegate-error":
                        require(failure_reason in (result.get("error_text") or ""),
                                "Host did not preserve the failed callback reason and correction")
                    elif case == "smoke-tool-failure":
                        items = result.get("content_items", [])
                        require(result.get("error_text") is None and len(items) == 1
                                and json.loads(items[0].get("text", "null")) == tool_failure,
                                "Host did not preserve the structured tool failure receipt")
                    else:
                        require(result.get("error_text") is None
                                and any(item.get("text") == "harness-smoke-ok" for item in result.get("content_items", [])),
                                "Host did not return dynamic callback result")
                    break
        await send({"type": "operation/request", "id": 5,
                    "request": {"method": "session/shutdown", "sessionId": "harness-smoke"}})
        while True:
            message = await receive()
            if message.get("id") == 5:
                require(message.get("result", {}).get("value", {}).get("type") == "session/closed",
                        "Host did not close session")
                break
        process.stdin.close()
        require(await process.wait() == 0, "Host exited unsuccessfully")
        print(json.dumps({"protocol": 1, "dynamic_tool_callbacks": callbacks,
                          "javascript_execution": "passed", "structured_tool_failure": "passed",
                          "delegate_error": "passed", "shutdown": "passed"}))

    try:
        await asyncio.wait_for(run(), timeout=20)
    finally:
        if process.returncode is None:
            # docker run forwards SIGTERM to its container; SIGKILL would orphan it.
            with suppress(ProcessLookupError):
                process.terminate()
            try:
                await asyncio.wait_for(process.wait(), timeout=3)
            except TimeoutError:
                with suppress(ProcessLookupError):
                    process.kill()
        await process.wait()


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Usage: test-codex-code-mode-host.py HOST_COMMAND [ARG ...]")
    asyncio.run(smoke(sys.argv[1:]))
