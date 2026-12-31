import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type Dispatch, type SetStateAction } from 'react'
import type { Agent } from './appTypes.ts'
import type { CodingConversation, CodingConversationRow, CodingMode, CodingProject, CodingSnapshot, CodingState, PullRequest } from './codingApi.ts'
import { aheadBehindLabel, branchStatusPresentation, codingReadOnly, isFinishedConversation, readShowFinished, storageKindLabel, writeShowFinished } from './codingModel.ts'
import { useAccountSession } from './AccountSessionContext.ts'
import { scopedStorage } from './accountStorage.ts'
import type { CodingExecution, CodingProjects } from './codingHooks.ts'
import { orderConversationsByActivity } from './conversationCreation.ts'
import { Icon } from './icons.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { onMousePress } from './earlyReads.ts'
import { catchDroppedFocus, focusableByScript, useFocusAfter } from './focusRestore.ts'

/** The projects listed before "All projects": the ones used last. */
const RECENT_PROJECTS = 5

export type ProjectSectionProps = {
  agents: Agent[]
  coding: CodingProjects
  execution: CodingExecution
  selectedConversationId: string | null
  /** Live state of the selected coding conversation, which its rail row shows instead of a read. */
  selected: {
    snapshot: CodingSnapshot; mode: CodingMode; state: CodingState | null; pullRequest: PullRequest | null
    /** A turn of it is queued or running. */
    running: boolean
    /** A question of the agent waits for the user's answer. */
    needsInput: boolean
  } | null
  openConversation: (conversation: CodingConversation) => void
  /** ConversationRail's, for a coding conversation's row. */
  pressConversation: (conversationId: string) => void
  openSettings: (project: CodingProject) => void
  newConversation: (project: CodingProject) => void
  /** A project to expand once (a newly created one). */
  revealProjectId: string | null
  /** The projects whose conversations are shown; kept while another view is open. */
  expanded: ReadonlySet<string>
  setExpanded: Dispatch<SetStateAction<ReadonlySet<string>>>
}

/**
 * The conversation list's Projects section: the projects used last, each expandable into its coding conversations with
 * branch, status, mode, working and needs-input state, ahead/behind and pull-request badges. Without a project there is
 * no section; the list's New project button starts one.
 */
export function ProjectSection({
  agents, coding, execution, selectedConversationId, selected, openConversation, pressConversation, openSettings, newConversation, revealProjectId, expanded, setExpanded,
}: ProjectSectionProps) {
  const { projects, conversations, upstreams, storage, reloadProjects, reloadConversations, readUpstream, checkStorage } = coding
  // "Show finished": merged and abandoned conversations can be hidden; the choice is this account's, in this browser.
  const { session } = useAccountSession()
  const preferences = useMemo(() => scopedStorage(() => window.localStorage, session.scope), [session.scope])
  const [showFinished, setShowFinished] = useState(() => readShowFinished(preferences))
  const chooseShowFinished = (shown: boolean) => { setShowFinished(shown); writeShowFinished(preferences, shown) }
  const selectedProjectId = selected?.snapshot.projectId ?? null
  const items = useMemo(() => projects?.status === 'loaded' ? orderConversationsByActivity(projects.value) : [], [projects])
  const [showAll, setShowAll] = useState(false)
  const focusAfterRead = useFocusAfter(projects?.status === 'loading')
  // The open conversation's project, and one just created, are listed however long ago the others were used.
  const listedProjects = showAll ? items : items.filter((project, index) => index < RECENT_PROJECTS || project.id === selectedProjectId || project.id === revealProjectId)

  // The selected conversation's project opens with it (restored sessions, notifications), and one just created once.
  const reveal = useCallback((projectId: string | null) => {
    if (projectId) setExpanded(current => current.has(projectId) ? current : new Set([...current, projectId]))
  }, [setExpanded])
  useLayoutEffect(() => reveal(selectedProjectId), [reveal, selectedProjectId])
  useLayoutEffect(() => reveal(revealProjectId), [reveal, revealProjectId])
  useEffect(() => {
    for (const projectId of expanded) {
      if (!conversations[projectId]) reloadConversations(projectId)
      if (!upstreams[projectId]) readUpstream(projectId)
      // A remote project's share state is read once when it is shown; refusals and polling keep it current.
      // Only a listed project's kind is known: a local project never gets a storage entry, so an
      // unlisted one (list loading or failed) would be read again on every re-run of this effect.
      const listed = items.find(project => project.id === projectId)
      if (!storage[projectId] && listed && listed.storageKind !== 'local') void checkStorage(projectId)
    }
  }, [checkStorage, conversations, expanded, items, readUpstream, reloadConversations, storage, upstreams])
  // The project's rows follow the selected conversation's snapshot: its mode, checkpoints and
  // rewinds, and the default branch commit (a fast-forward of main changes every row's counts);
  // and its turns and questions, so the list's working and needs-input state is current when
  // another conversation is selected.
  const selectedKey = selected ? [selected.snapshot.modeRevision, selected.snapshot.checkpointCount, selected.snapshot.worktreeState,
    selected.snapshot.worktreeError ?? '', selected.snapshot.pendingRewind?.rewindId ?? '', selected.snapshot.mainCommit ?? '',
    selected.running, selected.needsInput].join('|') : null
  const followed = useRef<{ projectId: string; key: string } | null>(null)
  useEffect(() => {
    if (!selectedProjectId || selectedKey === null) return
    const previous = followed.current
    followed.current = { projectId: selectedProjectId, key: selectedKey }
    // The first key of a selection is what the list read already shows; later ones are changes.
    if (previous?.projectId === selectedProjectId && previous.key !== selectedKey) reloadConversations(selectedProjectId)
  }, [reloadConversations, selectedKey, selectedProjectId])

  const toggle = (projectId: string) => setExpanded(current => {
    const next = new Set(current)
    if (!next.delete(projectId)) next.add(projectId)
    return next
  })
  const count = items.length
  if (projects?.status !== 'failed' && count === 0) return null
  return (
    <section aria-labelledby="projects-title" className="rail-section">
      <div className="rail-section-heading">
        <h3 className="context-label" id="projects-title">Projects</h3>
        {count > 0 && <label className="checkbox-label rail-filter" title="Also list merged and abandoned conversations">
          <input checked={showFinished} onChange={event => chooseShowFinished(event.target.checked)} type="checkbox" />
          <span>Show finished</span>
        </label>}
      </div>
      {execution.unsupported && count > 0 && <p className="coding-notice compact" role="status">
        {codingReadOnly}
      </p>}
      {projects?.status === 'failed' && <div className="rail-error" role="alert">
        <p>{projects.error}</p>
        <button className="secondary-button" onClick={() => {
          focusAfterRead(() => focusableByScript(document.getElementById('projects-title') ?? document.getElementById('chats-title')))
          reloadProjects()
        }} type="button">Retry</button>
      </div>}
      <div aria-label="Projects" role="list">
        {listedProjects.map(project => {
          const open = expanded.has(project.id)
          const list = conversations[project.id]
          const upstream = upstreams[project.id]
          const listed = list?.status === 'loaded' ? list.value : null
          const total = listed?.length ?? project.conversationCount
          const share = project.storageKind === 'local' ? null : storage[project.id] ?? null
          const offline = share?.state === 'offline'
          // The selected conversation is never hidden; the count badge keeps the total.
          const finishedHidden = showFinished ? 0 : (listed ?? []).filter(conversation =>
            conversation.conversationId !== selectedConversationId && isFinishedConversation(conversation.status, conversation.pullRequest)).length
          return <section aria-labelledby={`project-${project.id}`} className="project-group" data-open={open || undefined} key={project.id} onClick={catchDroppedFocus} role="listitem">
            <div className="project-row">
              <button aria-controls={open ? `project-${project.id}-conversations` : undefined} aria-expanded={open} className="project-toggle"
                id={`project-${project.id}`} onClick={() => toggle(project.id)} type="button">
                <Icon className="project-chevron" name="chevronRight" />
                <span className="project-copy">
                  <strong>{project.name}</strong>
                  <small>
                    {offline && <span className="tone-badge tone-danger project-storage-badge" title={share.reason ?? undefined}>
                      <Icon name="warning" />Offline</span>}
                    <Icon name="branch" /><span className="project-source">{project.defaultBranch}
                    {upstream?.status === 'loaded' && upstream.value.configured
                      ? <> · {upstream.value.repositoryOwner}/{upstream.value.repositoryName}</> : null}
                    {project.storageKind !== 'local' && <> · <abbr title={storageKindLabel[project.storageKind]}>{project.storageKind.toUpperCase()}</abbr></>}
                    {project.state === 'creating' && ' · creating…'}</span>
                  </small>
                </span>
                {total !== null && <span className="count-badge" aria-hidden="true">{total}</span>}
              </button>
              <button aria-haspopup="dialog" aria-label={`Settings for ${project.name}`} className="icon-button project-settings-button"
                onClick={() => openSettings(project)} title="Project settings" type="button"><Icon name="sliders" /></button>
            </div>
            {open && <div className="project-conversations" id={`project-${project.id}-conversations`}>
              {list?.status === 'loading' && <p className="muted" role="status">Loading conversations…</p>}
              {list?.status === 'failed' && <div className="rail-error" role="alert">
                <p>{list.error}</p>
                <button className="secondary-button" onClick={() => reloadConversations(project.id)} type="button">Retry</button>
              </div>}
              {offline && <p className="coding-notice danger compact project-offline-note">{share.reason ?? 'The share does not answer.'} New
                conversations wait until it answers.{' '}
                <button className="link-button" disabled={share.checking} onClick={() => void checkStorage(project.id, true)} type="button">
                  {share.checking ? 'Checking…' : 'Check now'}</button></p>}
              {listed?.length === 0 && <p className="muted project-empty">No conversations yet. Each one starts its own branch from {project.defaultBranch}.</p>}
              {!execution.unsupported && !execution.checking && <button aria-haspopup="dialog" className="project-new-conversation" disabled={project.state !== 'ready' || offline}
                onClick={() => newConversation(project)} title={offline ? 'A new conversation needs the project’s share, which is offline.' : undefined}
                type="button">
                <Icon name="plus" /><span>New conversation</span>
              </button>}
              {listed?.filter(conversation => showFinished || conversation.conversationId === selectedConversationId
                || !isFinishedConversation(conversation.status, conversation.pullRequest)).map(conversation => <CodingConversationRow
                agentName={agents.find(agent => agent.id === conversation.agentId)?.name ?? null}
                base={project.defaultBranch}
                conversation={conversation}
                key={conversation.conversationId}
                live={conversation.conversationId === selectedConversationId ? selected : null}
                open={() => openConversation(conversation)}
                press={() => pressConversation(conversation.conversationId)}
                selected={conversation.conversationId === selectedConversationId}
              />)}
              {finishedHidden > 0 && <button className="project-finished-hidden" onClick={() => chooseShowFinished(true)} type="button"
                title="Merged and abandoned conversations are hidden; show them again">{finishedHidden} finished hidden</button>}
            </div>}
          </section>
        })}
      </div>
      {(showAll ? count > RECENT_PROJECTS : listedProjects.length < count) && <button aria-expanded={showAll} className="link-button rail-more"
        onClick={() => setShowAll(!showAll)} type="button">{showAll ? 'Show recent projects only' : `All projects (${count})`}</button>}
    </section>
  )
}

/** Commits ahead of and behind the base branch: arrows on screen, the sentence for assistive technology. */
export function AheadBehind({ ahead, behind, base }: { ahead: number; behind: number; base: string }) {
  const label = aheadBehindLabel(ahead, behind, base)
  return <span className="ahead-behind" title={label}>
    <span aria-hidden="true">↑{ahead} ↓{behind}</span>
    <span className="visually-hidden">{label}</span>
  </span>
}

function CodingConversationRow({ conversation, agentName, base, selected, live, open, press }: {
  conversation: CodingConversationRow
  agentName: string | null
  base: string
  selected: boolean
  live: ProjectSectionProps['selected']
  open: () => void
  press: () => void
}) {
  // The selected row shows its live state; the others show what the list read reported.
  const ahead = live?.state?.git ? { ahead: live.state.git.ahead, behind: live.state.git.behind }
    : conversation.ahead !== null && conversation.behind !== null ? { ahead: conversation.ahead, behind: conversation.behind } : null
  const pullRequest = live?.pullRequest ?? conversation.pullRequest
  const status = branchStatusPresentation(conversation.status, pullRequest)
  const mode = live ? live.mode : conversation.mode
  const running = live ? live.running : conversation.running
  const needsInput = live ? live.needsInput : conversation.needsInput
  const worktree = live ? { state: live.snapshot.worktreeState, error: live.snapshot.worktreeError } : conversation.worktree
  return (
    <button aria-current={selected ? 'true' : undefined} className={`${workspaceClasses.row} coding-row`} onClick={open} onPointerDown={onMousePress(press)} type="button">
      <strong>{conversation.title ?? 'Untitled conversation'}</strong>
      <small className="coding-row-branch"><code>{conversation.branchName}</code>{agentName && <span>· {agentName}</span>}</small>
      <span className="coding-row-badges">
        <span className={`tone-badge tone-${status.tone}`}>{status.label}</span>
        {needsInput && <span className="tone-badge tone-warning" title="The agent asked a question and waits for your answer">Needs input</span>}
        {running && <span className="tone-badge tone-info" title="A turn is queued or running">Working</span>}
        {mode === 'plan' && <span className="tone-badge mode-badge" data-mode="plan">Plan</span>}
        {worktree.state === 'pending' && (worktree.error === null
          ? <span className="tone-badge tone-info">Preparing the files…</span>
          : <span className="tone-badge tone-warning">Files not ready</span>)}
        {ahead && <AheadBehind ahead={ahead.ahead} base={base} behind={ahead.behind} />}
      </span>
    </button>
  )
}
