"""One encrypted ESPHome voice session owned by the Harness server."""

from __future__ import annotations

import asyncio
import base64
from collections import deque
from concurrent.futures import CancelledError
from dataclasses import dataclass, field
import json
import logging
import re
import sys
import threading
from urllib.parse import urlsplit
from uuid import uuid4

from aioesphomeapi import APIClient, APIConnectionError
from aioesphomeapi.model import (
    VoiceAssistantCommandFlag,
    VoiceAssistantEventType as Event,
    VoiceAssistantFeature,
)
import webrtcvad


SAMPLE_RATE = 16_000
FRAME_MS = 20
FRAME_BYTES = SAMPLE_RATE * 2 * FRAME_MS // 1000
MAX_PCM_BYTES = SAMPLE_RATE * 2 * 60
MAX_COMMAND_BYTES = 4096
MAX_CHUNK_BYTES = 32_768
TURN_TIMEOUT = 115
CAPTURE_TIMEOUT = 65
END_TIMEOUT = 3
AMBIENT_IDLE_TIMEOUT = 55
AMBIENT_SPEECH_TIMEOUT = 20
AMBIENT_PCM_LIMIT = SAMPLE_RATE * 2 * AMBIENT_SPEECH_TIMEOUT
AMBIENT_PREROLL_FRAMES = 15
FIRMWARE_REPLAY_FRAMES = 50
DEFAULT_END_SILENCE_MS = 2000
SERVER_WAKE_FLAGS = int(VoiceAssistantCommandFlag.USE_VAD | VoiceAssistantCommandFlag.USE_WAKE_WORD)
TURN_ID_PATTERN = re.compile(
    r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"
)
DNS_LABEL_PATTERN = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?")


class ProtocolError(Exception):
    """A bounded, non-sensitive protocol failure."""


def unique_object(pairs):
    result = {}
    for name, value in pairs:
        if name in result:
            raise ProtocolError("Invalid ESPHome bridge request.")
        result[name] = value
    return result


def read_command():
    line = sys.stdin.buffer.readline(MAX_COMMAND_BYTES + 1)
    if not line:
        return None
    if len(line) > MAX_COMMAND_BYTES or not line.endswith(b"\n"):
        raise ProtocolError("Invalid ESPHome bridge request length.")
    try:
        command = json.loads(line.decode("utf-8"), object_pairs_hook=unique_object)
    except (ValueError, RecursionError):
        raise ProtocolError("Invalid ESPHome bridge request.") from None
    if not isinstance(command, dict):
        raise ProtocolError("Invalid ESPHome bridge request.")
    return command


def validate_configuration(command):
    required_fields = {"type", "host", "port", "encryptionKey"}
    if (
        command is None
        or command.get("type") != "configure"
        or not required_fields <= set(command) <= required_fields | {"continuousListening", "endSilenceMs"}
    ):
        raise ProtocolError("Missing ESPHome bridge configuration.")
    host, port, key = command["host"], command["port"], command["encryptionKey"]
    if (
        not isinstance(host, str)
        or re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.:-]{0,252}", host) is None
        or type(port) is not int
        or not 1 <= port <= 65535
    ):
        raise ProtocolError("Invalid ESPHome device address.")
    if not isinstance(key, str) or re.fullmatch(r"[A-Za-z0-9+/]{43}=", key) is None:
        raise ProtocolError("Invalid ESPHome encryption key.")
    decoded = base64.b64decode(key, validate=True)
    if len(decoded) != 32 or base64.b64encode(decoded).decode("ascii") != key:
        raise ProtocolError("Invalid ESPHome encryption key.")
    continuous_listening = command.get("continuousListening", False)
    if type(continuous_listening) is not bool:
        raise ProtocolError("Invalid ESPHome continuous listening setting.")
    end_silence_ms = command.get("endSilenceMs", DEFAULT_END_SILENCE_MS)
    if type(end_silence_ms) is not int or not 500 <= end_silence_ms <= 5000 or end_silence_ms % 100:
        raise ProtocolError("Invalid ESPHome end-of-speech pause.")
    return host, port, key, continuous_listening, end_silence_ms


def valid_audio_url(value):
    if (
        not isinstance(value, str)
        or not 1 <= len(value) <= 1023
        or not value.startswith("https://")
        or any(character in value for character in "@\\#")
        or any(not 33 <= ord(character) <= 126 for character in value)
    ):
        return False
    try:
        parsed = urlsplit(value)
        host = parsed.hostname
        # The pinned device downloader supports IPv4 literals and DNS A records,
        # and parses a single optional colon-delimited port.
        return (
            bool(host and parsed.path)
            and len(host) <= 253
            and all(DNS_LABEL_PATTERN.fullmatch(label) for label in host.split("."))
            and not parsed.netloc.endswith(":")
            and (parsed.port is None or parsed.port > 0)
        )
    except ValueError:
        return False


def emit(message):
    sys.stdout.write(json.dumps(message, ensure_ascii=True, separators=(",", ":")) + "\n")
    sys.stdout.flush()


@dataclass
class AmbientCapture:
    preroll: deque = field(default_factory=lambda: deque(maxlen=AMBIENT_PREROLL_FRAMES))
    remainder: bytes = b""
    replay_frames: int = FIRMWARE_REPLAY_FRAMES
    received_audio: bool = False


@dataclass
class Turn:
    trailing_silence_frames: int
    id: str = field(default_factory=lambda: str(uuid4()))
    phase: str = "capture"
    pcm: bytearray = field(default_factory=bytearray)
    vad: webrtcvad.Vad = field(default_factory=lambda: webrtcvad.Vad(2))
    onset: deque = field(default_factory=lambda: deque(maxlen=5))
    processed: int = 0
    speech: bool = False
    quiet_frames: int = 0
    timeout: asyncio.TimerHandle | None = None
    deadline: float = 0
    ambient: AmbientCapture | None = None

    def detect_onset(self, voiced):
        self.onset.append(voiced)
        self.speech = sum(self.onset) >= 3

    def silence_complete(self, voiced):
        self.quiet_frames = 0 if voiced else self.quiet_frames + 1
        return self.quiet_frames >= self.trailing_silence_frames

    def append(self, data):
        """Return when the controller should end capture; the device then sends EOS."""
        remaining = MAX_PCM_BYTES - len(self.pcm)
        self.pcm.extend(data[:remaining])
        while self.processed + FRAME_BYTES <= len(self.pcm):
            end = self.processed + FRAME_BYTES
            frame = bytes(self.pcm[self.processed:end])
            self.processed = end
            frames = end // FRAME_BYTES
            voiced = self.vad.is_speech(frame, SAMPLE_RATE)
            # LibreEcho retains 200 ms of pre-roll around the local wake detection.
            # Keep those samples, but give the just-spoken wake word time to clear.
            if frames <= 15:
                continue
            if not self.speech:
                self.detect_onset(voiced)
            if self.speech:
                if self.silence_complete(voiced):
                    return True
            elif frames >= 250:
                return True
        return len(self.pcm) == MAX_PCM_BYTES

    def append_ambient(self, data):
        ambient = self.ambient
        incoming = ambient.remainder + data
        end = len(incoming) - len(incoming) % FRAME_BYTES
        ambient.remainder = incoming[end:]
        for offset in range(0, end, FRAME_BYTES):
            if ambient.replay_frames:
                # LibreEcho sends up to one second from its ring at each rearm.
                ambient.replay_frames -= 1
                continue
            frame = incoming[offset:offset + FRAME_BYTES]
            voiced = self.vad.is_speech(frame, SAMPLE_RATE)
            if not self.speech:
                ambient.preroll.append(frame)
                self.detect_onset(voiced)
                if self.speech:
                    self.pcm.extend(b"".join(ambient.preroll))
                    ambient.preroll.clear()
            else:
                self.pcm.extend(frame)
                if len(self.pcm) >= AMBIENT_PCM_LIMIT or self.silence_complete(voiced):
                    self.processed = len(self.pcm)
                    return True
        self.processed = len(self.pcm)
        return False


class VoiceSession:
    """Single event-loop owner of the voice turn and its timers."""

    def __init__(self, client, output, continuous_listening=False, end_silence_ms=DEFAULT_END_SILENCE_MS):
        self.client = client
        self.output = output
        self.loop = asyncio.get_running_loop()
        self.turn = None
        self.accepting = False
        self.ready = False
        self.continuous_listening = continuous_listening
        self.listening = False
        self.trailing_silence_frames = end_silence_ms // FRAME_MS

    def notify(self, kind, turn, **fields):
        self.output({"type": kind, "turnId": turn.id, **fields})

    def event(self, event, fields=None):
        self.client.send_voice_assistant_event(event, fields)

    def set_timeout(self, turn, duration):
        if turn.timeout is not None:
            turn.timeout.cancel()
        turn.timeout = self.loop.call_later(
            min(duration, max(0, turn.deadline - self.loop.time())), self.expire, turn.id
        )

    def set_listening(self, active):
        if self.ready and self.listening != active:
            self.listening = active
            self.output({"type": "status", "state": "listening" if active else "ready"})

    def retire(self):
        turn, self.turn = self.turn, None
        if turn is not None:
            if turn.timeout is not None:
                turn.timeout.cancel()
            turn.pcm.clear()
            self.set_listening(False)
        return turn

    def cancel(self, *, notify=True, signal_device=False):
        turn = self.retire()
        if turn is None:
            return
        if notify and turn.phase in {"reply", "playback"}:
            self.notify("cancel", turn)
        if signal_device:
            try:
                self.event(Event.VOICE_ASSISTANT_ERROR, {"code": "harness-cancelled"})
            except APIConnectionError:
                # The session's stop callback already retires a dead connection.
                pass

    def expire(self, turn_id):
        turn = self.turn
        if turn is None or turn.id != turn_id:
            return
        if turn.ambient is not None and turn.phase == "capture" and self.loop.time() < turn.deadline:
            if turn.speech:
                self.end_capture(turn)
            else:
                self.finish_silently(turn)
        else:
            playing = turn.phase == "playback"
            self.cancel(notify=not playing, signal_device=True)
            if playing:
                self.notify("playback", turn, state="unconfirmed")

    def publish_ready(self):
        self.output({"type": "status", "state": "ready"})
        self.ready = True
        turn = self.turn
        if turn is None:
            return
        if turn.phase == "pending":
            self.publish_turn(turn)
        elif turn.phase in {"capture", "ending"} and turn.ambient is not None and turn.ambient.received_audio:
            self.set_listening(True)

    def publish_turn(self, turn):
        turn.phase = "reply"
        pcm = base64.b64encode(turn.pcm[:turn.processed]).decode("ascii")
        turn.pcm.clear()
        fields = {"ambient": True} if turn.ambient is not None else {}
        self.notify("utterance", turn, pcm=pcm, **fields)

    async def start(self, _conversation, flags, _audio_settings, wake_phrase):
        if not self.accepting or self.turn is not None:
            return None
        ambient = None
        if flags & ~int(VoiceAssistantCommandFlag.USE_VAD):
            if not self.continuous_listening or flags != SERVER_WAKE_FLAGS or wake_phrase is not None:
                return None
            ambient = AmbientCapture()
        self.turn = turn = Turn(
            trailing_silence_frames=self.trailing_silence_frames, deadline=self.loop.time() + TURN_TIMEOUT, ambient=ambient
        )
        self.set_timeout(turn, AMBIENT_IDLE_TIMEOUT if ambient is not None else CAPTURE_TIMEOUT)
        # The pinned client sends VoiceAssistantResponse(port=0) for API audio.
        return 0

    async def audio(self, data, second_channel):
        turn = self.turn
        if turn is None or turn.phase != "capture":
            return
        if second_channel or len(data) > MAX_CHUNK_BYTES:
            self.cancel(signal_device=True)
            return
        if turn.ambient is not None:
            if not data:
                return
            if not turn.ambient.received_audio:
                turn.ambient.received_audio = True
                self.set_listening(True)
            speech = turn.speech
            if turn.append_ambient(data):
                self.end_capture(turn)
            elif turn.speech and not speech:
                self.set_timeout(turn, AMBIENT_SPEECH_TIMEOUT)
        elif turn.append(data):
            if not turn.speech:
                self.cancel(signal_device=True)
                return
            self.end_capture(turn)

    def end_capture(self, turn):
        turn.phase = "ending"
        self.set_timeout(turn, END_TIMEOUT)
        try:
            self.event(Event.VOICE_ASSISTANT_STT_VAD_END)
        except APIConnectionError:
            self.cancel()

    def finish_silently(self, turn):
        # RUN_END clears the firmware run and acknowledges even without playback.
        # Keep ownership until that acknowledgement so it cannot settle another turn.
        turn.phase = "skipping"
        if turn.ambient is not None:
            turn.ambient.preroll.clear()
            turn.ambient.remainder = b""
        self.set_listening(False)
        self.set_timeout(turn, END_TIMEOUT)
        try:
            self.event(Event.VOICE_ASSISTANT_RUN_END)
        except APIConnectionError:
            self.cancel()

    async def stop(self, abort):
        turn = self.turn
        if turn is None:
            return
        if abort:
            self.cancel()
        elif turn.phase == "capture":
            # LibreEcho can send an unrequested EOS when privacy/mute interrupts capture.
            self.cancel(signal_device=True)
        elif turn.phase == "ending":
            self.set_listening(False)
            if turn.ambient is not None:
                turn.ambient.remainder = b""
            self.set_timeout(turn, TURN_TIMEOUT)
            if self.ready:
                self.publish_turn(turn)
            else:
                # Voice callbacks can run while the ordered subscription probe is
                # still awaiting its response. Send readiness before the utterance.
                turn.phase = "pending"

    async def announcement_finished(self, result):
        turn = self.turn
        if turn is not None and turn.phase == "playback":
            self.retire()
            self.notify("playback", turn, state="finished" if result.success else "failed")
        elif turn is not None and turn.phase == "skipping":
            self.retire()

    def command(self, message):
        kind = message.get("type")
        fields = {"type", "turnId", "url"} if kind == "reply" else {"type", "turnId"}
        if kind not in ("reply", "fail", "cancel", "skip") or set(message) != fields:
            raise ProtocolError("Invalid ESPHome turn response.")
        turn_id = message["turnId"]
        if not isinstance(turn_id, str) or TURN_ID_PATTERN.fullmatch(turn_id) is None:
            raise ProtocolError("Invalid ESPHome turn identifier.")
        turn = self.turn
        if turn is None or turn.id != turn_id:
            return
        # A failed/cancelled parent write can already have delivered a complete
        # reply frame before it reports failure. Stop any playback it started.
        if kind == "cancel" or (kind == "fail" and turn.phase in {"reply", "playback", "skipping"}):
            self.cancel(notify=False, signal_device=True)
        elif kind == "skip" and turn.phase == "reply":
            self.finish_silently(turn)
        elif kind == "reply" and turn.phase == "reply":
            url = message["url"]
            if not valid_audio_url(url):
                raise ProtocolError("Invalid ESPHome reply audio URL.")
            turn.phase = "playback"
            try:
                self.event(Event.VOICE_ASSISTANT_TTS_START)
                self.event(Event.VOICE_ASSISTANT_TTS_END, {"url": url})
                # LibreEcho applies RUN_END after playback drains and sends the completion ACK.
                self.event(Event.VOICE_ASSISTANT_RUN_END)
            except APIConnectionError:
                self.cancel()


async def commands(session):
    """Bounded stdin handoff, usable for both Windows and Linux subprocess pipes."""
    loop = asyncio.get_running_loop()
    queue = asyncio.Queue(maxsize=1)
    stopped = threading.Event()

    def reader():
        while not stopped.is_set():
            try:
                message = read_command()
            except (ProtocolError, OSError) as exc:
                message = exc
            if stopped.is_set():
                return
            pending = queue.put(message)
            try:
                future = asyncio.run_coroutine_threadsafe(pending, loop)
            except RuntimeError:
                pending.close()
                return
            try:
                future.result()
            except CancelledError:
                return
            if message is None or isinstance(message, Exception):
                return

    threading.Thread(target=reader, daemon=True).start()
    try:
        while True:
            message = await queue.get()
            if isinstance(message, Exception):
                raise message
            if message is None:
                return
            session.command(message)
    finally:
        stopped.set()


async def run(host, port, key, continuous_listening=False, end_silence_ms=DEFAULT_END_SILENCE_MS):
    # No time-sync privilege is needed by a voice transport.
    client = APIClient(host, port, noise_psk=key, client_info="Harness ESPHome Voice", provide_time=False)
    closed = asyncio.Event()
    session = VoiceSession(client, emit, continuous_listening, end_silence_ms)

    async def disconnected(_expected):
        session.accepting = False
        session.ready = False
        session.cancel()
        closed.set()

    emit({"type": "status", "state": "connecting"})
    try:
        async with asyncio.timeout(15):
            await client.connect(on_stop=disconnected, login=True, log_errors=False)
            info = await client.device_info()
            required = VoiceAssistantFeature.VOICE_ASSISTANT | VoiceAssistantFeature.API_AUDIO | VoiceAssistantFeature.ANNOUNCE
            if info.voice_assistant_feature_flags & required != required:
                raise ProtocolError("The device does not advertise ESPHome voice audio and playback.")
            client.subscribe_voice_assistant(
                handle_start=session.start, handle_stop=session.stop, handle_audio=session.audio,
                handle_announcement_finished=session.announcement_finished,
            )
            session.accepting = True
            # This ordered round trip catches a peer that closes on subscription, for example
            # because another controller already owns its voice session.
            await client.device_info()
            if closed.is_set():
                raise ProtocolError("The ESPHome device closed the voice subscription.")
        session.publish_ready()
        tasks = {asyncio.create_task(commands(session)), asyncio.create_task(closed.wait())}
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            for task in tasks:
                if not task.done():
                    task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
        if closed.is_set():
            emit({"type": "status", "state": "offline", "error": "The ESPHome device disconnected."})
    finally:
        session.accepting = False
        session.ready = False
        session.cancel(notify=False, signal_device=True)
        client.force_disconnect()


def main():
    # The CLI contract never publishes library diagnostics, which could include endpoint details.
    logging.disable(logging.CRITICAL)
    try:
        configuration = validate_configuration(read_command())
        asyncio.run(run(*configuration))
    except BrokenPipeError:
        return 0
    except ProtocolError as exc:
        emit({"type": "status", "state": "offline", "error": str(exc)})
        return 1
    except (APIConnectionError, OSError, TimeoutError):
        emit({"type": "status", "state": "offline", "error": "ESPHome authentication or connection failed."})
        return 1
    except Exception:
        emit({"type": "status", "state": "offline", "error": "The ESPHome voice adapter failed."})
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
