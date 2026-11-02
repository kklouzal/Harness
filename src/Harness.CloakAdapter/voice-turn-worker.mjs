// Owns the voice models on a worker thread: onnxruntime-node's run blocks the thread it is called
// on, and the bridge's main thread carries every speaker's audio. Both models run here, one at a
// time, in arrival order. Scores are only meaningful for the exact runtime, model files and session
// options below; the self-test and voice-turn.test.mjs catch a change in any of them.
import { join } from 'node:path'
import { parentPort, workerData, isMainThread } from 'node:worker_threads'
import { turnFeatures, TURN_MEL_BINS, TURN_MEL_FRAMES } from './voice-turn-features.mjs'

// The image build and voice-turn-selftest.mjs check these digests. Loading does not repeat that:
// it would read 34 MB into memory on every attach to re-prove a read-only image.
export const VOICE_TURN_MODELS = Object.freeze({
  turn: { file: 'smart-turn-v3.2-gpu.onnx', sha256: 'ab8dc64b88713f90b571c15b714bd1330e6c883cad8763dacf65c9376dc539be' },
  vad: { file: 'silero_vad.onnx', sha256: '1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3' },
})
const VAD_WINDOW = 512
const VAD_CONTEXT = 64
// Upstream's Silero wrappers reset its recurrent state about every 5 seconds. Here that waits for a
// window that is not speech, so a reset cannot land inside a word and read as a pause.
const VAD_RESET_WINDOWS = 156
const VAD_RESET_BELOW = 0.35

export async function loadVoiceTurnModels(directory) {
  // This build otherwise reports to Microsoft's telemetry service when it loads. The native library
  // reads the real environment: a worker inherits it from VoiceTurnModels, which sets it first.
  if (isMainThread) process.env.ORT_DISABLE_TELEMETRY = '1'
  else if (process.env.ORT_DISABLE_TELEMETRY !== '1') throw new Error('ONNX Runtime telemetry is not disabled.')
  const ort = (await import('onnxruntime-node')).default
  const options = { intraOpNumThreads: 1, interOpNumThreads: 1, executionMode: 'sequential',
    graphOptimizationLevel: 'all', executionProviders: ['cpu'],
    extra: { session: { intra_op: { allow_spinning: '0' } } } }
  const [turn, vad] = await Promise.all([
    ort.InferenceSession.create(join(directory, VOICE_TURN_MODELS.turn.file), options),
    ort.InferenceSession.create(join(directory, VOICE_TURN_MODELS.vad.file), options),
  ])
  return {
    async scoreTurn(pcm) {
      const features = turnFeatures(pcm)
      const output = await turn.run({ input_features: new ort.Tensor('float32', features, [1, TURN_MEL_BINS, TURN_MEL_FRAMES]) })
      const probability = output[turn.outputNames[0]].data[0]
      if (!(probability >= 0 && probability <= 1)) throw new Error('Smart Turn returned an invalid probability.')
      return probability
    },
    createVad() {
      const rate = new ort.Tensor('int64', BigInt64Array.from([16_000n]), [])
      const input = new Float32Array(VAD_CONTEXT + VAD_WINDOW)
      const inputTensor = new ort.Tensor('float32', input, [1, input.length])
      let state, filled, windows
      const reset = () => {
        state = new ort.Tensor('float32', new Float32Array(2 * 128), [2, 1, 128])
        input.fill(0)
        filled = 0
        windows = 0
      }
      reset()
      return {
        reset,
        // Returns [samples consumed by this chunk at each finished window, probability] pairs.
        async push(pcm) {
          const results = []
          for (let index = 0; index < pcm.length; index++) {
            input[VAD_CONTEXT + filled++] = pcm[index] / 32_768
            if (filled < VAD_WINDOW) continue
            // Awaited before the buffer next changes, so the tensor can view it without a copy.
            const output = await vad.run({ input: inputTensor, state, sr: rate })
            const probability = output.output.data[0]
            if (!(probability >= 0 && probability <= 1)) throw new Error('Silero VAD returned an invalid probability.')
            results.push([index + 1, probability])
            input.copyWithin(0, VAD_WINDOW, VAD_WINDOW + VAD_CONTEXT)
            filled = 0
            state = output.stateN
            if (++windows >= VAD_RESET_WINDOWS && probability < VAD_RESET_BELOW) {
              state = new ort.Tensor('float32', new Float32Array(2 * 128), [2, 1, 128])
              windows = 0
            }
          }
          return results
        },
      }
    },
    async release() { await Promise.all([turn.release(), vad.release()]) },
  }
}

// A deterministic chirp: scores on it must stay put, or the runtime or a file has changed what
// the thresholds and every logged score mean. Run at image build; see the Dockerfile.
export function voiceTurnSelfTestSignal() {
  const pcm = new Int16Array(32_000)
  for (let index = 0; index < 24_000; index++) {
    const time = index / 16_000
    pcm[index] = Math.round(8_000 * Math.sin(2 * Math.PI * (180 + 120 * time) * time)
      * (0.6 + 0.4 * Math.sin(2 * Math.PI * 3 * time)))
  }
  return pcm
}
export const VOICE_TURN_SELF_TEST_SCORE = 0.0155906081199646
export const VOICE_TURN_SELF_TEST_TOLERANCE = 0.0005

if (!isMainThread && parentPort && workerData?.voiceTurnWorker === true) {
  const models = await loadVoiceTurnModels(workerData.directory)
  const speakers = new Map()
  let tail = Promise.resolve()
  let closing = false
  const handle = async message => {
    if (closing) return
    if (message.op === 'forget') { speakers.delete(message.speaker); return }
    if (message.op === 'score') {
      const started = performance.now()
      const probability = await models.scoreTurn(message.pcm)
      parentPort.postMessage({ op: 'score', speaker: message.speaker, request: message.request,
        probability, milliseconds: performance.now() - started })
      return
    }
    let vad = speakers.get(message.speaker)
    if (!vad) speakers.set(message.speaker, vad = models.createVad())
    if (message.reset) vad.reset()
    const results = await vad.push(message.pcm)
    parentPort.postMessage({ op: 'vad', speaker: message.speaker, session: message.session,
      position: message.position, results })
  }
  parentPort.on('message', message => {
    if (message.op === 'close') {
      // Anything still queued is dropped. With the port closed the thread ends by itself.
      if (!closing) tail = tail.then(() => parentPort.close())
      closing = true
      return
    }
    // A model failure ends the worker: the owner treats that as the models being unavailable.
    tail = tail.then(() => handle(message)).catch(reason => { setImmediate(() => { throw reason }) })
  })
  parentPort.postMessage({ op: 'ready' })
}
