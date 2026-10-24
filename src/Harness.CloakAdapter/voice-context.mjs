import { randomUUID } from 'node:crypto'

// rtc-node publishes the track on its public participant/publication catalog
// before the SDK opens its AudioStream. Resolve identity once per native reader.
export function voiceTrackIdentity(room, track) {
  if (!(room?.remoteParticipants instanceof Map))
    throw new Error('Cloak voice participant catalog is unavailable.')
  let identity = null
  for (const participant of room.remoteParticipants.values()) {
    if (!(participant.trackPublications instanceof Map))
      throw new Error('Cloak voice publication catalog is invalid.')
    for (const publication of participant.trackPublications.values()) {
      if (publication.track !== track) continue
      if (identity !== null || typeof participant.identity !== 'string' || !participant.identity)
        throw new Error('Cloak voice track has an invalid or ambiguous participant.')
      identity = participant.identity
    }
  }
  if (identity === null) throw new Error('Cloak voice track has no current participant.')
  return identity
}

// A context epoch owns one uninterrupted receiver session. Credential-bearing
// SDK connection objects never cross the bridge; only the existing safe session
// projection and a fresh opaque identity leave this owner.
export function createVoiceContextPublisher({ getConnection, readSession, allowed, emitEvent }) {
  if ([getConnection, readSession, allowed, emitEvent].some(value => typeof value !== 'function'))
    throw new Error('Invalid Cloak voice context publisher.')
  let connection = null
  let sessionId = null
  let signature = null
  const publish = () => {
    const observed = getConnection()
    const usable = observed !== null && allowed(observed)
    const session = usable ? readSession() : { status: 'disconnected' }
    if (!usable) {
      connection = null
      sessionId = null
    } else if (observed !== connection) {
      connection = observed
      sessionId = randomUUID()
    }
    const envelope = { type: 'voice_context', sessionId, session }
    const nextSignature = JSON.stringify(envelope)
    if (nextSignature !== signature) {
      emitEvent(envelope)
      signature = nextSignature
    }
    return sessionId
  }
  return {
    publish,
    currentId() {
      const observed = getConnection()
      return observed !== null && observed === connection && allowed(observed) ? sessionId : null
    },
    invalidate() {
      connection = null
      sessionId = null
      const envelope = { type: 'voice_context', sessionId: null, session: { status: 'disconnected' } }
      const nextSignature = JSON.stringify(envelope)
      if (nextSignature !== signature) {
        emitEvent(envelope)
        signature = nextSignature
      }
    },
  }
}
