import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { uploadDefiniteRefusal } from './attachmentUploads.ts'
import { composerLimitsText, composerMediaLimits, isModelMedia, stagedMediaNotice, UNKNOWN_MEDIA_LIMITS, uploadRefusal } from './mediaLimits.ts'
import { isMcpToolProgress, mcpProgressText } from './mcp.ts'
import { decodeProviderModelCatalog } from './providerSelection.ts'

const MiB = 1024 * 1024
const mediaTypes = ['image/png', 'image/jpeg', 'image/webp', 'video/mp4', 'video/webm', 'video/x-matroska', 'audio/wav']
const media = { ceilingBytes: 256 * MiB, fileBytes: 25 * MiB, defaultBytes: 25 * MiB, maxFiles: 6, turnBytes: 150 * MiB, previewBytes: 25 * MiB, mediaTypes }
const model = { id: 'm', name: null, displayName: null, description: null, contextMaximum: null, supportedReasoningEfforts: null, defaultReasoningEffort: null,
  inputModalities: ['text', 'image', 'video', 'audio'], isDefault: null, mediaLimits: { imageBytes: 20 * MiB, videoBytes: 10 * MiB, audioBytes: 25 * MiB, sendableBytes: 22 * MiB, source: 'adapter' } }
const catalog = (extra: Record<string, unknown> = {}) => ({ providerId: 'p', providerType: 't', availability: 'available', error: null, models: [model], media, ...extra })
const limits = composerMediaLimits(decodeProviderModelCatalog(catalog()))
const selected = decodeProviderModelCatalog(catalog()).models[0]!
const file = (name: string, type: string, size: number) => ({ name, type, size })

test('the catalog carries media limits; an older catalog has none and invalid ones are refused', () => {
  assert.equal(limits.fileBytes, 25 * MiB)
  assert.deepEqual(limits.mediaTypes, mediaTypes)
  assert.equal(selected.mediaLimits?.videoBytes, 10 * MiB)
  const older = decodeProviderModelCatalog(catalog({ media: undefined, models: [{ ...model, mediaLimits: undefined }] }))
  assert.equal(older.media, null)
  assert.equal(older.models[0]!.mediaLimits, null)
  assert.equal(composerMediaLimits(older), UNKNOWN_MEDIA_LIMITS)
  for (const invalid of [catalog({ media: { ...media, ceilingBytes: '256' } }), catalog({ media: { ...media, maxFiles: 0 } }),
    catalog({ media: { ...media, fileBytes: undefined } }), catalog({ media: { ...media, mediaTypes: null } }), catalog({ media: { ...media, mediaTypes: [1] } }),
    catalog({ models: [{ ...model, mediaLimits: { ...model.mediaLimits, source: 'guess' } }] }),
    catalog({ models: [{ ...model, mediaLimits: { ...model.mediaLimits, imageBytes: -1 } }] })])
    assert.throws(() => decodeProviderModelCatalog(invalid), /media limits/)
})

test('model media is exactly the listed types; PDF, GIF, MP3 and QuickTime are not', () => {
  for (const [name, type] of [['a.png', 'image/png'], ['a', 'VIDEO/MP4; codecs=avc1'], ['a.wav', 'audio/x-wav'], ['a.mkv', ''], ['a.webm', 'application/octet-stream'], ['A.JPG', '']] as const)
    assert.equal(isModelMedia(file(name, type, 1), limits), true, name)
  for (const [name, type] of [['a.pdf', 'application/pdf'], ['a.gif', 'image/gif'], ['a.mp3', 'audio/mpeg'], ['a.mov', 'video/quicktime'], ['a.mov', ''], ['a.svg', 'image/svg+xml'], ['a.mp4', 'text/plain'], ['noextension', '']] as const)
    assert.equal(isModelMedia(file(name, type, 1), limits), false, `${name} ${type}`)
})

test('model media over the ceiling is refused before upload; over the model’s limit is not', () => {
  assert.equal(uploadRefusal([file('v.mp4', 'video/mp4', 11 * MiB)], [], limits), null)
  assert.equal(uploadRefusal([file('v.mp4', 'video/mp4', 150 * MiB)], [], limits), null)
  assert.match(uploadRefusal([file('v.mp4', 'video/mp4', 256 * MiB + 1)], [], { ...limits, turnBytes: 512 * MiB })!, /v\.mp4 is larger than the 256 MiB limit/)
})

test('everything else keeps fileBytes, including types a browser calls media', () => {
  assert.equal(uploadRefusal([file('a.zip', 'application/zip', 25 * MiB)], [], limits), null)
  for (const other of [file('a.pdf', 'application/pdf', 25 * MiB + 1), file('a.gif', 'image/gif', 25 * MiB + 1), file('a.mp3', 'audio/mpeg', 25 * MiB + 1), file('a.mov', 'video/quicktime', 25 * MiB + 1)])
    assert.match(uploadRefusal([other], [], limits)!, /is larger than 25 MiB/, other.name)
})

test('the file count and turn total count what is already staged', () => {
  const staged = Array.from({ length: 5 }, () => ({ byteLength: MiB }))
  assert.equal(uploadRefusal([file('a.png', 'image/png', 1)], staged, limits), null)
  assert.match(uploadRefusal([file('a.png', 'image/png', 1), file('b.png', 'image/png', 1)], staged, limits)!, /at most 6 files/)
  assert.match(uploadRefusal([file('v.mp4', 'video/mp4', 100 * MiB)], [{ byteLength: 51 * MiB }], limits)!, /total at most 150 MiB/)
})

test('without a catalog the long-standing limits apply and the refusal says why', () => {
  assert.match(uploadRefusal([file('v.mp4', 'video/mp4', 26 * MiB)], [], UNKNOWN_MEDIA_LIMITS)!, /no larger than 25 MiB until the selected model’s limits have loaded/)
  assert.equal(composerLimitsText(UNKNOWN_MEDIA_LIMITS), 'Up to 6 files, 25 MiB each, 150 MiB total.')
  assert.equal(composerLimitsText(limits), 'Up to 6 files, 150 MiB total: 256 MiB each for images, video and WAV audio, 25 MiB for anything else.')
})

test('a staged file’s notice follows the selected model, so it changes when the model does', () => {
  const video = { fileName: 'v.mp4', mediaType: 'video/mp4', byteLength: 11 * MiB }
  assert.match(stagedMediaNotice(video, selected, limits)!, /over this model’s 10 MiB limit for video.*compressed when the model views it.*still usable/)
  assert.equal(stagedMediaNotice(video, { ...selected, mediaLimits: { ...selected.mediaLimits!, videoBytes: 50 * MiB } }, limits), null)
  assert.match(stagedMediaNotice(video, { ...selected, inputModalities: ['text'] }, limits)!, /cannot view video/)
  // An unknown modality list is not a statement that the model lacks one.
  assert.match(stagedMediaNotice(video, { ...selected, inputModalities: null }, limits)!, /over this model/)
  assert.equal(stagedMediaNotice(video, null, limits), null)
})

test('a file within the limit but over what one request carries says it will be compressed', () => {
  const audio = { fileName: 'a.wav', mediaType: 'audio/wav', byteLength: 23 * MiB }
  assert.match(stagedMediaNotice(audio, selected, limits)!, /within this model’s limit.*about 22 MiB.*compressed/)
  assert.equal(stagedMediaNotice({ ...audio, byteLength: 21 * MiB }, selected, limits), null)
})

test('a file that never reaches a model as media gets no compression promise', () => {
  for (const mediaType of ['application/pdf', 'image/gif', 'audio/mpeg', 'video/quicktime', null])
    assert.equal(stagedMediaNotice({ fileName: 'a', mediaType, byteLength: 24 * MiB }, { ...selected, mediaLimits: { ...selected.mediaLimits!, audioBytes: MiB, videoBytes: MiB, imageBytes: MiB } }, limits), null, String(mediaType))
  assert.equal(stagedMediaNotice({ fileName: 'a.mp4', mediaType: 'video/mp4', byteLength: 24 * MiB }, selected, UNKNOWN_MEDIA_LIMITS), null)
})

test('a size refusal from the server is told apart from an unknown upload outcome', () => {
  assert.equal(uploadDefiniteRefusal(new ApiError('This file is over 25 MiB.', 413, 'file_too_large')), 'This file is over 25 MiB.')
  assert.equal(uploadDefiniteRefusal(new ApiError('Over the ceiling.', 413, 'media_over_ceiling')), 'Over the ceiling.')
  assert.equal(uploadDefiniteRefusal(new ApiError('413 Request Entity Too Large', 413)), '413 Request Entity Too Large', 'a proxy refusal has no code')
  assert.equal(uploadDefiniteRefusal(new ApiError('Busy', 503)), null)
  assert.equal(uploadDefiniteRefusal(new ApiError('The server is busy.', 503, 'media_busy')), 'The server is busy.', 'nothing was stored, so the remaining files can still go')
  assert.equal(uploadDefiniteRefusal(new Error('network')), null)
})

test('compression progress uses the one tool-progress form: attempt of total attempts', () => {
  const report = { conversationId: 'c', runId: '10000000-0000-4000-8000-000000000001', sequence: 1, toolExecutionId: '10000000-0000-4000-8000-000000000002',
    progress: 2, total: 3, message: 'Compressing v.mp4 for this model' }
  assert.equal(isMcpToolProgress(report, 'c'), true)
  assert.equal(mcpProgressText(report), '2 of 3')
  assert.equal(isMcpToolProgress({ toolExecutionId: report.toolExecutionId, message: report.message }, 'c'), false)
})

test('files held by queued messages count toward the turn limit, and the refusal says so', () => {
  const limits = composerMediaLimits(media, null)
  const small = (name: string) => ({ name, type: 'text/plain', size: 10 })
  assert.equal(uploadRefusal([small('a'), small('b')], [], limits, 4), null)
  assert.match(uploadRefusal([small('a'), small('b'), small('c')], [], limits, 4)!, /Queued messages hold 4 files .* only 2 more files fit now/)
  assert.match(uploadRefusal([small('a')], [{ byteLength: 1 }], limits, 5)!, /Queued messages hold 5 files .* no more files fit now/)
  assert.match(uploadRefusal([small('a'), small('b')], [], limits, 5)!, /only 1 more file fits now/)
  // Without queued files the plain limit text is unchanged.
  assert.equal(uploadRefusal(Array.from({ length: 7 }, (_, index) => small(String(index))), [], limits), 'A turn can include at most 6 files.')
})
