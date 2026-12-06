import asyncio
import base64
import json
from pathlib import Path
import struct
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from aioesphomeapi import api_pb2
from aioesphomeapi.core import MESSAGE_TYPE_TO_PROTO
from aioesphomeapi.model import VoiceAssistantCommandFlag, VoiceAssistantSubscriptionFlag
from noise.connection import NoiseConnection

import bridge
from bridge import Event, FRAME_BYTES, TRAILING_SILENCE_FRAMES, ProtocolError, VoiceSession, valid_audio_url, validate_configuration


class FakeClient:
    def __init__(self):
        self.events = []

    def send_voice_assistant_event(self, event, fields):
        self.events.append((event, fields))


class FixtureVad:
    def is_speech(self, data, rate):
        return data[0] == 1 and rate == 16_000


class VoiceSessionTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.output = []
        self.client = FakeClient()
        self.session = VoiceSession(self.client, self.output.append)
        self.session.accepting = True
        self.session.ready = True
        self.addCleanup(self.session.cancel, notify=False)

    async def feed_utterance(self):
        silence = bytes(FRAME_BYTES)
        speech = b"\1" + bytes(FRAME_BYTES - 1)
        for frame in [silence] * 15 + [speech] * 12 + [silence] * TRAILING_SILENCE_FRAMES:
            await self.session.audio(frame, None)

    async def start(self):
        self.assertEqual(await self.session.start("", 1, None, "Claudia"), 0)
        self.session.turn.vad = FixtureVad()
        return self.session.turn.id

    async def test_waits_for_end_marker_and_device_playback_completion(self):
        turn_id = await self.start()
        await self.feed_utterance()
        self.assertEqual(self.client.events, [(Event.VOICE_ASSISTANT_STT_VAD_END, None)])
        self.assertFalse(self.output)
        await self.session.stop(False)
        self.assertEqual(self.output[0]["type"], "utterance")
        self.assertEqual(self.output[0]["turnId"], turn_id)
        self.assertEqual(len(base64.b64decode(self.output[0]["pcm"])), (27 + TRAILING_SILENCE_FRAMES) * FRAME_BYTES)
        self.session.command({"type": "reply", "turnId": turn_id, "url": "https://harness.local/audio/token"})
        self.assertEqual(
            self.client.events[-3:],
            [
                (Event.VOICE_ASSISTANT_TTS_START, None),
                (Event.VOICE_ASSISTANT_TTS_END, {"url": "https://harness.local/audio/token"}),
                (Event.VOICE_ASSISTANT_RUN_END, None),
            ],
        )
        self.assertIsNone(await self.session.start("", 1, None, "Claudia"))
        await self.session.announcement_finished(SimpleNamespace(success=True))
        self.assertEqual(self.output[-1], {"type": "playback", "turnId": turn_id, "state": "finished"})
        self.assertIsNone(self.session.turn)

    async def test_early_wake_waits_to_publish_until_readiness(self):
        self.session.ready = False
        turn_id = await self.start()
        await self.feed_utterance()
        await self.session.stop(False)
        self.assertFalse(self.output)
        self.session.publish_ready()
        self.assertEqual(self.output[0], {"type": "status", "state": "ready"})
        self.assertEqual(self.output[1]["type"], "utterance")
        self.assertEqual(self.output[1]["turnId"], turn_id)

    async def test_never_admits_ambient_audio(self):
        self.assertIsNone(await self.session.start("", VoiceAssistantCommandFlag.USE_WAKE_WORD, None, None))
        await self.session.audio(b"\1" + bytes(FRAME_BYTES - 1), None)
        self.assertFalse(self.output)
        self.assertIsNone(self.session.turn)

    async def test_privacy_end_marker_discards_partial_audio(self):
        await self.start()
        await self.session.audio(b"\1" + bytes(FRAME_BYTES - 1), None)
        await self.session.stop(False)
        self.assertFalse(self.output)
        self.assertIsNone(self.session.turn)

    async def test_cancel_retires_reply_and_rejects_late_url(self):
        turn_id = await self.start()
        await self.feed_utterance()
        await self.session.stop(False)
        await self.session.stop(True)
        self.assertEqual(self.output[-1], {"type": "cancel", "turnId": turn_id})
        self.session.command({"type": "reply", "turnId": turn_id, "url": "https://harness.local/late"})
        self.assertEqual(self.client.events, [(Event.VOICE_ASSISTANT_STT_VAD_END, None)])

    async def test_parent_failure_cancels_a_reply_already_playing(self):
        turn_id = await self.start()
        await self.feed_utterance()
        await self.session.stop(False)
        self.session.command({"type": "reply", "turnId": turn_id, "url": "https://harness.local/audio/token"})
        self.session.command({"type": "fail", "turnId": turn_id})
        self.assertIsNone(self.session.turn)
        self.assertEqual(self.client.events[-1][0], Event.VOICE_ASSISTANT_ERROR)
        await self.session.announcement_finished(SimpleNamespace(success=True))
        self.assertEqual([event["type"] for event in self.output], ["utterance"])

    async def test_playback_deadline_reports_missing_ack_and_retires_only_that_turn(self):
        turn_id = await self.start()
        await self.feed_utterance()
        await self.session.stop(False)
        self.session.command({"type": "reply", "turnId": turn_id, "url": "https://harness.local/audio/token"})
        self.session.expire(turn_id)
        self.assertEqual(self.output[-1], {"type": "playback", "turnId": turn_id, "state": "unconfirmed"})
        self.assertEqual(self.client.events[-1][0], Event.VOICE_ASSISTANT_ERROR)
        count = len(self.output)
        new_turn = await self.start()
        self.session.expire(turn_id)
        await self.session.announcement_finished(SimpleNamespace(success=True))
        self.assertEqual(self.session.turn.id, new_turn)
        self.assertEqual(len(self.output), count)

    async def test_rejects_oversized_and_secondary_audio(self):
        await self.start()
        await self.session.audio(bytes(32_769), None)
        self.assertIsNone(self.session.turn)
        self.assertFalse(self.output)
        await self.start()
        await self.session.audio(bytes(FRAME_BYTES), bytes(FRAME_BYTES))
        self.assertIsNone(self.session.turn)
        self.assertFalse(self.output)

    async def test_real_vad_discards_silence(self):
        self.assertEqual(await self.session.start("", 1, None, "Claudia"), 0)
        for _ in range(250):
            await self.session.audio(bytes(FRAME_BYTES), None)
        self.assertIsNone(self.session.turn)
        self.assertFalse(self.output)
        self.assertEqual(self.client.events[-1][0], Event.VOICE_ASSISTANT_ERROR)


class ConfigurationTests(unittest.TestCase):
    def test_requires_noise_key(self):
        options = {
            "type": "configure",
            "host": "192.168.251.183",
            "port": 6053,
            "encryptionKey": base64.b64encode(bytes(range(32))).decode(),
        }
        self.assertEqual(validate_configuration(options), ("192.168.251.183", 6053, options["encryptionKey"]))
        with self.assertRaises(ProtocolError):
            validate_configuration({**options, "encryptionKey": ""})

    def test_playback_url_requires_https_and_ipv4_compatible_authority(self):
        self.assertTrue(valid_audio_url("https://192.168.251.183:8443/audio/token"))
        self.assertTrue(valid_audio_url("https://harness.example.test/audio/token"))
        for url in (
            "http://harness.example.test/audio/token",
            "https://[fd00::1]/audio/token",
            "https://harness.example.test:/audio/token",
            "https://harness.example.test./audio/token",
            "https://harness.example.test/audio/@token",
            "https://harness.example.test/audio/token#",
        ):
            with self.subTest(url=url):
                self.assertFalse(valid_audio_url(url))

    def test_cli_rejects_duplicate_config_without_echoing_it(self):
        result = subprocess.run(
            [sys.executable, "-I", "-u", str(Path(__file__).with_name("bridge.py"))],
            input='{"type":"configure","type":"unexpected","encryptionKey":"private"}\n',
            text=True, capture_output=True, timeout=10,
        )
        self.assertEqual(result.returncode, 1)
        self.assertEqual(json.loads(result.stdout), {
            "type": "status", "state": "offline", "error": "Invalid ESPHome bridge request.",
        })
        self.assertEqual(result.stderr, "")


class EncryptedVoiceProtocolTests(unittest.IsolatedAsyncioTestCase):
    """Exercise the pinned client against the relevant messages of a simulated Echo."""

    async def test_sdk_negotiates_encrypted_voice_and_plays_a_complete_turn(self):
        key = bytes(range(32))
        peer_finished = asyncio.get_running_loop().create_future()
        message_ids = {message_type: number for number, message_type in MESSAGE_TYPE_TO_PROTO.items()}
        voice_flags = 61  # The pinned LibreEcho DeviceInfoResponse.
        audio_url = "https://harness.example.test/voice/reply"
        events = []

        async def peer(reader, writer):
            def frame_bytes(payload):
                return struct.pack(">BH", 1, len(payload)) + payload

            def send_frame(payload):
                writer.write(frame_bytes(payload))

            async def receive_frame():
                marker, size = struct.unpack(">BH", await reader.readexactly(3))
                self.assertEqual(marker, 1)
                return await reader.readexactly(size)

            noise = NoiseConnection.from_name(b"Noise_NNpsk0_25519_ChaChaPoly_SHA256")
            noise.set_as_responder()
            noise.set_psks(key)
            noise.set_prologue(b"NoiseAPIInit\0\0")
            noise.start_handshake()

            def encode(message):
                data = message.SerializeToString()
                packet = struct.pack(">HH", message_ids[type(message)], len(data)) + data
                return frame_bytes(noise.encrypt(packet))

            def send(message):
                writer.write(encode(message))

            async def receive(expected):
                packet = bytes(noise.decrypt(await receive_frame()))
                message_id, payload_size = struct.unpack_from(">HH", packet)
                self.assertEqual(message_id, message_ids[expected])
                self.assertEqual(payload_size, len(packet) - 4)
                return expected.FromString(packet[4:])

            try:
                self.assertEqual(await receive_frame(), b"")
                handshake = await receive_frame()
                self.assertEqual(handshake[0], 0)
                send_frame(b"\x01fixture\0")
                noise.read_message(handshake[1:])
                send_frame(b"\x00" + noise.write_message())
                await receive(api_pb2.HelloRequest)
                send(api_pb2.HelloResponse(api_version_major=1, api_version_minor=14, name="fixture"))
                # LibreEcho discards legacy authentication after the Noise handshake.
                await receive(api_pb2.AuthenticationRequest)
                await receive(api_pb2.DeviceInfoRequest)
                info = api_pb2.DeviceInfoResponse(name="fixture", voice_assistant_feature_flags=voice_flags)
                send(info)
                subscription = await receive(api_pb2.SubscribeVoiceAssistantRequest)
                self.assertTrue(subscription.subscribe)
                self.assertEqual(subscription.flags, VoiceAssistantSubscriptionFlag.API_AUDIO)
                await receive(api_pb2.DeviceInfoRequest)
                writer.write(encode(info) + encode(api_pb2.VoiceAssistantRequest(start=True, flags=1)))
                self.assertEqual(await receive(api_pb2.VoiceAssistantResponse), api_pb2.VoiceAssistantResponse(port=0))

                silence = bytes(FRAME_BYTES)
                speech = b"\1" + bytes(FRAME_BYTES - 1)
                # A pause of 1.5 seconds belongs to the same utterance.
                frames = [silence] * 15 + [speech] * 12 + [silence] * 75
                frames += [speech] * 12 + [silence] * TRAILING_SILENCE_FRAMES
                for frame in frames:
                    send(api_pb2.VoiceAssistantAudio(data=frame))
                end = await receive(api_pb2.VoiceAssistantEventResponse)
                self.assertEqual(end.event_type, Event.VOICE_ASSISTANT_STT_VAD_END)
                send(api_pb2.VoiceAssistantAudio(end=True))
                tts_start = await receive(api_pb2.VoiceAssistantEventResponse)
                self.assertEqual(tts_start.event_type, Event.VOICE_ASSISTANT_TTS_START)
                tts_end = await receive(api_pb2.VoiceAssistantEventResponse)
                self.assertEqual(tts_end.event_type, Event.VOICE_ASSISTANT_TTS_END)
                self.assertEqual([(datum.name, datum.value) for datum in tts_end.data], [("url", audio_url)])
                run_end = await receive(api_pb2.VoiceAssistantEventResponse)
                self.assertEqual(run_end.event_type, Event.VOICE_ASSISTANT_RUN_END)
                send(api_pb2.VoiceAssistantAnnounceFinished(success=True))
                await writer.drain()
                peer_finished.set_result(None)
            except Exception as exc:
                peer_finished.set_exception(exc)
            finally:
                writer.close()
                await writer.wait_closed()

        async def respond(session):
            for _ in range(200):
                utterance = next((item for item in events if item["type"] == "utterance"), None)
                if utterance is not None:
                    session.command({"type": "reply", "turnId": utterance["turnId"], "url": audio_url})
                    return await asyncio.Future()
                await asyncio.sleep(.01)
            self.fail("The encrypted session did not deliver an utterance.")

        async def fixture():
            server = await asyncio.start_server(peer, "127.0.0.1", 0)
            async with server:
                port = server.sockets[0].getsockname()[1]
                await bridge.run("127.0.0.1", port, base64.b64encode(key).decode())

        # Replace only the VAD decision, not the adopted SDK, its Noise,
        # callback types, framing or device-facing state machine.
        with (
            patch.object(bridge.webrtcvad, "Vad", lambda _mode: FixtureVad()),
            patch.object(bridge, "commands", respond),
            patch.object(bridge, "emit", events.append),
        ):
            try:
                await asyncio.wait_for(fixture(), 8)
            finally:
                if peer_finished.done():
                    peer_finished.result()
        await asyncio.wait_for(peer_finished, 1)
        utterance = next(item for item in events if item["type"] == "utterance")
        self.assertLess(events.index({"type": "status", "state": "ready"}), events.index(utterance))
        self.assertEqual(len(base64.b64decode(utterance["pcm"])), (27 + 75 + 12 + TRAILING_SILENCE_FRAMES) * FRAME_BYTES)
        self.assertIn({"type": "playback", "turnId": utterance["turnId"], "state": "finished"}, events)


if __name__ == "__main__":
    unittest.main()
