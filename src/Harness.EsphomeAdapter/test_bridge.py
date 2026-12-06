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
from bridge import Event, FRAME_BYTES, ProtocolError, VoiceSession, valid_audio_url, validate_configuration


DEFAULT_QUIET_FRAMES = 100  # Two seconds of 20 ms test frames.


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
        for frame in [silence] * 15 + [speech] * 12 + [silence] * DEFAULT_QUIET_FRAMES:
            await self.session.audio(frame, None)

    async def start(self):
        self.assertEqual(await self.session.start("", 1, None, "Claudia"), 0)
        self.session.turn.vad = FixtureVad()
        return self.session.turn.id

    async def start_ambient(self):
        self.session.continuous_listening = True
        self.assertEqual(await self.session.start("", 3, None, None), 0)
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
        self.assertEqual(len(base64.b64decode(self.output[0]["pcm"])), (27 + DEFAULT_QUIET_FRAMES) * FRAME_BYTES)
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
        self.assertIsNone(await self.session.start("", 3, None, None))
        await self.session.audio(b"\1" + bytes(FRAME_BYTES - 1), None)
        self.assertFalse(self.output)
        self.assertIsNone(self.session.turn)

    async def test_continuous_opt_in_accepts_only_the_known_ambient_request(self):
        self.session.continuous_listening = True
        for flags, phrase in [(VoiceAssistantCommandFlag.USE_WAKE_WORD, None), (7, None), (3, "Claudia")]:
            self.assertIsNone(await self.session.start("", flags, None, phrase))
        self.assertFalse(self.output)
        await self.start()
        self.assertIsNone(self.session.turn.ambient)
        self.assertFalse(self.output)

    async def test_ambient_audio_during_probe_reports_ready_before_listening(self):
        self.session.ready = False
        await self.start_ambient()
        await self.session.audio(bytes(FRAME_BYTES), None)
        self.assertFalse(self.output)
        self.session.publish_ready()
        await self.session.audio(bytes(FRAME_BYTES), None)
        self.assertEqual(self.output, [{"type": "status", "state": state} for state in ("ready", "listening")])

    async def test_ambient_replay_and_idle_audio_stay_out_of_bounded_utterance(self):
        turn_id = await self.start_ambient()
        await self.session.audio(b"", None)
        self.assertFalse(self.output)
        replay = bytes([1, 9]) * (FRAME_BYTES // 2)
        quiet = bytes([2]) * FRAME_BYTES
        speech = bytes([1]) + bytes(FRAME_BYTES - 1)
        for frame in [replay] * 50 + [quiet] * 100:
            await self.session.audio(frame[:71], None)
            await self.session.audio(frame[71:], None)
        self.assertEqual(self.output, [{"type": "status", "state": "listening"}])
        self.assertFalse(self.session.turn.pcm)
        self.assertEqual(len(self.session.turn.ambient.preroll), 15)
        for frame in [speech] * 12 + [quiet] * DEFAULT_QUIET_FRAMES:
            await self.session.audio(frame, None)
        self.assertEqual(self.client.events, [(Event.VOICE_ASSISTANT_STT_VAD_END, None)])
        self.assertEqual(len(self.output), 1)
        await self.session.stop(False)
        self.assertEqual(self.output[1], {"type": "status", "state": "ready"})
        turn = self.output[2]
        self.assertEqual((turn["type"], turn["turnId"], turn["ambient"]), ("utterance", turn_id, True))
        self.assertEqual(base64.b64decode(turn["pcm"]), quiet * 12 + speech * 12 + quiet * DEFAULT_QUIET_FRAMES)

    async def test_ambient_privacy_abort_clears_partial_speech_and_allows_fresh_capture(self):
        turn_id = await self.start_ambient()
        speech = bytes([1]) * FRAME_BYTES
        for _ in range(60):
            await self.session.audio(speech, None)
        self.assertTrue(self.session.turn.pcm)
        await self.session.stop(True)
        self.assertEqual(self.output, [{"type": "status", "state": state} for state in ("listening", "ready")])
        self.assertIsNone(self.session.turn)
        self.assertFalse(self.client.events)
        self.assertNotEqual(await self.start_ambient(), turn_id)
        await self.session.audio(bytes(FRAME_BYTES), None)
        await self.session.stop(False)
        self.assertEqual([message["type"] for message in self.output], ["status"] * 4)

    async def test_ambient_idle_rearm_waits_for_its_private_acknowledgement(self):
        turn_id = await self.start_ambient()
        await self.session.audio(bytes(FRAME_BYTES), None)
        self.session.expire(turn_id)
        await self.session.stop(False)  # RUN_END can emit EOS before its completion acknowledgement.
        self.assertIsNone(await self.session.start("", 3, None, None))
        self.assertEqual(self.client.events, [(Event.VOICE_ASSISTANT_RUN_END, None)])
        await self.session.announcement_finished(SimpleNamespace(success=True))
        self.assertEqual(self.output, [{"type": "status", "state": state} for state in ("listening", "ready")])
        self.assertNotEqual(await self.start_ambient(), turn_id)

    async def test_ambient_sample_and_wall_limits_request_end_without_sending_partial_pcm(self):
        for end_by_size in (False, True):
            with self.subTest(end_by_size=end_by_size):
                turn_id = await self.start_ambient()
                speech = bytes([1]) * FRAME_BYTES
                await self.session.audio(speech * 50, None)
                self.assertFalse(self.session.turn.speech)
                await self.session.audio(speech * 3, None)
                self.assertTrue(self.session.turn.speech)
                if end_by_size:
                    for _ in range(20):
                        await self.session.audio(speech * 50, None)
                else:
                    self.session.expire(turn_id)
                self.assertEqual(self.client.events[-1][0], Event.VOICE_ASSISTANT_STT_VAD_END)
                self.assertEqual(self.session.turn.phase, "ending")
                self.assertLessEqual(len(self.session.turn.pcm), 640_000)
                self.assertEqual(self.output[-1]["type"], "status")
                await self.session.stop(True)  # A privacy stop racing end still cancels.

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
    def setUp(self):
        self.options = {
            "type": "configure",
            "host": "192.168.251.183",
            "port": 6053,
            "encryptionKey": base64.b64encode(bytes(range(32))).decode(),
        }

    def test_requires_noise_key(self):
        self.assertEqual(
            validate_configuration(self.options), ("192.168.251.183", 6053, self.options["encryptionKey"], False, 2000)
        )
        with self.assertRaises(ProtocolError):
            validate_configuration({**self.options, "encryptionKey": ""})

    def test_continuous_mode_requires_a_boolean(self):
        self.assertTrue(validate_configuration({**self.options, "continuousListening": True})[-2])
        for value in (0, 1, None, "true"):
            with self.subTest(value=value), self.assertRaises(ProtocolError):
                validate_configuration({**self.options, "continuousListening": value})

    def test_end_silence_accepts_only_in_range_hundred_millisecond_steps(self):
        for value in (500, 2300, 5000):
            with self.subTest(value=value):
                self.assertEqual(validate_configuration({**self.options, "endSilenceMs": value})[-1], value)
        for value in (499, 400, 501, 5050, 5100, True, None, "2000", 2000.0):
            with self.subTest(value=value), self.assertRaises(ProtocolError):
                validate_configuration({**self.options, "endSilenceMs": value})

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
        await self.encrypted_voice_turn(ambient=False)

    async def test_sdk_rearms_after_quiet_ambient_turn_then_plays_the_next_turn(self):
        await self.encrypted_voice_turn(ambient=True)

    async def test_sdk_custom_pause_applies_to_wake_and_ambient_turns(self):
        for ambient, end_silence_ms in ((False, 500), (True, 5000)):
            with self.subTest(ambient=ambient, end_silence_ms=end_silence_ms):
                await self.encrypted_voice_turn(ambient=ambient, end_silence_ms=end_silence_ms)

    async def encrypted_voice_turn(self, *, ambient, end_silence_ms=None):
        key = bytes(range(32))
        peer_finished = asyncio.get_running_loop().create_future()
        message_ids = {message_type: number for number, message_type in MESSAGE_TYPE_TO_PROTO.items()}
        voice_flags = 61  # The pinned LibreEcho DeviceInfoResponse.
        audio_url = "https://harness.example.test/voice/reply"
        events = []
        quiet_frames = DEFAULT_QUIET_FRAMES if end_silence_ms is None else end_silence_ms // 20
        mid_speech_pause = min(75, quiet_frames - 1)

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
                start = api_pb2.VoiceAssistantRequest(start=True, flags=3 if ambient else 1)
                writer.write(encode(info) + encode(start))

                silence = bytes(FRAME_BYTES)
                speech = b"\1" + bytes(FRAME_BYTES - 1)
                for turn_number in range(2 if ambient else 1):
                    self.assertEqual(await receive(api_pb2.VoiceAssistantResponse), api_pb2.VoiceAssistantResponse(port=0))
                    frames = [silence] * (65 if ambient else 15) + [speech] * 12 + [silence] * mid_speech_pause
                    frames += [speech] * 12 + [silence] * quiet_frames
                    for frame in frames:
                        send(api_pb2.VoiceAssistantAudio(data=frame))
                    end = await receive(api_pb2.VoiceAssistantEventResponse)
                    self.assertEqual(end.event_type, Event.VOICE_ASSISTANT_STT_VAD_END)
                    send(api_pb2.VoiceAssistantAudio(end=True))
                    if ambient and turn_number == 0:
                        skipped = await receive(api_pb2.VoiceAssistantEventResponse)
                        self.assertEqual(skipped.event_type, Event.VOICE_ASSISTANT_RUN_END)
                        writer.write(encode(api_pb2.VoiceAssistantAnnounceFinished(success=True)) + encode(start))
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
            skipped = None
            for _ in range(200):
                utterance = next((item for item in events if item["type"] == "utterance" and item["turnId"] != skipped), None)
                if utterance is not None and ambient and skipped is None:
                    skipped = utterance["turnId"]
                    session.command({"type": "skip", "turnId": skipped})
                elif utterance is not None:
                    session.command({"type": "reply", "turnId": utterance["turnId"], "url": audio_url})
                    return await asyncio.Future()
                await asyncio.sleep(.01)
            self.fail("The encrypted session did not deliver an utterance.")

        async def fixture():
            server = await asyncio.start_server(peer, "127.0.0.1", 0)
            async with server:
                port = server.sockets[0].getsockname()[1]
                options = {
                    "type": "configure", "host": "127.0.0.1", "port": port,
                    "encryptionKey": base64.b64encode(key).decode(), "continuousListening": ambient,
                }
                if end_silence_ms is not None:
                    options["endSilenceMs"] = end_silence_ms
                await bridge.run(*validate_configuration(options))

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
        utterances = [item for item in events if item["type"] == "utterance"]
        self.assertEqual(len(utterances), 2 if ambient else 1)
        self.assertLess(events.index({"type": "status", "state": "ready"}), events.index(utterances[0]))
        for utterance in utterances:
            self.assertEqual(utterance.get("ambient", False), ambient)
            expected_frames = (24 if ambient else 27) + mid_speech_pause + 12 + quiet_frames
            self.assertEqual(len(base64.b64decode(utterance["pcm"])), expected_frames * FRAME_BYTES)
        if ambient:
            self.assertEqual(
                [item["state"] for item in events if item["type"] == "status"],
                ["connecting", "ready", "listening", "ready", "listening", "ready", "offline"],
            )
        self.assertEqual(
            [item for item in events if item["type"] == "playback"],
            [{"type": "playback", "turnId": utterances[-1]["turnId"], "state": "finished"}],
        )


if __name__ == "__main__":
    unittest.main()
