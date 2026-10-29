import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { mkdir, open, readFile, readdir, rename, rm, stat } from 'node:fs/promises'
import { basename, dirname, join } from 'node:path'
import { MENTION_ENTITY_RE, pcmChunks } from '@cloak-software/bot-sdk'

// Music in the bot's voice channel (docs/channels.md, "Voice music"): "@bot /play <YouTube link>",
// "/stop", "/skip" and "/volume 1-10" from any channel of a server. yt-dlp downloads the audio to a
// private file, ffmpeg decodes it with the server's volume applied to every chunk, and the session's
// one VoicePlayer plays it. A spoken reply that arrives while a track plays is mixed into it, with
// the music ducked under the voice (createVoiceMix). A reply while no track plays holds the player:
// a track due to start waits until a moment after the reply's last chunk.

export const MUSIC_VOLUME_DEFAULT = 6
export const MUSIC_QUEUE_MAX = 50
export const MUSIC_MAX_SECONDS = 2 * 60 * 60
// Files live in the server's memory-backed /tmp, at most the playing and the next track at a time.
// The voice channel carries mono Opus at speech bitrates, so a ~70 kbps Opus source loses nothing
// audible there and keeps a two-hour track near 60 MiB.
export const MUSIC_MAX_BYTES = 96 * 1024 * 1024
const MUSIC_FORMAT = 'bestaudio[abr<=96]/bestaudio/best'
const MUSIC_DOWNLOAD_TIMEOUT_MS = 10 * 60_000
const MUSIC_KILL_GRACE_MS = 5_000
// How long a track waits for the bot to be back in its server's voice channel before the queue ends.
const MUSIC_MEDIA_WAIT_MS = 60_000
// A reply arrives as several chunks; a held track stays paused this long after one so it does not
// blip between them.
const MUSIC_RESUME_GRACE_MS = 2_500
// Ducking: music drops 12 dB under a spoken reply, over 150 ms before the voice starts, and comes
// back over 400 ms once the voice has been quiet for 1.5 s (the gap between a reply's chunks).
const DUCK_GAIN = 10 ** (-12 / 20)
const DUCK_ATTACK_STEP = (1 - DUCK_GAIN) / (0.15 * 48_000)
const DUCK_RELEASE_STEP = (1 - DUCK_GAIN) / (0.4 * 48_000)
const DUCK_HOLD_SAMPLES = 1.5 * 48_000
// Decoded voice read ahead of the mix.
const SPEECH_BUFFER_SAMPLES = 2 * 48_000
const MUSIC_POLL_MS = 1_000
const SAMPLE_RATE = 48_000
// 100 ms chunks: a volume change, pause or skip takes effect within the native queue plus one chunk.
const CHUNK_SAMPLES = 4_800
const MAX_SERVERS = 1_024
const MAX_OUTPUT_CHARS = 64 * 1024
const MAX_ERROR_CHARS = 8 * 1024

const VIDEO_ID = /^[A-Za-z0-9_-]{11}$/
const YOUTUBE_HOSTS = new Set(['youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com'])

// The command carried by a server message that starts with a mention of this bot, or null for any
// other message (which then follows the normal path).
export function parseMusicCommand(content, botId) {
  if (typeof content !== 'string' || typeof botId !== 'string' || !botId) return null
  const mention = new RegExp(`^\\s*${MENTION_ENTITY_RE.source}\\s*`).exec(content)
  if (!mention || mention[1].replaceAll('-', '').toLowerCase() !== botId.replaceAll('-', '').toLowerCase())
    return null
  const match = /^\/(play|stop|skip|volume)(?:\s+([\s\S]*))?$/i.exec(content.slice(mention[0].length).trim())
  if (!match) return null
  const name = match[1].toLowerCase()
  const argument = match[2]?.trim() || null
  if (name === 'play') return { name, videoId: argument === null ? null : youtubeVideoId(argument) }
  if (name === 'volume') {
    if (argument === null) return { name, level: null }
    return { name, level: /^(?:10|[1-9])$/.test(argument) ? Number(argument) : 'invalid' }
  }
  return { name }
}

// The video a YouTube or YouTube Music link names, or null. Only the 11-character id leaves this
// function: yt-dlp is always given the canonical watch URL built from it.
export function youtubeVideoId(text) {
  // Clients HTML-escape message bodies; links may be wrapped in <...>.
  const link = /https?:\/\/[^\s<>]+/i.exec(String(text).replaceAll('&amp;', '&'))?.[0]
  if (!link) return null
  let url
  try { url = new URL(link) } catch { return null }
  const host = url.hostname.toLowerCase()
  const segments = url.pathname.split('/').filter(Boolean)
  let id = null
  if (host === 'youtu.be') id = segments[0] ?? null
  else if (YOUTUBE_HOSTS.has(host)) {
    if (segments[0] === 'watch') id = url.searchParams.get('v')
    else if (['shorts', 'live', 'embed'].includes(segments[0])) id = segments[1] ?? null
  }
  return id !== null && VIDEO_ID.test(id) ? id : null
}

// 3 dB a step: 10 is the track's own level, 1 is 27 dB below it.
export function musicGain(level) {
  return 10 ** ((level - 10) * 3 / 20)
}

export function musicWatchUrl(videoId) {
  return `https://www.youtube.com/watch?v=${videoId}`
}

// Per-server volume, kept in a small private file beside the account keystore so it survives
// restarts. Writes are serialized and atomic (write, sync, rename, sync the directory).
export function createMusicVolumes(path, { io = { open, readFile, rename } } = {}) {
  const levels = new Map()
  let writing = Promise.resolve()
  const valid = level => Number.isInteger(level) && level >= 1 && level <= 10
  const persist = async () => {
    const temporary = `${path}.tmp`
    const body = `${JSON.stringify({ version: 1, servers: Object.fromEntries(levels) })}\n`
    const file = await io.open(temporary, 'w', 0o600)
    try { await file.writeFile(body); await file.sync() }
    finally { await file.close() }
    await io.rename(temporary, path)
    const directory = await io.open(dirname(path), 'r')
    try { await directory.sync() }
    finally { await directory.close() }
  }
  return {
    // A missing file is the first run. A malformed one is reported and replaced by the next change.
    async load() {
      let text
      try { text = await io.readFile(path, 'utf8') }
      catch (reason) { if (reason?.code === 'ENOENT') return; throw reason }
      const value = JSON.parse(text)
      if (value?.version !== 1 || !value.servers || typeof value.servers !== 'object')
        throw new Error('Cloak music volume file has an unsupported format.')
      for (const [serverId, level] of Object.entries(value.servers).slice(0, MAX_SERVERS))
        if (valid(level)) levels.set(serverId, level)
    },
    get(serverId) { return levels.get(serverId) ?? MUSIC_VOLUME_DEFAULT },
    set(serverId, level) {
      if (!valid(level)) throw new Error('Cloak music volume must be an integer from 1 to 10.')
      if (!levels.has(serverId) && levels.size >= MAX_SERVERS) levels.delete(levels.keys().next().value)
      levels.delete(serverId)
      levels.set(serverId, level)
      const write = writing.then(persist)
      writing = write.catch(() => {})
      return write
    },
    settled() { return writing },
  }
}

function lastLine(text) {
  return text.trim().split('\n').filter(Boolean).pop() ?? ''
}

// What yt-dlp said went wrong, as a short sentence for the channel.
export function downloadFailureText(stderr) {
  const line = lastLine(stderr).replace(/^ERROR:\s*(?:\[[^\]]*\]\s*)?(?:[A-Za-z0-9_-]{11}:\s*)?/, '')
  return (line || 'yt-dlp failed').slice(0, 200)
}

// Terminates a child and joins it. SIGTERM first: the standalone yt-dlp is a bootloader that
// forwards it to the Python process it runs; SIGKILL after the grace period.
function terminate(child, joined) {
  if (child.exitCode !== null || child.signalCode !== null) return joined
  child.kill('SIGTERM')
  const timer = setTimeout(() => {
    if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL')
  }, MUSIC_KILL_GRACE_MS)
  timer.unref?.()
  return joined.finally(() => clearTimeout(timer))
}

// Downloads one video's audio into `directory` as <uuid>.<ext>. Resolves { path, title };
// rejects with a message fit for the channel. Live streams, unknown or over-long durations and files
// over MUSIC_MAX_BYTES are refused before or during the download. Every file this download created
// is removed when it fails or is aborted.
export function createYtDlpDownloader({ directory, executable = 'yt-dlp', jsRuntime = process.execPath,
  spawnChild = spawn, timeoutMs = MUSIC_DOWNLOAD_TIMEOUT_MS } = {}) {
  const removeStem = async stem => {
    for (const name of await readdir(directory).catch(() => []))
      if (name.startsWith(`${stem}.`)) await rm(join(directory, name), { force: true })
  }
  return async function download(videoId, signal) {
    if (!VIDEO_ID.test(videoId)) throw new Error('That is not a YouTube video link.')
    signal?.throwIfAborted()
    const stem = randomUUID()
    const args = ['--ignore-config', '--no-playlist', '--no-warnings', '--no-progress', '--no-cache-dir',
      '--no-mtime', '--js-runtimes', `node:${jsRuntime}`, '--socket-timeout', '30', '--retries', '3',
      '--format', MUSIC_FORMAT, '--match-filters', `!is_live & duration <= ${MUSIC_MAX_SECONDS}`,
      '--max-filesize', String(MUSIC_MAX_BYTES), '--output', join(directory, `${stem}.%(ext)s`),
      '--no-simulate', '--print', 'after_move:%(.{title,filepath})j', '--', musicWatchUrl(videoId)]
    const child = spawnChild(executable, args, { stdio: ['ignore', 'pipe', 'pipe'], detached: false })
    let stdout = '', stderr = '', spawnError = null
    child.stdout.on('data', chunk => { if (stdout.length < MAX_OUTPUT_CHARS) stdout += chunk })
    child.stderr.on('data', chunk => { if (stderr.length < MAX_ERROR_CHARS) stderr += chunk })
    child.on('error', reason => { spawnError = reason })
    const joined = new Promise(resolve => child.once('close', (code, killedBy) => resolve({ code, killedBy })))
    let timedOut = false
    const stop = () => { void terminate(child, joined) }
    const timer = setTimeout(() => { timedOut = true; stop() }, timeoutMs)
    signal?.addEventListener('abort', stop, { once: true })
    try {
      const { code } = await joined
      signal?.throwIfAborted()
      if (timedOut) throw new Error('The download took too long.')
      if (spawnError) throw new Error(`yt-dlp could not start: ${spawnError.message}`)
      if (code !== 0) throw new Error(downloadFailureText(stderr))
      const printed = lastLine(stdout)
      if (!printed)
        throw new Error(`It is live, longer than ${MUSIC_MAX_SECONDS / 3600} hours, has no known length or is too large.`)
      const result = JSON.parse(printed)
      const path = result?.filepath
      if (typeof path !== 'string' || dirname(path) !== directory || !basename(path).startsWith(`${stem}.`))
        throw new Error('yt-dlp reported an unexpected output file.')
      const size = (await stat(path)).size
      if (size <= 0 || size > MUSIC_MAX_BYTES) throw new Error('The downloaded audio is empty or too large.')
      const title = typeof result.title === 'string' && result.title.trim()
        ? result.title.trim().slice(0, 200) : musicWatchUrl(videoId)
      return { path, title }
    } catch (reason) {
      await removeStem(stem)
      throw reason
    } finally {
      clearTimeout(timer)
      signal?.removeEventListener('abort', stop)
    }
  }
}

// Decodes a downloaded file from `offsetSeconds` into 48 kHz mono PCM chunks, scaling each by
// gain() as it is read, so a volume change applies to the playing track. ended() is true only once
// ffmpeg finished the whole file successfully; a stopped player leaves it false. positionSeconds()
// counts a chunk once the consumer asks for the next one: VoicePlayer.stop() drops the chunk it
// receives after the stop without capturing it.
export function createMusicDecoder(path, offsetSeconds, gain, { executable = 'ffmpeg', spawnChild = spawn } = {}) {
  const args = ['-nostdin', '-hide_banner', '-loglevel', 'error',
    ...(offsetSeconds > 0 ? ['-ss', offsetSeconds.toFixed(3)] : []),
    '-i', path, '-vn', '-f', 's16le', '-ar', String(SAMPLE_RATE), '-ac', '1', 'pipe:1']
  const child = spawnChild(executable, args, { stdio: ['ignore', 'pipe', 'pipe'], detached: false })
  let stderr = '', spawnError = null, samples = 0, ended = false
  child.stderr.on('data', chunk => { if (stderr.length < MAX_ERROR_CHARS) stderr += chunk })
  child.on('error', reason => { spawnError = reason })
  const joined = new Promise(resolve => child.once('close', (code, killedBy) => resolve({ code, killedBy })))
  async function* pcm() {
    for await (const chunk of pcmChunks(child.stdout, 1)) {
      for (let start = 0; start < chunk.length; start += CHUNK_SAMPLES) {
        const piece = chunk.slice(start, start + CHUNK_SAMPLES)
        const factor = gain()
        if (factor !== 1) for (let index = 0; index < piece.length; index++) piece[index] = Math.round(piece[index] * factor)
        yield piece
        samples += piece.length
      }
    }
    const { code, killedBy } = await joined
    if (spawnError) throw new Error(`ffmpeg could not start: ${spawnError.message}`)
    if (code !== 0) throw new Error(`ffmpeg failed (${code ?? killedBy}): ${lastLine(stderr).slice(0, 200)}`)
    ended = true
  }
  return {
    resource: { pcm: pcm(), sampleRate: SAMPLE_RATE, channels: 1,
      close() { if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL') } },
    ended: () => ended,
    positionSeconds: () => offsetSeconds + samples / SAMPLE_RATE,
    async settled() { await joined },
  }
}

// One spoken reply fed into a mix: its PCM is read ahead into a bounded buffer and handed out one
// sample at a time. `finished` resolves once the mix has handed out the last sample and the player
// has captured the chunk holding it; it rejects when the voice cannot be decoded or the mix ends first.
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

// Music with spoken replies mixed in. pcm yields the music's 100 ms chunks with each reply's samples
// added and the music ducked under them; a reply waits until the duck has reached its floor. When
// the music ends, or endMusic() abandons it (skip or stop during a reply), the mix carries on over
// silence until every reply has played, then ends. A track that fails does the same, then the mix
// throws its failure. If the player stops the mix (a session change), or never runs it (close()),
// every reply still in it fails. Replies are 48 kHz mono like the music.
export function createVoiceMix(music) {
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
        if (!musicDone && abandon) { musicDone = true; await iterator.return?.() }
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
    } finally { end() }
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

// One queue for the server whose voice channel the bot is in. Dependencies:
// - media(): { serverId, player, current(), takeQueuedMs() } while voice media is ready, else null.
//   takeQueuedMs() drops the PCM still queued in the native source and returns its duration.
// - download(videoId, signal), decode(path, offsetSeconds, gain) as above; volume(serverId).
// - removeFile(path); onError(reason) for failures nobody can be told about.
// Each item carries reply(text), which answers in the channel the request came from.
export function createMusicPlayer({ media, download, decode, volume, removeFile, onError = () => {},
  now = () => performance.now(), mediaWaitMs = MUSIC_MEDIA_WAIT_MS, resumeGraceMs = MUSIC_RESUME_GRACE_MS,
  pollMs = MUSIC_POLL_MS } = {}) {
  const queue = []
  let current = null
  let loop = null
  let closed = false
  let holds = 0
  let releasedAt = Number.NEGATIVE_INFINITY
  // The active play and its bookkeeping; resolves once the player is free again.
  let pumping = null
  let pumpingPlayer = null
  let activeMix = null
  let wake = null
  let downloading = false
  // Downloads and file removals that may outlive their item; close() joins them.
  const background = new Set()
  const track = promise => {
    const settled = promise.then(() => {}, onError)
    background.add(settled)
    void settled.finally(() => background.delete(settled))
  }
  const signal = () => { const resolve = wake; wake = null; resolve?.() }
  const pause = ms => new Promise(resolve => {
    wake = resolve
    const timer = setTimeout(signal, ms)
    timer.unref?.()
  })
  const say = (item, text) => { void Promise.resolve().then(() => item.reply(text)).catch(onError) }

  const startDownload = item => {
    if (item.download) return
    if (downloading) return
    downloading = true
    item.download = download(item.videoId, item.controller.signal)
    // Rejections are read by the loop or discard(); this joins the process and starts the next one.
    track(item.download.then(() => {}, () => {}).finally(() => {
      downloading = false
      item.fetched = true
      if (!closed) { prefetch(); signal() }
    }))
  }
  // One download at a time: the playing track, then the next one ahead of its turn.
  const prefetch = () => {
    if (current) startDownload(current)
    if (queue[0] && (!current || current.fetched)) startDownload(queue[0])
  }
  const discard = item => {
    item.controller.abort()
    if (item.download) track(item.download.then(file => removeFile(file.path), () => {}))
  }

  async function play(item, file, session) {
    const decoder = decode(file.path, item.offset, () => musicGain(volume(item.serverId)))
    const mix = createVoiceMix(decoder.resource.pcm)
    activeMix = mix
    let failure = null
    try {
      await session.player.play({ pcm: mix.pcm, sampleRate: SAMPLE_RATE, channels: 1,
        close: () => decoder.resource.close() })
    }
    catch (reason) { failure = reason }
    finally {
      if (activeMix === mix) activeMix = null
      mix.close()
    }
    let finished = true
    if (failure === null && !decoder.ended()) {
      // Stopped before the end: drop the music still queued so a skip or stop is heard at once,
      // unless the queue's tail is a reply.
      const queuedMs = session.current() && !mix.carriedSpeech ? session.takeQueuedMs() : 0
      if (item === current && !closed) {
        item.offset = Math.max(0, decoder.positionSeconds() - queuedMs / 1000)
        finished = false
      }
    }
    // The player closes the resource whenever it ran; a refused play never did.
    decoder.resource.close()
    await decoder.settled()
    if (failure !== null && item === current) say(item, `Stopped playing ${file.title}: ${failure.message}`)
    return finished
  }

  async function run() {
    while (!closed) {
      if (!current) {
        current = queue.shift() ?? null
        if (!current) return
      }
      const item = current
      prefetch()
      // An abandoned download may still be finishing; this one starts after it.
      while (!closed && item === current && !item.download) await pause(pollMs)
      if (closed || item !== current) continue
      let file
      try { file = await item.download }
      catch (reason) {
        if (item === current) {
          current = null
          if (!closed) say(item, `Couldn't play ${musicWatchUrl(item.videoId)}: ${reason.message}`)
        }
        continue
      }
      if (item !== current) continue
      let deadline = now() + mediaWaitMs
      let session = null
      while (!closed && item === current) {
        const ready = media()
        const here = ready !== null && ready.serverId === item.serverId
        if (here && holds === 0 && now() - releasedAt >= resumeGraceMs) { session = ready; break }
        if (here) deadline = now() + mediaWaitMs
        else if (now() >= deadline) break
        await pause(here && holds === 0 ? Math.max(1, resumeGraceMs - (now() - releasedAt)) : pollMs)
      }
      if (closed || item !== current) continue
      if (session === null) {
        say(item, "Music stopped: I'm no longer in a voice channel in this server.")
        clear()
        continue
      }
      if (!item.announced) {
        item.announced = true
        say(item, `Now playing: ${file.title}`)
      }
      pumpingPlayer = session.player
      pumping = play(item, file, session)
      let finished = true
      try { finished = await pumping }
      catch (reason) { onError(reason); say(item, `Stopped playing ${file.title}.`) }
      finally { pumping = null; pumpingPlayer = null }
      if (finished) {
        await Promise.resolve(removeFile(file.path)).catch(onError)
        if (item === current) current = null
      }
    }
  }
  const ensureRunning = () => {
    signal()
    if (loop || closed) return
    // An unexpected failure ends the queue: restarting the same item would fail again at once.
    loop = run().catch(reason => { onError(reason); clear() }).finally(() => {
      loop = null
      if (!closed && (current || queue.length)) ensureRunning()
    })
  }
  // A reply being mixed keeps playing: only the music under it ends.
  const stopActive = () => {
    if (activeMix?.speaking) activeMix.endMusic()
    else pumpingPlayer?.stop()
  }
  function clear() {
    for (const item of queue.splice(0)) discard(item)
    if (current) { discard(current); current = null }
    stopActive()
    signal()
  }

  return {
    // Adds a track. Returns 0 when it is the one playing (or about to), else its place in line.
    enqueue({ serverId, videoId, reply }) {
      if (closed) throw new Error('Music is shutting down.')
      const active = current ?? queue[0]
      if (active && active.serverId !== serverId) clear()
      if (queue.length + (current ? 1 : 0) >= MUSIC_QUEUE_MAX)
        throw new Error(`The queue is full (${MUSIC_QUEUE_MAX} tracks).`)
      const item = { serverId, videoId, reply, controller: new AbortController(), download: null,
        fetched: false, offset: 0, announced: false }
      queue.push(item)
      const place = (current ? 1 : 0) + queue.length - 1
      prefetch()
      ensureRunning()
      return place
    },
    skip(serverId) {
      if (current?.serverId !== serverId) return false
      discard(current)
      current = null
      stopActive()
      ensureRunning()
      return true
    },
    stop(serverId) {
      if ((current ?? queue[0])?.serverId !== serverId) return false
      clear()
      return true
    },
    // Whether a track is playing that speak() can mix a reply into.
    mixing() { return activeMix?.accepting === true },
    // The bridge stopped the session's player (a session change); a reply after it plays on its own.
    interrupted() { activeMix?.refuse() },
    // Mixes a reply into the playing track; resolves once the player captured its last sample
    // (playout follows the native queue). Null when no track is playing: use hold() and the player.
    speak(resource, { onStart } = {}) { return activeMix?.add(resource, onStart) ?? null },
    // A reply played on its own takes the player: a playing track pauses (its queued audio
    // dropped) and none starts until a moment after release().
    async hold() {
      holds++
      pumpingPlayer?.stop()
      while (pumping) await pumping.catch(() => {})
    },
    release() {
      holds = Math.max(0, holds - 1)
      releasedAt = now()
      signal()
    },
    async close() {
      closed = true
      clear()
      await loop
      while (background.size) await Promise.all([...background])
    },
  }
}

// The music working directory: emptied at bridge start (nothing in it outlives a process) and
// created private.
export async function prepareMusicDirectory(directory) {
  await rm(directory, { recursive: true, force: true })
  await mkdir(directory, { recursive: true, mode: 0o700 })
}
