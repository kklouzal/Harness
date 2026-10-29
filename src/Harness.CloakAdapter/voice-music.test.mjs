import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn, spawnSync } from 'node:child_process'
import { EventEmitter } from 'node:events'
import { mkdtemp, readFile, readdir, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { PassThrough } from 'node:stream'
import {
  MUSIC_MAX_BYTES, MUSIC_MAX_SECONDS, MUSIC_QUEUE_MAX, MUSIC_VOLUME_DEFAULT,
  createMusicDecoder, createMusicPlayer, createMusicVolumes, createVoiceMix, createYtDlpDownloader,
  downloadFailureText, musicGain, parseMusicCommand, prepareMusicDirectory, youtubeVideoId,
} from './voice-music.mjs'

const BOT = '0123456789abcdef0123456789abcdef'
const BOT_DASHED = '01234567-89ab-cdef-0123-456789abcdef'
const OTHER = 'fedcba9876543210fedcba9876543210'
const VIDEO = 'dQw4w9WgXcQ'

test('music commands need a leading mention of this bot', () => {
  assert.deepEqual(parseMusicCommand(`&lt;@${BOT}&gt; /skip`, BOT), { name: 'skip' })
  assert.deepEqual(parseMusicCommand(`  <@${BOT_DASHED}>   /STOP  `, BOT), { name: 'stop' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play https://youtu.be/${VIDEO}`, BOT_DASHED),
    { name: 'play', videoId: VIDEO })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play`, BOT), { name: 'play', videoId: null })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play https://example.com/watch?v=${VIDEO}`, BOT),
    { name: 'play', videoId: null })
  // Not addressed to this bot, not leading, not a music command, or the plain control form.
  assert.equal(parseMusicCommand(`<@${OTHER}> /skip`, BOT), null)
  assert.equal(parseMusicCommand(`hey <@${BOT}> /skip`, BOT), null)
  assert.equal(parseMusicCommand(`<@${BOT}> what is /skip`, BOT), null)
  assert.equal(parseMusicCommand(`<@${BOT}> /skipping`, BOT), null)
  assert.equal(parseMusicCommand(`<@${BOT}> /help`, BOT), null)
  assert.equal(parseMusicCommand('/stop', BOT), null)
  assert.equal(parseMusicCommand(`<@${BOT}> /stop`, ''), null)
})

test('volume accepts exactly the whole numbers 1 through 10', () => {
  for (let level = 1; level <= 10; level++)
    assert.deepEqual(parseMusicCommand(`<@${BOT}> /volume ${level}`, BOT), { name: 'volume', level })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /volume`, BOT), { name: 'volume', level: null })
  for (const bad of ['0', '11', '5.5', '05', '-1', 'loud', '5 6'])
    assert.deepEqual(parseMusicCommand(`<@${BOT}> /volume ${bad}`, BOT), { name: 'volume', level: 'invalid' })
})

test('YouTube and YouTube Music links resolve to their video id only', () => {
  for (const link of [
    `https://www.youtube.com/watch?v=${VIDEO}`,
    `https://youtube.com/watch?v=${VIDEO}&list=PL123&t=42`,
    `https://music.youtube.com/watch?v=${VIDEO}&si=abc`,
    `https://m.youtube.com/watch?feature=share&v=${VIDEO}`,
    `https://youtu.be/${VIDEO}?si=xyz`,
    `https://www.youtube.com/shorts/${VIDEO}`,
    `https://www.youtube.com/live/${VIDEO}`,
    `<https://www.youtube.com/watch?v=${VIDEO}>`,
    `https://www.youtube.com/watch?v=${VIDEO}&amp;list=PL1`,
    `check this out https://youtu.be/${VIDEO}`,
  ]) assert.equal(youtubeVideoId(link), VIDEO, link)
  for (const link of [
    'https://www.youtube.com/playlist?list=PL123',
    'https://www.youtube.com/@channel',
    `https://www.youtube.com.evil.example/watch?v=${VIDEO}`,
    `https://evil.example/?u=https%3A%2F%2Fyoutu.be%2F${VIDEO}`,
    'https://www.youtube.com/watch?v=short',
    `https://www.youtube.com/watch?v=${VIDEO};rm`,
    `ftp://youtu.be/${VIDEO}`,
    VIDEO,
  ]) assert.equal(youtubeVideoId(link), null, link)
})

test('volume steps are 3 dB from unity at 10', () => {
  assert.equal(musicGain(10), 1)
  assert.ok(Math.abs(20 * Math.log10(musicGain(9)) + 3) < 1e-9)
  assert.ok(Math.abs(20 * Math.log10(musicGain(1)) + 27) < 1e-9)
  for (let level = 2; level <= 10; level++) assert.ok(musicGain(level) > musicGain(level - 1))
})

test('per-server volume survives a restart through an atomic private file', async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-volume-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  const path = join(directory, 'music-volume.json')
  const first = createMusicVolumes(path)
  await first.load()
  assert.equal(first.get('a'), MUSIC_VOLUME_DEFAULT)
  await first.set('a', 3)
  await first.set('b', 10)
  await first.set('a', 8)
  assert.equal(first.get('a'), 8)
  assert.equal((await stat(path)).mode & 0o777, 0o600)
  assert.deepEqual(await readdir(directory), ['music-volume.json'])
  const second = createMusicVolumes(path)
  await second.load()
  assert.equal(second.get('a'), 8)
  assert.equal(second.get('b'), 10)
  assert.equal(second.get('c'), MUSIC_VOLUME_DEFAULT)
  assert.throws(() => second.set('a', 11), /1 to 10/)
  assert.throws(() => second.set('a', 2.5), /1 to 10/)

  await writeFile(path, '{"version":2}')
  await assert.rejects(createMusicVolumes(path).load(), /unsupported format/)
  await writeFile(path, JSON.stringify({ version: 1, servers: { a: 4, b: 99, c: 'x' } }))
  const filtered = createMusicVolumes(path)
  await filtered.load()
  assert.equal(filtered.get('a'), 4)
  assert.equal(filtered.get('b'), MUSIC_VOLUME_DEFAULT)
})

test('a failed volume write is reported and does not block later writes', async () => {
  let fail = true
  const written = []
  const io = {
    readFile: async () => { throw Object.assign(new Error('missing'), { code: 'ENOENT' }) },
    rename: async () => {},
    open: async (path) => ({
      writeFile: async (body) => { if (fail) throw new Error('disk full'); written.push([path, body]) },
      sync: async () => {}, close: async () => {},
    }),
  }
  const volumes = createMusicVolumes('/state/music-volume.json', { io })
  await volumes.load()
  await assert.rejects(volumes.set('a', 2), /disk full/)
  assert.equal(volumes.get('a'), 2)
  fail = false
  await volumes.set('a', 7)
  assert.deepEqual(JSON.parse(written[0][1]), { version: 1, servers: { a: 7 } })
})

test('yt-dlp failures read as one short sentence', () => {
  assert.equal(downloadFailureText(`WARNING: x\nERROR: [youtube] ${VIDEO}: Video unavailable\n`), 'Video unavailable')
  assert.equal(downloadFailureText('ERROR: Sign in to confirm your age'), 'Sign in to confirm your age')
  assert.equal(downloadFailureText(''), 'yt-dlp failed')
})

function fakeChild({ onKill } = {}) {
  const child = new EventEmitter()
  child.stdout = new PassThrough()
  child.stderr = new PassThrough()
  child.exitCode = null
  child.signalCode = null
  child.signals = []
  child.finish = (code, signal = null) => {
    child.exitCode = code
    child.signalCode = signal
    child.stdout.end()
    child.stderr.end()
    queueMicrotask(() => child.emit('close', code, signal))
  }
  child.kill = (signal) => { child.signals.push(signal); onKill?.(child, signal) }
  return child
}

test('the downloader asks yt-dlp for one bounded audio file of the canonical video', async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-download-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  let invocation
  const download = createYtDlpDownloader({ directory, executable: '/opt/yt-dlp', jsRuntime: '/node',
    spawnChild(executable, args, options) {
      invocation = { executable, args, options }
      const child = fakeChild()
      const output = args[args.indexOf('--output') + 1].replace('%(ext)s', 'webm')
      void writeFile(output, 'audio').then(() => {
        child.stdout.write(`${JSON.stringify({ title: '  A song  ', filepath: output })}\n`)
        child.finish(0)
      })
      return child
    } })
  const file = await download(VIDEO)
  assert.equal(file.title, 'A song')
  assert.equal(await readFile(file.path, 'utf8'), 'audio')
  assert.equal(invocation.executable, '/opt/yt-dlp')
  assert.deepEqual(invocation.options, { stdio: ['ignore', 'pipe', 'pipe'], detached: false })
  const { args } = invocation
  for (const flag of ['--ignore-config', '--no-playlist', '--no-cache-dir', '--no-simulate'])
    assert.ok(args.includes(flag), flag)
  assert.equal(args[args.indexOf('--js-runtimes') + 1], 'node:/node')
  assert.equal(args[args.indexOf('--match-filters') + 1], `!is_live & duration <= ${MUSIC_MAX_SECONDS}`)
  assert.equal(args[args.indexOf('--max-filesize') + 1], String(MUSIC_MAX_BYTES))
  assert.deepEqual(args.slice(-2), ['--', `https://www.youtube.com/watch?v=${VIDEO}`])
  await assert.rejects(download('bad id; rm'), /not a YouTube video/)
})

test('a refused, failed or aborted download leaves no file behind', async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-download-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  const stray = join(directory, 'keep.webm')
  await writeFile(stray, 'other')
  const scripted = (behavior) => createYtDlpDownloader({ directory, spawnChild(executable, args) {
    const child = fakeChild({ onKill: (self, signal) => { if (signal === 'SIGTERM') self.finish(null, 'SIGTERM') } })
    const output = args[args.indexOf('--output') + 1].replace('%(ext)s', 'webm.part')
    void writeFile(output, 'partial').then(() => behavior(child, output))
    return child
  } })
  // Filtered out (live or too long): yt-dlp exits 0 having printed nothing.
  await assert.rejects(scripted(child => child.finish(0))(VIDEO), /live, longer than 2 hours/)
  await assert.rejects(scripted(child => {
    child.stderr.write(`ERROR: [youtube] ${VIDEO}: Private video\n`); child.finish(1)
  })(VIDEO), /^Error: Private video$/)
  await assert.rejects(scripted((child, output) => {
    child.stdout.write(`${JSON.stringify({ title: 't', filepath: join(directory, '..', 'escape.webm') })}\n`)
    child.finish(0)
  })(VIDEO), /unexpected output file/)
  const controller = new AbortController()
  const aborted = scripted(() => controller.abort(new Error('skipped')))(VIDEO, controller.signal)
  await assert.rejects(aborted, /skipped/)
  assert.deepEqual(await readdir(directory), ['keep.webm'])
})

test('a download that outlives its deadline is terminated and joined', async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-download-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  let child
  const download = createYtDlpDownloader({ directory, timeoutMs: 20, spawnChild() {
    child = fakeChild({ onKill: (self, signal) => self.finish(null, signal) })
    return child
  } })
  await assert.rejects(download(VIDEO), /took too long/)
  assert.deepEqual(child.signals, ['SIGTERM'])
})

const hasFfmpeg = spawnSync('ffmpeg', ['-version']).status === 0

async function sineFile(directory, seconds) {
  const path = join(directory, 'tone.wav')
  await new Promise((resolve, reject) => {
    const child = spawn('ffmpeg', ['-nostdin', '-loglevel', 'error', '-f', 'lavfi', '-i',
      `sine=frequency=440:sample_rate=48000:duration=${seconds}`, '-ac', '1', path])
    child.once('error', reject)
    child.once('close', code => code === 0 ? resolve() : reject(new Error(`ffmpeg ${code}`)))
  })
  return path
}

async function drain(resource) {
  const chunks = []
  for await (const chunk of resource.pcm) chunks.push(chunk)
  return chunks
}

test('the decoder applies the current gain to every chunk and seeks on resume', { skip: !hasFfmpeg }, async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-decode-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  const path = await sineFile(directory, 1)
  const peak = chunks => Math.max(...chunks.map(chunk => Math.max(...chunk.map(Math.abs))))
  const full = createMusicDecoder(path, 0, () => 1)
  const unity = await drain(full.resource)
  await full.settled()
  assert.equal(full.ended(), true)
  assert.ok(unity.every(chunk => chunk.length <= 4_800 && chunk.byteOffset === 0))
  const total = unity.reduce((sum, chunk) => sum + chunk.length, 0)
  assert.ok(Math.abs(total - 48_000) <= 960, String(total))
  assert.ok(Math.abs(full.positionSeconds() - 1) < 0.03)

  const quiet = createMusicDecoder(path, 0, () => 0.25)
  const scaled = await drain(quiet.resource)
  assert.ok(Math.abs(peak(scaled) - peak(unity) * 0.25) <= 1)

  const resumed = createMusicDecoder(path, 0.5, () => 1)
  const rest = await drain(resumed.resource)
  const restTotal = rest.reduce((sum, chunk) => sum + chunk.length, 0)
  assert.ok(Math.abs(restTotal - 24_000) <= 960, String(restTotal))
  assert.ok(Math.abs(resumed.positionSeconds() - 1) < 0.03)
})

test('a stopped or failing decode is not mistaken for the end of the track', { skip: !hasFfmpeg }, async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-decode-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  const path = await sineFile(directory, 30)
  const decoder = createMusicDecoder(path, 0, () => 1)
  const iterator = decoder.resource.pcm[Symbol.asyncIterator]()
  // The player consumed the first chunk and received a second before it stopped: only the first
  // was heard.
  const first = await iterator.next()
  await iterator.next()
  await iterator.return()
  decoder.resource.close()
  await decoder.settled()
  assert.equal(decoder.ended(), false)
  assert.equal(decoder.positionSeconds(), first.value.length / 48_000)

  await writeFile(join(directory, 'broken.webm'), 'not media')
  const broken = createMusicDecoder(join(directory, 'broken.webm'), 0, () => 1)
  await assert.rejects(drain(broken.resource), /ffmpeg failed/)
  assert.equal(broken.ended(), false)
})

test('the music directory is emptied and private at start', async (t) => {
  const root = await mkdtemp(join(tmpdir(), 'harness-music-root-'))
  t.after(() => rm(root, { recursive: true, force: true }))
  const directory = join(root, 'music')
  await prepareMusicDirectory(directory)
  await writeFile(join(directory, 'left-over.webm'), 'x')
  await prepareMusicDirectory(directory)
  assert.deepEqual(await readdir(directory), [])
  assert.equal((await stat(directory)).mode & 0o777, 0o700)
})

// A scripted VoicePlayer: play() runs until finish() (natural end) or stop().
function scriptedPlayer() {
  const player = { plays: [], active: null }
  player.play = (resource) => {
    if (player.active) return Promise.reject(new Error('already playing'))
    return new Promise((resolve, reject) => {
      player.active = { resource, resolve: () => { player.active = null; resource.close(); resolve() },
        reject: (reason) => { player.active = null; resource.close(); reject(reason) } }
      player.plays.push(resource)
    })
  }
  player.stop = () => player.active?.resolve()
  return player
}

function harness({ mediaWaitMs = 200, resumeGraceMs = 30 } = {}) {
  const player = scriptedPlayer()
  const state = { serverId: 's1', ready: true, queuedMs: 0 }
  const replies = []
  const removed = []
  const downloads = new Map()
  const decoders = []
  const errors = []
  const music = createMusicPlayer({
    media: () => state.ready ? { serverId: state.serverId, player, current: () => true,
      takeQueuedMs: () => { const queued = state.queuedMs; state.queuedMs = 0; return queued } } : null,
    download(videoId, signal) {
      let entry
      const promise = new Promise((resolve, reject) => { entry = { resolve, reject } })
      signal.addEventListener('abort', () => entry.reject(signal.reason ?? new Error('aborted')), { once: true })
      downloads.set(videoId, { ...entry, signal, finish: (title = videoId) => entry.resolve({ path: `/m/${videoId}.webm`, title }) })
      return promise
    },
    decode(path, offset, gain) {
      const decoder = { path, offset, gain, ended: false, position: offset, closes: 0, settled: async () => {} }
      decoder.resource = { pcm: (async function* () {})(), close() { decoder.closes++ } }
      decoders.push(decoder)
      return { resource: decoder.resource, ended: () => decoder.ended, positionSeconds: () => decoder.position,
        settled: decoder.settled }
    },
    volume: () => 10,
    removeFile: (path) => { removed.push(path) },
    onError: (reason) => errors.push(reason),
    mediaWaitMs, resumeGraceMs, pollMs: 5,
  })
  const enqueue = (videoId, serverId = 's1') => music.enqueue({ serverId, videoId,
    reply: (text) => { replies.push([videoId, text]) } })
  const finishTrack = () => { decoders.at(-1).ended = true; player.active.resolve() }
  return { music, player, state, replies, removed, downloads, decoders, errors, enqueue, finishTrack }
}

const until = async (condition, label = 'condition') => {
  for (let attempt = 0; attempt < 400; attempt++) {
    if (condition()) return
    await new Promise(resolve => setTimeout(resolve, 5))
  }
  throw new Error(`Timed out waiting for ${label}`)
}

test('tracks play in order, one download at a time, and each file is removed after it plays', async () => {
  const h = harness()
  assert.equal(h.enqueue('aaaaaaaaaaa'), 0)
  assert.equal(h.enqueue('bbbbbbbbbbb'), 1)
  assert.equal(h.enqueue('ccccccccccc'), 2)
  assert.deepEqual([...h.downloads.keys()], ['aaaaaaaaaaa'])
  h.downloads.get('aaaaaaaaaaa').finish('First')
  await until(() => h.player.active, 'first play')
  assert.deepEqual(h.replies, [['aaaaaaaaaaa', 'Now playing: First']])
  // The next track downloads while this one plays; the one after waits its turn.
  await until(() => h.downloads.has('bbbbbbbbbbb'), 'prefetch')
  assert.equal(h.downloads.has('ccccccccccc'), false)
  h.downloads.get('bbbbbbbbbbb').finish('Second')
  h.finishTrack()
  await until(() => h.decoders.length === 2 && h.player.active, 'second play')
  assert.deepEqual(h.removed, ['/m/aaaaaaaaaaa.webm'])
  assert.equal(h.decoders[1].path, '/m/bbbbbbbbbbb.webm')
  assert.equal(h.decoders[1].offset, 0)
  await until(() => h.downloads.has('ccccccccccc'), 'third download')
  await h.music.close()
  assert.ok(h.removed.includes('/m/bbbbbbbbbbb.webm'))
  assert.deepEqual(h.errors, [])
})

test('a held player pauses the track and it resumes where the listener heard it', async () => {
  const h = harness()
  h.enqueue('aaaaaaaaaaa')
  h.downloads.get('aaaaaaaaaaa').finish('Song')
  await until(() => h.player.active, 'play')
  h.decoders[0].position = 42
  h.state.queuedMs = 800
  await h.music.hold()
  assert.equal(h.player.active, null)
  // While held, the player is the reply's.
  const reply = h.player.play({ pcm: [], close() {} })
  assert.ok(h.player.active)
  h.player.active.resolve()
  await reply
  h.music.release()
  await until(() => h.decoders.length === 2 && h.player.active, 'resume')
  assert.ok(Math.abs(h.decoders[1].offset - 41.2) < 1e-9)
  assert.deepEqual(h.removed, [])
  // Resuming does not announce the track again.
  assert.deepEqual(h.replies, [['aaaaaaaaaaa', 'Now playing: Song']])
  await h.music.close()
})

test('music stays paused between the chunks of one reply', async () => {
  const h = harness({ resumeGraceMs: 150 })
  h.enqueue('aaaaaaaaaaa')
  h.downloads.get('aaaaaaaaaaa').finish()
  await until(() => h.player.active, 'play')
  await h.music.hold()
  h.music.release()
  await new Promise(resolve => setTimeout(resolve, 40))
  assert.equal(h.player.active, null)
  await h.music.hold()
  await new Promise(resolve => setTimeout(resolve, 200))
  assert.equal(h.player.active, null)
  h.music.release()
  await until(() => h.player.active, 'resume after grace')
  await h.music.close()
})

test('skip moves to the next track and stop clears everything', async () => {
  const h = harness()
  assert.equal(h.music.skip('s1'), false)
  assert.equal(h.music.stop('s1'), false)
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.enqueue('ccccccccccc')
  h.downloads.get('aaaaaaaaaaa').finish()
  await until(() => h.player.active, 'play')
  h.state.queuedMs = 500
  assert.equal(h.music.skip('other-server'), false)
  assert.equal(h.music.skip('s1'), true)
  await until(() => h.removed.includes('/m/aaaaaaaaaaa.webm'), 'skipped file removed')
  // The skipped track's queued audio was dropped.
  assert.equal(h.state.queuedMs, 0)
  await until(() => h.downloads.has('bbbbbbbbbbb'), 'next download')
  h.downloads.get('bbbbbbbbbbb').finish()
  await until(() => h.player.active && h.decoders.length === 2, 'next play')
  assert.equal(h.music.stop('s1'), true)
  await until(() => h.player.active === null, 'stopped')
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.equal(h.decoders.length, 2)
  // The prefetched third track's download was abandoned too.
  assert.equal(h.downloads.get('ccccccccccc').signal.aborted, true)
  assert.equal(h.music.skip('s1'), false)
  await h.music.close()
  assert.ok(h.removed.includes('/m/bbbbbbbbbbb.webm'))
})

test('a failed download is reported and the queue moves on', async () => {
  const h = harness()
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.downloads.get('aaaaaaaaaaa').reject(new Error('Private video'))
  await until(() => h.downloads.has('bbbbbbbbbbb'), 'next download')
  assert.deepEqual(h.replies[0], ['aaaaaaaaaaa', "Couldn't play https://www.youtube.com/watch?v=aaaaaaaaaaa: Private video"])
  h.downloads.get('bbbbbbbbbbb').finish('Next')
  await until(() => h.player.active, 'next play')
  await h.music.close()
})

test('a session change pauses the track; leaving the server for good ends the queue', async () => {
  const h = harness({ mediaWaitMs: 60 })
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.downloads.get('aaaaaaaaaaa').finish()
  await until(() => h.player.active, 'play')
  h.decoders[0].position = 10
  // A media detach stops the player without a hold; the track waits for media to return.
  h.state.ready = false
  h.player.stop()
  await new Promise(resolve => setTimeout(resolve, 20))
  h.state.ready = true
  await until(() => h.decoders.length === 2 && h.player.active, 'resume after reattach')
  assert.equal(h.decoders[1].offset, 10)
  // Now the bot is in another server's channel: after the wait the queue ends with a notice.
  h.state.ready = false
  h.player.stop()
  await until(() => h.replies.some(([, text]) => text.startsWith('Music stopped')), 'notice')
  assert.equal(h.music.skip('s1'), false)
  await h.music.close()
})

test('a new server replaces the old queue; the queue is bounded', async () => {
  const h = harness()
  h.enqueue('aaaaaaaaaaa', 's0')
  h.enqueue('bbbbbbbbbbb', 's0')
  assert.equal(h.enqueue('ccccccccccc'), 0)
  assert.equal(h.downloads.get('aaaaaaaaaaa').signal.aborted, true)
  for (let index = 1; index < MUSIC_QUEUE_MAX; index++) h.enqueue(`q${String(index).padStart(10, '0')}`)
  assert.throws(() => h.enqueue('zzzzzzzzzzz'), /queue is full/)
  await h.music.close()
  assert.throws(() => h.enqueue('yyyyyyyyyyy'), /shutting down/)
})

test('a refused play still closes its decoder and drops the track with a notice', async () => {
  const h = harness()
  h.player.play = () => Promise.reject(new Error('already playing'))
  h.enqueue('aaaaaaaaaaa')
  h.downloads.get('aaaaaaaaaaa').finish('Song')
  await until(() => h.replies.some(([, text]) => text === 'Stopped playing Song: already playing'), 'notice')
  assert.ok(h.decoders[0].closes >= 1)
  assert.ok(h.removed.includes('/m/aaaaaaaaaaa.webm'))
  await h.music.close()
})

test('an unexpected loop failure is reported once and ends the queue instead of retrying it', async () => {
  let calls = 0
  const errors = []
  const removed = []
  const music = createMusicPlayer({
    media() { calls++; throw new Error('media lookup broke') },
    download: async videoId => ({ path: `/m/${videoId}.webm`, title: videoId }),
    decode() { throw new Error('unreachable') },
    volume: () => 10,
    removeFile: path => { removed.push(path) },
    onError: reason => errors.push(reason),
    pollMs: 5,
  })
  music.enqueue({ serverId: 's1', videoId: 'aaaaaaaaaaa', reply() {} })
  music.enqueue({ serverId: 's1', videoId: 'bbbbbbbbbbb', reply() {} })
  await until(() => errors.length > 0, 'failure')
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.equal(calls, 1)
  assert.deepEqual(errors.map(reason => reason.message), ['media lookup broke'])
  assert.equal(music.skip('s1'), false)
  await music.close()
  assert.ok(removed.includes('/m/aaaaaaaaaaa.webm'))
})

const CHUNK = 4_800
async function* constant(value, chunks, size = CHUNK) {
  for (let index = 0; index < chunks; index++) yield new Int16Array(size).fill(value)
}
const speechResource = (value, samples, size = 960) => ({ sampleRate: 48_000, channels: 1,
  pcm: (async function* () {
    for (let sent = 0; sent < samples; sent += size) yield new Int16Array(Math.min(size, samples - sent)).fill(value)
  })() })
const settle = () => new Promise(resolve => setImmediate(resolve))

test('a mix without replies is the music unchanged', async () => {
  const mix = createVoiceMix(constant(1000, 3))
  const out = []
  for await (const chunk of mix.pcm) out.push(chunk)
  assert.equal(out.length, 3)
  assert.ok(out.every(chunk => chunk.length === CHUNK && chunk.every(sample => sample === 1000)))
  assert.equal(mix.accepting, false)
  assert.equal(mix.add(speechResource(1, 10)), null)
})

test('a reply is mixed over ducked music, and the music comes back after it', async () => {
  const mix = createVoiceMix(constant(10_000, 200))
  const pull = mix.pcm[Symbol.asyncIterator]()
  assert.equal((await pull.next()).value[0], 10_000)
  let started = 0
  const finished = mix.add(speechResource(3000, 9_600), () => { started++ })
  assert.equal(mix.add({ ...speechResource(1, 1), sampleRate: 16_000 }), null)
  await settle()
  const samples = []
  let done = false
  void finished.then(() => { done = true })
  for (let index = 0; index < 60; index++) {
    samples.push(...(await pull.next()).value)
    await settle()
  }
  const floor = Math.round(10_000 * 10 ** (-12 / 20))
  // The duck reaches its floor (150 ms) before any of the voice is heard.
  // The ramp only falls; the voice's onset is the first rise.
  const firstVoice = samples.findIndex((sample, index) => index > 0 && sample > samples[index - 1])
  assert.ok(firstVoice >= 0.15 * 48_000 - 2 && firstVoice <= 0.15 * 48_000 + 2, String(firstVoice))
  const ramp = samples.slice(0, firstVoice)
  assert.ok(ramp.every((sample, index) => sample <= 10_000 && sample >= floor && (index === 0 || sample <= ramp[index - 1])))
  assert.equal(ramp.at(-1), floor)
  assert.equal(samples[firstVoice], floor + 3000)
  assert.equal(samples[firstVoice + 9_599], floor + 3000)
  assert.equal(samples[firstVoice + 9_600], floor)
  assert.equal(started, 1)
  assert.equal(done, true)
  // Held 1.5 s after the voice, then 400 ms back to full level.
  const lastVoice = firstVoice + 9_599
  assert.equal(samples[lastVoice + 1.5 * 48_000 - 10], floor)
  assert.equal(samples[lastVoice + 1.5 * 48_000 + 0.4 * 48_000 + 10], 10_000)
  await pull.return()
})

test('a reply finishes over silence when its music ends or is skipped under it', async () => {
  for (const ending of ['natural', 'abandoned']) {
    const music = constant(500, ending === 'natural' ? 2 : 1_000)
    const mix = createVoiceMix(music)
    const pull = mix.pcm[Symbol.asyncIterator]()
    await pull.next()
    const finished = mix.add(speechResource(2000, 48_000))
    await settle()
    if (ending === 'abandoned') { assert.equal(mix.speaking, true); mix.endMusic() }
    const out = []
    for (;;) {
      const next = await pull.next()
      if (next.done) break
      out.push(next.value)
      await settle()
    }
    await finished
    const flat = out.flatMap(chunk => [...chunk])
    assert.equal(flat.filter(sample => sample === 2000).length, 48_000, ending)
    assert.ok(flat.slice(-100).every(sample => sample === 2000 || sample === 0), ending)
    assert.equal(mix.accepting, false)
  }
})

test('mixed audio is clamped, and a stopped mix fails the reply in it', async () => {
  const mix = createVoiceMix(constant(32_000, 100))
  const pull = mix.pcm[Symbol.asyncIterator]()
  await pull.next()
  const finished = mix.add(speechResource(30_000, 48_000))
  await settle()
  const out = []
  for (let index = 0; index < 5; index++) { out.push(...(await pull.next()).value); await settle() }
  assert.ok(out.includes(32_767))
  assert.ok(out.every(sample => sample <= 32_767))
  await pull.return()
  await assert.rejects(finished, /interrupted/)
  assert.equal(mix.add(speechResource(1, 1)), null)
})

test('an undecodable reply fails without stopping the music', async () => {
  const mix = createVoiceMix(constant(100, 50))
  const pull = mix.pcm[Symbol.asyncIterator]()
  await pull.next()
  const finished = mix.add({ sampleRate: 48_000, channels: 1,
    pcm: (async function* () { yield new Int16Array(10).fill(5); throw new Error('ffmpeg failed') })() })
  await settle()
  await assert.rejects(finished, /ffmpeg failed/)
  for (let index = 0; index < 3; index++) assert.equal((await pull.next()).done, false)
  assert.equal(mix.speaking, false)
  await pull.return()
})

// A player that really pulls its resource, one chunk per tick, like VoicePlayer.
function pullingPlayer() {
  const player = { captured: [], playing: false, stopped: false }
  player.play = async (resource) => {
    if (player.playing) throw new Error('already playing')
    player.playing = true
    player.stopped = false
    try {
      for await (const chunk of resource.pcm) {
        if (player.stopped) break
        player.captured.push(chunk)
        await new Promise(resolve => setTimeout(resolve, 1))
      }
    } finally { player.playing = false; resource.close?.() }
  }
  player.stop = () => { player.stopped = true }
  return player
}

test('a reply during a track is mixed in, and skip under it keeps the reply and its queued audio', async () => {
  const player = pullingPlayer()
  let takes = 0
  const music = createMusicPlayer({
    media: () => ({ serverId: 's1', player, current: () => true, takeQueuedMs: () => { takes++; return 0 } }),
    download: async (videoId) => ({ path: `/m/${videoId}.webm`, title: videoId }),
    decode: (path, offset) => {
      let ended = false
      return { resource: { pcm: (async function* () { yield* constant(700, 100_000) ; ended = true })(), close() {} },
        ended: () => ended, positionSeconds: () => offset, settled: async () => {} }
    },
    volume: () => 10, removeFile: () => {}, resumeGraceMs: 0, pollMs: 5,
  })
  assert.equal(music.mixing(), false)
  assert.equal(music.speak(speechResource(1, 1)), null)
  music.enqueue({ serverId: 's1', videoId: 'aaaaaaaaaaa', reply: () => {} })
  await until(() => music.mixing(), 'mixing')
  const finished = music.speak(speechResource(4000, 24_000), { onStart() {} })
  assert.ok(finished)
  await until(() => player.captured.some(chunk => chunk.includes(Math.round(700 * 10 ** (-12 / 20)) + 4000)), 'voice')
  assert.equal(music.skip('s1'), true)
  await finished
  const voiced = player.captured.reduce((sum, chunk) => sum + chunk.filter(sample => sample >= 4000).length, 0)
  assert.equal(voiced, 24_000)
  await until(() => !player.playing, 'mix ended')
  // The native queue's tail was the reply: it was not dropped.
  assert.equal(takes, 0)
  await music.close()
})

test('a mix the player never ran fails the reply in it instead of leaving it waiting', async () => {
  const mix = createVoiceMix(constant(100, 10))
  const finished = mix.add(speechResource(1000, 4_800))
  mix.close()
  await assert.rejects(finished, /interrupted/)
  assert.equal(mix.accepting, false)
  assert.equal(mix.add(speechResource(1, 1)), null)
})

test('a track that fails under a reply lets the reply finish, then reports the failure', async () => {
  const mix = createVoiceMix((async function* () { yield new Int16Array(CHUNK).fill(100); throw new Error('ffmpeg failed (9)') })())
  const pull = mix.pcm[Symbol.asyncIterator]()
  await pull.next()
  const finished = mix.add(speechResource(2000, 9_600))
  await settle()
  let voiced = 0
  await assert.rejects((async () => {
    for (;;) {
      const next = await pull.next()
      if (next.done) return
      voiced += next.value.filter(sample => sample === 2000).length
      await settle()
    }
  })(), /ffmpeg failed/)
  await finished
  assert.equal(voiced, 9_600)
})

test('after an outside stop, a reply is not mixed into the ending track', async () => {
  const player = pullingPlayer()
  const music = createMusicPlayer({
    media: () => ({ serverId: 's1', player, current: () => true, takeQueuedMs: () => 0 }),
    download: async (videoId) => ({ path: `/m/${videoId}.webm`, title: videoId }),
    decode: (path, offset) => ({ resource: { pcm: constant(700, 100_000), close() {} },
      ended: () => false, positionSeconds: () => offset, settled: async () => {} }),
    volume: () => 10, removeFile: () => {}, resumeGraceMs: 0, pollMs: 5,
  })
  music.enqueue({ serverId: 's1', videoId: 'aaaaaaaaaaa', reply: () => {} })
  await until(() => music.mixing(), 'mixing')
  music.interrupted()
  player.stop()
  assert.equal(music.mixing(), false)
  assert.equal(music.speak(speechResource(1, 10)), null)
  await music.hold()
  assert.equal(player.playing, false)
  music.release()
  await music.close()
})
