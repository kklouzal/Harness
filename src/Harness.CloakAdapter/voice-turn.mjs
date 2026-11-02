// End-of-turn detection for voice (docs/channels.md, "Voice turn detection"). Silero VAD says
// whether a sound is speech; once a speaker pauses, Smart Turn says whether they have finished.
// The models live on a worker thread that exists only while the bot is attached to a voice room.
// When they are unavailable, voice keeps working on the loudness and fixed-silence rule in
// PcmUtteranceSegmenter, and a diagnostic says so. No audio leaves this process; only scores and
// timings are recorded.
import { Worker } from 'node:worker_threads'

export const VOICE_TURN_MODES = Object.freeze(['live', 'shadow', 'off'])

// Silero hysteresis, as in upstream's VADIterator: a speaker needs 0.5 to start, under 0.35 to stop.
const VAD_START = 0.5
const VAD_STOP = 0.35
// Smart Turn's own decision threshold. Held-out test data could not separate 0.3 to 0.7.
const TURN_DONE_PROBABILITY = 0.5
// Silence at which a pause is scored; the newest score stands. Rescoring lets a wrong "not
// finished" end before the cap. Scores below the minimum are recorded so that minimum can be
// lowered on evidence: the clip stays open, so a speaker resuming proves a score wrong. The second
// point leaves a score time to land before the minimum, so it does not delay a finished turn.
const TURN_SCORE_SILENCE_MS = Object.freeze([300, 650, 1_500, 3_000])
// A "finished" call waits for this much silence, chosen by the owner. Production pause lengths put
// false finishes near 1% here (review/voice-turn-detection-20261102); not yet measured directly.
export const TURN_MINIMUM_SILENCE_MS = 800
// The longest a silent speaker is waited for; longer pauses split the speech. That estimate found
// almost no mid-thought pause beyond 4 seconds.
export const TURN_MAXIMUM_SILENCE_MS = 4_000
// Speech an utterance needs when Silero is judging. Lower than the loudness rule's 200 ms because
// non-speech is already rejected and Silero starts about 60-85 ms into a word: at 200 ms, words
// of about 240 ms were dropped.
export const TURN_MINIMUM_SPEECH_MS = 100
// Silence kept at the end of a WAV: anything longer only costs speech-to-text time.
export const TURN_RETAINED_SILENCE_MS = 500
// A loud burst keeps Silero running this long after it fades, so a word's soft end is still heard.
const VAD_LINGER_MS = 300
const MAXIMUM_LOGGED_SCORES = 16
const WORKER_RESPONSE_DEADLINE_MS = 2_000
// Voice sessions last hours, so one bad moment must not cost the models for the rest of a session.
const WORKER_RESTART_MINIMUM_MS = 30_000
const WORKER_RESTART_MAXIMUM_MS = 5 * 60_000
// Chunks queued on the worker across all speakers. Beyond this the worker cannot keep up.
const MAXIMUM_QUEUED_CHUNKS = 2_048

function ms(samples, sampleRate) { return Math.round(samples * 1_000 / sampleRate) }

// The owner of the models for one attached voice session. `createWorker` is the test seam.
export class VoiceTurnModels {
  #worker = null
  #exited = null
  #speakers = new Map()
  #deadlines = new Map()
  #queued = 0
  #requests = 0
  #sessions = 0
  #clock
  #vadWaitingSince = null
  #onUnavailable
  #create
  #restartTimer = null
  #restartDelay = WORKER_RESTART_MINIMUM_MS
  #readySince = 0

  constructor({ mode, directory, onUnavailable = () => {}, createWorker = null, clock = () => performance.now() } = {}) {
    if (!VOICE_TURN_MODES.includes(mode)) throw new Error('Invalid voice turn detection mode.')
    this.mode = mode
    this.ready = false
    this.failed = false
    this.closed = false
    this.#onUnavailable = onUnavailable
    this.#clock = clock
    if (mode === 'off') return
    // Set on the real environment before the worker can load the native library; see the worker.
    process.env.ORT_DISABLE_TELEMETRY = '1'
    this.#create = createWorker ?? (() => new Worker(new URL('./voice-turn-worker.mjs', import.meta.url),
      { workerData: { voiceTurnWorker: true, directory }, name: 'voice-turn' }))
    this.#start()
  }

  // Events from a worker that has been replaced no longer mean anything.
  #start() {
    let worker
    try { worker = this.#create() }
    catch (reason) { this.#fail(reason); return }
    this.#worker = worker
    const current = () => this.#worker === worker
    worker.on('message', message => { if (current()) this.#receive(message) })
    worker.on('error', reason => { if (current()) this.#fail(reason) })
    this.#exited = new Promise(resolve => worker.once('exit', resolve))
    worker.on('exit', () => { if (current()) this.#fail(new Error('The voice model worker exited.')) })
    worker.unref?.()
  }

  get available() { return this.ready && !this.failed }

  #receive(message) {
    if (this.failed || this.closed) return
    if (message.op === 'ready') { this.ready = true; this.#readySince = this.#clock(); return }
    const speaker = this.#speakers.get(message.speaker)
    if (message.op === 'vad') {
      this.#queued--
      this.#vadWaitingSince = this.#queued > 0 ? this.#clock() : null
      speaker?.receiveVad(message)
    }
    else if (message.op === 'score') {
      const deadline = this.#deadlines.get(message.request)
      clearTimeout(deadline)
      this.#deadlines.delete(message.request)
      speaker?.receiveScore(message)
    }
  }

  #fail(reason) {
    if (this.failed || this.closed) return
    this.failed = true
    for (const deadline of this.#deadlines.values()) clearTimeout(deadline)
    this.#deadlines.clear()
    this.#stopWorker()
    for (const speaker of this.#speakers.values()) speaker.modelsLost()
    // Fixed rule meanwhile. A worker that had been healthy for a while starts the backoff afresh.
    if (this.#readySince > 0 && this.#clock() - this.#readySince >= WORKER_RESTART_MAXIMUM_MS)
      this.#restartDelay = WORKER_RESTART_MINIMUM_MS
    this.#readySince = 0
    this.#restartTimer = setTimeout(() => this.#restart(), this.#restartDelay)
    this.#restartTimer.unref?.()
    this.#restartDelay = Math.min(this.#restartDelay * 2, WORKER_RESTART_MAXIMUM_MS)
    this.#onUnavailable(reason instanceof Error ? reason : new Error(String(reason)))
  }

  #restart() {
    this.#restartTimer = null
    if (this.closed) return
    this.failed = false
    this.ready = false
    this.#queued = 0
    this.#vadWaitingSince = null
    this.#start()
  }

  // Asks the worker to stop once its current model run returns. Never Worker.terminate(): if a run
  // is under way, onnxruntime-node then throws from native code and aborts this whole process, and
  // a worker being given up on for falling behind is the likeliest to be mid-run.
  #stopWorker() { this.#worker?.postMessage({ op: 'close' }) }

  // Results are matched to their feed by this, so a speaker recreated under the same identity
  // cannot receive an earlier stream's.
  nextSession() { return ++this.#sessions }

  speaker(id, sampleRate) {
    if (this.mode === 'off') return null
    const speaker = new VoiceTurnSpeaker(this, id, sampleRate)
    this.#speakers.set(id, speaker)
    return speaker
  }

  forget(id) {
    if (!this.#speakers.delete(id)) return
    if (this.available) this.#worker.postMessage({ op: 'forget', speaker: id })
  }

  feed(id, session, position, pcm, reset) {
    // In live mode a stalled worker means speech goes unheard, so it must not wait for the queue.
    const now = this.#clock()
    this.#vadWaitingSince ??= now
    if (++this.#queued > MAXIMUM_QUEUED_CHUNKS || now - this.#vadWaitingSince > WORKER_RESPONSE_DEADLINE_MS) {
      this.#fail(new Error('The voice model worker cannot keep up with the room.'))
      return
    }
    this.#worker.postMessage({ op: 'vad', speaker: id, session, position, pcm, reset }, [pcm.buffer])
  }

  nextRequest() { return ++this.#requests }

  score(id, request, pcm) {
    const deadline = setTimeout(() => this.#fail(new Error('The voice model worker stopped answering.')),
      WORKER_RESPONSE_DEADLINE_MS)
    deadline.unref?.()
    this.#deadlines.set(request, deadline)
    this.#worker.postMessage({ op: 'score', speaker: id, request, pcm }, [pcm.buffer])
  }

  async close() {
    this.closed = true
    this.ready = false
    clearTimeout(this.#restartTimer)
    this.#restartTimer = null
    for (const deadline of this.#deadlines.values()) clearTimeout(deadline)
    this.#deadlines.clear()
    this.#speakers.clear()
    if (!this.#worker) return
    this.#stopWorker()
    this.#worker = null
    let timer
    const stopped = await Promise.race([this.#exited.then(() => true),
      new Promise(resolve => { timer = setTimeout(resolve, WORKER_RESPONSE_DEADLINE_MS, false) })])
    clearTimeout(timer)
    // The worker still leaves by itself when its run returns, and it cannot hold the process open.
    if (!stopped) throw new Error('The voice model worker has not stopped.')
  }
}

// One speaker's view of the models: what the last chunks of audio were, and whether the current
// pause has been called. Results arrive between frames; the segmenter reads them on the next frame.
// Time is counted in samples of the speaker's own stream, so decisions follow the audio.
class VoiceTurnSpeaker {
  #models
  #id
  #sampleRate
  #position = 0
  #feeding = false
  #session = 0
  // Where the last VAD result of this session ended, in the speaker's stream.
  #heardTo = 0
  #lingerUntil = 0
  #scoreIndex = 0
  #pause = 0
  #inFlight = null

  constructor(models, id, sampleRate) {
    this.#models = models
    this.#id = id
    this.#sampleRate = sampleRate
    this.speaking = false
    this.silenceSamples = 0
    this.done = false
    this.quietSamples = 0
    this.#clearUtterance()
    this.#clearNoise()
  }

  // Live: the models decide. Shadow or unavailable: loudness decides, and the models only record.
  get decides() { return this.#models.mode === 'live' && this.#models.available }
  // A rescore on its way may overturn the current call, so nothing ends on that call until it lands.
  get scoring() { return this.#inFlight !== null }

  #clearUtterance() {
    this.vadSpeechSamples = 0
    this.scores = []
    this.scoreCount = 0
    this.longestScoreMs = 0
  }

  #clearNoise() {
    this.noiseBursts = 0
    this.noiseSamples = 0
    this.burstSamples = 0
    this.burstHeardSpeech = false
  }

  // Called once per frame, before the segmenter uses `speaking`. Nothing runs while it is quiet.
  observe(pcm, loud, active) {
    const end = this.#position + pcm.length
    this.quietSamples = loud ? 0 : this.quietSamples + pcm.length
    if (!this.#models.available) { this.#position = end; return }
    if (loud) this.#lingerUntil = end + Math.ceil(VAD_LINGER_MS * this.#sampleRate / 1_000)
    if (loud || active || end <= this.#lingerUntil) {
      const reset = !this.#feeding
      if (reset) { this.#session = this.#models.nextSession(); this.#feeding = true; this.#heardTo = this.#position; this.burstSamples = 0; this.burstHeardSpeech = false }
      this.burstSamples += pcm.length
      this.#models.feed(this.#id, this.#session, this.#position, pcm.slice(), reset)
    }
    else if (this.#feeding) {
      this.#endFeed()
      if (!this.burstHeardSpeech) {
        this.noiseBursts++
        this.noiseSamples += this.burstSamples
      }
    }
    if (!this.speaking && this.#feeding) this.silenceSamples += pcm.length
    this.#position = end
  }

  // Results still on their way are about audio already dealt with, so they no longer match a session.
  #endFeed() {
    this.#feeding = false
    this.#session = 0
    this.speaking = false
    this.silenceSamples = 0
  }

  receiveVad({ session, results, position }) {
    if (session !== this.#session) return
    for (const [offset, probability] of results) {
      const end = position + offset
      if (this.speaking ? probability >= VAD_STOP : probability >= VAD_START) {
        if (!this.speaking) this.#resumed()
        this.speaking = true
        this.burstHeardSpeech = true
        // A window usually spans chunks: it covers everything since the last result, not just this chunk.
        this.vadSpeechSamples += end - this.#heardTo
        this.silenceSamples = Math.max(0, this.#position - end)
      }
      else if (this.speaking) {
        this.speaking = false
        // Silence began at this window; frames since then were counted as speech.
        this.silenceSamples = Math.max(0, this.#position - this.#heardTo)
      }
      this.#heardTo = end
    }
  }

  // Speech resumed: whatever had been decided about the last pause no longer holds.
  #resumed() {
    this.#pause++
    this.#scoreIndex = 0
    this.done = false
  }

  // Scores the pause when its silence reaches the next point. One request per speaker at a time.
  maybeScore(tailPcm) {
    if (!this.#models.available || this.#inFlight !== null
        || this.#scoreIndex >= TURN_SCORE_SILENCE_MS.length) return
    if (this.speaking || ms(this.silenceSamples, this.#sampleRate) < TURN_SCORE_SILENCE_MS[this.#scoreIndex]) return
    const pcm = tailPcm()
    const silenceMs = ms(this.silenceSamples, this.#sampleRate)
    this.#scoreIndex++
    const request = this.#models.nextRequest()
    this.#inFlight = { pause: this.#pause, silenceMs, request }
    this.#models.score(this.#id, request, pcm)
  }

  receiveScore({ request, probability, milliseconds }) {
    const flight = this.#inFlight
    if (flight?.request !== request) return
    this.#inFlight = null
    this.scoreCount++
    this.longestScoreMs = Math.max(this.longestScoreMs, Math.round(milliseconds))
    this.scores.push([flight.silenceMs, Math.round(probability * 1_000) / 1_000, flight.pause])
    if (this.scores.length > MAXIMUM_LOGGED_SCORES) this.scores.shift()
    if (flight.pause === this.#pause) this.done = probability > TURN_DONE_PROBABILITY
  }

  // Nothing known about the current pause or feed holds any more.
  #endPause() {
    this.#inFlight = null
    this.#scoreIndex = 0
    this.done = false
    this.#endFeed()
  }

  // The speaker outlives the worker. A new worker starts on this speaker's next audio, with no pause
  // counted, and the utterance's scores so far stay on its record.
  modelsLost() { this.#endPause() }

  // What this utterance looked like to the models, kept for later analysis; see docs/channels.md.
  summarize({ end, speechSamples, silenceSamples }) {
    const summary = {
      mode: this.decides ? 'live' : this.#models.mode === 'shadow' && this.#models.available ? 'shadow' : 'fixed',
      end,
      speechMs: ms(speechSamples, this.#sampleRate),
      silenceMs: ms(silenceSamples, this.#sampleRate),
      quietMs: ms(this.quietSamples, this.#sampleRate),
      vadSpeechMs: ms(this.vadSpeechSamples, this.#sampleRate),
      scores: this.scores,
      scoreCount: this.scoreCount,
      longestScoreMs: this.longestScoreMs,
      noiseBursts: this.noiseBursts,
      noiseMs: ms(this.noiseSamples, this.#sampleRate),
    }
    this.#clearNoise()
    return summary
  }

  // A clip too short to keep counts as noise rather than disappearing from the record.
  noteDropped(samples) {
    this.noiseBursts++
    this.noiseSamples += samples
  }

  // The utterance is gone; noise counts carry over to the next utterance that is kept.
  reset() {
    this.#clearUtterance()
    this.#endPause()
    this.#lingerUntil = 0
  }

  forget() { this.#models.forget(this.#id) }
}
