import test from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { PcmUtteranceSegmenter, voiceUtteranceEnvelope } from './bridge.mjs'
import { turnFeatures } from './voice-turn-features.mjs'
import { TURN_MAXIMUM_SILENCE_MS, TURN_MINIMUM_SILENCE_MS, TURN_RETAINED_SILENCE_MS, VoiceTurnModels } from './voice-turn.mjs'
import { loadVoiceTurnModels, VOICE_TURN_MODELS } from './voice-turn-worker.mjs'

const FRAME = 320
const FRAME_MS = 20
const fixture = name => new URL(`./test-fixtures/${name}`, import.meta.url)
const directory = fileURLToPath(new URL('./voice-turn-models/', import.meta.url))
const speech = (() => {
  const bytes = readFileSync(fixture('speech-16k-mono.pcm'))
  return new Int16Array(bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.length))
})()
const modelsPresent = Object.values(VOICE_TURN_MODELS).every(({ file }) => existsSync(directory + file))
const needsModels = modelsPresent ? {} : { skip: 'run scripts/fetch-voice-turn-models' }

// A worker whose answers the test chooses. VAD verdicts arrive on the next frame, as they would.
class FakeWorker extends EventEmitter {
  vadProbability = 0
  scoreProbability = null
  scoreRequests = []
  constructor() { super(); queueMicrotask(() => this.emit('message', { op: 'ready' })) }
  postMessage(message) {
    if (message.op === 'vad') {
      this.emit('message', { op: 'vad', speaker: message.speaker, session: message.session,
        position: message.position, count: message.pcm.length,
        results: [[message.pcm.length, this.vadProbability]] })
    }
    else if (message.op === 'score') {
      this.scoreRequests.push(message)
      if (this.scoreProbability !== null) this.answer(message, this.scoreProbability)
    }
  }
  answer(message, probability) {
    this.emit('message', { op: 'score', speaker: message.speaker, request: message.request, probability, milliseconds: 40 })
  }
  terminate() { return Promise.resolve() }
  unref() {}
}

async function rig(mode = 'live', options = {}) {
  const worker = new FakeWorker()
  const failures = []
  const models = new VoiceTurnModels({ mode, directory: '', createWorker: () => worker, onUnavailable: reason => failures.push(reason) })
  await Promise.resolve()
  const segmenter = new PcmUtteranceSegmenter({ turn: models.speaker('speaker', 16_000), ...options })
  const results = []
  const play = (milliseconds, { level = 4_000, vad = level > 0 ? 0.9 : 0.05 } = {}) => {
    worker.vadProbability = vad
    for (let elapsed = 0; elapsed < milliseconds; elapsed += FRAME_MS) {
      const data = new Int16Array(FRAME).fill(level)
      for (const pcm of segmenter.push({ data, sampleRate: 16_000, channels: 1, samplesPerChannel: FRAME }))
        results.push({ pcm, turn: segmenter.completedTurn, at: results.length })
    }
  }
  return { worker, models, segmenter, results, play, failures }
}

test('features match the Python implementation the model was trained on', () => {
  const golden = JSON.parse(readFileSync(fixture('speech-features.json')))
  const repeated = new Int16Array(speech.length * 4)
  for (let copy = 0; copy < 4; copy++) repeated.set(speech, copy * speech.length)
  for (const [pcm, expected] of [[speech, golden.short], [repeated, golden.overflowing]]) {
    const features = turnFeatures(pcm)
    assert.equal(features.length, 64_000)
    golden.indices.forEach((index, position) =>
      assert.ok(Math.abs(features[index] - expected[position]) < 1e-5, `feature ${index}: ${features[index]} vs ${expected[position]}`))
  }
})

test('real models score speech as a finished turn and hear it as speech', needsModels, async () => {
  const models = await loadVoiceTurnModels(directory)
  const silence = new Int16Array(8_000)
  const turn = new Int16Array(speech.length + silence.length)
  turn.set(speech)
  assert.ok(await models.scoreTurn(turn) > 0.5)
  const vad = models.createVad()
  const heard = await vad.push(speech)
  assert.equal(heard.length, Math.floor(speech.length / 512))
  assert.ok(heard.filter(([, probability]) => probability >= 0.5).length > heard.length / 2)
  vad.reset()
  const quiet = await vad.push(new Int16Array(16_000))
  assert.ok(quiet.every(([, probability]) => probability < 0.35))
  await models.release()
})

test('the real worker ends a spoken turn on a finished call', needsModels, async () => {
  const models = new VoiceTurnModels({ mode: 'live', directory })
  try {
    const deadline = Date.now() + 20_000
    while (!models.available) {
      assert.ok(!models.failed && Date.now() < deadline, 'models did not load')
      await new Promise(resolve => setTimeout(resolve, 10))
    }
    const segmenter = new PcmUtteranceSegmenter({ turn: models.speaker('speaker', 16_000) })
    const finished = []
    const pace = async data => {
      for (const pcm of segmenter.push({ data, sampleRate: 16_000, channels: 1, samplesPerChannel: data.length })) finished.push(pcm)
      await new Promise(resolve => setTimeout(resolve, 8))
    }
    for (let offset = 0; offset + FRAME <= speech.length; offset += FRAME) await pace(speech.slice(offset, offset + FRAME))
    for (let elapsed = 0; elapsed < TURN_MAXIMUM_SILENCE_MS && finished.length === 0; elapsed += FRAME_MS) await pace(new Int16Array(FRAME))
    assert.equal(finished.length, 1)
    assert.ok(finished[0].length / 2 >= speech.length * 0.95, 'the start of the speech survives the wait for Silero')
    assert.equal(segmenter.completedTurn.end, 'smart_turn')
    assert.ok(segmenter.completedTurn.vadSpeechMs > 500)
    assert.ok(segmenter.completedTurn.scores.length >= 1)
  }
  finally { await models.close() }
})

test('a finished call ends the turn at the minimum silence, not before and without the hold', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.9
  play(1_000)
  play(TURN_MINIMUM_SILENCE_MS - 100, { level: 0 })
  assert.equal(results.length, 0)
  assert.ok(worker.scoreRequests.length >= 1)
  play(200, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.end, 'smart_turn')
  assert.equal(results[0].turn.mode, 'live')
  assert.equal(results[0].turn.scores[0][1], 0.9)
})

test('a not-finished call holds to the limit and trims the wait from the audio', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.1
  play(1_000)
  play(TURN_MAXIMUM_SILENCE_MS - 100, { level: 0 })
  assert.equal(results.length, 0)
  play(200, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.end, 'hold_cap')
  const milliseconds = results[0].pcm.length / 32
  assert.ok(milliseconds <= 1_000 + TURN_RETAINED_SILENCE_MS + FRAME_MS * 2 + 250, `${milliseconds} ms kept`)
})

test('speech resuming during a hold stays one utterance and clears the earlier call', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.9
  play(1_000)
  play(500, { level: 0 })
  play(1_000)
  worker.scoreProbability = 0.1
  play(1_500, { level: 0 })
  assert.equal(results.length, 0, 'the first pause was not finished')
  worker.scoreProbability = 0.9
  play(1_600, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.end, 'smart_turn')
  assert.deepEqual(new Set(results[0].turn.scores.map(score => score[2])).size, 2)
})

test('the newest score of a pause stands', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = null
  play(500)
  play(320, { level: 0 })
  assert.equal(worker.scoreRequests.length, 1)
  worker.answer(worker.scoreRequests[0], 0.9)
  worker.scoreProbability = 0.2
  play(1_000, { level: 0 })
  assert.equal(results.length, 0, 'the 750 ms rescore said not finished')
})

test('a score that returns after speech resumed changes nothing', async () => {
  const { worker, results, play } = await rig()
  play(500)
  play(320, { level: 0 })
  const [late] = worker.scoreRequests
  play(200)
  worker.answer(late, 0.99)
  worker.scoreProbability = 0.1
  play(900, { level: 0 })
  assert.equal(results.length, 0)
})

test('loud noise that is not speech makes no utterance and is counted on the next one', async () => {
  const { worker, results, play, segmenter } = await rig()
  worker.scoreProbability = 0.9
  play(600, { vad: 0.02 })
  play(600, { level: 0, vad: 0.02 })
  assert.equal(results.length, 0)
  assert.equal(segmenter.active, null)
  play(600)
  play(1_100, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.noiseBursts, 1)
  assert.ok(results[0].turn.noiseMs >= 500)
})

test('a blip of speech below the minimum is dropped and counted', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.9
  play(100)
  play(1_100, { level: 0 })
  assert.equal(results.length, 0)
  play(600)
  play(1_100, { level: 0 })
  assert.equal(results.length, 1)
  assert.ok(results[0].turn.noiseBursts >= 1)
})

test('shadow mode keeps the fixed rule and still records what the models thought', async () => {
  const { worker, results, play } = await rig('shadow')
  worker.scoreProbability = 0.9
  play(1_000)
  play(740, { level: 0 })
  assert.equal(results.length, 0)
  play(40, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.mode, 'shadow')
  assert.equal(results[0].turn.end, 'fixed_silence')
  assert.ok(results[0].turn.scores.length >= 1)
})

test('shadow mode keeps loud non-speech as today and labels it for comparison', async () => {
  const { results, play } = await rig('shadow')
  play(600, { vad: 0.02 })
  play(800, { level: 0, vad: 0.02 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.vadSpeechMs, 0)
})

test('losing the models mid-utterance falls back to the fixed rule and reports it', async () => {
  const { worker, results, play, failures, models } = await rig()
  play(1_000)
  worker.emit('error', new Error('native failure'))
  assert.equal(failures.length, 1)
  assert.equal(models.available, false)
  play(800, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.mode, 'fixed')
  assert.equal(results[0].turn.end, 'fixed_silence')
})

test('a worker that stops answering is treated as lost', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const { worker, failures, play, models } = await rig()
  worker.scoreProbability = null
  play(500)
  play(320, { level: 0 })
  assert.equal(worker.scoreRequests.length, 1)
  t.mock.timers.tick(2_001)
  assert.equal(failures.length, 1)
  assert.equal(models.available, false)
})

test('a worker that cannot keep up is treated as lost, not queued without bound', async () => {
  const worker = new FakeWorker()
  worker.postMessage = () => {}
  const failures = []
  const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => worker, onUnavailable: reason => failures.push(reason) })
  await Promise.resolve()
  worker.emit('message', { op: 'ready' })
  for (let index = 0; index < 3_000 && !models.failed; index++) models.feed('speaker', 1, index, new Int16Array(FRAME), false)
  assert.equal(models.failed, true)
  assert.equal(failures.length, 1)
})

test('runtime telemetry is off before any worker can load the runtime', () => {
  delete process.env.ORT_DISABLE_TELEMETRY
  let seen
  const worker = new FakeWorker()
  const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => {
    seen = process.env.ORT_DISABLE_TELEMETRY
    return worker
  } })
  assert.equal(seen, '1')
  return models.close()
})

test('off runs no worker and leaves segmentation as it was', async () => {
  let created = false
  const models = new VoiceTurnModels({ mode: 'off', directory: '', createWorker: () => { created = true } })
  assert.equal(created, false)
  assert.equal(models.speaker('speaker', 16_000), null)
  await models.close()
  assert.throws(() => new VoiceTurnModels({ mode: 'sometimes', directory: '' }))
})

test('the model record travels on the utterance, bounded', () => {
  const base = { eventKey: 'k', messageId: 'm', scopeId: 's', conversationId: 'c', userId: 'u',
    audioPath: '/tmp/a.wav', mediaType: 'audio/wav' }
  assert.equal(voiceUtteranceEnvelope({ ...base, turn: { end: 'smart_turn' } }).turn.end, 'smart_turn')
  assert.throws(() => voiceUtteranceEnvelope({ ...base, turn: { padding: 'x'.repeat(4_000) } }))
})
