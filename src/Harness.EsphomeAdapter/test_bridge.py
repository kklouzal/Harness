import base64
import json
from pathlib import Path
import subprocess
import sys
from types import SimpleNamespace
import unittest

from aioesphomeapi.model import VoiceAssistantCommandFlag

from bridge import Event, FRAME_BYTES, ProtocolError, VoiceSession, validate_configuration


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
        self.session.ready = True
        self.addCleanup(self.session.cancel, notify=False)

    async def feed_utterance(self):
        silence = bytes(FRAME_BYTES)
        speech = b"\1" + bytes(FRAME_BYTES - 1)
        for frame in [silence] * 15 + [speech] * 12 + [silence] * 45:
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
        self.assertEqual(len(base64.b64decode(self.output[0]["pcm"])), 72 * FRAME_BYTES)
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


if __name__ == "__main__":
    unittest.main()
