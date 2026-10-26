import { useEffect, useId, useState, type FormEvent, type ReactNode } from 'react'
import { api, jsonRequest } from './appApi.ts'
import type { Agent } from './appTypes.ts'
import {
  codingConversationBody, codingPaths, decodeCodingConversationCreated, defaultBranchBody, decodeProject, decodeProjectCreated, decodeStorageReport,
  decodeUpstream, decodeUpstreamSync, emptyProjectDraft, MAX_CODING_TITLE_LENGTH, MAX_IMPORT_PATH_LENGTH, MAX_PROJECT_NAME_LENGTH,
  projectCreateBody, projectSettingsDraft, projectUpdateBody, upstreamDraft, upstreamRequestBody,
  type CodingCheckpoint, type CodingConversationCreated, type CodingProject, type ProjectCreated, type ProjectDraft,
  type ProjectSettingsDraft, type StorageReport, type UpstreamDraft, type UpstreamSyncResult, type UpstreamView,
} from './codingApi.ts'
import { fetchIntervals, storageKindLabel, storageUsage } from './codingModel.ts'
import { failureText, type Loadable } from './codingHooks.ts'
import { decodeProviderModelCatalog, providerModelLabel, type ProviderModelCatalog } from './providerSelection.ts'
import type { ProviderRecord } from './providerRegistry.ts'
import type { ProjectSettingsTab } from './CodingBar.tsx'
import { ConfirmButton, Dialog } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { readLanguagePackCatalog, type LanguagePackCatalog } from './languagePacks.ts'
import { Icon } from './icons.tsx'

// Project creation -----------------------------------------------------------------------------

/** New project: an empty repository, or a copy of a folder of an agent workspace (never moved). */
export function ProjectCreateDialog({ agents, defaultAgentId, created, close }: {
  agents: readonly Agent[]
  defaultAgentId: string
  /** With the notice text describing what was created and copied. */
  created: (result: ProjectCreated, summary: string) => void
  close: () => void
}) {
  const [draft, setDraft] = useState<ProjectDraft>(() => emptyProjectDraft(defaultAgentId))
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const set = (change: Partial<ProjectDraft>) => setDraft(current => ({ ...current, ...change }))
  const formId = useId()
  async function submit(event: FormEvent) {
    event.preventDefault()
    setError(null)
    let body: ReturnType<typeof projectCreateBody>
    try { body = projectCreateBody(draft) } catch (failure) { setError(failureText(failure, 'Check the project.')); return }
    setBusy(true)
    try {
      const result = decodeProjectCreated(await api<unknown>(codingPaths.projects, jsonRequest(body)))
      created(result, importSummary(result))
      close()
    } catch (failure) {
      setError(failureText(failure, 'The project was not created.'))
      setBusy(false)
    }
  }
  return <Dialog busy={busy} description="A git repository that Harness manages. Every coding conversation gets its own branch and worktree."
    onClose={close} title="New project"
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy} form={formId} type="submit">
        {busy ? draft.source === 'clone' ? 'Cloning from GitHub…' : 'Creating…' : 'Create project'}</button>
    </>}>
    <form className="dialog-form" id={formId} onSubmit={submit}>
      <label>Name
        <input data-autofocus disabled={busy} maxLength={MAX_PROJECT_NAME_LENGTH} onChange={event => set({ name: event.target.value })}
          required value={draft.name} /></label>
      <fieldset className="choice-group" disabled={busy}>
        <legend>Start from</legend>
        <label className="choice-card">
          <input checked={draft.source === 'empty'} name="project-source" onChange={() => set({ source: 'empty' })} type="radio" />
          <span><strong>An empty repository</strong><small>The default branch starts with an empty commit.</small></span>
        </label>
        <label className="choice-card">
          <input checked={draft.source === 'import'} name="project-source" onChange={() => set({ source: 'import' })} type="radio" />
          <span><strong>A copy of an agent workspace</strong>
            <small>Copies a folder into the new repository; the agent workspace is left untouched.</small></span>
        </label>
        <label className="choice-card">
          <input checked={draft.source === 'clone'} name="project-source" onChange={() => set({ source: 'clone' })} type="radio" />
          <span><strong>A clone of a GitHub repository</strong>
            <small>Starts from the repository’s default branch, with the repository as the project’s upstream for pull requests.</small></span>
        </label>
      </fieldset>
      {draft.source === 'clone' && <div className="dialog-grid">
        <label className="dialog-grid-wide">Repository URL
          <input disabled={busy} onChange={event => set({ cloneUrl: event.target.value })} placeholder="https://github.com/OWNER/REPOSITORY"
            required spellCheck={false} type="url" value={draft.cloneUrl} /></label>
        <label className="dialog-grid-wide">Access token (optional for a public repository)
          <input autoComplete="off" disabled={busy} onChange={event => set({ cloneToken: event.target.value })} placeholder="github_pat_…"
            spellCheck={false} type="password" value={draft.cloneToken} /></label>
        <small className="dialog-grid-wide">Write-only: stored encrypted for this project and never shown again; agents never see it. Pull requests need a
          fine-grained token for this repository with <strong>Contents</strong> and <strong>Pull requests</strong> read and write.</small>
      </div>}
      {draft.source === 'import' && <div className="dialog-grid">
        <label>Agent workspace
          <select disabled={busy} onChange={event => set({ importAgentId: event.target.value })} required value={draft.importAgentId}>
            {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
          </select></label>
        <label>Folder
          <input disabled={busy} maxLength={MAX_IMPORT_PATH_LENGTH} onChange={event => set({ importPath: event.target.value })}
            placeholder="Whole workspace" spellCheck={false} value={draft.importPath} /></label>
        <small className="dialog-grid-wide">A path relative to the workspace, such as <code>projects/site</code>. Links are copied as links;
          runtime folders (<code>.home</code>, <code>.tmp</code>, <code>.tools</code>, Harness inboxes) and nested repositories are skipped.</small>
      </div>}
      <label>Default agent
        <select disabled={busy} onChange={event => set({ defaultAgentId: event.target.value })} value={draft.defaultAgentId}>
          <option value="">No default (choose per conversation)</option>
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        </select></label>
      {draft.source !== 'clone' && <details className="dialog-more">
        <summary>More options</summary>
        <label>Default branch
          <input disabled={busy} maxLength={63} onChange={event => set({ defaultBranch: event.target.value })} spellCheck={false}
            value={draft.defaultBranch} /></label>
        <small>The branch conversations start from; Harness never commits to it. A project without a GitHub upstream can rename it later in its settings.</small>
        <label className="checkbox-label dialog-checkbox">
          <input checked={draft.addDefaultIgnores} disabled={busy} onChange={event => set({ addDefaultIgnores: event.target.checked })} type="checkbox" />
          <span><strong>Add language-pack ignores to .gitignore</strong>
            <small>Appends the ignore patterns of the installed language packs (build outputs, caches) in the first commit.</small></span>
        </label>
      </details>}
      {error && <p className="error" role="alert">{error}</p>}
    </form>
  </Dialog>
}

/** The rail notice after a project was created (and, for an import, what was copied). */
function importSummary(result: ProjectCreated): string {
  const report = result.import
  if (!report) return `Project “${result.project.name}” created.`
  const skipped = report.skippedRuntime + report.skippedRepositories + report.skippedSpecial
  return `Project “${result.project.name}” created: copied ${report.files.toLocaleString()} ${report.files === 1 ? 'file' : 'files'}`
    + ` (${compactByteCount(report.bytes)})${report.symbolicLinks ? ` and ${report.symbolicLinks} links` : ''}`
    + (skipped ? `; skipped ${skipped} runtime, repository or special ${skipped === 1 ? 'entry' : 'entries'}.` : '.')
}

// New coding conversation ----------------------------------------------------------------------

export function CodingConversationDialog({ project, agents, defaultAgentId, fork, created, close }: {
  project: CodingProject
  agents: readonly Agent[]
  defaultAgentId: string
  fork: { checkpoint: CodingCheckpoint; conversationTitle: string } | null
  created: (result: CodingConversationCreated) => void
  close: () => void
}) {
  const [title, setTitle] = useState('')
  const [agentId, setAgentId] = useState(project.defaultAgentId ?? defaultAgentId)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const formId = useId()
  async function submit(event: FormEvent) {
    event.preventDefault()
    setError(null)
    let body: ReturnType<typeof codingConversationBody>
    try { body = codingConversationBody({ title, agentId, forkFromCheckpointId: fork?.checkpoint.id ?? null }) }
    catch (failure) { setError(failureText(failure, 'Check the conversation.')); return }
    setBusy(true)
    try {
      const result = decodeCodingConversationCreated(await api<unknown>(codingPaths.conversations(project.id), jsonRequest(body)), project.id)
      created(result)
      close()
    } catch (failure) {
      setError(failureText(failure, 'The conversation was not created.'))
      setBusy(false)
    }
  }
  return <Dialog busy={busy} description={`In ${project.name}`} onClose={close} size="small"
    title={fork ? 'Fork a new conversation' : 'New coding conversation'}
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={close} type="button">Cancel</button>
      <button className="primary-button" disabled={busy} form={formId} type="submit">{busy ? 'Creating…' : 'Create conversation'}</button>
    </>}>
    <form className="dialog-form" id={formId} onSubmit={submit}>
      <label>Title
        <input data-autofocus disabled={busy} maxLength={MAX_CODING_TITLE_LENGTH} onChange={event => setTitle(event.target.value)}
          placeholder="New coding conversation" value={title} /></label>
      <small>The branch name is derived from the title.</small>
      <label>Agent
        <select disabled={busy} onChange={event => setAgentId(event.target.value)} required value={agentId}>
          {!agents.some(agent => agent.id === agentId) && <option value="">Choose an agent</option>}
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}{agent.id === project.defaultAgentId ? ' (project default)' : ''}</option>)}
        </select></label>
      <div className="dialog-facts">
        <p><Icon name="branch" /><span>{fork
          ? <>Starts at checkpoint #{fork.checkpoint.sequence} of “{fork.conversationTitle}”.</>
          : <>Starts from the latest <code>{project.defaultBranch}</code>.</>}</span></p>
        <p><Icon name="sparkles" /><span>{project.defaultModel
          ? <>Uses the project’s pinned model <code>{project.defaultModel}</code>; you can switch it in the conversation.</>
          : <>Uses your default chat model; you can switch it in the conversation.</>}</span></p>
      </div>
      {error && <p className="error" role="alert">{error}</p>}
    </form>
  </Dialog>
}

// Project settings ----------------------------------------------------------------------------

const settingsTabs: readonly { id: ProjectSettingsTab; label: string }[] = [
  { id: 'general', label: 'General' }, { id: 'github', label: 'GitHub' }, { id: 'storage', label: 'Storage' }, { id: 'project', label: 'Delete' },
]

export function ProjectSettingsDialog({ project, agents, providers, upstream, initialTab, saved, upstreamChanged, reloadUpstream, deleted,
  openRules, close }: {
  project: CodingProject
  agents: readonly Agent[]
  /** Enabled chat providers. */
  providers: readonly ProviderRecord[]
  upstream: Loadable<UpstreamView> | undefined
  initialTab: ProjectSettingsTab
  saved: (project: CodingProject) => void
  upstreamChanged: (view: UpstreamView) => void
  reloadUpstream: () => void
  deleted: (projectId: string) => void
  openRules: (project: CodingProject) => void
  close: () => void
}) {
  const [tab, setTab] = useState(initialTab)
  const [draft, setDraft] = useState<ProjectSettingsDraft>(() => projectSettingsDraft(project))
  const [saving, setSaving] = useState(false)
  const [notice, setNotice] = useState<{ tone: 'success' | 'error'; text: string } | null>(null)
  const baseId = useId()
  const dirty = JSON.stringify(draft) !== JSON.stringify(projectSettingsDraft(project))
  async function save() {
    setNotice(null)
    let body: ReturnType<typeof projectUpdateBody>
    try { body = projectUpdateBody(draft, project.revision) } catch (failure) {
      setNotice({ tone: 'error', text: failureText(failure, 'Check the settings.') }); return
    }
    setSaving(true)
    try {
      const updated = decodeProject(await api<unknown>(codingPaths.project(project.id), jsonRequest(body, 'PUT')))
      saved(updated)
      setDraft(projectSettingsDraft(updated))
      setNotice({ tone: 'success', text: 'Settings saved.' })
    } catch (failure) {
      setNotice({ tone: 'error', text: failureText(failure, 'The settings were not saved.') })
    } finally {
      setSaving(false)
    }
  }
  const savable = tab === 'general' || tab === 'storage'
  return <Dialog busy={saving} className="project-settings" description={project.name} onClose={close} size="large" title="Project settings"
    footer={savable ? <>
      {notice && <span className={notice.tone === 'success' ? 'dialog-footer-success' : 'dialog-footer-error'} role={notice.tone === 'error' ? 'alert' : 'status'}>
        {notice.text}</span>}
      <button className="secondary-button" disabled={saving} onClick={close} type="button">Close</button>
      <button className="primary-button" disabled={saving || !dirty} onClick={() => void save()} type="button">{saving ? 'Saving…' : 'Save changes'}</button>
    </> : undefined}>
    <div aria-label="Settings sections" className="dialog-tabs" role="tablist" onKeyDown={event => {
      const index = settingsTabs.findIndex(item => item.id === tab)
      const next = event.key === 'ArrowRight' ? (index + 1) % settingsTabs.length
        : event.key === 'ArrowLeft' ? (index + settingsTabs.length - 1) % settingsTabs.length
          : event.key === 'Home' ? 0 : event.key === 'End' ? settingsTabs.length - 1 : null
      if (next === null) return
      event.preventDefault()
      setTab(settingsTabs[next]!.id)
      document.getElementById(`${baseId}-${settingsTabs[next]!.id}`)?.focus()
    }}>
      {settingsTabs.map(item => <button aria-controls={`${baseId}-panel`} aria-selected={tab === item.id} id={`${baseId}-${item.id}`}
        key={item.id} onClick={() => setTab(item.id)} role="tab" tabIndex={tab === item.id ? 0 : -1} type="button">{item.label}</button>)}
    </div>
    <div aria-labelledby={`${baseId}-${tab}`} className="dialog-tab-panel" id={`${baseId}-panel`} role="tabpanel">
      {tab === 'general' && <GeneralSettings agents={agents} draft={draft} openRules={() => openRules(project)} project={project}
        providers={providers} saved={saved} saving={saving} setDraft={setDraft} upstream={upstream} />}
      {tab === 'github' && <UpstreamSettings changed={upstreamChanged} project={project} reload={reloadUpstream} upstream={upstream} />}
      {tab === 'storage' && <StorageSettings draft={draft} project={project} saving={saving} setDraft={setDraft} />}
      {tab === 'project' && <DeleteProject deleted={() => { deleted(project.id); close() }} project={project} />}
    </div>
  </Dialog>
}

function GeneralSettings({ project, agents, providers, draft, setDraft, saving, openRules, upstream, saved }: {
  project: CodingProject
  agents: readonly Agent[]
  providers: readonly ProviderRecord[]
  draft: ProjectSettingsDraft
  setDraft: (draft: ProjectSettingsDraft) => void
  saving: boolean
  openRules: () => void
  upstream: Loadable<UpstreamView> | undefined
  saved: (project: CodingProject) => void
}) {
  const [catalog, setCatalog] = useState<Loadable<ProviderModelCatalog> | null>(null)
  const providerId = draft.defaultProviderId
  useEffect(() => {
    if (!providerId) { setCatalog(null); return }
    const controller = new AbortController()
    setCatalog({ status: 'loading' })
    const current = draft.defaultModel ? `?model=${encodeURIComponent(draft.defaultModel)}` : ''
    api<unknown>(`/api/providers/${encodeURIComponent(providerId)}/models${current}`, { signal: controller.signal })
      .then(value => setCatalog({ status: 'loaded', value: decodeProviderModelCatalog(value) }))
      .catch(failure => { if (!controller.signal.aborted) setCatalog({ status: 'failed', error: failureText(failure, 'Models could not be listed.') }) })
    return () => controller.abort()
    // The catalog follows the provider; the current model only names itself in the read.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [providerId])
  const models = catalog?.status === 'loaded' && catalog.value.availability === 'available' ? catalog.value.models : null
  const set = (change: Partial<ProjectSettingsDraft>) => setDraft({ ...draft, ...change })
  return <fieldset className="dialog-form plain" disabled={saving}>
    <label>Name<input data-autofocus maxLength={MAX_PROJECT_NAME_LENGTH} onChange={event => set({ name: event.target.value })} required value={draft.name} /></label>
    <div className="dialog-facts">
      <DefaultBranch project={project} saved={saved} upstream={upstream} />
      <p><Icon name="folder" /><span>Stored on: {storageKindLabel[project.storageKind]}.</span></p>
    </div>
    <label>Default agent
      <select onChange={event => set({ defaultAgentId: event.target.value })} value={draft.defaultAgentId}>
        <option value="">No default (choose per conversation)</option>
        {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        {draft.defaultAgentId && !agents.some(agent => agent.id === draft.defaultAgentId) && <option value={draft.defaultAgentId}>Deleted agent</option>}
      </select></label>
    <div className="dialog-grid">
      <label>Default provider
        <select onChange={event => set({ defaultProviderId: event.target.value, defaultModel: '' })} value={draft.defaultProviderId}>
          <option value="">Your default chat provider</option>
          {providers.map(provider => <option key={provider.id} value={provider.id}>{provider.name}</option>)}
          {draft.defaultProviderId && !providers.some(provider => provider.id === draft.defaultProviderId) && <option value={draft.defaultProviderId}>Unavailable provider</option>}
        </select></label>
      <label>Default model
        {models
          ? <select disabled={!draft.defaultProviderId} onChange={event => set({ defaultModel: event.target.value })} value={draft.defaultModel}>
            <option value="">Provider default</option>
            {draft.defaultModel && !models.some(model => model.id === draft.defaultModel) && <option value={draft.defaultModel}>{draft.defaultModel} (not listed)</option>}
            {models.map(model => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}
          </select>
          : <input disabled={!draft.defaultProviderId} maxLength={500} onChange={event => set({ defaultModel: event.target.value })}
            placeholder={catalog?.status === 'loading' ? 'Loading models…' : 'Provider default'} spellCheck={false} value={draft.defaultModel} />}
      </label>
      {catalog?.status === 'failed' && <small className="dialog-grid-wide field-error">{catalog.error} Enter the model name instead.</small>}
    </div>
    <small>New conversations use this agent and model; any agent and model can still be chosen per conversation.</small>
    <LanguageSettings draft={draft} set={set} />
    <div className="dialog-link-row">
      <div><strong>Deny rules</strong><small>Project rules apply to every coding conversation here, with the repository’s <code>.harness/rules</code>.</small></div>
      <button className="secondary-button" onClick={openRules} type="button">Open in Settings → Rules</button>
    </div>
  </fieldset>
}

/**
 * The default branch, which conversations branch from and Harness never commits to. A local-only
 * project can rename it (refused by the server while a conversation is busy); with a GitHub
 * upstream it mirrors the repository's default branch and is renamed on GitHub.
 */
function DefaultBranch({ project, upstream, saved }: {
  project: CodingProject
  upstream: Loadable<UpstreamView> | undefined
  saved: (project: CodingProject) => void
}) {
  const [name, setName] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const mirrored = upstream?.status === 'loaded' && upstream.value.configured
  const known = upstream?.status === 'loaded'
  async function rename() {
    setError(null)
    let body: ReturnType<typeof defaultBranchBody>
    try { body = defaultBranchBody(name ?? '', project.revision) } catch (failure) { setError(failureText(failure, 'Check the name.')); return }
    setBusy(true)
    try {
      saved(decodeProject(await api<unknown>(codingPaths.defaultBranch(project.id), jsonRequest(body, 'PUT'))))
      setName(null)
    } catch (failure) {
      setError(failureText(failure, 'The default branch was not renamed.'))
    } finally {
      setBusy(false)
    }
  }
  if (name === null) return <p><Icon name="branch" /><span>Default branch <code>{project.defaultBranch}</code>{mirrored
    ? ': a read-only mirror of the GitHub repository’s default branch; rename it on GitHub.'
    : ': conversations branch from it; Harness never commits to it.'}
    {known && !mirrored && <> <button className="ghost-button inline-rename" disabled={project.state !== 'ready'} onClick={() => setName(project.defaultBranch)}
      type="button">Rename</button></>}</span></p>
  return <div className="default-branch-rename">
    <label>New default branch name
      <input data-autofocus disabled={busy} maxLength={63} onChange={event => setName(event.target.value)}
        spellCheck={false} value={name} /></label>
    <small>Renames <code>{project.defaultBranch}</code> in the repository. Every conversation compares against the new name from its next
      turn; it is refused while a conversation is working.</small>
    <div className="dialog-actions">
      <button className="secondary-button" disabled={busy} onClick={() => { setName(null); setError(null) }} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || name.trim() === project.defaultBranch} onClick={() => void rename()}
        type="button">{busy ? 'Renaming…' : 'Rename branch'}</button>
    </div>
    {error && <p className="error" role="alert">{error}</p>}
  </div>
}

/** docs/language-packs.md#project-settings: which installed packs apply here and the format switch. */
function LanguageSettings({ draft, set }: { draft: ProjectSettingsDraft; set: (change: Partial<ProjectSettingsDraft>) => void }) {
  const [catalog, setCatalog] = useState<Loadable<LanguagePackCatalog>>({ status: 'loading' })
  useEffect(() => {
    const controller = new AbortController()
    api<unknown>('/api/language-packs', { signal: controller.signal })
      .then(value => setCatalog({ status: 'loaded', value: readLanguagePackCatalog(value) }))
      .catch(failure => { if (!controller.signal.aborted) setCatalog({ status: 'failed', error: failureText(failure, 'Language packs could not be listed.') }) })
    return () => controller.abort()
  }, [])
  const packs = catalog.status === 'loaded' ? catalog.value.packs : []
  const installed = packs.filter(pack => pack.installed !== null).map(pack => pack.id)
  const selected = draft.languagePacks
  const choices = [...new Set([...installed, ...selected ?? []])].sort()
  const label = (id: string) => packs.find(pack => pack.id === id)?.language ?? id
  const toggle = (id: string, on: boolean) =>
    set({ languagePacks: [...new Set([...(selected ?? []).filter(item => item !== id), ...on ? [id] : []])].sort() })
  return <fieldset className="choice-group">
    <legend>Language packs</legend>
    <label className="choice-card">
      <input checked={selected === null} name="project-language-packs" onChange={() => set({ languagePacks: null })} type="radio" />
      <span><strong>Every installed pack</strong>
        <small>Diagnostics after edits, code navigation and formatting from all packs in Settings → Language packs.</small></span>
    </label>
    <label className="choice-card">
      <input checked={selected !== null} name="project-language-packs" onChange={() => set({ languagePacks: [...installed].sort() })} type="radio" />
      <span><strong>Only selected packs</strong><small>Other packs give this project no diagnostics, navigation or formatting.</small></span>
    </label>
    {selected !== null && (choices.length === 0
      ? <small>{catalog.status === 'loading' ? 'Loading language packs…' : 'No language pack is installed.'}</small>
      : choices.map(id => <label className="checkbox-label dialog-checkbox" key={id}>
        <input checked={selected.includes(id)} onChange={event => toggle(id, event.target.checked)} type="checkbox" />
        <span><strong>{label(id)}</strong>{!installed.includes(id) && catalog.status === 'loaded' && <small>Not installed</small>}</span>
      </label>))}
    {catalog.status === 'failed' && <small className="field-error">{catalog.error}</small>}
    <label>Format after edits
      <select onChange={event => set({ formatOnEdit: event.target.value as ProjectSettingsDraft['formatOnEdit'] })} value={draft.formatOnEdit}>
        <option value="file">As the repository’s .harness/format.json says</option>
        <option value="on">Always, with each pack’s formatter</option>
        <option value="off">Never</option>
      </select></label>
  </fieldset>
}

function UpstreamSettings({ project, upstream, changed, reload }: {
  project: CodingProject
  upstream: Loadable<UpstreamView> | undefined
  changed: (view: UpstreamView) => void
  reload: () => void
}) {
  if (!upstream || upstream.status === 'loading') return <p className="muted" role="status">Reading the GitHub upstream…</p>
  if (upstream.status === 'failed') return <div className="pane-error" role="alert"><p>{upstream.error}</p>
    <button className="secondary-button" onClick={reload} type="button">Retry</button></div>
  return <UpstreamForm changed={changed} key={upstream.value.revision ?? 'new'} project={project} view={upstream.value} />
}

function UpstreamForm({ project, view, changed }: { project: CodingProject; view: UpstreamView; changed: (view: UpstreamView) => void }) {
  const [draft, setDraft] = useState<UpstreamDraft>(() => upstreamDraft(view))
  const [busy, setBusy] = useState<'save' | 'remove' | 'sync' | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [sync, setSync] = useState<UpstreamSyncResult | null>(null)
  const set = (change: Partial<UpstreamDraft>) => setDraft(current => ({ ...current, ...change }))
  const formId = useId()
  async function run(kind: 'save' | 'remove' | 'sync', work: () => Promise<void>) {
    setError(null); setBusy(kind)
    try { await work() } catch (failure) { setError(failureText(failure, 'GitHub did not accept the change.')) } finally { setBusy(null) }
  }
  const save = (event: FormEvent) => {
    event.preventDefault()
    void run('save', async () => {
      const body = upstreamRequestBody(draft, view.revision)
      const saved = decodeUpstream(await api<unknown>(codingPaths.upstream(project.id), jsonRequest(body, 'PUT')), project.id)
      setDraft(upstreamDraft(saved))
      changed(saved)
    })
  }
  const remove = () => void run('remove', async () => {
    await api<unknown>(`${codingPaths.upstream(project.id)}${view.revision ? `?expectedRevision=${view.revision}` : ''}`, { method: 'DELETE' })
    changed(decodeUpstream(await api<unknown>(codingPaths.upstream(project.id)), project.id))
  })
  const syncNow = () => void run('sync', async () => {
    setSync(decodeUpstreamSync(await api<unknown>(codingPaths.upstreamSync(project.id), { method: 'POST' })))
    changed(decodeUpstream(await api<unknown>(codingPaths.upstream(project.id)), project.id))
  })
  const interval = fetchIntervals.some(item => item.seconds === draft.fetchIntervalSeconds) ? fetchIntervals
    : [...fetchIntervals, { seconds: draft.fetchIntervalSeconds, label: `Every ${draft.fetchIntervalSeconds} seconds` }]
  const tokenStatus: ReactNode = !view.credentialStorageAvailable
    ? <span className="tone-badge tone-danger">Token storage unavailable on this server</span>
    : !view.credentialConfigured ? <span className="tone-badge tone-neutral">No token</span>
      : !view.credentialUsable ? <span className="tone-badge tone-danger">Saved token unusable: enter it again</span>
        : <span className="tone-badge tone-positive">Token saved{view.credentialExpiresAt
          ? ` · expires ${new Date(view.credentialExpiresAt).toLocaleDateString()}` : ''}</span>
  return <form className="dialog-form plain" id={formId} onSubmit={save}>
    <p className="muted">{view.configured
      ? <>Pull requests from this project go to <a href={view.url ?? undefined} rel="noopener noreferrer" target="_blank">
        {view.repositoryOwner}/{view.repositoryName} <Icon name="external" /></a>. Local <code>{project.defaultBranch}</code> mirrors its
        default branch; Harness never merges into it.</>
      : <>This project is local-only. Connect a GitHub repository to push conversation branches and open pull requests; merging happens on GitHub.</>}</p>
    <fieldset className="dialog-form plain" disabled={busy !== null}>
      <label>Repository URL
        <input onChange={event => set({ url: event.target.value })} placeholder="https://github.com/OWNER/REPOSITORY" required spellCheck={false}
          type="url" value={draft.url} /></label>
      <div className="dialog-grid">
        <label>Default branch on GitHub
          <input onChange={event => set({ defaultBranch: event.target.value })} placeholder="The repository’s default" spellCheck={false}
            value={draft.defaultBranch} /></label>
        <label>Branch prefix
          <input onChange={event => set({ branchPrefix: event.target.value })} placeholder={view.defaultBranchPrefix} spellCheck={false}
            value={draft.branchPrefix} /></label>
        <small className="dialog-grid-wide">Harness pushes only <code>{(draft.branchPrefix || view.defaultBranchPrefix)}&lt;conversation&gt;</code> branches,
          never the default branch.</small>
        <label>Sync from GitHub
          <select onChange={event => set({ fetchIntervalSeconds: event.target.value === '' ? null : Number(event.target.value) })}
            value={draft.fetchIntervalSeconds ?? ''}>
            {interval.map(item => <option key={item.seconds ?? 'manual'} value={item.seconds ?? ''}>{item.label}</option>)}
          </select></label>
        <label className="checkbox-label dialog-checkbox">
          <input checked={draft.autoUpdatePullRequests} onChange={event => set({ autoUpdatePullRequests: event.target.checked })} type="checkbox" />
          <span><strong>Update open pull requests after each turn</strong><small>Each new turn commit is pushed and the summary refreshed.</small></span>
        </label>
      </div>
      <fieldset className="token-field">
        <legend>Access token {tokenStatus}</legend>
        {view.credentialConfigured && <div className="token-actions" role="radiogroup" aria-label="Saved token">
          {(['keep', 'replace', 'remove'] as const).map(action => <label className="checkbox-label" key={action}>
            <input checked={draft.credentialAction === action} name={`${formId}-token`} onChange={() => set({ credentialAction: action, token: '' })} type="radio" />
            <span>{action === 'keep' ? 'Keep the saved token' : action === 'replace' ? 'Replace it' : 'Remove it'}</span>
          </label>)}
        </div>}
        {draft.credentialAction === 'replace' && <label>{view.credentialConfigured ? 'New token' : 'Token'}
          <input autoComplete="off" disabled={!view.credentialStorageAvailable} onChange={event => set({ token: event.target.value })}
            placeholder="github_pat_…" spellCheck={false} type="password" value={draft.token} /></label>}
        <small>Write-only: Harness stores it encrypted and never shows it again, and agents never see it. Use a fine-grained token
          for this repository only, with <strong>Contents: Read and write</strong> and <strong>Pull requests: Read and write</strong>.
          A public repository can sync without one; pull requests need it.</small>
      </fieldset>
    </fieldset>
    {error && <p className="error" role="alert">{error}</p>}
    {view.lastFetch && <p className="muted dialog-note">Last sync <time dateTime={view.lastFetch.at}>{new Date(view.lastFetch.at).toLocaleString()}</time>
      {view.lastFetch.status ? ` · ${view.lastFetch.status.replaceAll('_', ' ')}` : ''}{view.lastFetch.error ? ` · ${view.lastFetch.error}` : ''}</p>}
    {sync && <p className={sync.status === 'diverged' ? 'coding-notice danger compact' : 'workspace-success'} role="status">{sync.message}</p>}
    <div className="dialog-actions">
      <button className="primary-button" disabled={busy !== null} type="submit">
        {busy === 'save' ? 'Verifying with GitHub…' : view.configured ? 'Save GitHub settings' : 'Connect repository'}</button>
      {view.configured && <button className="secondary-button" disabled={busy !== null} onClick={syncNow} type="button">
        <Icon name="refresh" />{busy === 'sync' ? 'Syncing…' : 'Sync from GitHub now'}</button>}
      {view.configured && <ConfirmButton className="danger-button" confirmLabel="Remove upstream" disabled={busy !== null}
        message="Removes the repository settings, the saved token and every branch record. Pull requests stay on GitHub."
        onConfirm={remove}>Remove upstream</ConfirmButton>}
    </div>
  </form>
}

function StorageSettings({ project, draft, setDraft, saving }: {
  project: CodingProject
  draft: ProjectSettingsDraft
  setDraft: (draft: ProjectSettingsDraft) => void
  saving: boolean
}) {
  const [report, setReport] = useState<Loadable<StorageReport>>({ status: 'loading' })
  const [refresh, setRefresh] = useState<{ attempt: number; measure: boolean }>({ attempt: 0, measure: false })
  useEffect(() => {
    const controller = new AbortController()
    setReport(current => current.status === 'loaded' ? current : { status: 'loading' })
    api<unknown>(codingPaths.storage(project.id, refresh.measure), { signal: controller.signal })
      .then(value => setReport({ status: 'loaded', value: decodeStorageReport(value) }))
      .catch(failure => { if (!controller.signal.aborted) setReport({ status: 'failed', error: failureText(failure, 'Storage could not be read.') }) })
    return () => controller.abort()
  }, [project.id, refresh])
  const value = report.status === 'loaded' ? report.value : null
  const usage = value ? storageUsage(value) : null
  const measurement = value?.measurement ?? null
  return <div className="dialog-form plain storage-settings">
    <div className="dialog-facts"><p><Icon name="folder" /><span>Location: {storageKindLabel[project.storageKind]} (the existing workspace volume).</span></p></div>
    {report.status === 'loading' && <p className="muted" role="status">Reading storage…</p>}
    {report.status === 'failed' && <div className="pane-error" role="alert"><p>{report.error}</p>
      <button className="secondary-button" onClick={() => setRefresh(current => ({ attempt: current.attempt + 1, measure: false }))} type="button">Retry</button></div>}
    {value && <>
      {usage?.usedBytes !== null && usage && <div className={`quota-meter${usage.overQuota ? ' over' : usage.ratio !== null && usage.ratio > 0.8 ? ' near' : ''}`}>
        <div className="quota-meter-label">
          <strong>{compactByteCount(usage.usedBytes!)}</strong><span>of {compactByteCount(value.softQuotaBytes)} soft quota</span>
        </div>
        <div aria-label={`Storage used: ${Math.round((usage.ratio ?? 0) * 100)} percent of the soft quota`} aria-valuemax={100} aria-valuemin={0}
          aria-valuenow={Math.min(100, Math.round((usage.ratio ?? 0) * 100))} className="quota-meter-track" role="meter">
          <span style={{ width: `${Math.min(100, (usage.ratio ?? 0) * 100)}%` }} />
        </div>
        {usage.overQuota && <p className="field-error">Above the soft quota. Remove finished conversations or raise the quota; nothing is deleted automatically.</p>}
      </div>}
      {value.warnings.map(warning => <p className="coding-notice warning compact" key={warning.id} role="status">{warning.message}</p>)}
      <dl className="storage-metrics">
        <div><dt>History</dt><dd>{measurement ? compactByteCount(measurement.historyBytes) : '—'}</dd></div>
        <div><dt>Worktrees</dt><dd>{measurement ? `${compactByteCount(measurement.worktreeBytes)} · ${measurement.worktrees}` : '—'}</dd></div>
        <div><dt>Dependencies</dt><dd>{measurement ? compactByteCount(measurement.dependencyBytes) : '—'}</dd></div>
        <div><dt>Package caches</dt><dd>{measurement ? compactByteCount(measurement.cacheBytes) : '—'}</dd></div>
        <div><dt>Snapshots kept</dt><dd>{value.snapshotCount.toLocaleString()}</dd></div>
        <div><dt>Workspace disk free</dt><dd>{value.disk ? `${compactByteCount(value.disk.freeBytes)} of ${compactByteCount(value.disk.totalBytes)}` : '—'}</dd></div>
      </dl>
      <p className="muted dialog-note">{measurement
        ? <>Measured <time dateTime={measurement.measuredAt}>{new Date(measurement.measuredAt).toLocaleString()}</time>
          {measurement.truncated ? ' (partial: very large trees are sampled)' : ''}. Dependencies are counted inside worktrees.</>
        : 'Not measured yet.'}{value.refreshRequested ? ' A new measurement is scheduled; refresh in a moment.' : ''}</p>
      <div className="dialog-actions">
        <button className="secondary-button" onClick={() => setRefresh(current => ({ attempt: current.attempt + 1, measure: true }))} type="button">
          <Icon name="refresh" />Measure now</button>
        <button className="ghost-button" onClick={() => setRefresh(current => ({ attempt: current.attempt + 1, measure: false }))} type="button">Refresh</button>
      </div>
    </>}
    <label>Soft quota (GiB)
      <input disabled={saving} inputMode="decimal" onChange={event => setDraft({ ...draft, softQuotaGiB: event.target.value })} value={draft.softQuotaGiB} /></label>
    <small>A warning threshold for history, worktrees and caches together; Harness never deletes work to stay under it.</small>
  </div>
}

function DeleteProject({ project, deleted }: { project: CodingProject; deleted: () => void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const remove = async () => {
    setBusy(true); setError(null)
    try {
      await api<unknown>(codingPaths.project(project.id), { method: 'DELETE' })
      deleted()
    } catch (failure) {
      setError(failureText(failure, 'The project was not deleted.'))
      setBusy(false)
    }
  }
  return <div className="danger-panel">
    <strong>Delete {project.name}</strong>
    <p>Deletes the repository, its worktrees, checkpoints and project rules from this server. Branches already pushed to GitHub stay there.
      A project with conversations cannot be deleted: delete its conversations first.</p>
    {error && <p className="error" role="alert">{error}</p>}
    <ConfirmButton className="danger-button" confirmLabel="Delete permanently" disabled={busy}
      message={`Delete “${project.name}” and everything Harness stores for it? This cannot be undone.`} onConfirm={() => void remove()}>
      {busy ? 'Deleting…' : 'Delete project'}</ConfirmButton>
  </div>
}
