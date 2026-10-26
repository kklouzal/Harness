import { memo, useEffect, useRef, useState, type ReactNode } from 'react'
import type { Agent } from './appTypes.ts'
import type { CodingConversation, CodingMode, CodingProject, CodingSnapshot, CodingState, PullRequest } from './codingApi.ts'
import { aheadBehindLabel, branchStatusPresentation } from './codingModel.ts'
import { codingRowKey, createCodingRowLoader, type CodingProjects, type CodingRowDetails } from './codingHooks.ts'
import type { ContentLoader } from './contentLoader.ts'
import { CountBadge, useLoadedContent, WorkspaceEmptyState, WorkspaceHeader, WorkspaceRail } from './AppPrimitives.tsx'
import { Icon } from './icons.tsx'
import { workspaceClasses } from './viewArchitecture.ts'

type ProjectRailProps = {
  modeSwitch: ReactNode
  agents: Agent[]
  coding: CodingProjects
  selectedConversationId: string | null
  /** Live state of the selected coding conversation, which its rail row shows instead of a read. */
  selected: { snapshot: CodingSnapshot; mode: CodingMode; state: CodingState | null; pullRequest: PullRequest | null } | null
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
 * status, mode, ahead/behind and pull-request badges. Memoized like ConversationRail so
 * transcript streaming does not re-render it.
 */
export const ProjectRail = memo(function ProjectRail({
  modeSwitch, agents, coding, selectedConversationId, selected, openConversation, createProject, openSettings, newConversation,
  manageControls, notice, revealProjectId,
}: ProjectRailProps) {
  const { projects, conversations, upstreams, reloadProjects, reloadConversations, reloadUpstream } = coding
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set())
  // Owned by the mounted rail: an effect creates and disposes it (also across StrictMode's remount).
  const [rowLoader, setRowLoader] = useState<ContentLoader<CodingRowDetails> | null>(null)
  useEffect(() => {
    const loader = createCodingRowLoader()
    setRowLoader(loader)
    return () => loader.dispose()
  }, [])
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
    }
  }, [conversations, expanded, reloadConversations, reloadUpstream, upstreams])
  // The selected branch's list row follows its snapshot (mode, new checkpoints, status).
  const selectedKey = selected ? `${selected.snapshot.modeRevision}|${selected.snapshot.checkpointCount}|${selected.snapshot.worktreeState}` : null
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
      <button aria-haspopup="dialog" className="rail-action" onClick={createProject} type="button">
        <span className="rail-action-icon"><Icon name="plus" /></span>
        <span><strong>New project</strong><small>Empty, or copied from an agent workspace</small></span>
      </button>
      {notice}
      <div aria-label="Projects" className={`${workspaceClasses.list} project-list`} role="list">
        {projects?.status === 'loading' && <p className="muted" role="status">Loading projects…</p>}
        {projects?.status === 'failed' && <div className="rail-error" role="alert">
          <p>{projects.error}</p>
          <button className="secondary-button" onClick={reloadProjects} type="button">Retry</button>
        </div>}
        {projects?.status === 'loaded' && count === 0 && <WorkspaceEmptyState headingLevel="h3" title="No projects yet"
          description="A project is a git repository that Harness manages. Each coding conversation works on its own branch and worktree." />}
        {items.map(project => {
          const open = expanded.has(project.id)
          const list = conversations[project.id]
          const upstream = upstreams[project.id]
          const listed = list?.status === 'loaded' ? list.value : null
          return <section aria-labelledby={`project-${project.id}`} className="project-group" data-open={open || undefined} key={project.id} role="listitem">
            <div className="project-row">
              <button aria-controls={`project-${project.id}-conversations`} aria-expanded={open} className="project-toggle"
                id={`project-${project.id}`} onClick={() => toggle(project.id)} type="button">
                <Icon className="project-chevron" name="chevronRight" />
                <span className="project-copy">
                  <strong>{project.name}</strong>
                  <small>
                    <Icon name="branch" />{project.defaultBranch}
                    {upstream?.status === 'loaded' && upstream.value.configured
                      ? <> · {upstream.value.repositoryOwner}/{upstream.value.repositoryName}</> : null}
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
              {listed?.length === 0 && <p className="muted project-empty">No conversations yet. Each one starts its own branch from {project.defaultBranch}.</p>}
              {listed?.map(conversation => <CodingConversationRow
                agentName={agents.find(agent => agent.id === conversation.agentId)?.name ?? null}
                base={project.defaultBranch}
                conversation={conversation}
                key={conversation.conversationId}
                live={conversation.conversationId === selectedConversationId ? selected : null}
                loader={rowLoader}
                open={() => openConversation(conversation)}
                selected={conversation.conversationId === selectedConversationId}
              />)}
              <button aria-haspopup="dialog" className="project-new-conversation" disabled={project.state !== 'ready'}
                onClick={() => newConversation(project)} type="button">
                <Icon name="plus" /><span>New conversation</span>
              </button>
            </div>}
          </section>
        })}
      </div>
      {manageControls}
    </WorkspaceRail>
  )
})

function CodingConversationRow({ conversation, agentName, base, selected, live, loader, open }: {
  conversation: CodingConversation
  agentName: string | null
  base: string
  selected: boolean
  live: ProjectRailProps['selected']
  loader: ContentLoader<CodingRowDetails> | null
  open: () => void
}) {
  // Rows other than the selected one read their branch details once per activity change.
  const key = live || conversation.status !== 'active' ? null : codingRowKey(conversation)
  const loaded = useLoadedContent(loader, key)
  useEffect(() => { if (key !== null) loader?.request(key) }, [key, loader])
  const details = loaded?.status === 'loaded' ? loaded.value : null
  const ahead = live?.state?.git ? { ahead: live.state.git.ahead, behind: live.state.git.behind } : details
  const pullRequest = live ? live.pullRequest : details && details.pullRequest !== 'unavailable' ? details.pullRequest : null
  const status = branchStatusPresentation(conversation.status, pullRequest)
  const mode = live ? live.mode : conversation.mode
  return (
    <button aria-current={selected ? 'true' : undefined} className={`${workspaceClasses.row} coding-row`} onClick={open} type="button">
      <strong>{conversation.title ?? 'Untitled conversation'}</strong>
      <small className="coding-row-branch"><code>{conversation.branchName}</code>{agentName && <> · {agentName}</>}</small>
      <span className="coding-row-badges">
        <span className={`tone-badge tone-${status.tone}`}>{status.label}</span>
        {mode === 'plan' && <span className="tone-badge mode-badge" data-mode="plan">Plan</span>}
        {conversation.worktree.state === 'pending' && <span className="tone-badge tone-warning">Worktree pending</span>}
        {ahead && <span className="ahead-behind" title={aheadBehindLabel(ahead.ahead, ahead.behind, base)}>
          <span aria-hidden="true">↑{ahead.ahead} ↓{ahead.behind}</span>
          <span className="visually-hidden">{aheadBehindLabel(ahead.ahead, ahead.behind, base)}</span>
        </span>}
      </span>
    </button>
  )
}
