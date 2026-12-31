# ESPHome voice devices

Devices → Voice connects an ESPHome voice satellite directly to Harness. LibreEcho on the Echo 2 is a target. With the default settings, the device detects its wake word locally. The device controls the microphone, mute, listening indicator and speaker. Harness transcribes the utterance, runs the selected agent in the selected private conversation and delivers a spoken reply. Live room context, named speakers, music controls and Cloak account settings are outside this connection.

## Deployment

Set `VoiceDevices__AllowedNetworks` to the approved private IPv4 CIDRs for your network. Prefer the Echo's reserved address as a `/32`. The Harness server must reach the Echo directly on TCP 6053. The allowlist starts empty. Provision the existing [credential key](configuration.md#credential-key) so Harness can store the ESPHome Noise key.

Set `VoiceDevices__PlaybackBaseUrl` to the LAN HTTPS origin of the Harness web proxy, such as `https://harness.example.internal/`. From the Echo's network, the proxy hostname must resolve to a reachable IPv4 address. The Echo needs an accurate clock and must trust the proxy's certificate. If you install a private CA on LibreEcho 0.14.6 after its voice service has started, reapply the current voice pipeline to restart that service and load the new trust. The Echo fetches each spoken reply directly from the web proxy. The short-lived URL grants access only to that turn's audio and requires no browser session.

Configure the instance's default [speech-to-text and text-to-speech providers](media.md#speech). On Kubernetes, set the two `VoiceDevices__` variables on the server Deployment and use the web proxy's [managed HTTPS hostname](../deploy/kubernetes/sites/home/README.md#https-and-browser-notifications).

Before upgrading an existing deployment to schema 55, stop application writes and take a consistent PostgreSQL backup. The migration disables any older satellite binding attached to a conversation reserved for another workflow, such as a coding project or cron job. Its credentials and conversation history are preserved. To reactivate it, select an eligible private Chat conversation in Devices → Voice and enable the binding. For a rollback, restore the pre-upgrade database and redeploy the matching server and web images before restarting. Restoring that backup discards writes made after the snapshot. See [upgrades and recovery](setup.md#upgrades-and-recovery).

The server image includes the pinned ESPHome bridge. When running the server directly in development, install the bridge's locked dependencies in a separate Python environment and set `VoiceDevices__PythonPath` and `VoiceDevices__BridgePath` to the environment's interpreter and the bridge script.

### Compose development

In Compose, set `HARNESS_VOICE_DEVICE_ALLOWED_NETWORKS` and `HARNESS_VOICE_DEVICE_PLAYBACK_BASE_URL`. The default Compose listeners support loopback development. For an Echo on the LAN, use a local Compose override to publish the web container's TLS port and mount a certificate the Echo trusts. Point both `HARNESS_PUBLIC_ORIGIN` and `HARNESS_VOICE_DEVICE_PLAYBACK_BASE_URL` to that published HTTPS origin, and add its hostname to `HARNESS_ALLOWED_HOSTS`.

For an instance at `https://harness.example.internal:8443`, the following override publishes TLS on the host's LAN interface. Store `tls.crt`, `tls.key`, and the existing credential key in a sibling directory outside the repository and Docker build context. The web container's nginx user must be able to read its TLS files, and the server container's UID 1654 must be able to read the credential key file.

```yaml
services:
  web:
    ports:
      - "192.168.1.10:8443:8443"
    volumes:
      - ../harness-local-secrets/voice-tls:/var/run/harness-tls-source:ro
  server:
    environment:
      Upstream__CredentialKeyPath: /run/secrets/harness-credential-key
    volumes:
      - ../harness-local-secrets/credential-key:/run/secrets/harness-credential-key:ro
```

Keep the local override and the secret files outside version control. Run Compose with `-f compose.yaml -f <local-override>` so it reads both files.

## Connect the Echo

1. On LibreEcho, select the Home Assistant / ESPHome voice pipeline and keep wake detection local. This setting names the ESPHome protocol. A separate Home Assistant server is unnecessary. Keep the device's configured wake word. If Home Assistant already manages this Echo, disable its **Assist Satellite** entity when you hand voice over to Harness. LibreEcho accepts one voice subscriber at a time. Its other Home Assistant entities can stay enabled.
2. In Harness, choose Devices → Voice → Add voice satellite. Set the Echo address, its ESPHome encryption key, and a conversation of the agent that should answer. Use a dedicated private conversation for the speaker: while the device is enabled, every reply in it is written to be spoken, also the reply to a message you type there. The key is encrypted and cannot be read back.
3. Select the built-in tools the binding should have. A new voice device starts with these tools switched off. Spoken activation identifies the device and could come from anyone within earshot. Like a Cloak binding, the tool restrictions apply to work in its bound conversation and are inherited by subagents. The selected conversation still controls its model and MCP configuration. Active memory can be chosen for voice-origin turns. Select **Binding enabled** and save.
4. Wait for the device to show Ready. Say the wake word and make a request. Check the conversation for that turn and listen for the spoken reply. Web Chat still answers in Web Chat. To stop playback in progress, use the device's own cancel control. A standalone configured stop phrase is consumed without beginning a run.

If a reply appears in the conversation and the speaker stays silent, check connectivity in both directions. **Ready** confirms the ESPHome connection from Harness to the Echo. For audio, the Echo opens a separate HTTPS connection to the playback origin. Check the Echo's DNS, firewall access to the proxy port, clock, and loaded CA.

Satellite replies use the instance's configured speech providers. The private satellite transcript stays outside the Cloak speech-expression decision service. LibreEcho requires a PCM16 WAV reply with one or two channels at 8–48 kHz. It can retry briefly if the audio fetch stalls. A device disconnect or expired turn can end playback. Runtime operation keeps short turns in memory and admits their transcripts to the selected conversation. Removing or editing a device fences that connection's old turns. Restart cancels leftover device turns before new sessions start.

### End-of-speech timing

In **Devices → Voice**, edit the satellite's **End-of-speech silence** to set how long Harness waits for more speech before ending capture. The default is 2.0 seconds, with choices from 0.5 to 5.0 seconds in 0.1-second steps. The setting applies after wake-word activation and during continuous listening. A longer wait keeps more pauses within one request and makes the reply start later.

## Continuous listening

Enable **Continuous listening** on the Harness voice binding if you want speech to start a turn without a wake word. Anyone within earshot can speak to the agent with the tools allowed on that binding. You can also enable **Only respond when addressed by name** to require the selected agent's name in each spoken request. Harness checks the name after transcription, so speech can reach the configured speech-to-text provider even if the transcript is discarded.

On LibreEcho 0.14.6, keep Home Assistant enabled under **Integrations** and set the top-level JSON property `"esphome_server_wake": true` in the Echo's existing `web-config.json`. The daemon's default path is `/etc/libreecho/web-config.json`. Restart the Echo to apply the change. LibreEcho provides this experimental setting through its configuration file. A separate Home Assistant server is unnecessary. [LibreEcho 0.14.6 ESPHome voice guide](https://github.com/aslater3/LibreEcho-UI/blob/1f7e60cbc3b0d15d27688895aa400ab48b37549e/docs/HOME_ASSISTANT_VOICE.md#server-side-wake-word-optional-off-by-default)

Harness shows **Listening** while the satellite streams room audio over the encrypted ESPHome connection. **Ready** means the satellite is connected between streams. Harness buffers audio for one utterance at a time and keeps admitted transcripts in the selected conversation. Room audio and ignored transcripts are kept out of conversation history. Capture pauses while Harness processes a turn and plays its reply, then resumes when the device opens its next stream.

Harness ignores the first second of each ambient stream to avoid reusing audio from the previous turn. It keeps about 300 milliseconds of rolling audio to preserve the start of speech and accepts up to 20 seconds per utterance. An idle stream refreshes after about 55 seconds. LibreEcho waits a second before opening the next stream while the microphone is unmuted.

The Echo's listening ring pulses while it streams. Use microphone mute to pause listening, or disable **Continuous listening** in Harness to stop accepting room audio. The action button cancels the current turn and the device can then resume listening. To restore the Echo's local wake word, turn off **Continuous listening**, set `esphome_server_wake` to `false`, and restart the Echo. [LibreEcho server-side wake behavior](https://github.com/aslater3/LibreEcho-UI/pull/486)
