import { memo, type ReactElement } from 'react'
import {
  CHATTER_STATE_TEXT, LIVE_REASON_TEXT, formatProbability,
  type ChannelChatterItem, type ChatterPlacement, type ChatterView,
} from './channelChatter.ts'
import { formatDateTime, formatTime } from './dateTime.ts'
import type { TranscriptInterleave } from './transcriptView.ts'

/** The live decision is available even when no Sidechat score was recorded. */
const ChatterDecisionLine = memo(function ChatterDecisionLine({ decision, score }: Pick<ChannelChatterItem, 'decision' | 'score'>) {
  const live = <><span className="chatter-decision" data-decision={decision.live}>Live: {decision.live}</span>
    {' '}{LIVE_REASON_TEXT[decision.reason]}</>
  if (score === null) return <p className="chatter-score">{live}</p>
  return <details className="chatter-score">
    <summary>{live}</summary>
    <dl className="chatter-score-details">
      <div><dt>Sidechat outcome</dt><dd>{score.outcome.replaceAll('_', ' ')}</dd></div>
      {score.probability !== null && <div><dt>Reply probability</dt><dd>{formatProbability(score.probability)}</dd></div>}
      {score.inferenceMs !== null && <div><dt>Inference time</dt><dd>{score.inferenceMs.toFixed(1)} ms</dd></div>}
      <div><dt>Model revision</dt><dd>{score.modelRevision}</dd></div>
    </dl>
  </details>
})

/** Another person's message in the channel: gray while it did not reach the model. */
export const ChatterBubble = memo(function ChatterBubble({ item }: { item: ChannelChatterItem }) {
  const speaker = item.speaker || 'Someone'
  return <article aria-label={`${speaker}: ${CHATTER_STATE_TEXT[item.state]}`} className="chatter-bubble" data-state={item.state}>
    <div className="message-header">
      <span className="message-label"><strong>{speaker}</strong>
        <span className="chatter-state">{CHATTER_STATE_TEXT[item.state]}</span>
        <span>{item.channelMode === 'voice' ? 'voice' : 'text'}</span></span>
      <time dateTime={item.occurredAt}>{formatDateTime(item.occurredAt)}</time>
    </div>
    {item.text === null ? <p className="chatter-pruned">Text no longer kept</p> : <p className="plain-message-body">{item.text}</p>}
    <ChatterDecisionLine decision={item.decision} score={item.score} />
  </article>
})

/** The decision for an admitted message, under the bubble it became. */
const ChatterAttached = memo(function ChatterAttached({ item }: { item: ChannelChatterItem }) {
  return <div className="chatter-attached" role="group" aria-label={`Reply decision for ${item.speaker || 'this message'}`}>
    <span className="chatter-attached-label"><time dateTime={item.occurredAt}>{formatTime(item.occurredAt)}</time></span>
    <ChatterDecisionLine decision={item.decision} score={item.score} />
  </div>
})

const entry = (key: string, child: ReactElement) => <div data-transcript-key={key} key={key}>{child}</div>

/** The chatter's history entries for renderTranscript: bubbles at their time, reply decisions below their messages, Load
 * earlier before the oldest shown bubble, and the read's status first. */
export function chatterInterleave(placement: ChatterPlacement, view: ChatterView): TranscriptInterleave {
  const standalone = (item: ChannelChatterItem) => entry(`chatter:${item.eventId}`, <ChatterBubble item={item} />)
  const leading: ReactElement[] = []
  const status = view.error !== null
    ? <p className="error" role="alert">Channel chatter could not be read: {view.error}{' '}
      <button className="link-button" onClick={view.retry} type="button">Retry</button></p>
    : view.loading ? <p className="muted" role="status">Reading channel chatter…</p> : null
  if (status) leading.push(entry('chatter:status', <div className="chatter-status">{status}</div>))
  const earlier = !view.complete && !view.loading && placement.hiddenOlder === 0
    ? entry('chatter:earlier', <div className="chatter-earlier">
      <button className="secondary-button" disabled={view.loadingEarlier} onClick={view.loadEarlier} type="button">
        {view.loadingEarlier ? 'Loading earlier channel chatter…' : 'Load earlier channel chatter'}</button></div>)
    : null
  const before = new Map<string, ReactElement[]>()
  for (const [key, items] of placement.before) {
    const elements = items.map(standalone)
    if (earlier && items[0] === placement.oldestShown) elements.unshift(earlier)
    before.set(key, elements)
  }
  const after = new Map<string, ReactElement[]>()
  for (const [key, items] of placement.after) after.set(key, items.map((item) => entry(`chatter:${item.eventId}`, <ChatterAttached item={item} />)))
  const trailing = placement.trailing.map(standalone)
  if (earlier) {
    if (placement.trailing[0] !== undefined && placement.trailing[0] === placement.oldestShown) trailing.unshift(earlier)
    else if (placement.oldestShown === null) leading.push(earlier)
  }
  return { leading, before, after, trailing }
}
