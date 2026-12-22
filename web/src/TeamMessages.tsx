// The Chat page's Team messages view (teamMessages.ts): the team's board and its tasks and direct messages, read-only.
// The newest page is read when the view opens and again whenever the snapshot's teamMessagesVersion changes (refreshKey),
// at most one read in flight and one more after it; older pages load on request. No polling.
import { useEffect, useRef, useState } from 'react'
import { api, failureText } from './appApi.ts'
import { formatDateTime } from './dateTime.ts'
import { catchDroppedFocus, keepingFocus } from './focusRestore.ts'
import {
  MAIN_SENDER, MAX_KEPT_TEAM_MESSAGES, decodeTeamMessagePage, teamMessageTime, teamMessagesPath, withNewestPage, withOlderPage,
  type TeamMessage, type TeamMessagePage,
} from './teamMessages.ts'

/** Bodies longer than this (characters or lines) are collapsed behind Show more. */
const COLLAPSED_CHARACTERS = 600
const COLLAPSED_LINES = 8

const participant = (name: string) => name === MAIN_SENDER ? 'Main' : name
const timeOf = (value: string) => teamMessageTime(value, new Date())

function MessageBody({ body }: { body: string }) {
  const [expanded, setExpanded] = useState(false)
  const long = body.length > COLLAPSED_CHARACTERS || body.split('\n').length > COLLAPSED_LINES
  return <>
    <p className={`team-message-body${long && !expanded ? ' collapsed' : ''}`}>{body}</p>
    {long && <button aria-expanded={expanded} className="team-message-more" onClick={() => setExpanded(value => !value)} type="button">
      {expanded ? 'Show less' : 'Show more'}</button>}
  </>
}

function MessageItem({ message }: { message: TeamMessage }) {
  const sender = <span className="team-message-sender">{participant(message.sender)}{message.senderRetired && ' (retired)'}</span>
  return <li className={`team-message ${message.kind}`}>
    <p className="team-message-meta">
      {message.kind === 'post'
        ? <><span className="team-message-number">#{message.number}</span>{sender}
          {message.replyTo !== null && <span>reply to #{message.replyTo}</span>}</>
        : <>{message.kind === 'task' && <span className="team-message-kind">Task</span>}{sender}
          <span><span aria-hidden="true">→ </span><span className="visually-hidden">to </span>{message.recipients.map(participant).join(', ')}</span></>}
      <time dateTime={message.createdAt} title={formatDateTime(message.createdAt)}>{timeOf(message.createdAt)}</time>
    </p>
    <MessageBody body={message.body} />
  </li>
}

export function TeamMessages({ conversationId, refreshKey }: {
  /** The team's root conversation. */
  conversationId: string
  /** Changes when the team's messages did (the snapshot's teamMessagesVersion): the newest page is read again. */
  refreshKey: unknown
}) {
  const [held, setHeld] = useState<TeamMessagePage | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [older, setOlder] = useState<{ loading: boolean; problem: string | null }>({ loading: false, problem: null })
  const [attempt, setAttempt] = useState(0)
  const read = useRef<{ controller: AbortController; inFlight: boolean; again: boolean } | null>(null)

  useEffect(() => {
    const controller = new AbortController()
    const state = { controller, inFlight: false, again: false }
    read.current = state
    setHeld(null); setProblem(null); setOlder({ loading: false, problem: null })
    return () => { controller.abort(); if (read.current === state) read.current = null }
  }, [conversationId, attempt])

  useEffect(() => {
    const state = read.current
    if (!state) return
    const readNewest = async () => {
      if (state.inFlight) { state.again = true; return }
      state.inFlight = true
      try {
        const page = decodeTeamMessagePage(await api<unknown>(teamMessagesPath(conversationId, null), { signal: state.controller.signal }))
        if (state.controller.signal.aborted) return
        setHeld(current => withNewestPage(current, page))
        setProblem(null)
      } catch (reason) {
        if (!state.controller.signal.aborted) setProblem(failureText(reason, 'The team messages could not be loaded.'))
      } finally {
        state.inFlight = false
        if (state.again && !state.controller.signal.aborted) { state.again = false; void readNewest() }
      }
    }
    void readNewest()
  }, [conversationId, attempt, refreshKey])

  const loadOlder = keepingFocus(async () => {
    const state = read.current
    const first = held?.items[0]
    if (!state || !first || older.loading) return
    setOlder({ loading: true, problem: null })
    try {
      const page = decodeTeamMessagePage(await api<unknown>(teamMessagesPath(conversationId, first), { signal: state.controller.signal }))
      if (state.controller.signal.aborted) return
      setHeld(current => current && withOlderPage(current, page))
      setOlder({ loading: false, problem: null })
    } catch (reason) {
      if (!state.controller.signal.aborted) setOlder({ loading: false, problem: failureText(reason, 'Older team messages could not be loaded.') })
    }
  }, { preventScroll: true })

  const posts = held?.items.filter(item => item.kind === 'post') ?? []
  const messages = held?.items.filter(item => item.kind !== 'post') ?? []
  const atBound = (held?.items.length ?? 0) >= MAX_KEPT_TEAM_MESSAGES
  return <div className="team-messages" onClick={catchDroppedFocus}>
    <p className="team-messages-note" role="note">The board and messages are read-only. The main agent talks with its team; ask it to relay.</p>
    {problem && <div className="subagent-view-problem" role="alert"><p>{problem}</p>
      <button className="secondary-button" onClick={() => setAttempt(value => value + 1)} type="button">Retry</button></div>}
    {!held && !problem && <p className="muted" role="status">Loading team messages…</p>}
    {held && <>
      {held.hasMore && <div className="team-messages-older">
        {atBound ? <p className="muted">Showing the newest {MAX_KEPT_TEAM_MESSAGES.toLocaleString('en-US')} team messages.</p>
          : <button className="secondary-button" disabled={older.loading} onClick={() => void loadOlder()} type="button">
            {older.loading ? 'Loading older messages…' : 'Load older messages'}</button>}
        {older.problem && <p role="alert">{older.problem}</p>}
      </div>}
      <section aria-labelledby="team-board-title" className="team-messages-section">
        <h4 id="team-board-title">Board <span>{posts.length}</span></h4>
        {posts.length === 0 ? <p className="muted">No board posts{held.hasMore ? ' in these messages' : ''}.</p>
          : <ol className="team-message-list">{posts.map(item => <MessageItem key={item.id} message={item} />)}</ol>}
      </section>
      <section aria-labelledby="team-direct-title" className="team-messages-section">
        <h4 id="team-direct-title">Messages <span>{messages.length}</span></h4>
        {messages.length === 0 ? <p className="muted">No tasks or messages{held.hasMore ? ' in these messages' : ''}.</p>
          : <ol className="team-message-list">{messages.map(item => <MessageItem key={item.id} message={item} />)}</ol>}
      </section>
    </>}
  </div>
}
