import test from 'node:test'
import assert from 'node:assert/strict'
import { EventEmitter } from 'node:events'
import { spawnSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { PcmBufferBudget, PcmUtteranceSegmenter, consumeVoiceFrames, voiceUtteranceEnvelope } from './bridge.mjs'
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
  heldVad = null
  constructor() { super(); queueMicrotask(() => this.emit('message', { op: 'ready' })) }
  postMessage(message) {
    if (message.op === 'vad') {
      const result = { op: 'vad', speaker: message.speaker, session: message.session,
        position: message.position, results: this.windows(message) }
      if (this.heldVad) this.heldVad.push(result)
      else this.emit('message', result)
    }
    else if (message.op === 'score') {
      this.scoreRequests.push(message)
      if (this.scoreProbability !== null) this.answer(message, this.scoreProbability)
    }
    else if (message.op === 'close') queueMicrotask(() => this.emit('exit'))
  }
  windows(message) { return [[message.pcm.length, this.vadProbability]] }
  answer(message, probability) {
    this.emit('message', { op: 'score', speaker: message.speaker, request: message.request, probability, milliseconds: 40 })
  }
  unref() {}
}

// Answers per 512-sample window as Silero does, so a result usually covers more than its chunk.
class WindowedWorker extends FakeWorker {
  filled = 0
  windows(message) {
    if (message.reset) this.filled = 0
    const results = []
    for (let index = 0; index < message.pcm.length; index++) {
      if (++this.filled < 512) continue
      this.filled = 0
      results.push([index + 1, this.vadProbability])
    }
    return results
  }
}

async function rig(mode = 'live', { worker = new FakeWorker(), ...options } = {}) {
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
    const pace = async (data, milliseconds) => {
      for (const pcm of segmenter.push({ data, sampleRate: 16_000, channels: 1, samplesPerChannel: data.length })) finished.push(pcm)
      await new Promise(resolve => setTimeout(resolve, milliseconds))
    }
    for (let offset = 0; offset + FRAME <= speech.length; offset += FRAME) await pace(speech.slice(offset, offset + FRAME), 8)
    // The silence arrives in real time, as from a call: the hold is counted in audio, while the model scores the pause on
    // the wall clock, so faster-than-real-time silence would shorten the model's time to answer and test the host's speed.
    for (let elapsed = 0; elapsed < TURN_MAXIMUM_SILENCE_MS && finished.length === 0; elapsed += FRAME_MS) await pace(new Int16Array(FRAME), FRAME_MS)
    assert.equal(finished.length, 1)
    assert.ok(finished[0].length / 2 >= speech.length * 0.95, 'the start of the speech survives the wait for Silero')
    assert.equal(segmenter.completedTurn.end, 'smart_turn')
    assert.ok(segmenter.completedTurn.vadSpeechMs > 500)
    assert.ok(segmenter.completedTurn.scores.length >= 1)
  }
  finally { await models.close() }
})

// In a child process, because the failure this guards against aborts the whole process.
const stopDuringRun = `(async () => {
  const { VoiceTurnModels } = await import(${JSON.stringify(new URL('./voice-turn.mjs', import.meta.url).href)})
  const sleep = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds))
  for (const delay of [30, 60, 90, 120, 150]) {
    const models = new VoiceTurnModels({ mode: 'live', directory: ${JSON.stringify(directory)} })
    while (!models.available) {
      if (models.failed) throw new Error('models did not load')
      await sleep(2)
    }
    models.speaker('speaker', 16_000)
    models.score('speaker', models.nextRequest(), new Int16Array(32_000))
    await sleep(delay)
    if (process.argv[1] === 'behind') {
      for (let index = 0; index <= 2_048 && !models.failed; index++) models.feed('speaker', 1, index, new Int16Array(320), false)
      if (!models.failed) throw new Error('models were not given up on')
    }
    await models.close()
  }
  console.log('survived')
})()`

for (const situation of ['detach', 'behind']) {
  test(`stopping the worker during a model run leaves the process alive (${situation})`, needsModels, () => {
    const child = spawnSync(process.execPath, ['-e', stopDuringRun, situation], { encoding: 'utf8', timeout: 60_000 })
    assert.equal(child.status, 0, child.stderr)
    assert.equal(child.stdout.trim(), 'survived')
  })
}

test('a worker that will not stop is reported, and closing does not wait on it for ever', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const worker = new FakeWorker()
  worker.postMessage = () => {}
  const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => worker })
  const closing = models.close()
  t.mock.timers.tick(2_001)
  await assert.rejects(closing, /has not stopped/)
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
  assert.equal(results.length, 0, 'the 650 ms rescore said not finished')
})

test('a rescore on its way can overturn the call, so the turn waits for it', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = null
  play(500)
  play(320, { level: 0 })
  worker.answer(worker.scoreRequests[0], 0.9)
  play(TURN_MINIMUM_SILENCE_MS, { level: 0 })
  assert.equal(worker.scoreRequests.length, 2, 'the 650 ms rescore is out')
  assert.equal(results.length, 0, 'past the minimum, but the rescore has not landed')
  worker.answer(worker.scoreRequests[1], 0.2)
  play(100, { level: 0 })
  assert.equal(results.length, 0, 'the rescore said not finished')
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
  play(60)
  play(1_100, { level: 0 })
  assert.equal(results.length, 0)
  play(600)
  play(1_100, { level: 0 })
  assert.equal(results.length, 1)
  assert.ok(results[0].turn.noiseBursts >= 1)
})

test('a short word Silero calls speech is kept, though the loudness rule would need more', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.9
  play(140)
  play(1_100, { level: 0 })
  assert.equal(results.length, 1)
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

test('losing the models during a hold drops the wait from the audio', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.1
  play(1_000)
  play(2_000, { level: 0 })
  worker.emit('error', new Error('native failure'))
  play(40, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.end, 'fixed_silence')
  assert.ok(results[0].turn.silenceMs >= 2_000)
  assert.equal(results[0].pcm.length / 32, 1_000 + 750)
})

test('a mute or source ending during a hold finishes at once without the long wait', async () => {
  for (const ending of ['source_mute_changed', 'source_end']) {
    const worker = new FakeWorker()
    worker.scoreProbability = 0.1
    const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => worker })
    await Promise.resolve()
    const bufferBudget = new PcmBufferBudget()
    const queue = []
    let wake = null, muted = false, clock = 1_000, finished
    const delivered = new Promise(resolve => { finished = resolve })
    const add = item => { queue.push(item); wake?.() }
    const frames = (async function* () {
      for (;;) {
        while (queue.length > 0) {
          const item = queue.shift()
          if (item === null) return
          yield item
        }
        await new Promise(resolve => { wake = resolve })
      }
    })()
    const work = consumeVoiceFrames(frames, () => true, async (identity, pcm, timing) => finished({ milliseconds: pcm.length / 32, turn: timing.turn }), {
      bufferBudget, turnModels: models, now: () => clock, isSpeakerMuted: () => muted, enqueueControl: add,
      inputOwner: { frameMetadata: () => ({ epoch: null, speakerEpoch: null, sourceId: 'native', receivedAt: clock, identity: 'speaker' }),
        releaseFrame() {}, sourceHasFrames: () => false, observeSourceDrain: () => () => {} },
    })
    const frame = (count, level, vad) => {
      worker.vadProbability = vad
      for (let index = 0; index < count; index++) {
        clock += FRAME_MS
        add({ identity: 'speaker', sourceId: 'source', frame: { data: new Int16Array(FRAME).fill(level), sampleRate: 16_000, channels: 1, samplesPerChannel: FRAME } })
      }
      return new Promise(resolve => setImmediate(resolve))
    }
    await frame(50, 4_000, 0.9)
    await frame(150, 0, 0.05)
    muted = ending === 'source_mute_changed'
    add({ kind: ending, identity: 'speaker', sourceId: 'source', receivedAt: clock })
    const { milliseconds, turn } = await delivered
    assert.equal(turn.end, muted ? 'mute' : 'source_end')
    assert.ok(turn.silenceMs >= 2_900)
    assert.equal(milliseconds, 1_000 + 750)
    add(null)
    await work
    assert.equal(bufferBudget.retainedBytes, 0)
    await models.close()
  }
})

test('speech time counts whole Silero windows, however they fall across frames', async () => {
  const { worker, results, play, segmenter } = await rig('live', { worker: new WindowedWorker() })
  worker.scoreProbability = 0.9
  play(2_000)
  play(100, { level: 0 })
  // The window that first heard silence began where the last speech window ended, 31,744 samples in.
  assert.equal(segmenter.turn.silenceSamples, 32_000 + 1_600 - 31_744)
  play(1_000, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.vadSpeechMs, 1_984)
})

test('VAD results still on their way when audio is dealt with change nothing', async () => {
  const { worker, results, play, segmenter } = await rig()
  worker.scoreProbability = 0.9
  play(1_000)
  play(TURN_MINIMUM_SILENCE_MS - 20, { level: 0 })
  worker.heldVad = []
  play(20)
  assert.equal(results[0].turn.end, 'smart_turn')
  const requests = worker.scoreRequests.length
  const afterFinish = worker.heldVad
  worker.heldVad = null
  for (const message of afterFinish) worker.emit('message', message)
  assert.equal(segmenter.turn.speaking, false)
  play(600, { level: 0 })
  assert.equal(segmenter.active, null, 'no utterance starts from a result about the finished one')
  assert.equal(worker.scoreRequests.length, requests)

  // The same when a loud sound fades without ever being called speech.
  play(20, { vad: 0.02 })
  play(280, { level: 0, vad: 0.02 })
  worker.heldVad = []
  play(20, { level: 0, vad: 0.9 })
  const afterFade = worker.heldVad
  worker.heldVad = null
  play(20, { level: 0 })
  for (const message of afterFade) worker.emit('message', message)
  assert.equal(segmenter.turn.speaking, false)
  play(20, { level: 0 })
  assert.equal(segmenter.active, null)
})

test('the image makes the models it downloads readable by its unprivileged user', () => {
  const dockerfile = readFileSync(new URL('../Harness.Server/Dockerfile', import.meta.url), 'utf8')
  const downloads = dockerfile.match(/^ADD .*\\\n\s+https:.*\\\n\s+\.\/voice-turn-models\/.*$/gm)
  assert.equal(downloads?.length, Object.keys(VOICE_TURN_MODELS).length)
  for (const download of downloads) assert.match(download, /^ADD --chmod=0644 /)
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

test('a worker that stops answering VAD is treated as lost, long before its queue fills', async () => {
  const worker = new FakeWorker()
  worker.postMessage = () => {}
  const failures = []
  let time = 0
  const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => worker,
    onUnavailable: reason => failures.push(reason), clock: () => time })
  await Promise.resolve()
  worker.emit('message', { op: 'ready' })
  models.feed('speaker', 1, 0, new Int16Array(FRAME), true)
  time = 1_900
  models.feed('speaker', 1, FRAME, new Int16Array(FRAME), false)
  assert.equal(models.failed, false)
  time = 2_100
  models.feed('speaker', 1, FRAME * 2, new Int16Array(FRAME), false)
  assert.equal(models.failed, true)
  assert.equal(failures.length, 1)
})

test('lost models come back after a backoff, and events from the old worker are ignored', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const workers = []
  const failures = []
  const models = new VoiceTurnModels({ mode: 'live', directory: '', onUnavailable: reason => failures.push(reason),
    createWorker: () => { const worker = new FakeWorker(); workers.push(worker); return worker } })
  await Promise.resolve()
  assert.equal(models.available, true)
  workers[0].emit('error', new Error('native failure'))
  assert.equal(models.available, false)
  t.mock.timers.tick(29_999)
  assert.equal(workers.length, 1)
  t.mock.timers.tick(1)
  assert.equal(workers.length, 2)
  await Promise.resolve()
  assert.equal(models.available, true, 'the replacement is ready')
  workers[0].emit('exit')
  assert.equal(models.available, true, 'the old worker leaving means nothing')
  assert.equal(failures.length, 1)
  workers[1].emit('error', new Error('again'))
  t.mock.timers.tick(30_000)
  assert.equal(workers.length, 2, 'a second loss in a row waits longer')
  t.mock.timers.tick(30_000)
  assert.equal(workers.length, 3)
  workers[2].emit('error', new Error('again'))
  await models.close()
  t.mock.timers.tick(10 * 60_000)
  assert.equal(workers.length, 3, 'closing cancels the retry')
})

test('the backoff starts afresh after a healthy worker, and a worker that cannot be created is retried', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const workers = []
  let time = 1, refuse = false
  const models = new VoiceTurnModels({ mode: 'live', directory: '', clock: () => time, createWorker: () => {
    if (refuse) throw new Error('no thread')
    const worker = new FakeWorker()
    workers.push(worker)
    return worker
  } })
  await Promise.resolve()
  workers[0].emit('error', new Error('native failure'))
  t.mock.timers.tick(30_000)
  await Promise.resolve()
  assert.equal(models.available, true)
  time += 5 * 60_000
  workers[1].emit('error', new Error('after five good minutes'))
  t.mock.timers.tick(29_999)
  assert.equal(workers.length, 2, 'still waiting')
  refuse = true
  t.mock.timers.tick(1)
  assert.equal(models.failed, true, 'back to 30 s, and this attempt could not start')
  refuse = false
  t.mock.timers.tick(59_999)
  assert.equal(workers.length, 2, 'that failure doubled the wait')
  t.mock.timers.tick(1)
  assert.equal(workers.length, 3)
  await Promise.resolve()
  assert.equal(models.available, true)
  await models.close()
})

test('a worker that returns during an utterance counts the pause afresh', async t => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const workers = []
  const models = new VoiceTurnModels({ mode: 'live', directory: '', createWorker: () => {
    const worker = new FakeWorker()
    worker.scoreProbability = 0.1
    workers.push(worker)
    return worker
  } })
  await Promise.resolve()
  const segmenter = new PcmUtteranceSegmenter({ turn: models.speaker('speaker', 16_000) })
  const play = (milliseconds, level, vad) => {
    workers.at(-1).vadProbability = vad
    for (let elapsed = 0; elapsed < milliseconds; elapsed += FRAME_MS)
      assert.equal([...segmenter.push({ data: new Int16Array(FRAME).fill(level), sampleRate: 16_000, channels: 1, samplesPerChannel: FRAME })].length, 0)
  }
  play(500, 4_000, 0.9)
  play(620, 0, 0.05)
  assert.equal(workers[0].scoreRequests.length, 1)
  workers[0].emit('error', new Error('native failure'))
  // On the fixed rule the speaker talks on, past the backoff, so the utterance stays open.
  play(200, 4_000, 0.9)
  t.mock.timers.tick(30_000)
  await Promise.resolve()
  assert.equal(models.available, true)
  // The new worker has no verdict yet. The 620 ms from before the outage is not a pause now.
  play(60, 4_000, 0.05)
  assert.equal(workers[1].scoreRequests.length, 0)
  play(260, 0, 0.05)
  assert.equal(workers[1].scoreRequests.length, 1)
  assert.equal(segmenter.turn.scores.at(-1)[0], 300)
  await models.close()
})

test('quietMs is the time since the last loud frame, whatever decided the ending', async () => {
  const { worker, results, play } = await rig()
  worker.scoreProbability = 0.9
  play(1_000)
  // Silero hears the tail of the word after the loudness has fallen.
  play(200, { level: 0, vad: 0.9 })
  play(1_000, { level: 0 })
  assert.equal(results.length, 1)
  assert.equal(results[0].turn.silenceMs, TURN_MINIMUM_SILENCE_MS)
  assert.equal(results[0].turn.quietMs, TURN_MINIMUM_SILENCE_MS + 200)
  // The quiet between utterances belongs to neither.
  play(2_000, { level: 0 })
  play(500)
  play(1_000, { level: 0 })
  assert.equal(results.length, 2)
  assert.equal(results[1].turn.quietMs, TURN_MINIMUM_SILENCE_MS)
  // A loud sound Silero rejects does not break the pause, but it is loud.
  play(500)
  play(400, { level: 0 })
  play(20, { vad: 0.02 })
  play(1_000, { level: 0 })
  assert.equal(results.length, 3)
  assert.equal(results[2].turn.silenceMs, TURN_MINIMUM_SILENCE_MS)
  assert.equal(results[2].turn.quietMs, TURN_MINIMUM_SILENCE_MS - 420)
  // Losing the models does not stop the count. The fixed rule ends partway through a frame.
  play(500)
  worker.emit('error', new Error('native failure'))
  play(800, { level: 0 })
  assert.equal(results.length, 4)
  assert.equal(results[3].turn.end, 'fixed_silence')
  assert.equal(results[3].turn.silenceMs, 750)
  assert.equal(results[3].turn.quietMs, 760)
})

// Loading no longer hashes the files, and a small change to them passes every other test here.
test('the local models and runtime pass the self-test the image build runs', needsModels, () => {
  const child = spawnSync(process.execPath, [fileURLToPath(new URL('./voice-turn-selftest.mjs', import.meta.url))],
    { encoding: 'utf8', timeout: 60_000 })
  assert.equal(child.status, 0, child.stderr)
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
