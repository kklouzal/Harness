# ESPHome voice adapter

Harness runs one adapter process per active, private voice device. The adapter uses
the ESPHome Python client's Noise and voice APIs. It only negotiates a voice
subscription with the device. Harness owns the user, binding, conversation,
providers, and tool policy. Run the adapter with the project-pinned environment:

```sh
python -m pip install --require-hashes -r requirements.txt
python -I -u bridge.py
```

The protocol is UTF-8 JSON Lines over redirected standard input and output.
The first input is `{"type":"configure","host":"192.168.251.183","port":6053,"encryptionKey":"…"}`.
`encryptionKey` is a canonical base64-encoded 32-byte Noise key and is never included
in output. The parent authorizes the endpoint before launching the adapter.
`continuousListening` is an optional boolean and defaults to `false`.
`endSilenceMs` is an optional integer from 500 to 5000 in steps of 100 and
defaults to 2000. It sets the trailing silence after speech for both modes.

| Output type | Fields |
|---|---|
| `status` | `state` (`connecting`, `ready`, `listening`, or `offline`), optional sanitized `error` |
| `utterance` | `turnId` (UUID) and `pcm` (base64, at most 1,920,000 bytes decoded), `ambient: true` for continuous listening |
| `cancel` | `turnId` whose admitted work must be fenced |
| `playback` | `turnId` and `state` (`finished` or `failed` on device acknowledgement, `unconfirmed` if the playback acknowledgement times out) |

For an utterance, the parent sends `{"type":"reply","turnId":"…","url":"…"}`
or `{"type":"fail","turnId":"…"}`. The HTTPS URL names a temporary WAV the device
can fetch using an IPv4 literal or a hostname with a reachable IPv4 DNS A record.
The device must trust the certificate and have an accurate clock. ESPHome sends
neither browser credentials nor custom headers. LibreEcho can re-fetch the
same URL after a stall and locally skip the incomplete transfer's prior bytes.
The parent can also send `{"type":"skip","turnId":"…"}` to finish a turn quietly
or `{"type":"cancel","turnId":"…"}` to stop an in-flight turn. A skipped turn
waits for the device's internal completion acknowledgement. A failure for the
current reply also clears playback if the reply was
already delivered before the parent reported a failed write. Responses with
stale turn IDs are ignored. A device disconnect retires its turn and exits the
adapter. The parent retries on its next three-second reconciliation.

The bridge implements the native API audio path used by LibreEcho 0.14.6.
By default each admitted turn starts from the Echo's local wake or button request.
It retains at most 60 seconds of signed 16-bit LE
mono 16 kHz audio. WebRTC VAD checks 20 ms frames and allows two seconds of
trailing silence after speech. The bridge asks LibreEcho to close capture using
`STT_VAD_END` and waits for the device's end marker before sending the utterance. An unsolicited end
while capturing is treated as a mute or privacy interruption, and its audio is
discarded. If a wake arrives during the encrypted subscription handshake's final
readiness probe, the bridge buffers that turn and publishes readiness before
the utterance. The socket sends `TTS_START`, `TTS_END`, and `RUN_END` to play a
reply. LibreEcho confirms playback after draining the speaker.

Continuous listening also requires LibreEcho's `esphome_server_wake` setting.
When the unmuted device requests an ambient stream, the bridge accepts API
audio and reports `listening` on the first valid chunk with samples. It discards
the first second of samples to exclude the device's replay from its microphone
ring buffer. Before speech onset, the bridge keeps up to 300 ms of rolling
pre-roll plus an incomplete 20 ms frame.
The bridge requests EOS after the configured trailing silence or at the
20-second utterance limit. It sends an utterance only after the end marker for
its request. A native stop or a spontaneous end marker discards the capture.

At the end of capture the bridge reports `ready`. LibreEcho reopens the ambient
stream one second after the preceding run clears, provided the microphone is
unmuted. The bridge quietly closes the run after 55 seconds of idle time to
leave time for speech and the reply within the firmware's 120-second limit.

Run `python -m unittest -v` in this directory for the hardware-free checks,
including an encrypted loopback turn through the pinned SDK. Real device
interoperability still needs a test with a compatible, reachable ESPHome
voice endpoint and reply server.
