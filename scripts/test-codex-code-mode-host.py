#!/usr/bin/env python3
"""Exercise pinned Codex 0.180.0 host IPC and a real JS dynamic-tool callback.

Python 3.11+. No model calls, credentials, or workspace files. Pass a direct host
command, or `docker run --rm -i --network none --entrypoint
/usr/local/bin/codex-code-mode-host IMAGE`. IPC deadline: 20 seconds; independent
owned cleanup controls have bounded waits and fail explicitly when unconfirmed.
Verifies success and failure callback delivery, not provider/model tool selection.
Wire contract: openai/codex rust-v0.180.0
code-mode-protocol/src/grpc/codex.code_mode.v1.proto, gRPC over the host's stdio.
"""
import asyncio
from contextlib import suppress
import json
import os
import sys
import uuid


def encode(*fields):
    """Protobuf message from (field number, value) pairs: an int, a str, or bytes (also a nested message)."""
    def varint(value):
        out = bytearray()
        while value > 0x7F:
            out.append(value & 0x7F | 0x80)
            value >>= 7
        return bytes(out) + bytes([value])
    message = b""
    for number, value in fields:
        if isinstance(value, int):
            message += varint(number << 3) + varint(value)
        else:
            data = value.encode() if isinstance(value, str) else value
            message += varint(number << 3 | 2) + varint(len(data)) + data
    return message


def decode(message):
    """Protobuf fields as {number: value}. No message this check reads repeats a field."""
    fields, at = {}, 0
    def varint():
        nonlocal at
        value = shift = 0
        while True:
            byte = message[at]
            at += 1
            value |= (byte & 0x7F) << shift
            shift += 7
            if byte < 0x80:
                return value
    while at < len(message):
        key = varint()
        if key >> 3 in fields:
            raise RuntimeError("Host repeated a protobuf field")
        if key & 7 == 0:
            fields[key >> 3] = varint()
        elif key & 7 == 2:
            size = varint()
            if size > len(message) - at:
                raise RuntimeError("Host sent a truncated protobuf field")
            fields[key >> 3] = message[at:at + size]
            at += size
        else:
            raise RuntimeError("Host sent an unexpected protobuf wire type")
    return fields


class HostConnection:
    """The few gRPC calls this check makes, on one HTTP/2 connection over the host's stdio.

    Everything exchanged stays far below HTTP/2's initial 64 KiB windows, so no flow control is needed.
    HTTP/2 frame types and flags: RFC 9113 section 6. gRPC framing: one flag byte and a 4-byte length.
    """
    DATA, HEADERS, RST_STREAM, SETTINGS, PING, GOAWAY = 0, 1, 3, 4, 6, 7
    END_STREAM = ACK = 1
    END_HEADERS = 4

    def __init__(self, process):
        self.process = process
        self.started = False
        self.calls = {}

    async def frame(self, kind, flags, stream, payload=b""):
        self.process.stdin.write(len(payload).to_bytes(3, "big") + bytes([kind, flags])
                                 + stream.to_bytes(4, "big") + payload)
        await self.process.stdin.drain()

    async def connect(self):
        self.process.stdin.write(b"PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")
        await self.frame(self.SETTINGS, 0, 0)
        while not self.started:
            await self.receive()

    async def call(self, method, request=b""):
        stream = len(self.calls) * 2 + 1
        self.calls[stream] = {"method": method, "buffer": b"", "messages": [], "accepted": False, "ended": False}
        headers = b""
        for name, value in ((":method", "POST"), (":scheme", "http"), (":authority", "localhost"),
                            (":path", "/codex.code_mode.v1.CodeModeHost/" + method),
                            ("content-type", "application/grpc"), ("te", "trailers")):
            # HPACK literal without indexing and without Huffman coding.
            headers += b"\0" + bytes([len(name)]) + name.encode() + bytes([len(value)]) + value.encode()
        await self.frame(self.HEADERS, self.END_HEADERS, stream, headers)
        await self.frame(self.DATA, self.END_STREAM, stream, b"\0" + len(request).to_bytes(4, "big") + request)
        return stream

    async def receive(self):
        header = await self.process.stdout.readexactly(9)
        size, kind, flags = int.from_bytes(header[:3], "big"), header[3], header[4]
        stream = int.from_bytes(header[5:], "big") & 0x7FFFFFFF
        if size > 16384:
            raise RuntimeError("Host exceeded the HTTP/2 frame size")
        payload = await self.process.stdout.readexactly(size)
        if kind == self.SETTINGS and not flags & self.ACK:
            self.started = True
            await self.frame(self.SETTINGS, self.ACK, 0)
        elif kind == self.PING and not flags & self.ACK:
            await self.frame(self.PING, self.ACK, 0, payload)
        elif kind == self.GOAWAY:
            raise RuntimeError("Host closed the connection")
        elif stream in self.calls:
            call = self.calls[stream]
            call["accepted"] |= kind == self.HEADERS
            call["ended"] |= kind == self.RST_STREAM or kind in (self.DATA, self.HEADERS) and flags & self.END_STREAM != 0
            if kind == self.DATA:
                call["buffer"] += payload
                while len(call["buffer"]) >= 5:
                    end = 5 + int.from_bytes(call["buffer"][1:5], "big")
                    if call["buffer"][0] != 0 or end > 1024 * 1024:
                        raise RuntimeError("Host sent a compressed or unexpectedly large message")
                    if len(call["buffer"]) < end:
                        break
                    call["messages"].append(decode(call["buffer"][5:end]))
                    call["buffer"] = call["buffer"][end:]

    async def message(self, *streams):
        """The next (stream, message) of these calls. A call the host refuses ends without a message."""
        while True:
            for stream in streams:
                if self.calls[stream]["messages"]:
                    return stream, self.calls[stream]["messages"].pop(0)
            for stream in streams:
                if self.calls[stream]["ended"]:
                    raise RuntimeError("Host refused or ended " + self.calls[stream]["method"])
            await self.receive()

    async def accepted(self, stream):
        while not self.calls[stream]["accepted"]:
            await self.receive()


async def container_control(docker, *arguments):
    """Bounded, exact generated fixture target; never prints container output."""
    process = await asyncio.create_subprocess_exec(
        docker, *arguments, stdin=asyncio.subprocess.DEVNULL,
        stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.DEVNULL)
    async def collect():
        output = bytearray()
        while True:
            chunk = await process.stdout.read(4097 - len(output))
            if not chunk:
                break
            output.extend(chunk)
            if len(output) > 4096:
                raise RuntimeError("Fixture container-control response exceeded its bound")
        await process.wait()
        return process.returncode, output.decode("utf-8", errors="strict").strip()
    try:
        return await asyncio.wait_for(collect(), timeout=8)
    finally:
        if process.returncode is None:
            with suppress(ProcessLookupError):
                process.kill()
        await process.wait()


async def smoke(command):
    container = None
    if os.path.basename(command[0]) == "docker" and len(command) > 1 and command[1] == "run":
        if any(argument in ("--name", "--cidfile") or argument.startswith(("--name=", "--cidfile="))
               for argument in command[2:]):
            raise ValueError("The smoke owns its generated container identity; omit --name and --cidfile")
        nonce = uuid.uuid4().hex
        container = (command[0], "harness-code-mode-smoke-" + nonce, nonce)
        command = [*command[:2], "--name", container[1], "--label",
                   "harness.audit.code-mode=" + nonce, *command[2:]]
    process = await asyncio.create_subprocess_exec(
        *command, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE
    )

    host = HostConnection(process)

    def require(condition, message):
        if not condition:
            raise RuntimeError(message)

    async def run():
        await host.connect()
        events = await host.call("OpenSession")
        _, opened = await host.message(events)
        require(1 in opened, "Host did not open a session")
        session = decode(opened[1])[1]
        # The host accepts the call once the subscription exists; only then can it receive callbacks.
        subscription = await host.call("SubscribeToToolCalls", encode((1, session)))
        await host.accepted(subscription)
        callbacks = 0
        failure_reason = "harness-smoke-invalid: value is unsupported; retry with a supported value."
        tool_failure = {"status": "error", "reason": "harness-smoke-invalid: value is unsupported",
                        "correctiveAction": "Retry with a supported value."}
        schema = {"type": "object", "properties": {"value": {"type": "string"}}, "required": ["value"],
                  "additionalProperties": False}
        function_kind = 1
        tool = encode((1, "harness_smoke"), (2, encode((1, "harness_smoke"))), (3, "Echo smoke sentinel"),
                      (4, function_kind), (5, json.dumps(schema)))
        # A successful IPC delivery can carry a failed tool receipt; a delegate
        # transport error instead rejects the JS call. Neither simulates the
        # separate app-server DynamicToolCallResponse.success flag.
        for case in ("smoke-success", "smoke-tool-failure", "smoke-delegate-error"):
            execution = await host.call("Execute", encode(
                (1, session), (2, case), (3, case),
                (4, 'text(await tools.harness_smoke({value: "sentinel"}));'), (5, tool), (6, 10000), (7, 100)))
            case_callbacks = 0
            while True:
                stream, message = await host.message(subscription, execution)
                if stream == subscription:
                    require(message[2].decode() == case, "Callback names another execution")
                    require(decode(message[6])[1] == b"harness_smoke", "Wrong dynamic tool invoked")
                    require(json.loads(message[8]) == {"value": "sentinel"}, "Wrong callback arguments")
                    callbacks += 1
                    case_callbacks += 1
                    require(case_callbacks == 1, "Duplicate dynamic tool callback")
                    callback_value = tool_failure if case == "smoke-tool-failure" else "harness-smoke-ok"
                    outcome = ((4, encode((1, failure_reason))) if case == "smoke-delegate-error"
                               else (3, encode((1, json.dumps(callback_value)))))
                    await host.message(await host.call(
                        "CompleteToolCall", encode((1, session), (2, message[4]), outcome)))
                elif 2 in message:
                    result = decode(message[2])
                    require(case_callbacks == 1, "Host did not invoke the dynamic callback")
                    require(5 in result, "Host did not complete the script")
                    error_text = decode(result[5]).get(1)
                    if case == "smoke-delegate-error":
                        require(failure_reason in (error_text or b"").decode(),
                                "Host did not preserve the failed callback reason and correction")
                        break
                    require(error_text is None and 2 in result, "Host did not return dynamic callback result")
                    text = decode(decode(result[2])[1])[1].decode()
                    if case == "smoke-tool-failure":
                        require(json.loads(text) == tool_failure,
                                "Host did not preserve the structured tool failure receipt")
                    else:
                        require(text == "harness-smoke-ok", "Host did not return dynamic callback result")
                    break
        await host.message(await host.call("CloseSession", encode((1, session))))
        process.stdin.close()
        require(await process.wait() == 0, "Host exited unsuccessfully")
        print(json.dumps({"protocol": "codex.code_mode.v1", "dynamic_tool_callbacks": callbacks,
                          "javascript_execution": "passed", "structured_tool_failure": "passed",
                          "delegate_error": "passed", "shutdown": "passed"}))

    primary = None
    try:
        await asyncio.wait_for(run(), timeout=20)
    except BaseException as failure:
        primary = failure
    finally:
        failures = []
        if process.returncode is None:
            with suppress(ProcessLookupError):
                process.terminate()
            try:
                await asyncio.wait_for(process.wait(), timeout=3)
            except TimeoutError:
                with suppress(ProcessLookupError):
                    process.kill()
        await process.wait()
        # A Docker CLI exit or SIGTERM does not prove container settlement.
        # Address only our generated identity, validate its ownership label, and
        # explicitly join/remove it even if the CLI has already failed/exited.
        if container:
            docker, name, nonce = container
            try:
                status, state = await container_control(docker, "container", "ls", "--all",
                    "--filter", "name=^" + name + "$", "--format",
                    '{{.Names}}|{{.Label "harness.audit.code-mode"}}')
                if status != 0:
                    raise RuntimeError("Owned code-mode fixture container inspection is unconfirmed: " + name)
                if state:
                    if state != name + "|" + nonce:
                        raise RuntimeError("Fixture container identity ownership is unconfirmed; no removal attempted")
                    status, _ = await container_control(docker, "rm", "--force", name)
                    if status != 0:
                        raise RuntimeError("Owned code-mode fixture container removal is unconfirmed")
                elif not host.started and process.returncode != 0:
                    raise RuntimeError("Container creation may still be unconfirmed; reconcile exact fixture identity: " + name)
            except BaseException as failure:
                failures.append(failure)
        if primary:
            failures.insert(0, primary)
        if failures:
            raise BaseExceptionGroup("Code-mode smoke or owned cleanup failed", failures)


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Usage: test-codex-code-mode-host.py HOST_COMMAND [ARG ...]")
    asyncio.run(smoke(sys.argv[1:]))
