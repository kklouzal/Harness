import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import { mkdir, open, readFile, readdir, rename, rm, stat } from 'node:fs/promises'
import { basename, dirname, join } from 'node:path'
import { MENTION_ENTITY_RE, pcmChunks } from '@cloak-software/bot-sdk'

// Music in the bot's voice channel (docs/channels.md, "Voice music"): "@bot /play <YouTube link>",
// "/playlist <link>", "/skip", "/clear", "/pause", "/resume", "/queue", "/nowplaying", "/shuffle",
// "/remove <number>" and "/volume 1-10" from any channel of a server. yt-dlp downloads the audio to a
// private file, ffmpeg decodes it with the server's volume applied to every chunk, and the session's
// one VoicePlayer plays it. A spoken reply that arrives while a track plays is mixed into it, with
// the music ducked under the voice (createVoiceMix). A reply while no track plays holds the player:
// a track due to start waits until a moment after the reply's last chunk.

export const MUSIC_VOLUME_DEFAULT = 6
// Queued tracks cost nothing until their turn (one download at a time), so a whole playlist fits.
export const MUSIC_QUEUE_MAX = 500
export const MUSIC_MAX_SECONDS = 2 * 60 * 60
// Files live in the server's memory-backed /tmp, at most the playing and the next track at a time.
// The voice channel carries mono Opus at speech bitrates, so a ~70 kbps Opus source loses nothing
// audible there and keeps a two-hour track near 60 MiB.
export const MUSIC_MAX_BYTES = 96 * 1024 * 1024
const MUSIC_FORMAT = 'bestaudio[abr<=96]/bestaudio/best'
const MUSIC_DOWNLOAD_TIMEOUT_MS = 10 * 60_000
const MUSIC_LIST_TIMEOUT_MS = 2 * 60_000
// yt-dlp lookups (playlist reads and searches) running at once, counted until their yt-dlp has
// exited (an abandoned one too): each is a process, and every request would otherwise start another.
const MUSIC_LOOKUPS_MAX = 2
const MUSIC_SEARCH_TIMEOUT_MS = 60_000
// Recent tracks that could not play, kept for the agent's status (cloak_music).
const MUSIC_FAILURES_KEPT = 5
// Recently started tracks (metadata only, the file is deleted after play), kept in memory so the agent
// can name them and generate_audio can download "the song that just played" again by its id.
export const MUSIC_PLAYED_KEPT = 10
// Title lookups for /play tracks in flight at once (see createOEmbedDescriber).
const MUSIC_DESCRIBE_MAX = 4
// Failure notices one playlist posts before it skips its unplayable tracks quietly.
const MUSIC_BATCH_NOTICES = 3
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
// A reply is spoken piece by piece while it is written (voice_play continues: more of it may follow).
// After such a piece the music stays ducked, and a held track stays paused, this long for the next
// one, so the music does not swell between the sentences of one reply; a longer silence (a tool
// call) lets it back.
export const REPLY_CONTINUES_MS = 6_000
const REPLY_CONTINUES_SAMPLES = REPLY_CONTINUES_MS / 1_000 * 48_000
// Decoded voice read ahead of the mix.
const SPEECH_BUFFER_SAMPLES = 2 * 48_000
const MUSIC_POLL_MS = 1_000
const SAMPLE_RATE = 48_000
// 100 ms chunks: a volume change, pause or skip takes effect within the native queue plus one chunk.
const CHUNK_SAMPLES = 4_800
const MAX_SERVERS = 1_024
const MAX_OUTPUT_CHARS = 64 * 1024
const MAX_LIST_OUTPUT_CHARS = 512 * 1024
const MAX_ERROR_CHARS = 8 * 1024

const VIDEO_ID = /^[A-Za-z0-9_-]{11}$/
const PLAYLIST_ID = /^[A-Za-z0-9_-]{2,64}$/
const YOUTUBE_HOSTS = new Set(['youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com'])

// The command carried by a server message that starts with a mention of this bot, or null for any
// other message (which then follows the normal path).
export function parseMusicCommand(content, botId) {
  if (typeof content !== 'string' || typeof botId !== 'string' || !botId) return null
  const mention = new RegExp(`^\\s*${MENTION_ENTITY_RE.source}\\s*`).exec(content)
  if (!mention || mention[1].replaceAll('-', '').toLowerCase() !== botId.replaceAll('-', '').toLowerCase())
    return null
  const match = /^\/(play|playlist|clear|stop|skip|pause|resume|volume|queue|nowplaying|shuffle|remove|music)(?:\s+([\s\S]*))?$/i.exec(content.slice(mention[0].length).trim())
  if (!match) return null
  const name = match[1].toLowerCase()
  const argument = match[2]?.trim() || null
  // /play queues one song: the link's video, else the first song of its playlist. /playlist queues
  // the link's whole playlist from the start, whatever song the link points at.
  if (name === 'play' || name === 'playlist') {
    const link = argument === null ? null : youtubeLink(argument)
    return { name, videoId: link?.videoId ?? null, playlistId: link?.playlistId ?? null }
  }
  if (name === 'remove')
    return { name, number: argument !== null && /^[1-9]\d{0,3}$/.test(argument) ? Number(argument) : null }
  if (name === 'volume') {
    if (argument === null) return { name, level: null }
    return { name, level: /^(?:10|[1-9])$/.test(argument) ? Number(argument) : 'invalid' }
  }
  return { name }
}

// The video and the playlist a YouTube or YouTube Music link names ({ videoId, playlistId }, either
// null), or null when it names neither. Only these ids leave this function: yt-dlp is always given
// a canonical URL built from them.
export function youtubeLink(text) {
  // Clients HTML-escape message bodies; links may be wrapped in <...>.
  const link = /https?:\/\/[^\s<>]+/i.exec(String(text).replaceAll('&amp;', '&'))?.[0]
  if (!link) return null
  let url
  try { url = new URL(link) } catch { return null }
  const host = url.hostname.toLowerCase()
  const segments = url.pathname.split('/').filter(Boolean)
  let videoId = null
  if (host === 'youtu.be') videoId = segments[0] ?? null
  else if (YOUTUBE_HOSTS.has(host)) {
    if (segments[0] === 'watch') videoId = url.searchParams.get('v')
    else if (['shorts', 'live', 'embed'].includes(segments[0])) videoId = segments[1] ?? null
  } else return null
  if (videoId !== null && !VIDEO_ID.test(videoId)) videoId = null
  let playlistId = url.searchParams.get('list')
  if (playlistId !== null && !PLAYLIST_ID.test(playlistId)) playlistId = null
  if (playlistId !== null && host !== 'youtu.be' && !['watch', 'playlist'].includes(segments[0]))
    playlistId = null
  return videoId === null && playlistId === null ? null : { videoId, playlistId }
}

// The one video a link names as /play takes it: the link's video, else the first song of its playlist.
// Resolves { videoId, title } (title null when only the link was read). generate_audio's link sources
// use this same rule (audio-source.mjs), so a link works there exactly when /play would play it.
export async function playLinkVideo(text, listPlaylist, signal) {
  const link = youtubeLink(text)
  if (!link) throw new Error('That is not a YouTube or YouTube Music link.')
  if (link.videoId !== null) return { videoId: link.videoId, title: null }
  const [first] = (await listPlaylist(link.playlistId, 1, signal)).tracks
  return { videoId: first.videoId, title: first.title }
}

// 3 dB a step: 10 is the track's own level, 1 is 27 dB below it.
export function musicGain(level) {
  return 10 ** ((level - 10) * 3 / 20)
}

export function musicWatchUrl(videoId) {
  return `https://www.youtube.com/watch?v=${videoId}`
}

export function musicPlaylistUrl(playlistId) {
  return `https://www.youtube.com/playlist?list=${playlistId}`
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

// A title or duration from yt-dlp or oEmbed, or null when it is missing or unusable.
function trackTitle(value) {
  if (typeof value !== 'string') return null
  const title = value.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim()
  return title ? title.slice(0, 200) : null
}
function trackDuration(value) {
  return Number.isFinite(value) && value > 0 && value <= 366 * 24 * 3600 ? value : null
}

// "m:ss", or "h:mm:ss" from an hour.
export function formatMusicTime(seconds) {
  const total = Math.max(0, Math.floor(seconds))
  const hours = Math.floor(total / 3600), minutes = Math.floor(total / 60) % 60, rest = String(total % 60).padStart(2, '0')
  return hours > 0 ? `${hours}:${String(minutes).padStart(2, '0')}:${rest}` : `${minutes}:${rest}`
}

const trackLabel = track => track.title ?? track.url
const trackLine = (number, track, length) => `#${number} ${trackLabel(track).slice(0, 90)}`
  + (length ? ` (${length})` : '') + (track.requester ? ` · ${track.requester}` : '')
export function formatNowPlaying(track) {
  const position = formatMusicTime(track.elapsed) + (track.duration ? ` / ${formatMusicTime(track.duration)}` : '')
  const state = track.state === 'paused' ? 'Paused' : track.state === 'loading' ? 'Getting ready' : 'Now playing'
  return `${state}: ${trackLabel(track)} (${position})${track.requester ? `, requested by ${track.requester}` : ''}. ${track.url}`
}
// /nowplaying's answer is formatNowPlaying; /queue's is formatQueue: the queue as numbered lines (#1 is the current track), at most 15 and about 1,800 characters.
export function formatQueue(current, upcoming) {
  if (current === null) return 'The queue is empty.'
  const lines = [`Queue (${upcoming.length + 1} track${upcoming.length === 0 ? '' : 's'}):`]
  const state = current.state === 'paused' ? 'paused' : current.state === 'loading' ? 'getting ready' : 'playing'
  lines.push(`${trackLine(1, current, `${state}, ${formatMusicTime(current.elapsed)}${current.duration ? ` / ${formatMusicTime(current.duration)}` : ''}`)}`)
  let shown = 0, size = lines.join('\n').length
  for (const [index, track] of upcoming.entries()) {
    const line = trackLine(index + 2, track, track.duration ? formatMusicTime(track.duration) : null)
    if (shown >= 14 || size + line.length + 1 > 1_750) break
    lines.push(line)
    size += line.length + 1
    shown++
  }
  if (upcoming.length > shown) lines.push(`…and ${upcoming.length - shown} more.`)
  return lines.join('\n')
}

// Looks up a video's title and channel ({ title, author }) with YouTube's public oEmbed endpoint
// (one small JSON request, no yt-dlp): names /play tracks before their download, and the artists
// of YouTube Music search results. Resolves null when it fails; bounded to 5 seconds and 64 KiB.
export function createOEmbedDescriber({ fetchJson = fetch, timeoutMs = 5_000 } = {}) {
  return async function describe(videoId, signal) {
    if (!VIDEO_ID.test(videoId)) return null
    const url = `https://www.youtube.com/oembed?format=json&url=${encodeURIComponent(musicWatchUrl(videoId))}`
    const response = await fetchJson(url, { signal: AbortSignal.any([signal, AbortSignal.timeout(timeoutMs)]),
      redirect: 'error', headers: { accept: 'application/json' } })
    if (!response.ok) return null
    const text = await boundedText(response, 64 * 1024)
    if (text === null) return null
    let value
    try { value = JSON.parse(text) } catch { return null }
    const title = trackTitle(value?.title)
    return title === null ? null : { title, author: trackTitle(value.author_name) }
  }
}

// A response body as text, or null past `limit` bytes; reading stops there (text() would buffer
// the whole body first).
async function boundedText(response, limit) {
  if (!response.body) return ''
  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let text = '', size = 0
  try {
    for (;;) {
      const { done, value } = await reader.read()
      if (done) return text + decoder.decode()
      size += value.byteLength
      if (size > limit) return null
      text += decoder.decode(value, { stream: true })
    }
  } finally { await reader.cancel().catch(() => {}) }
}

function lastLine(text) {
  return text.trim().split('\n').filter(Boolean).pop() ?? ''
}

// What yt-dlp said went wrong, as a short sentence for the channel.
export function downloadFailureText(stderr) {
  // "ERROR: [extractor] <video or playlist id>: what went wrong"
  const line = lastLine(stderr).replace(/^ERROR:\s*(?:\[[^\]]*\]\s*(?:[A-Za-z0-9_-]+:\s*)?)?/, '')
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

// Runs yt-dlp once and joins it: { code, stdout, stderr } with both outputs bounded. Rejects when
// it cannot start, outlives timeoutMs (timeoutText) or is aborted; the child is terminated first.
async function runYtDlp(spawnChild, executable, args, { signal, timeoutMs, timeoutText, maxOutput = MAX_OUTPUT_CHARS }) {
  signal?.throwIfAborted()
  const child = spawnChild(executable, args, { stdio: ['ignore', 'pipe', 'pipe'], detached: false })
  let stdout = '', stderr = '', spawnError = null
  child.stdout.setEncoding('utf8').on('data', chunk => { stdout += chunk.slice(0, maxOutput - stdout.length) })
  child.stderr.setEncoding('utf8').on('data', chunk => { stderr += chunk.slice(0, MAX_ERROR_CHARS - stderr.length) })
  child.on('error', reason => { spawnError = reason })
  const joined = new Promise(resolve => child.once('close', (code, killedBy) => resolve({ code, killedBy })))
  let timedOut = false
  const stop = () => { void terminate(child, joined) }
  const timer = setTimeout(() => { timedOut = true; stop() }, timeoutMs)
  signal?.addEventListener('abort', stop, { once: true })
  try {
    const { code } = await joined
    signal?.throwIfAborted()
    if (timedOut) throw new Error(timeoutText)
    if (spawnError) throw new Error(`yt-dlp could not start: ${spawnError.message}`)
    return { code, stdout, stderr }
  } finally {
    clearTimeout(timer)
    signal?.removeEventListener('abort', stop)
  }
}

// Lists a playlist's videos without downloading anything: { title, tracks, total } with at most
// `limit` tracks ({ videoId, title, duration }) in playlist order; total is the playlist's own count
// when YouTube reports it. Entries without a usable id are left out; a private or removed video is
// still listed and fails its own download later.
export function createYtDlpPlaylistReader({ executable = 'yt-dlp', jsRuntime = process.execPath,
  spawnChild = spawn, timeoutMs = MUSIC_LIST_TIMEOUT_MS } = {}) {
  return async function list(playlistId, limit, signal) {
    if (!PLAYLIST_ID.test(playlistId)) throw new Error('That is not a YouTube playlist link.')
    if (!Number.isSafeInteger(limit) || limit < 1) throw new Error('Invalid playlist limit.')
    const args = ['--ignore-config', '--flat-playlist', '--no-warnings', '--no-cache-dir',
      '--js-runtimes', `node:${jsRuntime}`, '--socket-timeout', '30', '--retries', '3',
      '--playlist-items', `1:${limit}`, '--print', '%(.{id,title,duration,playlist_title,playlist_count})j',
      '--', musicPlaylistUrl(playlistId)]
    const { code, stdout, stderr } = await runYtDlp(spawnChild, executable, args, { signal, timeoutMs,
      timeoutText: 'Reading the playlist took too long.', maxOutput: MAX_LIST_OUTPUT_CHARS })
    if (code !== 0) throw new Error(downloadFailureText(stderr))
    const tracks = []
    let title = null, total = null
    for (const line of stdout.split('\n')) {
      let entry
      // A line cut off by the output bound is not JSON and is left out.
      try { entry = JSON.parse(line) } catch { continue }
      if (!VIDEO_ID.test(entry?.id ?? '') || tracks.length >= limit) continue
      tracks.push({ videoId: entry.id, title: trackTitle(entry.title), duration: trackDuration(entry.duration) })
      title ??= trackTitle(entry.playlist_title)
      total ??= Number.isSafeInteger(entry.playlist_count) && entry.playlist_count > 0 ? entry.playlist_count : null
    }
    if (tracks.length === 0) throw new Error('The playlist is empty or unavailable.')
    return { title, tracks, total }
  }
}

// Searches YouTube for the agent's cloak_music tool. Resolves up to 5 results in order:
// - source 'video': YouTube videos ({ videoId, title, duration, channel, views }; a live stream has
//   no duration);
// - source 'music': YouTube Music songs ({ videoId, title }: the listing names nothing more);
// - source 'playlist': YouTube playlists ({ playlistId, title }).
// The query is passed as one argument after `--`, never through a shell.
export function createYtDlpSearch({ executable = 'yt-dlp', jsRuntime = process.execPath,
  spawnChild = spawn, timeoutMs = MUSIC_SEARCH_TIMEOUT_MS } = {}) {
  return async function search(query, source, signal) {
    const text = trackTitle(query)
    if (text === null) throw new Error('The search is empty.')
    const encoded = encodeURIComponent(text)
    const target = source === 'video' ? `ytsearch5:${text}`
      : source === 'music' ? `https://music.youtube.com/search?q=${encoded}#songs`
      : source === 'playlist' ? `https://www.youtube.com/results?search_query=${encoded}&sp=EgIQAw%3D%3D`
      : null
    if (target === null) throw new Error('Invalid search source.')
    const args = ['--ignore-config', '--flat-playlist', '--no-warnings', '--no-cache-dir',
      '--js-runtimes', `node:${jsRuntime}`, '--socket-timeout', '30', '--retries', '3',
      '--playlist-items', '1:5', '--print', '%(.{id,title,duration,channel,view_count,ie_key})j', '--', target]
    const { code, stdout, stderr } = await runYtDlp(spawnChild, executable, args, { signal, timeoutMs,
      timeoutText: 'The search took too long.' })
    if (code !== 0) throw new Error(downloadFailureText(stderr))
    const results = []
    for (const line of stdout.split('\n')) {
      let entry
      try { entry = JSON.parse(line) } catch { continue }
      if (results.length >= 5) break
      if (source === 'playlist') {
        if (entry?.ie_key === 'YoutubeTab' && PLAYLIST_ID.test(entry.id ?? ''))
          results.push({ playlistId: entry.id, title: trackTitle(entry.title) })
      } else if (VIDEO_ID.test(entry?.id ?? '') && entry.ie_key !== 'YoutubeTab') {
        results.push(source === 'music' ? { videoId: entry.id, title: trackTitle(entry.title) } : {
          videoId: entry.id, title: trackTitle(entry.title), duration: trackDuration(entry.duration),
          channel: trackTitle(entry.channel), views: Number.isSafeInteger(entry.view_count) && entry.view_count >= 0 ? entry.view_count : null,
        })
      }
    }
    return results
  }
}

// The first video result that can play: not live (a known duration) and at most MUSIC_MAX_SECONDS.
export function firstPlayable(results) {
  return results.find(result => result.duration !== null && result.duration <= MUSIC_MAX_SECONDS) ?? null
}

// Downloads one video's audio into `directory` as <uuid>.<ext>. Resolves { path, title, duration };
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
    const stem = randomUUID()
    const args = ['--ignore-config', '--no-playlist', '--no-warnings', '--no-progress', '--no-cache-dir',
      '--no-mtime', '--js-runtimes', `node:${jsRuntime}`, '--socket-timeout', '30', '--retries', '3',
      '--format', MUSIC_FORMAT, '--match-filters', `!is_live & duration <= ${MUSIC_MAX_SECONDS}`,
      '--max-filesize', String(MUSIC_MAX_BYTES), '--output', join(directory, `${stem}.%(ext)s`),
      '--no-simulate', '--print', 'after_move:%(.{title,duration,filepath})j', '--', musicWatchUrl(videoId)]
    try {
      const { code, stdout, stderr } = await runYtDlp(spawnChild, executable, args, { signal, timeoutMs,
        timeoutText: 'The download took too long.' })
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
      return { path, title: trackTitle(result.title) ?? musicWatchUrl(videoId), duration: trackDuration(result.duration) }
    } catch (reason) {
      await removeStem(stem)
      throw reason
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
  child.stderr.setEncoding('utf8').on('data', chunk => { stderr += chunk.slice(0, MAX_ERROR_CHARS - stderr.length) })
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
      // Also drops the output read: a child's close (settled) waits for its pipes, and unread
      // output left in a paused pipe would hold it open forever.
      close() {
        if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL')
        child.stdout?.destroy()
      } },
    ended: () => ended,
    positionSeconds: () => offsetSeconds + samples / SAMPLE_RATE,
    async settled() { await joined },
  }
}

// One spoken reply fed into a mix: its PCM is read ahead into a bounded buffer and handed out in
// runs of consecutive samples. `finished` resolves once the mix has handed out the last sample and
// the player has captured the chunk holding it; it rejects when the voice cannot be decoded or the
// mix ends first.
function createMixedSpeech(resource, onStart) {
  const chunks = []
  let head = 0, offset = 0, buffered = 0, done = false, cancelled = false, started = false, wakeReader = null
  let resolve, reject
  const finished = new Promise((res, rej) => { resolve = res; reject = rej })
  void finished.catch(() => {})
  // The run take() last handed out: samples[start, end) of one buffered chunk.
  const run = { samples: null, start: 0, end: 0 }
  const speech = {
    finished,
    failed: false,
    // True once every sample has been handed out.
    get drained() { return done && buffered === 0 },
    // Hands out up to `maximum` (at least 1) of the next buffered samples as `run`, all from one
    // chunk; an empty run when none is buffered. The caller mixes every sample it takes.
    take(maximum) {
      if (buffered === 0) { run.start = run.end = 0; return run }
      if (!started) { started = true; onStart?.() }
      const chunk = chunks[head]
      const count = Math.min(maximum, chunk.length - offset)
      run.samples = chunk; run.start = offset; run.end = offset + count
      offset += count
      buffered -= count
      if (offset === chunk.length) { chunks[head++] = undefined; offset = 0 }
      if (head > 64) { chunks.splice(0, head); head = 0 }
      if (buffered <= SPEECH_BUFFER_SAMPLES) { const wake = wakeReader; wakeReader = null; wake?.() }
      return run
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
  let duck = 1, sinceSpeech = DUCK_HOLD_SAMPLES, hold = DUCK_HOLD_SAMPLES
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
        // The run of replies[0] being mixed in: samples[next, last). Once a reply is mixed in, it is
        // mixed into every later sample of this chunk (the duck stays at its floor while a reply is
        // queued), so a run never outlasting the chunk is all played. Only end() (from onStart) can
        // drop the reply first, and it fails the reply.
        let samples = null, next = 0, last = 0
        for (let index = 0; index < chunk.length; index++) {
          const target = replies.length > 0 || sinceSpeech < hold ? DUCK_GAIN : 1
          if (duck > target) duck = Math.max(target, duck - DUCK_ATTACK_STEP)
          else if (duck < target) duck = Math.min(target, duck + DUCK_RELEASE_STEP)
          let value = chunk[index] * duck
          const speech = replies[0]
          if (speech && (musicDone || duck <= DUCK_GAIN)) {
            if (next === last) ({ samples, start: next, end: last } = speech.take(chunk.length - index))
            if (next < last) { value += samples[next++]; sinceSpeech = 0 }
            else sinceSpeech++
            if (next === last && speech.drained) { replies.shift(); captured.push(speech) }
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
    // Whether the native queue may still hold reply audio: it must not be dropped. Any chunk that
    // carried reply audio ended under DUCK_HOLD_SAMPLES after its last reply sample.
    get carriedSpeech() { return replies.length > 0 || sinceSpeech < DUCK_HOLD_SAMPLES },
    get speaking() { return replies.length > 0 },
    // Adds a reply; null when the mix has already ended.
    add(resource, onStart) {
      if (!accepting || resource?.sampleRate !== SAMPLE_RATE || resource?.channels !== 1) return null
      const speech = createMixedSpeech(resource, onStart)
      replies.push(speech)
      hold = DUCK_HOLD_SAMPLES
      return speech.finished
    },
    // The reply just mixed in continues: the duck is held longer for its next piece.
    expectMore() { hold = REPLY_CONTINUES_SAMPLES },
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
// - media(): { serverId, channelId, player, current(), queuedMs(), takeQueuedMs() } while voice media is ready,
//   else null. queuedMs() is the duration of the PCM still queued in the native source;
//   takeQueuedMs() drops it and returns that duration.
// - download(videoId, signal), decode(path, offsetSeconds, gain) and
//   listPlaylist(playlistId, limit, signal) as above; volume(serverId).
// - removeFile(path); onError(reason) for failures nobody can be told about.
// Each item carries reply(text), which answers in the channel the request came from.
export function createMusicPlayer({ media, download, decode, volume, removeFile, listPlaylist,
  describe = null, onError = () => {}, now = () => performance.now(), mediaWaitMs = MUSIC_MEDIA_WAIT_MS, resumeGraceMs = MUSIC_RESUME_GRACE_MS,
  replyContinuesMs = REPLY_CONTINUES_MS,
  pollMs = MUSIC_POLL_MS } = {}) {
  const queue = []
  // Playlist lookups still running for this queue; clearing the queue abandons them.
  const listings = new Set()
  let lookups = 0
  // Title lookups (describe) in flight; past the bound a track shows its link until it downloads.
  let describing = 0
  // The last few tracks that could not play, newest first.
  const failures = []
  const remember = (item, reason) => {
    failures.unshift({ title: item.title, url: musicWatchUrl(item.videoId), reason: String(reason?.message ?? reason).slice(0, 200) })
    failures.length = Math.min(failures.length, MUSIC_FAILURES_KEPT)
  }
  // Tracks that started playing, newest first: { serverId, channelId, videoId, title, duration,
  // requester, requesterTag }. Metadata only; lost on restart.
  const played = []
  // The server this queue, its pending lookups and its pause belong to.
  let owner = null
  let paused = false
  let current = null
  let loop = null
  let closed = false
  let holds = 0
  let releasedAt = Number.NEGATIVE_INFINITY
  // The active play and its bookkeeping; resolves once the player is free again.
  let pumping = null
  let pumpingPlayer = null
  let activeMix = null
  // What /nowplaying reads while a track plays.
  let activeDecoder = null
  let activeSession = null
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
    const started = item.download = download(item.videoId, item.controller.signal)
    // Rejections are read by the loop or discard(); this joins the process and starts the next one.
    track(started.then(() => {}, () => {}).finally(() => {
      downloading = false
      // A refetch() replaced this download: the item is not fetched until its new one settles.
      if (item.download === started) item.fetched = true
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
  // Drops a queued track's download (shuffled away from the front) so it downloads again in its
  // turn: a shuffled queue never keeps more than the playing and the next file.
  const refetch = item => {
    discard(item)
    item.controller = new AbortController()
    item.download = null
    item.fetched = false
  }
  const nameTrack = item => {
    if (item.title !== null || describe === null || describing >= MUSIC_DESCRIBE_MAX) return
    describing++
    const signal = item.controller.signal
    track(Promise.resolve().then(() => describe(item.videoId, signal))
      .then(found => { if (found?.title && item.title === null) item.title = found.title }, () => {})
      .finally(() => { describing-- }))
  }
  const describeItem = item => ({ title: item.title, url: musicWatchUrl(item.videoId),
    duration: item.duration, requester: item.requester,
    ...(item.requesterTag != null ? { requesterTag: item.requesterTag } : {}) })

  async function play(item, file, session) {
    const decoder = decode(file.path, item.offset, () => musicGain(volume(item.serverId)))
    const mix = createVoiceMix(decoder.resource.pcm)
    activeMix = mix
    activeDecoder = decoder
    activeSession = session
    let failure = null
    try {
      await session.player.play({ pcm: mix.pcm, sampleRate: SAMPLE_RATE, channels: 1,
        close: () => decoder.resource.close() })
    }
    catch (reason) { failure = reason }
    finally {
      if (activeMix === mix) activeMix = null
      if (activeDecoder === decoder) { activeDecoder = null; activeSession = null }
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
    if (failure !== null && item === current) {
      remember(item, failure)
      say(item, `Stopped playing ${file.title}: ${failure.message}`)
    }
    return finished
  }

  // The next track becomes the current one, at once: a skip (or a play-now) is answered from the state
  // it leaves, so its reply, /resume and the agent's status never see the moment between two tracks.
  function promote() {
    current = queue.shift() ?? null
    // A pause lasts while there is music; an emptied queue starts the next /play at once.
    if (!current) paused = false
  }

  async function run() {
    while (!closed) {
      if (!current) {
        promote()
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
          if (!closed) remember(item, reason)
          // A playlist of unavailable videos notices its first few, not every one.
          const notices = item.batch ? ++item.batch.failures : 1
          if (!closed && notices <= MUSIC_BATCH_NOTICES)
            say(item, `Couldn't play ${item.title ?? musicWatchUrl(item.videoId)}: ${reason.message}`
              + (notices === MUSIC_BATCH_NOTICES ? ' Further tracks of this playlist that cannot play are skipped without a notice.' : ''))
        }
        continue
      }
      if (item !== current) continue
      item.title ??= file.title
      item.duration ??= file.duration ?? null
      let deadline = now() + mediaWaitMs
      let session = null
      while (!closed && item === current) {
        const ready = media()
        const here = ready !== null && ready.serverId === item.serverId
        if (here && holds === 0 && !paused && now() - releasedAt >= resumeGraceMs) { session = ready; break }
        // A paused queue waits for /resume, not for media; the media wait starts after it.
        if (here || paused) deadline = now() + mediaWaitMs
        else if (now() >= deadline) break
        await pause(here && holds === 0 && !paused ? Math.max(1, resumeGraceMs - (now() - releasedAt)) : pollMs)
      }
      if (closed || item !== current) continue
      if (session === null) {
        // Out of voice, or in it without working audio: the notice is true of both.
        say(item, "Music stopped and the queue was cleared: I could not play in a voice channel of this server for a minute.")
        clear()
        continue
      }
      if (!item.announced) {
        item.announced = true
        say(item, `Now playing: ${file.title}`)
        played.unshift({ serverId: item.serverId, channelId: session.channelId ?? null, videoId: item.videoId,
          title: item.title, duration: item.duration, requester: item.requester, requesterTag: item.requesterTag ?? null })
        played.length = Math.min(played.length, MUSIC_PLAYED_KEPT)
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
  // Requests from another server replace this queue (the bot plays in one voice channel).
  const claim = serverId => {
    if (owner !== null && owner !== serverId) clear()
    owner = serverId
  }
  const owns = serverId => owner === serverId && (current !== null || queue.length > 0 || listings.size > 0)
  // A reply being mixed keeps playing: only the music under it ends.
  const stopActive = () => {
    if (activeMix?.speaking) activeMix.endMusic()
    else pumpingPlayer?.stop()
  }
  function clear() {
    for (const listing of listings) listing.abort(new Error('The queue was cleared.'))
    listings.clear()
    failures.length = 0
    owner = null
    paused = false
    for (const item of queue.splice(0)) discard(item)
    if (current) { discard(current); current = null }
    stopActive()
    signal()
  }

  return {
    // Adds tracks in order, as many as fit. Returns { place, added }: place is 0 when the first one
    // is playing (or about to), else its place in line.
    // tracks: [{ videoId, title?, duration? }]; requester names who asked (or null), requesterTag the
    // agent's owner that queued them (opaque; null for a native command). A batch (a
    // playlist) shares its failure notices. when: 'last' (the end of the queue, the default),
    // 'next' (ahead of the upcoming tracks) or 'now' (ahead of them, and the current track is
    // skipped so the first of these plays at once).
    enqueue({ serverId, tracks, requester = null, requesterTag = null, reply, when = 'last' }) {
      if (closed) throw new Error('Music is shutting down.')
      if (!['last', 'next', 'now'].includes(when)) throw new Error('Invalid queue position.')
      claim(serverId)
      const room = MUSIC_QUEUE_MAX - queue.length - (current ? 1 : 0) + (when === 'now' && current ? 1 : 0)
      if (room <= 0) throw new Error(`The queue is full (${MUSIC_QUEUE_MAX} tracks).`)
      const added = tracks.slice(0, room)
      const batch = added.length > 1 ? { failures: 0 } : null
      const items = added.map(({ videoId, title = null, duration = null }) => ({ serverId, videoId, title, duration,
        requester, requesterTag, batch, reply, controller: new AbortController(), download: null, fetched: false, offset: 0, announced: false }))
      let place
      if (when === 'last') {
        place = (current ? 1 : 0) + queue.length
        queue.push(...items)
      } else {
        // The former next track loses its place at the front: its download is dropped like a shuffle's.
        const front = queue[0]
        queue.unshift(...items)
        if (front?.download) refetch(front)
        place = current ? 1 : 0
        if (when === 'now' && current) {
          discard(current)
          promote()
          stopActive()
          place = 0
        }
      }
      for (const item of items) nameTrack(item)
      prefetch()
      ensureRunning()
      return { place, added: added.length }
    },
    // Looks a playlist up and adds its first `limit` songs (all that fit when limit is omitted).
    // Resolves { place, added, title, total }, or null when the queue was cleared or replaced (a
    // /clear, or a request from another server) while the lookup ran.
    enqueuePlaylist({ serverId, playlistId, limit, requester = null, requesterTag = null, reply, when = 'last' }) {
      return this.enqueueLookup({ serverId, requester, requesterTag, reply, when,
        lookup: (room, signal) => listPlaylist(playlistId, Math.min(limit ?? room, room), signal) })
    },
    // Runs lookup(room, signal) (a playlist read or a search: { title, tracks, total }) and queues
    // its tracks like enqueue(); the same result and null contract as enqueuePlaylist.
    async enqueueLookup({ serverId, lookup, requester = null, requesterTag = null, reply, when = 'last' }) {
      if (closed) throw new Error('Music is shutting down.')
      // Refused before claim(): a refused request must not replace another server's queue.
      if (lookups >= MUSIC_LOOKUPS_MAX) throw new Error('Another playlist or search is still running; try again in a moment.')
      claim(serverId)
      const listing = new AbortController()
      listings.add(listing)
      try {
        const room = MUSIC_QUEUE_MAX - queue.length - (current ? 1 : 0)
        if (room <= 0) throw new Error(`The queue is full (${MUSIC_QUEUE_MAX} tracks).`)
        lookups++
        let found
        try { found = Promise.resolve(lookup(room, listing.signal)) }
        catch (reason) { lookups--; throw reason }
        // Joined by close(); its rejection is answered in the channel, not reported again.
        track(found.then(() => {}, () => {}).finally(() => { lookups-- }))
        let result
        try { result = await found }
        catch (reason) { if (listing.signal.aborted) return null; throw reason }
        if (listing.signal.aborted || closed) return null
        if (result.tracks.length === 0) return { place: null, added: 0, title: result.title, total: result.total }
        const { place, added } = this.enqueue({ serverId, tracks: result.tracks, requester, requesterTag, reply, when })
        return { place, added, title: result.title, total: result.total }
      } finally { listings.delete(listing) }
    },
    skip(serverId) {
      if (current?.serverId !== serverId) return false
      discard(current)
      promote()
      stopActive()
      ensureRunning()
      return true
    },
    // The voice stop word: stops and empties the queue whichever server owns it; a reply being mixed in is
    // stopped by the bridge with the player. True when something was playing or queued.
    stopAll() {
      const had = current !== null || queue.length > 0 || listings.size > 0
      activeMix?.refuse()
      clear()
      return had
    },
    // Stops whatever plays and empties the queue (and any playlist still being read).
    clear(serverId) {
      if (!owns(serverId)) return false
      clear()
      return true
    },
    // Pauses the playing track where listeners are; nothing plays until resume(). A reply being
    // mixed in finishes on its own. Returns 'paused', 'already' or 'idle' (nothing to pause).
    pause(serverId) {
      if (owner !== serverId || current === null) return 'idle'
      if (paused) return 'already'
      paused = true
      stopActive()
      return 'paused'
    },
    resume(serverId) {
      if (owner !== serverId || !paused) return false
      paused = false
      signal()
      return true
    },
    paused(serverId) { return owner === serverId && paused },
    // The current track for /nowplaying: { title, url, duration, requester, elapsed, state } with
    // state 'playing', 'paused' or 'loading' (downloading or waiting for voice), or null.
    nowPlaying(serverId) {
      if (owner !== serverId || current === null) return null
      const playing = activeDecoder !== null && pumping !== null
      const elapsed = playing
        ? Math.max(0, activeDecoder.positionSeconds() - (activeSession.queuedMs?.() ?? 0) / 1000)
        : current.offset
      return { ...describeItem(current), elapsed,
        state: paused ? 'paused' : playing ? 'playing' : 'loading' }
    },
    // Recent tracks that could not play ({ title, url, reason }, newest first) for this server.
    recentFailures(serverId) { return owner === serverId ? failures.map(failure => ({ ...failure })) : [] },
    // Tracks that started playing in this server, newest first (the playing one first while it plays):
    // { channelId, videoId, title, url, duration, requester, requesterTag }.
    recentlyPlayed(serverId) {
      return played.filter(entry => entry.serverId === serverId).map(({ serverId: _, ...entry }) =>
        ({ ...entry, url: musicWatchUrl(entry.videoId) }))
    },
    // The upcoming tracks in order (#2 onward), for /queue.
    upcoming(serverId) { return owner === serverId ? queue.map(describeItem) : [] },
    // Removes the track at place `number` (#1 is the current track, so 2 or more). Resolves the
    // removed track's description, or null when there is no such place.
    remove(serverId, number) {
      if (owner !== serverId || !Number.isSafeInteger(number) || number < 2 || number - 2 >= queue.length) return null
      const [item] = queue.splice(number - 2, 1)
      discard(item)
      prefetch()
      return describeItem(item)
    },
    // Shuffles the upcoming tracks (the current one stays). Returns how many were shuffled.
    shuffle(serverId, random = Math.random) {
      if (owner !== serverId) return 0
      const front = queue[0]
      for (let index = queue.length - 1; index > 0; index--) {
        const other = Math.floor(random() * (index + 1))
        ;[queue[index], queue[other]] = [queue[other], queue[index]]
      }
      if (front && queue[0] !== front && front.download) refetch(front)
      prefetch()
      return queue.length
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
    // continues: more of the same reply may follow, so a waiting track stays paused longer.
    release(continues = false) {
      holds = Math.max(0, holds - 1)
      releasedAt = now() + (continues ? Math.max(0, replyContinuesMs - resumeGraceMs) : 0)
      signal()
    },
    // The reply just mixed into the playing track continues: the music stays ducked for its next piece.
    expectReply() { activeMix?.expectMore() },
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
