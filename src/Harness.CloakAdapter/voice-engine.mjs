import { readFile } from 'node:fs/promises'

const RTC_VERSION = '0.13.31'
const FFI_VERSION = '0.12.60'

// Upstream's pinned setKey omits its required key argument. Use Cloak's engine
// injection seam, never modify vendor files/prototypes. roomHandle is a known
// TypeScript-private runtime field: exact pins and guards make drift fail closed.
export function createHarnessVoiceEngine(rtc, ffi) {
  if (typeof rtc?.Room !== 'function'
      || !['FfiRequest', 'FfiResponse', 'E2eeRequest', 'SetKeyRequest']
        .every(name => typeof ffi?.[name] === 'function')
      || typeof ffi.livekitFfiRequest !== 'function')
    throw new Error('Unsupported Cloak voice engine compatibility contract.')

  class HarnessVoiceRoom {
    #room = new rtc.Room()
    #provider = null
    get localParticipant() { return this.#room.localParticipant }
    get remoteParticipants() { return this.#room.remoteParticipants }
    get e2eeManager() {
      return this.#provider ? { keyProvider: this.#provider } : undefined
    }
    on(...args) { this.#room.on(...args) }
    off(...args) { this.#room.off(...args) }
    async connect(...args) {
      try {
        // Native connect can fail after allocating/connecting the room (for
        // example while acknowledging readiness). Cleanup owns that path too.
        await this.#room.connect(...args)
        const provider = this.#room.e2eeManager?.keyProvider
        if (typeof provider?.roomHandle !== 'bigint' || provider.roomHandle <= 0n)
          throw new Error('Cloak voice engine room-key layout changed; refusing unencrypted or incomplete key setup.')
        const roomHandle = provider.roomHandle
        const adapted = {
          setKey: (participantIdentity, key, keyIndex) => {
            if (this.#provider !== adapted)
              throw new Error('Cloak voice key provider is no longer connected.')
            if (typeof participantIdentity !== 'string' || !participantIdentity
                || participantIdentity.length > 256 || !(key instanceof Uint8Array)
                || key.byteLength !== 32 || keyIndex !== 0)
              throw new Error('Invalid Cloak voice frame-key request.')
            const request = new ffi.FfiRequest({ message: {
              case: 'e2ee', value: new ffi.E2eeRequest({ roomHandle, message: {
                case: 'setKey', value: new ffi.SetKeyRequest({
                  participantIdentity, key, keyIndex,
                }),
              } }),
            } })
            const response = ffi.FfiResponse.fromBinary(ffi.livekitFfiRequest(request.toBinary()))
            if (response.message.case !== 'e2ee'
                || response.message.value.message.case !== 'setKey')
              throw new Error('Cloak voice engine returned an unexpected key-install response.')
          },
        }
        this.#provider = adapted
      } catch (error) {
        this.#provider = null
        try { await this.#room.disconnect() }
        catch (cleanup) { throw new AggregateError([error, cleanup], 'Cloak voice setup and cleanup failed.') }
        throw error
      }
    }
    async disconnect() {
      this.#provider = null
      await this.#room.disconnect()
    }
  }
  return { ...rtc, Room: HarnessVoiceRoom }
}

export async function loadHarnessVoiceEngine() {
  const rtcUrl = import.meta.resolve('@livekit/rtc-node')
  const ffiUrl = import.meta.resolve('@livekit/rtc-ffi-bindings')
  const [rtcPackage, ffiPackage] = await Promise.all([
    readFile(new URL('../package.json', rtcUrl), 'utf8'),
    readFile(new URL('./package.json', ffiUrl), 'utf8'),
  ])
  if (JSON.parse(rtcPackage).version !== RTC_VERSION
      || JSON.parse(ffiPackage).version !== FFI_VERSION)
    throw new Error('Cloak voice compatibility requires rtc-node 0.13.31 and rtc-ffi-bindings 0.12.60.')
  const [rtc, ffi] = await Promise.all([
    import('@livekit/rtc-node'), import('@livekit/rtc-ffi-bindings'),
  ])
  return createHarnessVoiceEngine(rtc, ffi)
}
