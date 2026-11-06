// Test oracle for voice-music.mjs createVoiceMix: the per-sample mix it replaced (voice-music.mjs at
// 643af355), kept verbatim apart from these constants. The shipping mix hands reply audio out in
// runs; voice-music.test.mjs requires its output and callbacks to match this one exactly.
const DUCK_GAIN = 10 ** (-12 / 20)
const DUCK_ATTACK_STEP = (1 - DUCK_GAIN) / (0.15 * 48_000)
const DUCK_RELEASE_STEP = (1 - DUCK_GAIN) / (0.4 * 48_000)
const DUCK_HOLD_SAMPLES = 1.5 * 48_000
const SPEECH_BUFFER_SAMPLES = 2 * 48_000
const SAMPLE_RATE = 48_000
const CHUNK_SAMPLES = 4_800

function createMixedSpeech(resource, onStart) {
  const chunks = []
  let head = 0, offset = 0, buffered = 0, done = false, cancelled = false, started = false, wakeReader = null
  let resolve, reject
  const finished = new Promise((res, rej) => { resolve = res; reject = rej })
  void finished.catch(() => {})
  const speech = {
    finished,
    failed: false,
    // True once every sample has been handed out.
    get drained() { return done && buffered === 0 },
    next() {
      if (buffered === 0) return null
      if (!started) { started = true; onStart?.() }
      const chunk = chunks[head]
      const sample = chunk[offset++]
      buffered--
      if (offset === chunk.length) { chunks[head++] = undefined; offset = 0 }
      if (head > 64) { chunks.splice(0, head); head = 0 }
      if (buffered <= SPEECH_BUFFER_SAMPLES) { const wake = wakeReader; wakeReader = null; wake?.() }
      return sample
    },
    complete() { resolve() },
    fail(reason) {
      if (speech.failed) return
      speech.failed = true
      cancelled = true
      const wake = wakeReader; wakeReader = null; wake?.()
      reject(reason)
    },
  }
  void (async () => {
    try {
      for await (const chunk of resource.pcm) {
        if (cancelled) return
        if (chunk.length === 0) continue
        chunks.push(chunk)
        buffered += chunk.length
        while (buffered > SPEECH_BUFFER_SAMPLES && !cancelled) await new Promise(wake => { wakeReader = wake })
        if (cancelled) return
      }
      done = true
    } catch (reason) { speech.fail(reason) }
  })()
  return speech
}

export function referenceVoiceMix(music) {
  const replies = []
  let iterator = null
  let accepting = true, musicDone = false, abandon = false, musicFailed = false, musicFailure
  let duck = 1, sinceSpeech = DUCK_HOLD_SAMPLES, carriedSpeech = false
  let captured = []
  const end = () => {
    accepting = false
    const reason = new Error('Cloak voice playback was interrupted by a session change.')
    for (const speech of [...captured, ...replies.splice(0)]) speech.fail(reason)
    captured = []
  }
  async function* pcm() {
    iterator = music[Symbol.asyncIterator]()
    try {
      for (;;) {
        // Resuming here means the player captured the previous chunk.
        for (const speech of captured) speech.complete()
        captured = []
        let chunk = null
        if (!musicDone && abandon) {
          musicDone = true
          // The decoder counts a chunk once the next is asked for: pull one more (never played) so
          // the chunk just captured counts and a paused track resumes after it, not 100 ms before.
          try { if (!(await iterator.next()).done) await iterator.return?.() }
          catch { /* The music was being abandoned; its failure changes nothing. */ }
        }
        if (!musicDone) {
          try {
            const next = await iterator.next()
            if (next.done) musicDone = true
            else chunk = next.value
          } catch (reason) { musicDone = true; musicFailed = true; musicFailure = reason }
        }
        while (replies.length && replies[0].failed) replies.shift()
        if (musicDone && replies.length === 0) {
          if (musicFailed) throw musicFailure
          return
        }
        chunk ??= new Int16Array(CHUNK_SAMPLES)
        carriedSpeech = false
        for (let index = 0; index < chunk.length; index++) {
          const target = replies.length > 0 || sinceSpeech < DUCK_HOLD_SAMPLES ? DUCK_GAIN : 1
          if (duck > target) duck = Math.max(target, duck - DUCK_ATTACK_STEP)
          else if (duck < target) duck = Math.min(target, duck + DUCK_RELEASE_STEP)
          let value = chunk[index] * duck
          const speech = replies[0]
          if (speech && (musicDone || duck <= DUCK_GAIN)) {
            const sample = speech.next()
            if (sample !== null) { value += sample; sinceSpeech = 0; carriedSpeech = true }
            else sinceSpeech++
            if (speech.drained) { replies.shift(); captured.push(speech) }
          } else sinceSpeech++
          chunk[index] = Math.max(-32_768, Math.min(32_767, Math.round(value)))
        }
        yield chunk
      }
    } finally {
      end()
      // A stopped player (skip, pause, a reply taking it) ends the mix mid-track: close the music too,
      // or its decoder keeps a paused read of ffmpeg's output and never settles.
      if (!musicDone) await Promise.resolve(iterator?.return?.()).catch(() => {})
    }
  }
  return {
    pcm: pcm(),
    get accepting() { return accepting },
    // Whether the native queue may still hold reply audio: it must not be dropped.
    get carriedSpeech() { return carriedSpeech || replies.length > 0 || sinceSpeech < DUCK_HOLD_SAMPLES },
    get speaking() { return replies.length > 0 },
    // Adds a reply; null when the mix has already ended.
    add(resource, onStart) {
      if (!accepting || resource?.sampleRate !== SAMPLE_RATE || resource?.channels !== 1) return null
      const speech = createMixedSpeech(resource, onStart)
      replies.push(speech)
      return speech.finished
    },
    endMusic() { abandon = true },
    // The player was stopped from outside (a session change): no further reply may join a mix
    // that is about to end; the ones already in it fail with it.
    refuse() { accepting = false },
    // Ends a mix the player never ran (a refused play) so no reply waits on it; a no-op once the
    // player has finished with it.
    close: end,
  }
}
