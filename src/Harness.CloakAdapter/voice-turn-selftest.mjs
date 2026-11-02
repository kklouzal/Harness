// Fails the image build if the runtime or a model no longer gives the scores everything was
// measured on. The expected values come from this exact runtime and these exact files.
import { createHash } from 'node:crypto'
import { readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { loadVoiceTurnModels, voiceTurnSelfTestSignal, VOICE_TURN_MODELS, VOICE_TURN_SELF_TEST_SCORE, VOICE_TURN_SELF_TEST_TOLERANCE } from './voice-turn-worker.mjs'

const directory = fileURLToPath(new URL('./voice-turn-models/', import.meta.url))
// This runs as root; the bridge does not, and owns none of these files. Without this check an
// unreadable model only shows at the first attach, as voice quietly staying on the fixed rule.
for (const { file, sha256 } of Object.values(VOICE_TURN_MODELS)) {
  if ((statSync(join(directory, file)).mode & 0o004) === 0) throw new Error(`Voice model ${file} is not readable by other users.`)
  if (createHash('sha256').update(readFileSync(join(directory, file))).digest('hex') !== sha256)
    throw new Error(`Voice model ${file} does not match its pinned hash.`)
}
const models = await loadVoiceTurnModels(directory)
const score = await models.scoreTurn(voiceTurnSelfTestSignal())
const results = await models.createVad().push(voiceTurnSelfTestSignal().subarray(0, 512))
await models.release()
if (Math.abs(score - VOICE_TURN_SELF_TEST_SCORE) > VOICE_TURN_SELF_TEST_TOLERANCE || results.length !== 1)
  throw new Error(`Voice model self-test failed: Smart Turn scored ${score}, Silero returned ${results.length} results.`)
console.log(`Voice models verified: Smart Turn ${score}`)
