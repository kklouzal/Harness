// Fails the image build if the runtime or a model no longer gives the scores everything was
// measured on. The expected values come from this exact runtime and these exact files.
import { fileURLToPath } from 'node:url'
import { loadVoiceTurnModels, voiceTurnSelfTestSignal, VOICE_TURN_SELF_TEST_SCORE, VOICE_TURN_SELF_TEST_TOLERANCE } from './voice-turn-worker.mjs'

const models = await loadVoiceTurnModels(fileURLToPath(new URL('./voice-turn-models/', import.meta.url)))
const score = await models.scoreTurn(voiceTurnSelfTestSignal())
const results = await models.createVad().push(voiceTurnSelfTestSignal().subarray(0, 512))
await models.release()
if (Math.abs(score - VOICE_TURN_SELF_TEST_SCORE) > VOICE_TURN_SELF_TEST_TOLERANCE || results.length !== 1)
  throw new Error(`Voice model self-test failed: Smart Turn scored ${score}, Silero returned ${results.length} results.`)
console.log(`Voice models verified: Smart Turn ${score}`)
