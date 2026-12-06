# ESPHome voice devices

Devices → Voice connects an ESPHome voice satellite directly to Harness. LibreEcho on the Echo 2 is a target. The device detects its wake word locally and controls the microphone, mute, listening indicator and speaker. Harness transcribes the subsequent utterance, runs the selected agent in the selected private conversation and delivers a spoken reply. Live room context, named speakers, music controls and Cloak account settings are outside this connection.

## Deployment

Set `VoiceDevices__AllowedNetworks` to the approved private IPv4 CIDRs for this deployment. Prefer the Echo's reserved address as a `/32`. Ports are fixed to ESPHome's TCP 6053. The Harness server must reach that address directly. The allowlist has no default. Harness also requires its existing credential-protection key to store the ESPHome Noise key.

Set `VoiceDevices__PlaybackBaseUrl` to the LAN HTTPS origin for the Harness web proxy, for example `https://harness.example.internal/`. The Echo must be able to resolve and reach that origin and trust its certificate. The server publishes each spoken reply through a short-lived, one-use audio URL with no browser session. A playback URL grants access only to that turn's audio. The Docker image contains the pinned ESPHome voice bridge. For a development host, install its locked dependencies in a separate Python environment and supply `VoiceDevices__PythonPath` and `VoiceDevices__BridgePath` when they differ from the image paths.

## Connect the Echo

1. On LibreEcho, select the Home Assistant / ESPHome voice pipeline and keep wake detection local. This setting names the ESPHome protocol. A separate Home Assistant server is unnecessary. Keep the existing Claudia model selected.
2. In Harness, choose Devices → Voice → Add voice device. Set the Echo address, its ESPHome encryption key, and a conversation of the agent that should answer. Use a dedicated private conversation for the speaker. The key is encrypted and cannot be read back.
3. Select the built-in tools the binding should have. A new voice device starts with these tools switched off. Spoken activation identifies the device and could come from anyone within earshot. Like a Cloak binding, the tool restrictions apply to work in its bound conversation and are inherited by subagents. The selected conversation still controls its model and MCP configuration. Active memory can be chosen for voice-origin turns.
4. Wait for the device to show Ready. Say the wake word, make a request, and check the conversation for that turn. Web Chat still answers in Web Chat. To stop playback in progress, use the device's own cancel control. A standalone configured stop phrase is consumed without beginning a run.

Replies use the instance's configured speech providers. LibreEcho requires a PCM16 WAV reply with one or two channels at 8–48 kHz. A disconnect or expired turn can end playback, and the bridge will not replay audio after it reconnects. Runtime operation keeps short turns in memory and admits their transcripts to the selected conversation. Removing or editing a device fences that connection's old turns. Restart cancels leftover device turns before new sessions start.
