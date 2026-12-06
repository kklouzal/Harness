// The SDK's public audio taps own one native track iterator each. This owner
// merges them with one pending read per source and a bounded ready queue;
// stable idle reads never acquire another Promise.race reaction per PCM frame.
export function createVoiceFrameReceiver(session, {
  releaseFrame,
  claimFrame = () => {},
  readFromSource = (_, read) => read(),
  retireSourceHandoffs = async () => {},
  maximumSources = 64,
  now = () => Math.trunc(performance.timeOrigin + performance.now()),
} = {}) {
  if (typeof session?.on !== 'function' || typeof session?.off !== 'function'
      || [releaseFrame, claimFrame, readFromSource, retireSourceHandoffs, now].some(value => typeof value !== 'function')
      || !Number.isSafeInteger(maximumSources) || maximumSources < 1 || maximumSources > 64)
    throw new Error('Invalid Cloak voice tap receiver.')
  const sources = new Set()
  const tails = new Map()
  const controls = new Map()
  const ready = []
  let waiter = null, closed = false, closing = null, failure = null, claimed = false
  const wake = () => { const resolve = waiter; waiter = null; resolve?.() }
  const fail = reason => {
    failure ??= reason instanceof Error ? reason : new Error('Cloak voice tap receiver failed.')
    wake()
  }
  const discard = item => { if (item?.frame) releaseFrame(item.frame.data) }
  const enqueue = item => {
    if (closed) { discard(item); return }
    if (ready.length >= maximumSources * 3) {
      discard(item)
      fail(new Error('Cloak voice tap ready queue is full; the receive stream failed.'))
      return
    }
    ready.push(item)
    wake()
  }
  const end = source => {
    if (source.settling || !source.started || source.pending || source.returning && !source.returned) return
    source.settling = Promise.resolve().then(() => retireSourceHandoffs(source)).then(() => {
      source.endQueued = true
      enqueue({ kind: 'source_end', identity: source.identity, sourceId: source, receivedAt: now() })
    }, reason => { fail(reason); throw reason })
    void source.settling.catch(() => {})
  }
  const retire = source => {
    source.retired = true
    if (!source.returning) {
      source.returning = Promise.resolve().then(() => source.iterator.return?.()).then(() => {
        source.returned = true
        end(source)
      }, reason => { fail(reason); throw reason })
    }
    end(source)
    return source.returning
  }
  const read = source => {
    if (closed || source.pending || source.endQueued) return
    if (source.retired) { end(source); return }
    source.pending = Promise.resolve().then(() => readFromSource(source, () => source.iterator.next())).then(item => {
      source.pending = null
      if (item.done) { void retire(source).catch(() => {}); return }
      const value = { identity: source.identity, frame: item.value, sourceId: source }
      claimFrame(item.value.data)
      enqueue(value)
      if (source.retired) end(source)
    }).catch(reason => { source.pending = null; fail(reason) })
  }
  const start = source => {
    source.started = true
    if (source.retired) end(source)
    else read(source)
  }
  const onAudio = audio => {
    if (closed || failure) return
    try {
      if (typeof audio?.identity !== 'string' || !audio.identity || audio.identity.length > 500
          || typeof audio.frames?.[Symbol.asyncIterator] !== 'function')
        throw new Error('Cloak returned an invalid public audio tap.')
      const previous = tails.get(audio.identity)
      if (previous?.audio === audio) return
      if (sources.size >= maximumSources)
        throw new Error('Cloak voice tap admission is full; the receive stream failed.')
      const source = { identity: audio.identity, audio, iterator: audio.frames[Symbol.asyncIterator](),
        pending: null, returning: null, returned: false, retired: false, started: false,
        endQueued: false, next: null, lastMuted: false, lastMuteAt: null, settling: null }
      sources.add(source)
      tails.set(source.identity, source)
      if (previous) { previous.next = source; void retire(previous).catch(() => {}) }
      else start(source)
    } catch (reason) { fail(reason) }
  }
  // Register before subscription refresh: the caller cycles every current
  // eligible native participant, and all future taps arrive on this listener.
  session.on('audio', onAudio)
  const control = event => {
    if (closed || failure || !sources.has(event.sourceId)) return
    // Mute progress is advisory and rechecked against current authority/state.
    // One pending control per source bounds timer/drain/mute notifications.
    const pending = controls.get(event.sourceId)
    if (pending) Object.assign(pending, event)
    else { controls.set(event.sourceId, event); enqueue(event) }
  }
  const close = () => {
    if (closing) return closing
    closed = true
    session.off('audio', onAudio)
    wake()
    closing = (async () => {
      const results = await Promise.allSettled([...sources].map(retire))
      const errors = results.filter(result => result.status === 'rejected').map(result => result.reason)
      if (!errors.length) {
        await Promise.all([...sources].map(source => source.pending))
        const settled = await Promise.allSettled([...sources].map(source => source.settling ?? retireSourceHandoffs(source)))
        errors.push(...settled.filter(result => result.status === 'rejected').map(result => result.reason))
      }
      if (!errors.length) {
        for (const item of ready) discard(item)
        ready.length = 0
        sources.clear()
        tails.clear()
        controls.clear()
      }
      if (errors.length) throw new AggregateError(errors, 'Cloak public audio tap cleanup failed.')
    })()
    return closing
  }
  return {
    close,
    control,
    muteObservedAt(sourceId) { return sourceId.lastMuteAt },
    refreshMuteState(isMuted) {
      for (const source of sources) {
        const muted = isMuted(source.identity)
        if (source.lastMuted === muted) continue
        source.lastMuted = muted
        if (muted) source.lastMuteAt = now()
        control({ kind: 'source_mute_changed', identity: source.identity, sourceId: source, receivedAt: muted ? source.lastMuteAt : null })
      }
    },
    [Symbol.asyncIterator]() {
      if (claimed) throw new Error('Cloak voice tap receiver already has a consumer.')
      claimed = true
      return {
        async next() {
          while (true) {
            if (failure) throw failure
            if (closed) return { done: true }
            const item = ready.shift()
            if (item) {
              const source = item.sourceId
              if (item.kind === 'source_mute_changed' || item.kind === 'source_mute_deadline') {
                controls.delete(source)
                return { done: false, value: item }
              }
              if (item.kind === 'source_end') {
                sources.delete(source)
                if (tails.get(source.identity) === source) tails.delete(source.identity)
                if (source.next) start(source.next)
              } else read(source)
              return { done: false, value: item }
            }
            await new Promise(resolve => { waiter = resolve })
          }
        },
        async return() { await close(); return { done: true } },
      }
    },
  }
}
