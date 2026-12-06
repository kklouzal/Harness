// Downloads the audio of one YouTube video for generate_audio's link and "played" sources
// (docs/media.md, "Audio sources"). Core runs it as its own process:
//   node audio-source.mjs <directory> link <text>   the video a link names, by /play's rule
//   node audio-source.mjs <directory> video <id>    a video by its id (a track that played)
// It prints one JSON line, { path, title, duration, videoId }, and exits 0; on failure it prints
// { error } and exits 1, having removed what it downloaded. The link rule, the download and its
// limits (no live streams, at most 2 hours and 96 MiB, 10 minutes) are /play's own (voice-music.mjs),
// so a link works here exactly when /play would play it. Core owns the directory and deletes the file.
import { isAbsolute, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { createYtDlpDownloader, createYtDlpPlaylistReader, playLinkVideo } from './voice-music.mjs'

export async function fetchAudioSource({ directory, kind, value, signal, download, listPlaylist }) {
  if (typeof directory !== 'string' || !isAbsolute(directory)) throw new Error('The download directory must be an absolute path.')
  if (typeof value !== 'string' || value.length === 0 || value.length > 2_048) throw new Error('The source is empty or too long.')
  download ??= createYtDlpDownloader({ directory })
  listPlaylist ??= createYtDlpPlaylistReader()
  let videoId, title = null
  if (kind === 'link') ({ videoId, title } = await playLinkVideo(value, listPlaylist, signal))
  else if (kind === 'video') videoId = value
  else throw new Error('Unknown source kind.')
  const file = await download(videoId, signal)
  return { path: file.path, title: file.title ?? title, duration: file.duration, videoId }
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  const [directory, kind, value] = process.argv.slice(2)
  const controller = new AbortController()
  for (const name of ['SIGTERM', 'SIGINT']) process.once(name, () => controller.abort(new Error('Cancelled.')))
  try {
    const result = await fetchAudioSource({ directory, kind, value, signal: controller.signal })
    process.stdout.write(`${JSON.stringify(result)}\n`)
  } catch (reason) {
    process.stdout.write(`${JSON.stringify({ error: String(reason?.message ?? reason).slice(0, 300) })}\n`)
    process.exitCode = 1
  }
}
