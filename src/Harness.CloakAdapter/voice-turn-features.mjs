// Smart Turn's input: the Whisper log-mel spectrogram of the last 8 seconds of a turn, left-padded
// with zeros. This reproduces transformers' WhisperFeatureExtractor(chunk_length=8) with
// do_normalize=True, which the model was trained on. voice-turn.test.mjs checks it against values
// from the Python implementation; the two must agree or the model's scores mean nothing.
const TURN_SAMPLE_RATE = 16_000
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

// The 400-point real FFT, as a 200-point complex FFT over even and odd samples. Each frame needs
// only the power spectrum, and this runs 800 times per score. Radix order 5, 5, 2, 2, 2, iterative,
// with the input order and twiddles worked out once.
const HALF_SIZE = FFT_SIZE / 2
const twiddleCos = Float64Array.from({ length: HALF_SIZE }, (_, index) => Math.cos(2 * Math.PI * index / HALF_SIZE))
const twiddleSin = Float64Array.from({ length: HALF_SIZE }, (_, index) => -Math.sin(2 * Math.PI * index / HALF_SIZE))
const unpackCos = Float64Array.from({ length: SPECTRUM_BINS }, (_, index) => Math.cos(2 * Math.PI * index / FFT_SIZE))
const unpackSin = Float64Array.from({ length: SPECTRUM_BINS }, (_, index) => -Math.sin(2 * Math.PI * index / FFT_SIZE))
const inputOrder = new Uint16Array(HALF_SIZE)
{
  const radixes = [5, 5, 2, 2, 2]
  let next = 0
  const place = (offset, stride, level) => {
    if (level === radixes.length) { inputOrder[next++] = offset; return }
    for (let index = 0; index < radixes[level]; index++) place(offset + index * stride, stride * radixes[level], level + 1)
  }
  place(0, 1, 0)
}
const real = new Float64Array(HALF_SIZE)
const imaginary = new Float64Array(HALF_SIZE)
const scratchReal = new Float64Array(5)
const scratchImaginary = new Float64Array(5)

function halfSizeFft() {
  for (const [radix, size] of [[2, 2], [2, 4], [2, 8], [5, 40], [5, 200]]) {
    const part = size / radix
    const step = HALF_SIZE / size
    for (let block = 0; block < HALF_SIZE; block += size) {
      for (let bin = 0; bin < part; bin++) {
        if (radix === 2) {
          const low = block + bin, high = low + part
          const cos = twiddleCos[bin * step], sin = twiddleSin[bin * step]
          const highReal = real[high] * cos - imaginary[high] * sin
          const highImaginary = real[high] * sin + imaginary[high] * cos
          real[high] = real[low] - highReal
          imaginary[high] = imaginary[low] - highImaginary
          real[low] += highReal
          imaginary[low] += highImaginary
          continue
        }
        for (let index = 0; index < radix; index++) {
          const angle = (index * bin * step) % HALF_SIZE
          const position = block + index * part + bin
          scratchReal[index] = real[position] * twiddleCos[angle] - imaginary[position] * twiddleSin[angle]
          scratchImaginary[index] = real[position] * twiddleSin[angle] + imaginary[position] * twiddleCos[angle]
        }
        for (let target = 0; target < radix; target++) {
          let sumReal = 0, sumImaginary = 0
          for (let index = 0; index < radix; index++) {
            const angle = (index * target * HALF_SIZE / radix) % HALF_SIZE
            sumReal += scratchReal[index] * twiddleCos[angle] - scratchImaginary[index] * twiddleSin[angle]
            sumImaginary += scratchReal[index] * twiddleSin[angle] + scratchImaginary[index] * twiddleCos[angle]
          }
          real[block + target * part + bin] = sumReal
          imaginary[block + target * part + bin] = sumImaginary
        }
      }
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
  for (let index = 0; index < HALF_SIZE; index++) {
    const source = inputOrder[index]
    real[index] = frame[2 * source]
    imaginary[index] = frame[2 * source + 1]
  }
  halfSizeFft()
  for (let bin = 0; bin < SPECTRUM_BINS; bin++) {
    const mirror = bin === 0 || bin === HALF_SIZE ? 0 : HALF_SIZE - bin
    const at = bin === HALF_SIZE ? 0 : bin
    const evenReal = (real[at] + real[mirror]) / 2, evenImaginary = (imaginary[at] - imaginary[mirror]) / 2
    const oddReal = (imaginary[at] + imaginary[mirror]) / 2, oddImaginary = (real[mirror] - real[at]) / 2
    const cos = unpackCos[bin], sin = unpackSin[bin]
    const outReal = evenReal + oddReal * cos - oddImaginary * sin
    const outImaginary = evenImaginary + oddReal * sin + oddImaginary * cos
    power[bin] = outReal * outReal + outImaginary * outImaginary
  }
  for (let band = 0; band < TURN_MEL_BINS; band++) {
    const { first, weights } = filters[band]
    let energy = 0
    for (let index = 0; index < weights.length; index++) energy += weights[index] * power[first + index]
    column[band] = Math.log10(Math.max(energy, LOG_FLOOR))
  }
}

// Reused across calls: one thread computes one window at a time, and this is 1.5 MB per score.
const samples = new Float64Array(TURN_WINDOW_SAMPLES)
const logMel = new Float64Array(TURN_MEL_BINS * TURN_MEL_FRAMES)

// Takes 16-bit PCM and returns a Float32Array of TURN_MEL_BINS * TURN_MEL_FRAMES, row by mel band.
export function turnFeatures(pcm) {
  if (!(pcm instanceof Int16Array)) throw new Error('Smart Turn features need 16-bit PCM.')
  const count = Math.min(pcm.length, TURN_WINDOW_SAMPLES)
  const padding = TURN_WINDOW_SAMPLES - count
  samples.fill(0, 0, padding)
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
