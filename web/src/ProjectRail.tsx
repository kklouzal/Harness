import { memo, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import type { Agent } from './appTypes.ts'
import type { CodingConversation, CodingConversationRow, CodingMode, CodingProject, CodingSnapshot, CodingState, PullRequest } from './codingApi.ts'
import { branchStatusPresentation, codingAlternative, isFinishedConversation, readShowFinished, storageKindLabel, writeShowFinished } from './codingModel.ts'
import { useAccountSession } from './AccountSessionContext.ts'
import { scopedStorage } from './accountStorage.ts'
import { AheadBehind } from './CodingBar.tsx'
import type { CodingExecution, CodingProjects } from './codingHooks.ts'
import { CountBadge, WorkspaceEmptyState, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { Icon } from './icons.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { catchDroppedFocus, focusIfDropped, focusableByScript } from './focusRestore.ts'

type ProjectRailProps = {
  modeSwitch: ReactNode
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
  createProject: () => void
  openSettings: (project: CodingProject) => void
  newConversation: (project: CodingProject) => void
  /** Rename/delete of the selected conversation (shared with the conversation rail). */
  manageControls: ReactNode
  notice: ReactNode
  /** A project to expand once (a newly created one). */
  revealProjectId: string | null
}

/**
 * Coding mode's rail: projects, each expandable into its coding conversations with branch,
 * status, mode, working and needs-input state, ahead/behind and pull-request badges. Memoized
 * like ConversationRail so transcript streaming does not re-render it.
 */
export const ProjectRail = memo(function ProjectRail({
  modeSwitch, agents, coding, execution, selectedConversationId, selected, openConversation, createProject, openSettings, newConversation,
  manageControls, notice, revealProjectId,
}: ProjectRailProps) {
  const { projects, conversations, upstreams, storage, reloadProjects, reloadConversations, reloadUpstream, checkStorage } = coding
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set())
  // "Show finished": merged and abandoned conversations can be hidden; the choice is this account's, in this browser.
  const { session } = useAccountSession()
  const preferences = useMemo(() => scopedStorage(() => window.localStorage, session.scope), [session.scope])
  const [showFinished, setShowFinished] = useState(() => readShowFinished(preferences))
  const chooseShowFinished = (shown: boolean) => { setShowFinished(shown); writeShowFinished(preferences, shown) }
  const selectedProjectId = selected?.snapshot.projectId ?? null
  const revealId = revealProjectId ?? selectedProjectId
  const items = projects?.status === 'loaded' ? projects.value : []

  // The selected conversation's project opens with it (restored sessions, notifications).
  const [revealed, setRevealed] = useState<string | null>(null)
  if (revealId && revealed !== revealId) {
    setRevealed(revealId)
    if (!expanded.has(revealId)) setExpanded(new Set([...expanded, revealId]))
  }
  useEffect(() => {
    for (const projectId of expanded) {
      if (!conversations[projectId]) reloadConversations(projectId)
      if (!upstreams[projectId]) reloadUpstream(projectId)
      // A remote project's share state is read once when it is shown; refusals and polling keep it current.
      // Only a listed project's kind is known: a local project never gets a storage entry, so an
      // unlisted one (list loading or failed) would be read again on every re-run of this effect.
      const listed = items.find(project => project.id === projectId)
      if (!storage[projectId] && listed && listed.storageKind !== 'local') void checkStorage(projectId)
    }
  }, [checkStorage, conversations, expanded, items, reloadConversations, reloadUpstream, storage, upstreams])
  // The project's rows follow the selected conversation's snapshot: its mode, checkpoints and
  // rewinds, and the default branch commit (a fast-forward of main changes every row's counts);
  // and its turns and questions, so the list's working and needs-input state is current when
  // another conversation is selected.
  const selectedKey = selected ? [selected.snapshot.modeRevision, selected.snapshot.checkpointCount, selected.snapshot.worktreeState,
    selected.snapshot.pendingRewind?.rewindId ?? '', selected.snapshot.mainCommit ?? '', selected.running, selected.needsInput].join('|') : null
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
  return (
    <WorkspaceRail className="project-rail" labelledBy="projects-title">
      <WorkspaceHeader
        actions={<CountBadge count={count} label={`${count} ${count === 1 ? 'project' : 'projects'}`} />}
        title="Projects"
        titleId="projects-title"
      />
      {modeSwitch}
      {count > 0 && <label className="checkbox-label rail-filter">
        <input checked={showFinished} onChange={event => chooseShowFinished(event.target.checked)} type="checkbox" />
        <span>Show finished</span>
      </label>}
      {execution.unsupported ? <p className="coding-notice compact" role="status">
        {count > 0 ? 'Open a project below to read its conversations. Creating a new branch requires Kubernetes.' : codingAlternative}
      </p> : !execution.checking && <button aria-haspopup="dialog" className="rail-action" onClick={createProject} type="button">
        <span className="rail-action-icon"><Icon name="plus" /></span>
        <span><strong>New project</strong><small>Empty, from an agent’s files or one of its conversations, or cloned from GitHub</small></span>
      </button>}
      {notice}
      {/* Status lines stay outside the list: a list owns only its items. */}
      {projects?.status === 'loading' && <p className="muted" role="status">Loading projects…</p>}
      {projects?.status === 'failed' && <div className="rail-error" role="alert">
        <p>{projects.error}</p>
        <button className="secondary-button" onClick={() => { reloadProjects(); focusIfDropped(() => focusableByScript(document.getElementById('projects-title'))) }} type="button">Retry</button>
      </div>}
      {!execution.unsupported && !execution.checking && projects?.status === 'loaded' && count === 0 && <WorkspaceEmptyState headingLevel="h3" title="No projects yet"
        description="Choose New project to start from scratch, copy an agent folder or clone from GitHub. Each conversation gets its own Git branch." />}
      <div aria-label="Projects" className={`${workspaceClasses.list} project-list`} role="list">
        {items.map(project => {
          const open = expanded.has(project.id)
          const list = conversations[project.id]
          const upstream = upstreams[project.id]
          const listed = list?.status === 'loaded' ? list.value : null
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
                    <Icon name="branch" />{project.defaultBranch}
                    {upstream?.status === 'loaded' && upstream.value.configured
                      ? <> · {upstream.value.repositoryOwner}/{upstream.value.repositoryName}</> : null}
                    {project.storageKind !== 'local' && <> · <abbr title={storageKindLabel[project.storageKind]}>{project.storageKind.toUpperCase()}</abbr></>}
                    {project.state === 'creating' && ' · creating…'}
                  </small>
                </span>
                {listed && <span className="count-badge" aria-hidden="true">{listed.length}</span>}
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
                selected={conversation.conversationId === selectedConversationId}
              />)}
              {finishedHidden > 0 && <button className="project-finished-hidden" onClick={() => chooseShowFinished(true)} type="button"
                title="Merged and abandoned conversations are hidden; show them again">{finishedHidden} finished hidden</button>}
            </div>}
          </section>
        })}
      </div>
      {manageControls}
    </WorkspaceRail>
  )
})

function CodingConversationRow({ conversation, agentName, base, selected, live, open }: {
  conversation: CodingConversationRow
  agentName: string | null
  base: string
  selected: boolean
  live: ProjectRailProps['selected']
  open: () => void
}) {
  // The selected row shows its live state; the others show what the list read reported.
  const ahead = live?.state?.git ? { ahead: live.state.git.ahead, behind: live.state.git.behind }
    : conversation.ahead !== null && conversation.behind !== null ? { ahead: conversation.ahead, behind: conversation.behind } : null
  const pullRequest = live?.pullRequest ?? conversation.pullRequest
  const status = branchStatusPresentation(conversation.status, pullRequest)
  const mode = live ? live.mode : conversation.mode
  const running = live ? live.running : conversation.running
  const needsInput = live ? live.needsInput : conversation.needsInput
  return (
    <button aria-current={selected ? 'true' : undefined} className={`${workspaceClasses.row} coding-row`} onClick={open} type="button">
      <strong>{conversation.title ?? 'Untitled conversation'}</strong>
      <small className="coding-row-branch"><code>{conversation.branchName}</code>{agentName && <> · {agentName}</>}</small>
      <span className="coding-row-badges">
        <span className={`tone-badge tone-${status.tone}`}>{status.label}</span>
        {needsInput && <span className="tone-badge tone-warning" title="The agent asked a question and waits for your answer">Needs input</span>}
        {running && <span className="tone-badge tone-info" title="A turn is queued or running">Working</span>}
        {mode === 'plan' && <span className="tone-badge mode-badge" data-mode="plan">Plan</span>}
        {conversation.worktree.state === 'pending' && <span className="tone-badge tone-warning">Worktree pending</span>}
        {ahead && <AheadBehind ahead={ahead.ahead} base={base} behind={ahead.behind} />}
      </span>
    </button>
  )
}
