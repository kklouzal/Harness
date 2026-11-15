import { memo, type ReactElement } from 'react'
import {
  CHATTER_STATE_TEXT, LIVE_REASON_TEXT, SHADOW_REASON_TEXT, formatProbability, rosterText,
  type ChannelChatterItem, type ChatterDecision, type ChatterPlacement, type ChatterScore, type ChatterView,
} from './channelChatter.ts'
import { formatDateTime, formatTime } from './dateTime.ts'
import type { TranscriptInterleave } from './transcriptView.ts'

/** One decision of the three; a legacy or shadow decision that differs from what Harness did is marked. */
function Decision({ name, decision, reason, differs }: { name: string; decision: ChatterDecision | null; reason: string | null; differs: boolean }) {
  return <span className="chatter-decision" data-decision={decision ?? 'none'} data-differs={differs || undefined}>
    {name}: {decision ?? 'none'}{reason ? <span className="chatter-decision-reason"> ({reason})</span> : null}
    {differs && <span className="visually-hidden"> (differs from live)</span>}
  </span>
}

/** How Audience scored one message: whom it was for and the three decisions, with every person's probability on expand. */
export const ChatterScoreLine = memo(function ChatterScoreLine({ score }: { score: ChatterScore | null }) {
  if (score === null) return <p className="chatter-score chatter-score-none">Not scored</p>
  const { decisions } = score
  const legacyDiffers = decisions.legacy !== decisions.live
  const shadowDiffers = decisions.shadow !== null && decisions.shadow !== decisions.live
  const people = [...score.people].sort((left, right) => right.probability - left.probability)
  return <details className="chatter-score" data-disagrees={legacyDiffers || shadowDiffers || undefined}>
    <summary>
      {score.error !== null && <span className="chatter-score-error">Scoring failed</span>}
      {score.top && <span className="chatter-score-top" title="Whom Audience thinks the message was addressed to">
        For {score.top.label}{score.top.isAgent ? ' (agent)' : ''} {formatProbability(score.top.probability)}</span>}
      {score.agentProbability !== null && <span title="Probability that the message was addressed to the agent">
        agent {formatProbability(score.agentProbability)}</span>}
      {score.unclear !== null && <span title="Probability that the addressee is unclear">unclear {formatProbability(score.unclear)}</span>}
      {score.toGroup !== null && <span title="Probability that the message was addressed to the whole group">group {formatProbability(score.toGroup)}</span>}
      <span className="chatter-decisions">
        <Decision decision={decisions.live} differs={false} name="Live" reason={decisions.liveReason === 'audience' ? 'Audience' : null} />
        <Decision decision={decisions.legacy} differs={legacyDiffers} name="Legacy" reason={null} />
        <Decision decision={decisions.shadow} differs={shadowDiffers} name="Shadow" reason={null} />
      </span>
      {score.roster?.crowded && <span className="chatter-score-crowded" title="Too many people for Audience: its threshold does not admit such a message">crowded</span>}
    </summary>
    <div className="chatter-score-details">
      {people.length > 0 && <table>
        <caption className="visually-hidden">Probability per person</caption>
        <thead><tr><th scope="col">Person</th><th scope="col">Probability</th></tr></thead>
        <tbody>{people.map((person, index) => <tr key={index}>
          <th scope="row">{person.label}{person.isAgent && <span className="chatter-agent-tag"> (agent)</span>}</th>
          <td>{formatProbability(person.probability)}</td>
        </tr>)}</tbody>
      </table>}
      <dl>
        <div><dt>Live</dt><dd>{decisions.live} ({LIVE_REASON_TEXT[decisions.liveReason]})</dd></div>
        <div><dt>Legacy</dt><dd>{decisions.legacy} (name anywhere)</dd></div>
        <div><dt>Shadow</dt><dd>{decisions.shadow ?? 'none'}{decisions.shadowReason ? ` (${SHADOW_REASON_TEXT[decisions.shadowReason]})` : ''}</dd></div>
        {score.roster !== null && <div><dt>Roster</dt><dd>{rosterText(score.roster)}</dd></div>}
        <div><dt>Latency</dt><dd>{score.latencyMs === null ? 'none' : `${score.latencyMs.toFixed(1)} ms`}</dd></div>
        <div><dt>Release</dt><dd>{score.release}</dd></div>
        {score.error !== null && <div><dt>Error</dt><dd>{score.error}</dd></div>}
      </dl>
    </div>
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
    <ChatterScoreLine score={item.score} />
  </article>
})

/** The score of an admitted message, under the bubble it became. */
const ChatterAttached = memo(function ChatterAttached({ item }: { item: ChannelChatterItem }) {
  return <div className="chatter-attached" role="group" aria-label={`Audience score of ${item.speaker || 'this message'}`}>
    <span className="chatter-attached-label">Audience · <time dateTime={item.occurredAt}>{formatTime(item.occurredAt)}</time></span>
    <ChatterScoreLine score={item.score} />
  </div>
})

const entry = (key: string, child: ReactElement) => <div data-transcript-key={key} key={key}>{child}</div>

/** The chatter's history entries for renderTranscript: bubbles at their time, score lines after their messages, Load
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
