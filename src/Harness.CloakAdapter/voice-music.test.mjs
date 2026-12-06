import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn, spawnSync } from 'node:child_process'
import { EventEmitter, once } from 'node:events'
import { mkdtemp, readFile, readdir, rm, stat, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { PassThrough } from 'node:stream'
import { fileURLToPath } from 'node:url'
import {
  MUSIC_MAX_BYTES, MUSIC_MAX_SECONDS, MUSIC_PLAYED_KEPT, MUSIC_QUEUE_MAX, MUSIC_VOLUME_DEFAULT,
  createMusicDecoder, createMusicPlayer, createMusicVolumes, createOEmbedDescriber, createVoiceMix, createYtDlpDownloader, createYtDlpSearch, firstPlayable,
  formatMusicTime, formatNowPlaying, formatQueue,
  createYtDlpPlaylistReader, downloadFailureText, musicGain, musicWatchUrl, parseMusicCommand, playLinkVideo, prepareMusicDirectory, youtubeLink,
} from './voice-music.mjs'
import { fetchAudioSource } from './audio-source.mjs'
import { referenceVoiceMix } from './test-fixtures/voice-mix-reference.mjs'
import { MUSIC_HELP, runMusicCommand } from './bridge.mjs'

const BOT = '0123456789abcdef0123456789abcdef'
const BOT_DASHED = '01234567-89ab-cdef-0123-456789abcdef'
const OTHER = 'fedcba9876543210fedcba9876543210'
const VIDEO = 'dQw4w9WgXcQ'

test('music commands need a leading mention of this bot', () => {
  assert.deepEqual(parseMusicCommand(`&lt;@${BOT}&gt; /skip`, BOT), { name: 'skip' })
  assert.deepEqual(parseMusicCommand(`  <@${BOT_DASHED}>   /CLEAR  `, BOT), { name: 'clear' })
  // /stop is only a hint now (the bridge answers it); it no longer clears anything.
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /stop`, BOT), { name: 'stop' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play https://youtu.be/${VIDEO}`, BOT_DASHED),
    { name: 'play', videoId: VIDEO, playlistId: null })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play`, BOT), { name: 'play', videoId: null, playlistId: null })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /play https://example.com/watch?v=${VIDEO}`, BOT),
    { name: 'play', videoId: null, playlistId: null })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /PLAYLIST https://www.youtube.com/watch?v=${VIDEO}&list=PLabc_123`, BOT),
    { name: 'playlist', videoId: VIDEO, playlistId: 'PLabc_123' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /playlist`, BOT), { name: 'playlist', videoId: null, playlistId: null })
  assert.equal(parseMusicCommand(`<@${BOT}> /playlists x`, BOT), null)
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /pause`, BOT), { name: 'pause' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /Resume`, BOT), { name: 'resume' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /queue`, BOT), { name: 'queue' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /nowplaying`, BOT), { name: 'nowplaying' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /shuffle`, BOT), { name: 'shuffle' })
  assert.deepEqual(parseMusicCommand(`<@${BOT}> /remove 12`, BOT), { name: 'remove', number: 12 })
  for (const bad of ['', '0', '-2', 'two', '3 4', '12345'])
    assert.deepEqual(parseMusicCommand(`<@${BOT}> /remove ${bad}`, BOT), { name: 'remove', number: null }, bad)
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

test('YouTube and YouTube Music links resolve to their video and playlist ids only', () => {
  const both = (videoId, playlistId) => ({ videoId, playlistId })
  for (const [link, expected] of [
    [`https://www.youtube.com/watch?v=${VIDEO}`, both(VIDEO, null)],
    [`https://youtube.com/watch?v=${VIDEO}&list=PL123&t=42`, both(VIDEO, 'PL123')],
    [`https://music.youtube.com/watch?v=${VIDEO}&si=abc`, both(VIDEO, null)],
    [`https://music.youtube.com/watch?v=${VIDEO}&list=RDAMVM${VIDEO}`, both(VIDEO, `RDAMVM${VIDEO}`)],
    [`https://m.youtube.com/watch?feature=share&v=${VIDEO}`, both(VIDEO, null)],
    [`https://youtu.be/${VIDEO}?si=xyz`, both(VIDEO, null)],
    [`https://youtu.be/${VIDEO}?list=PLx`, both(VIDEO, 'PLx')],
    [`https://www.youtube.com/shorts/${VIDEO}`, both(VIDEO, null)],
    [`https://www.youtube.com/live/${VIDEO}`, both(VIDEO, null)],
    [`<https://www.youtube.com/watch?v=${VIDEO}>`, both(VIDEO, null)],
    [`https://www.youtube.com/watch?v=${VIDEO}&amp;list=PL1&amp;index=4`, both(VIDEO, 'PL1')],
    [`check this out https://youtu.be/${VIDEO}`, both(VIDEO, null)],
    ['https://www.youtube.com/playlist?list=PL123', both(null, 'PL123')],
    ['https://music.youtube.com/playlist?list=OLAK5uy_kXyZ', both(null, 'OLAK5uy_kXyZ')],
    [`https://www.youtube.com/watch?v=short&list=PL9`, both(null, 'PL9')],
    [`https://www.youtube.com/playlist?list=PL1;rm`, null],
  ]) assert.deepEqual(youtubeLink(link), expected, link)
  for (const link of [
    'https://www.youtube.com/@channel',
    'https://www.youtube.com/@channel?list=PL1',
    `https://www.youtube.com.evil.example/watch?v=${VIDEO}`,
    `https://evil.example/playlist?list=PL1`,
    `https://evil.example/?u=https%3A%2F%2Fyoutu.be%2F${VIDEO}`,
    'https://www.youtube.com/watch?v=short',
    `https://www.youtube.com/watch?v=${VIDEO};rm`,
    `ftp://youtu.be/${VIDEO}`,
    VIDEO,
  ]) assert.equal(youtubeLink(link), null, link)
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

function harness({ mediaWaitMs = 200, resumeGraceMs = 30, replyContinuesMs = 300 } = {}) {
  const player = scriptedPlayer()
  const state = { serverId: 's1', ready: true, queuedMs: 0 }
  const replies = []
  const removed = []
  const downloads = new Map()
  const decoders = []
  const errors = []
  const music = createMusicPlayer({
    media: () => state.ready ? { serverId: state.serverId, channelId: state.channelId ?? 'room1', player, current: () => true,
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
    mediaWaitMs, resumeGraceMs, replyContinuesMs, pollMs: 5,
  })
  const enqueue = (videoId, serverId = 's1') => music.enqueue({ serverId, tracks: [{ videoId }],
    reply: (text) => { replies.push([videoId, text]) } }).place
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

test('a held track waits longer for the next piece of a reply that continues', async () => {
  const h = harness({ resumeGraceMs: 30, replyContinuesMs: 300 })
  h.enqueue('aaaaaaaaaaa')
  h.downloads.get('aaaaaaaaaaa').finish()
  await until(() => h.player.active, 'play')
  await h.music.hold()
  const released = performance.now()
  h.music.release(true)
  // Past the ordinary grace the track is still paused: the reply's next piece may come.
  await new Promise(resolve => setTimeout(resolve, 120))
  assert.equal(h.player.active, null)
  await until(() => h.player.active, 'resume after the longer wait')
  assert.ok(performance.now() - released >= 290, String(performance.now() - released))
  // The reply's last piece releases with the ordinary grace.
  await h.music.hold()
  const last = performance.now()
  h.music.release()
  await until(() => h.player.active, 'resume after grace')
  assert.ok(performance.now() - last < 250, String(performance.now() - last))
  await h.music.close()
})

test('skip moves to the next track and stop clears everything', async () => {
  const h = harness()
  assert.equal(h.music.skip('s1'), false)
  assert.equal(h.music.clear('s1'), false)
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
  assert.equal(h.music.clear('s1'), true)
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
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply() {} })
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'bbbbbbbbbbb' }], reply() {} })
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

test('music stays ducked between the pieces of a reply that continues', async () => {
  const floor = Math.round(10_000 * 10 ** (-12 / 20))
  const mix = createVoiceMix(constant(10_000, 400))
  const pull = mix.pcm[Symbol.asyncIterator]()
  await pull.next()
  const read = async chunks => {
    const samples = []
    for (let index = 0; index < chunks; index++) { samples.push(...(await pull.next()).value); await settle() }
    return samples
  }
  // The first piece plays and says more may follow; 3 s pass before the next piece (twice the ordinary hold).
  const first = mix.add(speechResource(3000, 9_600))
  await settle()
  let samples = await read(5)
  await first
  mix.expectMore()
  samples = await read(30)
  assert.ok(samples.every(sample => sample === floor), 'ducked through the 3 s between two pieces')
  // The last piece: the music is already down, so it starts at once, and the ordinary 1.5 s hold follows it.
  const last = mix.add(speechResource(3000, 9_600))
  await settle()
  samples = await read(25)
  await last
  assert.equal(samples[0], floor + 3000)
  assert.equal(samples[9_599], floor + 3000)
  assert.equal(samples[9_599 + 1.5 * 48_000 - 10], floor)
  assert.equal(samples[9_599 + 1.5 * 48_000 + 0.4 * 48_000 + 10], 10_000)
  // Without a further piece the longer hold ends too: 6 s after the voice the music is back.
  const again = mix.add(speechResource(3000, 9_600))
  await settle()
  samples = await read(5)
  await again
  mix.expectMore()
  samples = await read(70)
  assert.equal(samples[5.5 * 48_000], floor)
  assert.equal(samples.at(-1), 10_000)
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

// A seeded mix session: music (full-scale noise, a short last chunk, sometimes a decoder failure),
// up to four replies joining at any point (chunks of 1 sample to past the 100 ms music chunk, empty
// chunks, slow readers, failures), sometimes a skip (endMusic) or a stopped player.
function mixScenario(seed) {
  let state = seed
  const random = () => { state = (Math.imul(state, 1_103_515_245) + 12_345) >>> 0; return state / 2 ** 32 }
  const pick = values => values[Math.floor(random() * values.length)]
  const integer = (low, high) => low + Math.floor(random() * (high - low + 1))
  const musicChunks = integer(0, 24)
  const musicSamples = Array.from({ length: musicChunks }, (_, index) => {
    const chunk = new Int16Array(index === musicChunks - 1 ? integer(1, CHUNK) : CHUNK)
    for (let at = 0; at < chunk.length; at++) chunk[at] = (state = (Math.imul(state, 1_103_515_245) + 12_345) >>> 0) >>> 16
    return chunk
  })
  const replies = Array.from({ length: integer(0, 4) }, (_, id) => {
    const sizes = []
    const usual = pick([1, 7, 960, 4_800, 4_801, 32_768, integer(1, 50_000)])
    for (let left = pick([0, 1, 4_799, 4_800, 9_601, 48_000, 120_000, integer(1, 150_000)]); left > 0;) {
      const size = Math.min(left, random() < 0.8 ? Math.max(usual, Math.ceil(left / 64)) : integer(1, 50_000))
      sizes.push(size, ...(random() < 0.1 ? [0] : []))
      left -= size
    }
    return { id, at: integer(0, musicChunks + 2), sizes, value: integer(-20_000, 20_000),
      stall: random() < 0.3 ? integer(1, 4) : 0, fails: random() < 0.1 }
  })
  return { musicSamples, musicFails: random() < 0.15, replies,
    endMusicAt: random() < 0.25 ? integer(0, musicChunks) : -1,
    stopAt: random() < 0.15 ? integer(1, musicChunks + 2) : -1 }
}

// What a mix yields for a scenario, when each reply starts and settles, and how the mix ends.
async function recordMixSession(createMix, { musicSamples, musicFails, replies, endMusicAt, stopAt }) {
  const music = (async function* () {
    for (const chunk of musicSamples) yield Int16Array.from(chunk)
    if (musicFails) throw new Error('ffmpeg failed (1)')
  })()
  const events = []
  const output = []
  const mix = createMix(music)
  const pull = mix.pcm[Symbol.asyncIterator]()
  let pulls = 0
  const addReplies = () => {
    for (const reply of replies.filter(reply => reply.at === pulls)) {
      const resource = { sampleRate: 48_000, channels: 1, pcm: (async function* () {
        for (const size of reply.sizes) {
          for (let wait = 0; wait < reply.stall; wait++) await settle()
          yield new Int16Array(size).fill(reply.value)
        }
        if (reply.fails) throw new Error(`reply ${reply.id} failed`)
      })() }
      const finished = mix.add(resource, () => events.push(['start', reply.id, pulls]))
      events.push(['add', reply.id, pulls, finished !== null])
      void finished?.then(() => events.push(['played', reply.id, pulls]),
        reason => events.push(['failed', reply.id, pulls, reason.message]))
    }
  }
  try {
    for (;;) {
      addReplies()
      if (pulls === endMusicAt) mix.endMusic()
      if (pulls === stopAt) { await pull.return(); events.push(['stopped', pulls]); break }
      const next = await pull.next()
      if (next.done) { events.push(['done', pulls]); break }
      output.push(Int16Array.from(next.value))
      events.push(['chunk', pulls, mix.speaking, mix.carriedSpeech])
      pulls++
      await settle()
    }
  } catch (reason) { events.push(['threw', pulls, reason.message]) }
  for (let index = 0; index < 8; index++) await settle()
  return { output, events }
}

test('the mix hands replies out in runs with exactly the per-sample output and callbacks', async () => {
  let started = 0
  for (let seed = 1; seed <= 160; seed++) {
    const scenario = mixScenario(seed)
    const expected = await recordMixSession(referenceVoiceMix, scenario)
    const actual = await recordMixSession(createVoiceMix, scenario)
    assert.deepEqual(actual.events, expected.events, `seed ${seed}`)
    assert.equal(actual.output.length, expected.output.length, `seed ${seed}`)
    actual.output.forEach((chunk, index) => assert.ok(Buffer.from(chunk.buffer).equals(Buffer.from(expected.output[index].buffer)),
      `seed ${seed} chunk ${index}`))
    started += expected.events.filter(event => event[0] === 'start').length
  }
  // The seeds cover replies actually mixed in, not just music.
  assert.ok(started >= 100, String(started))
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
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply: () => {} })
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
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply: () => {} })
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

test('the playlist reader lists bounded video ids in order from the canonical playlist page', async () => {
  let invocation
  const list = createYtDlpPlaylistReader({ executable: '/opt/yt-dlp', jsRuntime: '/node', spawnChild(executable, args) {
    invocation = { executable, args }
    const child = fakeChild()
    queueMicrotask(() => {
      const entry = (id, title, duration) => `${JSON.stringify({ id, title, duration, playlist_title: ' My\tmix ', playlist_count: 212 })}\n`
      child.stdout.write(entry('aaaaaaaaaaa', 'First\nsong', 201.5) + entry('NA', 'x', 1) + entry('bad id', 'x', 1) + '{"id":"truncat')
      child.stdout.write(`\n${entry('bbbbbbbbbbb', null, null)}${entry('ccccccccccc', 'Third', 3)}`)
      child.finish(0)
    })
    return child
  } })
  assert.deepEqual(await list('PLabc', 2), { title: 'My mix', total: 212, tracks: [
    { videoId: 'aaaaaaaaaaa', title: 'First song', duration: 201.5 },
    { videoId: 'bbbbbbbbbbb', title: null, duration: null }] })
  const { args } = invocation
  assert.equal(invocation.executable, '/opt/yt-dlp')
  for (const flag of ['--ignore-config', '--flat-playlist', '--no-cache-dir']) assert.ok(args.includes(flag), flag)
  assert.equal(args.includes('--no-playlist'), false)
  assert.equal(args[args.indexOf('--playlist-items') + 1], '1:2')
  assert.deepEqual(args.slice(-2), ['--', 'https://www.youtube.com/playlist?list=PLabc'])
  await assert.rejects(list('PL;rm', 5), /not a YouTube playlist/)
  await assert.rejects(list('PLabc', 0), /Invalid playlist limit/)
})

test('an unreadable, empty or abandoned playlist lookup fails plainly', async () => {
  const scripted = (behavior) => createYtDlpPlaylistReader({ spawnChild() {
    const child = fakeChild({ onKill: (self, signal) => { if (signal === 'SIGTERM') self.finish(null, 'SIGTERM') } })
    queueMicrotask(() => behavior(child))
    return child
  } })
  await assert.rejects(scripted(child => { child.stderr.write('ERROR: [youtube:tab] PLx: The playlist does not exist.\n'); child.finish(1) })('PLx', 5),
    /^Error: The playlist does not exist\.$/)
  await assert.rejects(scripted(child => { child.stdout.write('{"id":"NA","title":"NA"}\n'); child.finish(0) })('PLx', 5), /empty or unavailable/)
  const controller = new AbortController()
  await assert.rejects(scripted(() => controller.abort(new Error('stopped')))('PLx', 5, controller.signal), /stopped/)
  let late
  const slow = createYtDlpPlaylistReader({ timeoutMs: 20, spawnChild() {
    late = fakeChild({ onKill: (self, signal) => self.finish(null, signal) })
    return late
  } })
  await assert.rejects(slow('PLx', 5), /took too long/)
  assert.deepEqual(late.signals, ['SIGTERM'])
})

function playlistHarness(lists) {
  const h = harness()
  const lookups = []
  h.music = createMusicPlayer({
    media: () => null,
    // Downloads never finish here; an abandoned one ends with its abort.
    download: (videoId, signal) => new Promise((_, reject) =>
      signal.addEventListener('abort', () => reject(signal.reason), { once: true })),
    decode() { throw new Error('unused') },
    volume: () => 10, removeFile: () => {}, onError: (reason) => h.errors.push(reason), pollMs: 5,
    listPlaylist(playlistId, limit, signal) {
      const lookup = { playlistId, limit, signal }
      lookups.push(lookup)
      return new Promise((resolve, reject) => {
        lookup.resolve = () => resolve(lists[playlistId](limit))
        lookup.reject = reject
        signal.addEventListener('abort', () => reject(signal.reason), { once: true })
      })
    },
  })
  return { ...h, lookups }
}
const ids = (count, prefix = 'v') => Array.from({ length: count }, (_, index) => ({ videoId: `${prefix}${String(index).padStart(10, '0')}`, title: `Song ${index}`, duration: 60 + index }))

test('a playlist queues every song in order behind what is already queued', async () => {
  const h = playlistHarness({ PL1: limit => ({ title: 'Road trip', tracks: ids(Math.min(limit, 7)), total: 7 }) })
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply() {} })
  const pending = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 1, 'lookup')
  assert.equal(h.lookups[0].limit, MUSIC_QUEUE_MAX - 1)
  h.lookups[0].resolve()
  assert.deepEqual(await pending, { place: 1, added: 7, title: 'Road trip', total: 7 })
  // /play of a playlist link without a song asks for exactly one.
  const first = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', limit: 1, reply() {} })
  await until(() => h.lookups.length === 2, 'second lookup')
  assert.equal(h.lookups[1].limit, 1)
  h.lookups[1].resolve()
  assert.deepEqual(await first, { place: 8, added: 1, title: 'Road trip', total: 7 })
  await h.music.close()
})

test('a playlist larger than the queue adds what fits, and a full queue refuses it', async () => {
  const h = playlistHarness({ BIG: () => ({ title: null, tracks: ids(MUSIC_QUEUE_MAX + 50), total: 900 }) })
  const pending = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'BIG', reply() {} })
  await until(() => h.lookups.length === 1, 'lookup')
  h.lookups[0].resolve()
  assert.deepEqual(await pending, { place: 0, added: MUSIC_QUEUE_MAX, title: null, total: 900 })
  await assert.rejects(h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'BIG', reply() {} }), /queue is full/)
  assert.throws(() => h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'zzzzzzzzzzz' }], reply() {} }), /queue is full/)
  await h.music.close()
})

test('a stop or another server during the lookup abandons the playlist', async () => {
  const h = playlistHarness({ PL1: () => ({ title: 't', tracks: ids(3), total: 3 }) })
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply() {} })
  const stopped = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 1, 'lookup')
  assert.equal(h.music.clear('s1'), true)
  assert.equal(await stopped, null)
  assert.equal(h.lookups[0].signal.aborted, true)
  assert.equal(h.music.skip('s1'), false)

  const replaced = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 2, 'second lookup')
  h.music.enqueue({ serverId: 's2', tracks: [{ videoId: 'bbbbbbbbbbb' }], reply() {} })
  assert.equal(await replaced, null)
  assert.equal(h.music.clear('s1'), false)

  const failing = h.music.enqueuePlaylist({ serverId: 's2', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 3, 'third lookup')
  h.lookups[2].reject(new Error('The playlist does not exist.'))
  await assert.rejects(failing, /does not exist/)
  const closing = h.music.enqueuePlaylist({ serverId: 's2', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 4, 'fourth lookup')
  await h.music.close()
  assert.equal(await closing, null)
  assert.deepEqual(h.errors, [])
})

test('pause keeps the place and resume plays on from it; skip and new tracks stay paused; stop clears it', async () => {
  const h = harness()
  assert.equal(h.music.pause('s1'), 'idle')
  assert.equal(h.music.resume('s1'), false)
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.downloads.get('aaaaaaaaaaa').finish('Song')
  await until(() => h.player.active, 'play')
  h.decoders[0].position = 30
  h.state.queuedMs = 500
  assert.equal(h.music.pause('other'), 'idle')
  assert.equal(h.music.pause('s1'), 'paused')
  assert.equal(h.music.pause('s1'), 'already')
  assert.equal(h.music.paused('s1'), true)
  await until(() => h.player.active === null, 'paused')
  await new Promise(resolve => setTimeout(resolve, 60))
  assert.equal(h.decoders.length, 1)
  assert.equal(h.music.resume('s1'), true)
  await until(() => h.decoders.length === 2 && h.player.active, 'resumed')
  assert.equal(h.decoders[1].offset, 29.5)
  assert.deepEqual(h.replies.filter(([, text]) => text.startsWith('Now playing')).length, 1)
  // Skipping while paused moves to the next track without playing it.
  assert.equal(h.music.pause('s1'), 'paused')
  await until(() => h.player.active === null, 'paused again')
  await until(() => h.downloads.has('bbbbbbbbbbb'), 'prefetch')
  h.downloads.get('bbbbbbbbbbb').finish('Next')
  assert.equal(h.music.skip('s1'), true)
  assert.equal(h.music.paused('s1'), true)
  await new Promise(resolve => setTimeout(resolve, 60))
  assert.equal(h.decoders.length, 2)
  assert.equal(h.music.clear('s1'), true)
  assert.equal(h.music.paused('s1'), false)
  assert.equal(h.music.resume('s1'), false)
  await h.music.close()
})

test('pausing during a mixed reply lets the reply finish, then the track waits at its place', async () => {
  const player = pullingPlayer()
  const positions = []
  const music = createMusicPlayer({
    media: () => ({ serverId: 's1', player, current: () => true, takeQueuedMs: () => 0 }),
    download: async (videoId) => ({ path: `/m/${videoId}.webm`, title: videoId }),
    decode: (path, offset) => {
      positions.push(offset)
      return { resource: { pcm: constant(700, 100_000), close() {} },
        ended: () => false, positionSeconds: () => offset + 12, settled: async () => {} }
    },
    volume: () => 10, removeFile: () => {}, resumeGraceMs: 0, pollMs: 5,
  })
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply: () => {} })
  await until(() => music.mixing(), 'mixing')
  const finished = music.speak(speechResource(4000, 9_600))
  await until(() => player.captured.some(chunk => chunk.some(sample => sample >= 4000)), 'voice')
  assert.equal(music.pause('s1'), 'paused')
  await finished
  const voiced = player.captured.reduce((sum, chunk) => sum + chunk.filter(sample => sample >= 4000).length, 0)
  assert.equal(voiced, 9_600)
  await until(() => !player.playing, 'mix ended')
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.deepEqual(positions, [0])
  assert.equal(music.resume('s1'), true)
  await until(() => positions.length === 2, 'resumed')
  assert.equal(positions[1], 12)
  await music.close()
})

test('lookups are bounded at two, and a refused one leaves the other server its queue', async () => {
  const h = playlistHarness({ PL1: () => ({ title: 't', tracks: ids(2), total: 2 }) })
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], reply() {} })
  const first = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  const second = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 2, 'lookups')
  await assert.rejects(h.music.enqueuePlaylist({ serverId: 's2', playlistId: 'PL1', reply() {} }), /still running/)
  assert.equal(h.lookups.length, 2)
  assert.ok(h.lookups.every(lookup => !lookup.signal.aborted))
  h.lookups[0].resolve()
  assert.deepEqual(await first, { place: 1, added: 2, title: 't', total: 2 })
  // A slot is free again once a lookup has settled.
  const third = h.music.enqueuePlaylist({ serverId: 's1', playlistId: 'PL1', reply() {} })
  await until(() => h.lookups.length === 3, 'third lookup')
  h.lookups[1].resolve()
  h.lookups[2].resolve()
  assert.equal((await second).added, 2)
  assert.equal((await third).added, 2)
  await h.music.close()
})

test('music abandoned under a reply has counted every chunk that was played', async () => {
  // Counts like createMusicDecoder: a chunk once the next one is asked for.
  let counted = 0, ended = false
  const music = (async function* () {
    for (let index = 0; index < 1_000; index++) { yield new Int16Array(CHUNK).fill(100); counted++ }
    ended = true
  })()
  const mix = createVoiceMix(music)
  const pull = mix.pcm[Symbol.asyncIterator]()
  let played = 0
  for (let index = 0; index < 3; index++) { await pull.next(); played++ }
  const finished = mix.add(speechResource(2000, 4_800))
  mix.endMusic()
  for (;;) { const next = await pull.next(); if (next.done) break; await settle() }
  await finished
  assert.equal(counted, played)
  assert.equal(ended, false)
})

test('times read as m:ss, or h:mm:ss from an hour', () => {
  assert.equal(formatMusicTime(0), '0:00')
  assert.equal(formatMusicTime(65.9), '1:05')
  assert.equal(formatMusicTime(3600 + 62), '1:01:02')
  assert.equal(formatMusicTime(-3), '0:00')
})

test('now playing and the queue read as numbered lines with titles, lengths and requesters', () => {
  const current = { title: 'Song A', url: 'https://www.youtube.com/watch?v=aaaaaaaaaaa', duration: 225,
    requester: 'Kyle', elapsed: 83, state: 'playing' }
  assert.equal(formatNowPlaying(current),
    'Now playing: Song A (1:23 / 3:45), requested by Kyle. https://www.youtube.com/watch?v=aaaaaaaaaaa')
  assert.equal(formatNowPlaying({ ...current, title: null, duration: null, requester: null, state: 'paused', elapsed: 5 }),
    'Paused: https://www.youtube.com/watch?v=aaaaaaaaaaa (0:05). https://www.youtube.com/watch?v=aaaaaaaaaaa')
  assert.match(formatNowPlaying({ ...current, state: 'loading' }), /^Getting ready: Song A/)
  assert.equal(formatQueue(null, []), 'The queue is empty.')
  const upcoming = Array.from({ length: 40 }, (_, index) => ({ title: `Track ${index + 2}`, url: `u${index}`,
    duration: index === 0 ? 61 : null, requester: index === 0 ? 'Ann' : null }))
  const text = formatQueue(current, upcoming)
  const lines = text.split('\n')
  assert.equal(lines[0], 'Queue (41 tracks):')
  assert.equal(lines[1], '#1 Song A (playing, 1:23 / 3:45) · Kyle')
  assert.equal(lines[2], '#2 Track 2 (1:01) · Ann')
  assert.equal(lines[3], '#3 Track 3')
  assert.equal(lines.at(-1), '…and 26 more.')
  assert.equal(lines.length, 1 + 1 + 14 + 1)
  // Long titles are cut, and the whole answer stays bounded.
  const long = formatQueue(current, upcoming.map(track => ({ ...track, title: 'x'.repeat(500) })))
  assert.ok(long.length <= 1_900, String(long.length))
  assert.match(long, /…and \d+ more\.$/)
})

test('oEmbed names a track by its video id, bounded and failing quietly', async () => {
  const requests = []
  let oversized = null
  const describe = createOEmbedDescriber({ fetchJson: async (url, options) => {
    requests.push({ url, options })
    if (url.includes('bbbbbbbbbbb')) return new Response('', { status: 404 })
    if (url.includes('ccccccccccc')) return new Response('not json')
    if (url.includes('ddddddddddd')) {
      // An endless body: the bound stops reading it.
      let pulled = 0
      return new Response(new ReadableStream({ pull(controller) { pulled++; controller.enqueue(new Uint8Array(16_384).fill(120)) },
        cancel() { oversized = pulled } }))
    }
    if (url.includes('eeeeeeeeeee')) return new Response(JSON.stringify({ author_name: 'untitled' }))
    return new Response(JSON.stringify({ title: ' Song\ttitle ', author_name: 'Queen - Topic' }))
  } })
  const signal = new AbortController().signal
  assert.deepEqual(await describe('aaaaaaaaaaa', signal), { title: 'Song title', author: 'Queen - Topic' })
  assert.equal(await describe('eeeeeeeeeee', signal), null)
  assert.equal(requests[0].url, `https://www.youtube.com/oembed?format=json&url=${encodeURIComponent('https://www.youtube.com/watch?v=aaaaaaaaaaa')}`)
  assert.equal(requests[0].options.redirect, 'error')
  assert.ok(requests[0].options.signal instanceof AbortSignal)
  for (const id of ['bbbbbbbbbbb', 'ccccccccccc', 'ddddddddddd']) assert.equal(await describe(id, signal), null, id)
  assert.equal(await describe('bad;id', signal), null)
  assert.equal(requests.length, 5)
  assert.ok(oversized !== null && oversized <= 6, String(oversized))
})

test('a /play track is named before its turn, and /nowplaying reads the playing track', async () => {
  const h = harness()
  const named = []
  h.music = createMusicPlayer({
    media: () => ({ serverId: 's1', player: h.player, current: () => true, takeQueuedMs: () => 0, queuedMs: () => 1000 }),
    download: (videoId) => Promise.resolve({ path: `/m/${videoId}.webm`, title: `File ${videoId}`, duration: 200 }),
    decode(path, offset) {
      const decoder = { ended: false }
      h.decoders.push(decoder)
      return { resource: { pcm: (async function* () {})(), close() {} }, ended: () => decoder.ended,
        positionSeconds: () => offset + 31, settled: async () => {} }
    },
    describe: async (videoId) => { named.push(videoId); return videoId === 'bbbbbbbbbbb' ? { title: 'Named B', author: 'B' } : null },
    volume: () => 10, removeFile: () => {}, resumeGraceMs: 0, pollMs: 5,
  })
  assert.equal(h.music.nowPlaying('s1'), null)
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }], requester: 'Kyle', reply: () => {} })
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'bbbbbbbbbbb' }], requester: 'Ann', requesterTag: 'owner-a', reply: () => {} })
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'ccccccccccc', title: 'Listed C', duration: 90 }], reply: () => {} })
  await until(() => h.player.active, 'play')
  // A track with a title from its playlist needs no lookup.
  assert.deepEqual(named.sort(), ['aaaaaaaaaaa', 'bbbbbbbbbbb'])
  const now = h.music.nowPlaying('s1')
  assert.deepEqual(now, { title: 'File aaaaaaaaaaa', url: 'https://www.youtube.com/watch?v=aaaaaaaaaaa',
    duration: 200, requester: 'Kyle', elapsed: 30, state: 'playing' })
  assert.equal(h.music.nowPlaying('other'), null)
  // An agent's track keeps the opaque owner tag it was queued with (the tool's status names only that owner's).
  assert.deepEqual(h.music.upcoming('s1').map(track => [track.title, track.duration, track.requester, track.requesterTag ?? null]),
    [['Named B', null, 'Ann', 'owner-a'], ['Listed C', 90, null, null]])
  assert.equal(h.music.pause('s1'), 'paused')
  await until(() => h.player.active === null, 'paused')
  assert.equal(h.music.nowPlaying('s1').state, 'paused')
  await h.music.close()
})

test('remove takes one upcoming track out; shuffle keeps the current one and refetches a moved next', async () => {
  const h = harness()
  for (const id of ['aaaaaaaaaaa', 'bbbbbbbbbbb', 'ccccccccccc', 'ddddddddddd', 'eeeeeeeeeee']) h.enqueue(id)
  h.downloads.get('aaaaaaaaaaa').finish('A')
  await until(() => h.player.active && h.downloads.has('bbbbbbbbbbb'), 'next prefetched')
  assert.equal(h.music.remove('s1', 1), null)
  assert.equal(h.music.remove('s1', 6), null)
  assert.equal(h.music.remove('other', 2), null)
  assert.deepEqual(h.music.remove('s1', 3), { title: null, url: 'https://www.youtube.com/watch?v=ccccccccccc', duration: null, requester: null })
  assert.deepEqual(h.music.upcoming('s1').map(track => track.url.slice(-11)), ['bbbbbbbbbbb', 'ddddddddddd', 'eeeeeeeeeee'])
  // A shuffle that moves the prefetched next track drops its download.
  const prefetched = h.downloads.get('bbbbbbbbbbb')
  prefetched.finish('B')
  await until(() => h.downloads.has('ddddddddddd') === false, 'settle')
  const order = [0.1, 0.1]
  assert.equal(h.music.shuffle('s1', () => order.shift() ?? 0), 3)
  const shuffled = h.music.upcoming('s1').map(track => track.url.slice(-11))
  assert.deepEqual([...shuffled].sort(), ['bbbbbbbbbbb', 'ddddddddddd', 'eeeeeeeeeee'])
  assert.notEqual(shuffled[0], 'bbbbbbbbbbb')
  await until(() => h.removed.includes('/m/bbbbbbbbbbb.webm'), 'moved file dropped')
  assert.equal(prefetched.signal.aborted, true)
  await until(() => h.downloads.has(shuffled[0]), 'new next prefetched')
  assert.equal(h.music.shuffle('other'), 0)
  await h.music.close()
})

test('a playlist of unplayable tracks posts its first few notices, and an emptied queue ends a pause', async () => {
  const h = harness()
  const replies = []
  h.music.enqueue({ serverId: 's1', tracks: ids(6), reply: (text) => replies.push(text) })
  for (let index = 0; index < 6; index++) {
    const id = ids(6)[index].videoId
    await until(() => h.downloads.has(id), `download ${index}`)
    h.downloads.get(id).reject(new Error('Private video'))
  }
  await until(() => replies.length === 3, 'notices')
  await new Promise(resolve => setTimeout(resolve, 30))
  assert.equal(replies.length, 3)
  assert.equal(replies[0], "Couldn't play Song 0: Private video")
  assert.match(replies[2], /skipped without a notice/)
  // Pause, then skip the only track: the next /play starts without /resume.
  h.enqueue('aaaaaaaaaaa')
  assert.equal(h.music.pause('s1'), 'paused')
  assert.equal(h.music.skip('s1'), true)
  // At once: the skip's own reply and a /resume right after it read this state.
  assert.equal(h.music.paused('s1'), false)
  assert.equal(h.music.resume('s1'), false)
  h.enqueue('bbbbbbbbbbb')
  await until(() => h.downloads.has('bbbbbbbbbbb'), 'download after the abandoned one')
  h.downloads.get('bbbbbbbbbbb').finish('B')
  await until(() => h.player.active, 'plays without resume')
  await h.music.close()
})

test('a skip and a play-now make the next track current before they return', async () => {
  const h = harness()
  h.music.enqueue({ serverId: 's1', tracks: ids(3), reply() {} })
  await until(() => h.downloads.has(ids(3)[0].videoId), 'first download')
  assert.equal(h.music.skip('s1'), true)
  // What the skip's reply and the agent's status report: the second track, with one upcoming.
  assert.equal(h.music.nowPlaying('s1').title, 'Song 1')
  assert.deepEqual(h.music.upcoming('s1').map(track => track.title), ['Song 2'])
  // Paused music stays paused while a track follows.
  assert.equal(h.music.pause('s1'), 'paused')
  assert.equal(h.music.skip('s1'), true)
  assert.equal(h.music.paused('s1'), true)
  assert.equal(h.music.nowPlaying('s1').title, 'Song 2')
  assert.equal(h.music.resume('s1'), true)
  const { place } = h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'nnnnnnnnnnn', title: 'Now' }], reply() {}, when: 'now' })
  assert.equal(place, 0)
  assert.equal(h.music.nowPlaying('s1').title, 'Now')
  assert.deepEqual(h.music.upcoming('s1'), [])
  await h.music.close()
})

test('the text music commands answer from the state they leave', async () => {
  const h = harness()
  const replies = []
  const levels = new Map()
  const volumes = { get: id => levels.get(id) ?? MUSIC_VOLUME_DEFAULT, set: async (id, level) => { levels.set(id, level) } }
  const say = async (text, { serverId = 's1', inVoice = true } = {}) => {
    const command = parseMusicCommand(`<@${BOT}> ${text}`, BOT)
    assert.notEqual(command, null, text)
    replies.length = 0
    await runMusicCommand({ music: h.music, volumes, serverId, command, inVoice, requester: 'kyle',
      reply: async reply => { replies.push(reply) }, reportError(reason) { throw reason } })
    return replies.join('\n')
  }
  // Nothing queued: every command says so instead of doing nothing.
  assert.equal(await say('/skip'), 'Nothing is playing.')
  assert.equal(await say('/pause'), 'Nothing is playing.')
  assert.equal(await say('/resume'), 'Nothing is paused.')
  assert.equal(await say('/clear'), 'The queue is already empty.')
  assert.equal(await say('/nowplaying'), 'Nothing is playing.')
  assert.equal(await say('/shuffle'), 'There is nothing to shuffle.')
  assert.equal(await say('/remove 1'), 'The queue is empty.')
  assert.equal(await say('/remove 2'), 'There is no #2 in the queue.')
  assert.equal(await say('/remove x'), 'Mention me with /remove and a number from /queue.')
  assert.equal(await say('/volume'), `Volume is ${MUSIC_VOLUME_DEFAULT}/10.`)
  assert.equal(await say('/volume 11'), 'Volume must be a whole number from 1 to 10.')
  assert.equal(await say('/volume 3'), 'Volume set to 3/10.')
  assert.equal(await say('/stop'), 'Use /pause to pause, or /clear to stop the music and clear the queue.')
  assert.equal(await say('/music'), MUSIC_HELP)
  for (const name of ['play', 'playlist', 'pause', 'resume', 'skip', 'queue', 'nowplaying', 'shuffle', 'remove', 'volume', 'clear'])
    assert.match(MUSIC_HELP, new RegExp(`/${name}\\b`), name)
  assert.equal(await say('/play'), 'Mention me with /play and a YouTube or YouTube Music link.')
  assert.equal(await say(`/play https://youtu.be/${VIDEO}`, { inVoice: false }), "I'm not in a voice channel in this server.")

  // A paused track that is the only one: the skip ends the pause, and says nothing about one.
  h.music.enqueue({ serverId: 's1', tracks: ids(1), reply() {} })
  assert.equal(await say('/remove 1'), '#1 is the current track; use /skip for it.')
  assert.equal(await say('/pause'), 'Paused.')
  assert.equal(await say('/pause'), 'Already paused.')
  assert.equal(await say('/skip'), 'Skipped.')
  assert.equal(await say('/resume'), 'Nothing is paused.')
  // With a track to follow, the pause stays and the reply says how to go on.
  h.music.enqueue({ serverId: 's1', tracks: ids(3), reply() {} })
  assert.equal(await say('/pause'), 'Paused.')
  assert.equal(await say('/skip'), 'Skipped. Music is still paused; /resume to play.')
  assert.equal(await say('/resume'), 'Resumed.')
  assert.equal(await say('/remove 2'), 'Removed #2: Song 2.')
  assert.equal(await say('/clear'), 'Stopped, and cleared the queue.')
  await h.music.close()
})

test('searches list YouTube videos, YouTube Music songs and playlists from their own pages', async () => {
  let invocation
  const reply = (lines) => createYtDlpSearch({ executable: '/opt/yt-dlp', jsRuntime: '/node', spawnChild(executable, args) {
    invocation = { executable, args }
    const child = fakeChild()
    queueMicrotask(() => {
      // Include every byte boundary within the Unicode titles.
      for (const byte of Buffer.from(lines.map(line => `${JSON.stringify(line)}\n`).join('')))
        child.stdout.write(Uint8Array.of(byte))
      child.finish(0)
    })
    return child
  } })
  const videos = reply([
    { id: 'livestream1', title: 'Live now', duration: null, channel: 'Radio', view_count: 10, ie_key: 'Youtube' },
    { id: 'fJ9rUzIMcZQ', title: 'Queen – Bohemian Rhapsody', duration: 360, channel: 'Queen Official', view_count: 1_900_000_000, ie_key: 'Youtube' },
    { id: 'PLnotavideo', title: 'a playlist', ie_key: 'YoutubeTab' },
  ])
  assert.deepEqual(await videos(' bohemian\nrhapsody ', 'video'), [
    { videoId: 'livestream1', title: 'Live now', duration: null, channel: 'Radio', views: 10 },
    { videoId: 'fJ9rUzIMcZQ', title: 'Queen – Bohemian Rhapsody', duration: 360, channel: 'Queen Official', views: 1_900_000_000 },
  ])
  assert.deepEqual(invocation.args.slice(-2), ['--', 'ytsearch5:bohemian rhapsody'])
  assert.ok(invocation.args.includes('--flat-playlist'))
  assert.deepEqual(firstPlayable(await videos('x', 'video')), { videoId: 'fJ9rUzIMcZQ', title: 'Queen – Bohemian Rhapsody',
    duration: 360, channel: 'Queen Official', views: 1_900_000_000 })
  const songs = reply([{ id: 'BSTsnWoslP4', title: 'Bohemian Rhapsody', ie_key: 'Youtube' }])
  assert.deepEqual(await songs('bohemian rhapsody', 'music'), [{ videoId: 'BSTsnWoslP4', title: 'Bohemian Rhapsody' }])
  assert.equal(invocation.args.at(-1), 'https://music.youtube.com/search?q=bohemian%20rhapsody#songs')
  const playlists = reply([
    { id: 'aaaaaaaaaaa', title: 'a video', duration: 10, ie_key: 'Youtube' },
    { id: 'PLXIclLvfETS3AgCnZg4N6QqHu', title: 'Lofi Hip Hop', ie_key: 'YoutubeTab' },
  ])
  assert.deepEqual(await playlists('lofi hip hop', 'playlist'), [{ playlistId: 'PLXIclLvfETS3AgCnZg4N6QqHu', title: 'Lofi Hip Hop' }])
  assert.equal(invocation.args.at(-1), 'https://www.youtube.com/results?search_query=lofi%20hip%20hop&sp=EgIQAw%3D%3D')
  assert.deepEqual(await reply([{ id: 'x', title: 'nothing usable' }])('anything', 'video'), [])
  assert.equal(firstPlayable([{ videoId: 'a', duration: null }, { videoId: 'b', duration: 36_000 }]), null)
  await assert.rejects(videos('  ', 'video'), /empty/)
  await assert.rejects(videos('x', 'channel'), /Invalid search source/)
})

test('search ignores a complete record that arrives beyond its output limit in the same chunk', async () => {
  const search = createYtDlpSearch({ spawnChild() {
    const child = fakeChild()
    queueMicrotask(() => {
      const tail = JSON.stringify({ id: 'fJ9rUzIMcZQ', title: 'Over the limit', ie_key: 'Youtube' })
      child.stdout.write(`${' '.repeat(64 * 1024)}\n${tail}\n`)
      child.finish(0)
    })
    return child
  } })
  assert.deepEqual(await search('a video', 'video'), [])
})

test('play now replaces the current track and play next goes ahead of the upcoming ones', async () => {
  const h = harness()
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.downloads.get('aaaaaaaaaaa').finish('A')
  await until(() => h.player.active && h.downloads.has('bbbbbbbbbbb'), 'playing, next prefetched')
  const nextDownload = h.downloads.get('bbbbbbbbbbb')
  assert.deepEqual(h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'ccccccccccc', title: 'C' }], reply() {}, when: 'next' }),
    { place: 1, added: 1 })
  assert.deepEqual(h.music.upcoming('s1').map(track => track.url.slice(-11)), ['ccccccccccc', 'bbbbbbbbbbb'])
  // The track that lost the front place gave up its download.
  assert.equal(nextDownload.signal.aborted, true)
  assert.deepEqual(h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'ddddddddddd', title: 'D' }], reply() {}, when: 'now' }),
    { place: 0, added: 1 })
  await until(() => h.removed.includes('/m/aaaaaaaaaaa.webm'), 'current dropped')
  await until(() => h.downloads.has('ddddddddddd'), 'now track downloading')
  h.downloads.get('ddddddddddd').finish('D')
  await until(() => h.music.nowPlaying('s1')?.title === 'D' && h.player.active, 'now track playing')
  assert.deepEqual(h.music.upcoming('s1').map(track => track.url.slice(-11)), ['ccccccccccc', 'bbbbbbbbbbb'])
  assert.throws(() => h.music.enqueue({ serverId: 's1', tracks: [{ videoId: 'eeeeeeeeeee' }], reply() {}, when: 'soon' }), /Invalid queue position/)
  await h.music.close()
})

test('recent failures remember the last few tracks that could not play, and a clear forgets them', async () => {
  const h = harness()
  for (let index = 0; index < 7; index++) h.enqueue(`f${String(index).padStart(10, '0')}`)
  for (let index = 0; index < 7; index++) {
    const id = `f${String(index).padStart(10, '0')}`
    await until(() => h.downloads.has(id), `download ${index}`)
    h.downloads.get(id).reject(new Error(`gone ${index}`))
  }
  await until(() => h.music.recentFailures('s1').length === 5 && h.music.recentFailures('s1')[0].reason === 'gone 6', 'failures')
  assert.deepEqual(h.music.recentFailures('s1').map(failure => failure.reason), ['gone 6', 'gone 5', 'gone 4', 'gone 3', 'gone 2'])
  assert.deepEqual(h.music.recentFailures('other'), [])
  h.enqueue('aaaaaaaaaaa')
  h.music.clear('s1')
  h.enqueue('bbbbbbbbbbb')
  assert.deepEqual(h.music.recentFailures('s1'), [])
  await h.music.close()
})

test('tracks that started playing are remembered newest first, bounded, with their room and requester', async () => {
  const h = harness()
  const ids = Array.from({ length: 12 }, (_, index) => `p${String(index).padStart(10, '0')}`)
  h.music.enqueue({ serverId: 's1', tracks: [{ videoId: ids[0], title: 'First' }], requester: 'Ann', requesterTag: 'owner-a', reply: () => {} })
  await until(() => h.downloads.has(ids[0]), 'first download')
  h.downloads.get(ids[0]).finish('First')
  await until(() => h.player.active, 'first plays')
  // The playing track is already the latest.
  assert.deepEqual(h.music.recentlyPlayed('s1'), [{ channelId: 'room1', videoId: ids[0], title: 'First', url: musicWatchUrl(ids[0]),
    duration: null, requester: 'Ann', requesterTag: 'owner-a' }])
  assert.deepEqual(h.music.recentlyPlayed('s2'), [])
  h.finishTrack()
  for (const [index, id] of ids.slice(1).entries()) {
    h.state.channelId = index % 2 === 0 ? 'room2' : 'room1'
    h.enqueue(id)
    await until(() => h.downloads.has(id), `download ${id}`)
    h.downloads.get(id).finish()
    await until(() => h.player.active, `${id} plays`)
    h.finishTrack()
  }
  await until(() => h.music.recentlyPlayed('s1')[0]?.videoId === ids[11], 'last remembered')
  // Ten are kept, each with the room it played in.
  const played = h.music.recentlyPlayed('s1')
  assert.equal(played.length, MUSIC_PLAYED_KEPT)
  assert.deepEqual(played.map(track => track.videoId), ids.slice(2).reverse())
  assert.deepEqual(played.slice(0, 2).map(track => track.channelId), ['room2', 'room1'])
  // A cleared queue keeps its history: the tracks did play.
  h.music.clear('s1')
  assert.equal(h.music.recentlyPlayed('s1').length, MUSIC_PLAYED_KEPT)
  await h.music.close()
})

test('a link names the one video /play would play: its video, else its playlist first song', async () => {
  const lists = []
  const listPlaylist = async (playlistId, limit) => { lists.push([playlistId, limit]); return { tracks: [{ videoId: 'firstsong01', title: 'First song' }] } }
  assert.deepEqual(await playLinkVideo('https://youtu.be/dQw4w9WgXcQ?list=PL1', listPlaylist), { videoId: 'dQw4w9WgXcQ', title: null })
  assert.deepEqual(await playLinkVideo('<https://music.youtube.com/playlist?list=PLabc>', listPlaylist),
    { videoId: 'firstsong01', title: 'First song' })
  assert.deepEqual(lists, [['PLabc', 1]])
  for (const text of ['https://example.com/watch?v=dQw4w9WgXcQ', 'https://www.youtube.com/channel/UC1', 'not a link'])
    await assert.rejects(playLinkVideo(text, listPlaylist), /not a YouTube or YouTube Music link/)
})

test('audio-source downloads the linked or named video with the /play downloader and reports its file', async () => {
  const downloads = []
  const directory = join(tmpdir(), 'harness-audio-source')
  const download = async videoId => { downloads.push(videoId); return { path: join(directory, `${videoId}.webm`), title: 'Downloaded', duration: 61 } }
  const listPlaylist = async () => ({ tracks: [{ videoId: 'firstsong01', title: 'Listed' }] })
  assert.deepEqual(await fetchAudioSource({ directory, kind: 'link', value: 'https://www.youtube.com/watch?v=dQw4w9WgXcQ', download, listPlaylist }),
    { path: join(directory, 'dQw4w9WgXcQ.webm'), title: 'Downloaded', duration: 61, videoId: 'dQw4w9WgXcQ' })
  assert.equal((await fetchAudioSource({ directory, kind: 'link', value: 'https://www.youtube.com/playlist?list=PL1', download, listPlaylist })).videoId,
    'firstsong01')
  assert.equal((await fetchAudioSource({ directory, kind: 'video', value: 'abcdefghijk', download, listPlaylist })).videoId, 'abcdefghijk')
  assert.deepEqual(downloads, ['dQw4w9WgXcQ', 'firstsong01', 'abcdefghijk'])
  await assert.rejects(fetchAudioSource({ directory: 'relative', kind: 'video', value: 'abcdefghijk', download, listPlaylist }), /absolute/)
  await assert.rejects(fetchAudioSource({ directory, kind: 'other', value: 'abcdefghijk', download, listPlaylist }), /Unknown/)
  await assert.rejects(fetchAudioSource({ directory, kind: 'link', value: 'https://vimeo.com/1', download, listPlaylist }), /not a YouTube/)
  // The real downloader refuses an id that is not a video id before running anything.
  await assert.rejects(fetchAudioSource({ directory, kind: 'video', value: '../etc', listPlaylist }), /not a YouTube video link/)
})

test('audio-source run as a process prints one JSON line and exits 1 on failure', async () => {
  const child = spawn(process.execPath, [fileURLToPath(new URL('./audio-source.mjs', import.meta.url)), tmpdir(), 'link', 'https://example.com/'],
    { stdio: ['ignore', 'pipe', 'pipe'] })
  let output = ''
  child.stdout.on('data', chunk => { output += chunk })
  const [code] = await once(child, 'close')
  assert.equal(code, 1)
  assert.deepEqual(JSON.parse(output), { error: 'That is not a YouTube or YouTube Music link.' })
})

test('skipping a real ffmpeg track under the mix settles it and plays the next track', { skip: !hasFfmpeg, timeout: 30_000 }, async (t) => {
  const directory = await mkdtemp(join(tmpdir(), 'harness-music-skip-'))
  t.after(() => rm(directory, { recursive: true, force: true }))
  const path = await sineFile(directory, 30)
  const player = pullingPlayer()
  const decodes = []
  const music = createMusicPlayer({
    media: () => ({ serverId: 's1', player, current: () => true, takeQueuedMs: () => 0, queuedMs: () => 0 }),
    download: async (videoId) => ({ path, title: videoId, duration: 30 }),
    decode: (file, offset, gain) => { decodes.push(file); return createMusicDecoder(file, offset, gain) },
    volume: () => 10, removeFile: () => {}, resumeGraceMs: 0, pollMs: 5,
  })
  music.enqueue({ serverId: 's1', tracks: [{ videoId: 'aaaaaaaaaaa' }, { videoId: 'bbbbbbbbbbb' }], reply: () => {} })
  await until(() => player.playing && player.captured.length > 3, 'first track playing')
  assert.equal(music.skip('s1'), true)
  await until(() => decodes.length === 2 && player.playing, 'second track playing')
  // A reply after a skip gets the player (hold settles), and pausing a real track settles too.
  await music.hold()
  music.release()
  assert.equal(music.pause('s1'), 'paused')
  await until(() => !player.playing, 'paused')
  const held = await Promise.race([music.hold().then(() => 'held'), new Promise(resolve => setTimeout(() => resolve('hung'), 3_000))])
  assert.equal(held, 'held')
  music.release()
  await music.close()
})

test('the voice stop word stops the playing track and empties the queue whichever server owns it', async () => {
  const h = harness()
  assert.equal(h.music.stopAll(), false)
  h.enqueue('aaaaaaaaaaa')
  h.enqueue('bbbbbbbbbbb')
  h.downloads.get('aaaaaaaaaaa').finish()
  await until(() => h.player.active, 'play')
  assert.equal(h.music.stopAll(), true)
  await until(() => h.player.active === null, 'stopped')
  await new Promise(resolve => setTimeout(resolve, 30))
  // Nothing started after the stop and the upcoming track's download was abandoned.
  assert.equal(h.decoders.length, 1)
  assert.equal(h.downloads.get('bbbbbbbbbbb').signal.aborted, true)
  assert.equal(h.music.nowPlaying('s1'), null)
  assert.deepEqual(h.music.upcoming('s1'), [])
  assert.equal(h.music.stopAll(), false)
  await h.music.close()
})
