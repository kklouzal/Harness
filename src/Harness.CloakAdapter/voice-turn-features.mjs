// Smart Turn's input: the Whisper log-mel spectrogram of the last 8 seconds of a turn, left-padded
// with zeros. This reproduces transformers' WhisperFeatureExtractor(chunk_length=8) with
// do_normalize=True, which the model was trained on. voice-turn.test.mjs checks it against values
// from the Python implementation; the two must agree or the model's scores mean nothing.
export const TURN_SAMPLE_RATE = 16_000
export const TURN_WINDOW_SAMPLES = 8 * TURN_SAMPLE_RATE
export const TURN_MEL_BINS = 80
export const TURN_MEL_FRAMES = 800

const FFT_SIZE = 400
const HOP = 160
const SPECTRUM_BINS = FFT_SIZE / 2 + 1
const LOG_FLOOR = 1e-10

const hann = Float64Array.from({ length: FFT_SIZE }, (_, index) => 0.5 - 0.5 * Math.cos(2 * Math.PI * index / FFT_SIZE))
const hertzToMel = hertz => hertz < 1_000 ? 3 * hertz / 200 : 15 + Math.log(hertz / 1_000) * 27 / Math.log(6.4)
const melToHertz = mel => mel < 15 ? 200 * mel / 3 : 1_000 * Math.exp((mel - 15) * Math.log(6.4) / 27)

// Slaney-normalized triangular filters, each holding only its nonzero span.
const filters = (() => {
  const top = hertzToMel(TURN_SAMPLE_RATE / 2)
  const edges = Array.from({ length: TURN_MEL_BINS + 2 }, (_, index) => melToHertz(top * index / (TURN_MEL_BINS + 1)))
  return Array.from({ length: TURN_MEL_BINS }, (_, band) => {
    const [low, center, high] = [edges[band], edges[band + 1], edges[band + 2]]
    const normalize = 2 / (high - low)
    const weights = []
    let first = -1
    for (let bin = 0; bin < SPECTRUM_BINS; bin++) {
      const frequency = bin * (TURN_SAMPLE_RATE / 2) / (SPECTRUM_BINS - 1)
      const weight = Math.max(0, Math.min((frequency - low) / (center - low), (high - frequency) / (high - center)))
      if (weight > 0) {
        if (first < 0) first = bin
        weights[bin - first] = weight * normalize
      }
    }
    return { first, weights: Float64Array.from(weights, value => value ?? 0) }
  })
})()

// Decimation-in-time FFT for 400 = 5 * 5 * 2 * 2 * 2 * 2 with a shared twiddle table. Scratch is
// used only after both recursive calls return, so one set of buffers serves every level.
const twiddleCos = Float64Array.from({ length: FFT_SIZE }, (_, index) => Math.cos(2 * Math.PI * index / FFT_SIZE))
const twiddleSin = Float64Array.from({ length: FFT_SIZE }, (_, index) => -Math.sin(2 * Math.PI * index / FFT_SIZE))
const outputReal = new Float64Array(FFT_SIZE)
const outputImaginary = new Float64Array(FFT_SIZE)
const scratchReal = new Float64Array(5)
const scratchImaginary = new Float64Array(5)

function fft(input, size, stride, outputOffset, inputOffset) {
  if (size === 1) {
    outputReal[outputOffset] = input[inputOffset]
    outputImaginary[outputOffset] = 0
    return
  }
  const radix = size % 5 === 0 ? 5 : 2
  const part = size / radix
  for (let index = 0; index < radix; index++)
    fft(input, part, stride * radix, outputOffset + index * part, inputOffset + index * stride)
  const step = FFT_SIZE / size
  const radixStep = FFT_SIZE / radix
  for (let bin = 0; bin < part; bin++) {
    for (let index = 0; index < radix; index++) {
      const angle = (index * bin * step) % FFT_SIZE
      const cos = twiddleCos[angle], sin = twiddleSin[angle]
      const real = outputReal[outputOffset + index * part + bin]
      const imaginary = outputImaginary[outputOffset + index * part + bin]
      scratchReal[index] = real * cos - imaginary * sin
      scratchImaginary[index] = real * sin + imaginary * cos
    }
    for (let target = 0; target < radix; target++) {
      let real = 0, imaginary = 0
      for (let index = 0; index < radix; index++) {
        const angle = (index * target * radixStep) % FFT_SIZE
        const cos = twiddleCos[angle], sin = twiddleSin[angle]
        real += scratchReal[index] * cos - scratchImaginary[index] * sin
        imaginary += scratchReal[index] * sin + scratchImaginary[index] * cos
      }
      outputReal[outputOffset + target * part + bin] = real
      outputImaginary[outputOffset + target * part + bin] = imaginary
    }
  }
}

const frame = new Float64Array(FFT_SIZE)
const power = new Float64Array(SPECTRUM_BINS)
const column = new Float64Array(TURN_MEL_BINS)

function melColumn(samples, center) {
  for (let index = 0; index < FFT_SIZE; index++) {
    let position = center - FFT_SIZE / 2 + index
    if (position < 0) position = -position
    else if (position >= samples.length) position = 2 * samples.length - 2 - position
    frame[index] = samples[position] * hann[index]
  }
  fft(frame, FFT_SIZE, 1, 0, 0)
  for (let bin = 0; bin < SPECTRUM_BINS; bin++)
    power[bin] = outputReal[bin] * outputReal[bin] + outputImaginary[bin] * outputImaginary[bin]
  for (let band = 0; band < TURN_MEL_BINS; band++) {
    const { first, weights } = filters[band]
    let energy = 0
    for (let index = 0; index < weights.length; index++) energy += weights[index] * power[first + index]
    column[band] = Math.log10(Math.max(energy, LOG_FLOOR))
  }
}

// Takes 16-bit PCM and returns a Float32Array of TURN_MEL_BINS * TURN_MEL_FRAMES, row by mel band.
export function turnFeatures(pcm) {
  if (!(pcm instanceof Int16Array)) throw new Error('Smart Turn features need 16-bit PCM.')
  const count = Math.min(pcm.length, TURN_WINDOW_SAMPLES)
  const samples = new Float64Array(TURN_WINDOW_SAMPLES)
  const padding = TURN_WINDOW_SAMPLES - count
  for (let index = 0; index < count; index++) samples[padding + index] = pcm[pcm.length - count + index] / 32_768
  // Normalized over the whole window, padding included, as the training pipeline does.
  let mean = 0
  for (let index = 0; index < samples.length; index++) mean += samples[index]
  mean /= samples.length
  let variance = 0
  for (let index = 0; index < samples.length; index++) variance += (samples[index] - mean) ** 2
  variance /= samples.length
  const deviation = Math.sqrt(variance + 1e-7)
  for (let index = 0; index < samples.length; index++) samples[index] = (samples[index] - mean) / deviation

  const logMel = new Float64Array(TURN_MEL_BINS * TURN_MEL_FRAMES)
  let maximum = -Infinity
  // Every frame wholly inside the padding is the same constant signal: compute it once.
  const constantFrames = Math.max(0, Math.floor((padding - FFT_SIZE / 2) / HOP) + 1)
  for (let time = 0; time < TURN_MEL_FRAMES; time++) {
    if (time === 0 || time >= constantFrames) melColumn(samples, time * HOP)
    for (let band = 0; band < TURN_MEL_BINS; band++) {
      const value = column[band]
      logMel[band * TURN_MEL_FRAMES + time] = value
      if (value > maximum) maximum = value
    }
  }
  const floor = maximum - 8
  const features = new Float32Array(logMel.length)
  for (let index = 0; index < logMel.length; index++) features[index] = (Math.max(logMel[index], floor) + 4) / 4
  return features
}
