import { createContext, useContext, useEffect, useId, useLayoutEffect, useRef, useState, type FormEvent, type InputHTMLAttributes, type ReactNode } from 'react'
import { api, ApiError, failureText, jsonRequest } from './appApi.ts'
import type { Agent } from './appTypes.ts'
import {
  codingConversationBody, codingPaths, decodeCodingConversationCreated, decodeDeletionCheck, defaultBranchBody, decodeProject, decodeProjectCreated, decodeStorageReport,
  decodeUpstream, decodeUpstreamSync, emptyProjectDraft, MAX_CODING_TITLE_LENGTH, MAX_IMPORT_PATH_LENGTH, MAX_PROJECT_NAME_LENGTH,
  projectCreateBody, projectSettingsDraft, projectUpdateBody, upstreamDraft, upstreamRequestBody,
  type CodingCheckpoint, type CodingConversationCreated, type CodingConversationRow, type CodingProject, type ProjectCreated, type ProjectDraft,
  type ProjectSettingsDraft, type ProjectSources, type StorageCredentialView, type StorageLocation, type StorageReport, type UpstreamDraft, type UpstreamSyncResult, type UpstreamView,
} from './codingApi.ts'
import {
  codingAlternative, codingUnavailable, fetchIntervals, gitConfigFacts, tokenExpired, storageKindLabel, storageSourceLabel, storageStateLabel, storageUsage,
} from './codingModel.ts'
import {
  DEFAULT_SMB_MODE, expectedStorageDifferences, forcedStorageOptions, isStorageOffline, nfsIntegerOptions, nfsVersions, smbCacheModes,
  credentialDraftErrors, smbEchoInterval, smbVersions, storageCredentialBody, StorageDraftError, storageChoiceLabel, storageDraftErrors,
  storageErrorField, type CredentialDraft, type IntegerOption, type RemoteStorageKind, type StorageDraft, type StorageErrors, type StorageField,
} from './remoteStorage.ts'
import type { CodingExecution, Loadable } from './codingHooks.ts'
import { ConversationProjectSource } from './ConversationProjectSource.tsx'
import { decodeProviderModelCatalog, providerModelLabel, type ProviderModelCatalog } from './providerSelection.ts'
import type { ProviderRecord } from './providerRegistry.ts'
import { PaneError, type ProjectSettingsTab } from './CodingBar.tsx'
import { ConfirmButton, Dialog, SegmentedControl } from './AppPrimitives.tsx'
import { SubagentNumberSelect } from './SubagentNumberControls.tsx'
import { useDialogDraft } from './useDialogDraft.ts'
import { compactByteCount } from './byteCount.ts'
import { CLIENT_BOOTSTRAP_PATH, decodeClientBootstrap, type ClientBootstrap } from './clientBootstrap.ts'
import { decodeRemoteRoots, remoteRootLine, remoteRootPaths, type RemoteRoot } from './remoteRoots.ts'
import { Icon } from './icons.tsx'
import { formatDate, formatDateTime } from './dateTime.ts'
import { openAccountPanel } from './accountPanelLink.ts'
import { catchDroppedFocus, focusIfDropped, keepFocusInSection, keepingFocus, rememberFocus, useFocusAfter } from './focusRestore.ts'

function PausedCreation({ execution, message }: { execution: CodingExecution; message: string }) {
  const focusAfterCheck = useFocusAfter(execution.retrying)
  return <p className="coding-notice warning compact" role="alert" ref={reveal}>
    {message} Your draft stays here while this dialog is open.{' '}
    {execution.failed && !execution.retrying && 'The last check failed. '}
    <button className="link-button" disabled={execution.retrying} type="button" onClick={() => { focusAfterCheck(); execution.refresh?.() }}>
      {execution.retrying ? 'Checking…' : 'Retry execution check'}
    </button>
  </p>
}

// Project creation -----------------------------------------------------------------------------

/** New project: its form once Harness knows that this installation can create one, and until then, or otherwise, why not. */
export function NewProjectDialog(props: Parameters<typeof ProjectCreateDialog>[0]) {
  const { execution, close } = props
  // A form once shown stays: it says itself when creating has become unavailable, and keeps what was typed.
  const [admitted, setAdmitted] = useState(false)
  if (!admitted && !execution.checking && !execution.unsupported) setAdmitted(true)
  if (admitted) return <ProjectCreateDialog {...props} />
  return <Dialog onClose={close} size="small" title={execution.unsupported ? codingUnavailable : 'New project'}
    footer={<button className="secondary-button" data-autofocus onClick={close} type="button">Close</button>}>
    {execution.unsupported ? <p>{codingAlternative}</p> : <p className="muted" role="status">Checking project availability…</p>}
  </Dialog>
}

/** An empty repository, a copy of a folder of an agent workspace (never moved), a chat that moves in with a
 * copy of its files, or a clone, on this server or a share. */
function ProjectCreateDialog({ execution, agents, defaultAgentId, beginCreation, reloadProjects, storageObserved, close }: {
  execution: CodingExecution
  agents: readonly Agent[]
  defaultAgentId: string
  /** Bind the navigation intent at submission. The result comes with the notice text describing what was created and copied. */
  beginCreation: () => (result: ProjectCreated, summary: string) => void
  reloadProjects: () => void
  /** The created remote project's first storage read, shared with the rail and the coding bar. */
  storageObserved: (projectId: string, location: StorageLocation) => void
  close: () => void
}) {
  const [initial] = useState(() => emptyProjectDraft(defaultAgentId))
  const [draft, setDraft] = useState<ProjectDraft>(initial)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  /** What the chosen chat could bring along (source 'conversation'). */
  const [sources, setSources] = useState<Loadable<ProjectSources> | null>(null)
  /** Client errors show for fields left once and for every field after a submit; server ones until their field changes. */
  const [touched, setTouched] = useState<ReadonlySet<StorageField>>(() => new Set())
  const [submitted, setSubmitted] = useState(false)
  const [serverError, setServerError] = useState<{ field: StorageField; message: string } | null>(null)
  const [done, setDone] = useState<{ project: CodingProject; location: Loadable<StorageLocation> } | 'unreadable' | null>(null)
  const { leave, dialog } = useDialogDraft(() => !done && (Boolean(draft.cloneToken || draft.storage.password)
    || JSON.stringify(draft) !== JSON.stringify(initial)))
  const set = (change: Partial<ProjectDraft>) => setDraft(current => ({ ...current, ...change }))
  const setStorage = (change: Partial<StorageDraft>, field?: StorageField) => {
    setDraft(current => ({ ...current, storage: { ...current.storage, ...change } }))
    if (field && serverError?.field === field) setServerError(null)
  }
  const formId = useId()
  const form = useRef<HTMLFormElement>(null)
  const remote = draft.storage.kind !== 'local'
  const clientErrors = storageDraftErrors(draft.storage)
  const shownErrors: StorageErrors = Object.fromEntries(Object.entries(clientErrors).filter(([field]) => submitted || touched.has(field as StorageField)))
  if (serverError) shownErrors[serverError.field] = serverError.message
  // The field to focus once the form is enabled again (a refused request re-enables it in the same update).
  const focusTarget = useRef<StorageField | null>(null)
  const focusField = (field: StorageField) => { focusTarget.current = field; setFocusRequest(value => value + 1) }
  const openMountOptions = () => form.current?.querySelector<HTMLDetailsElement>('.storage-options')?.setAttribute('open', '')
  const [focusRequest, setFocusRequest] = useState(0)
  useEffect(() => {
    if (busy || focusTarget.current === null) return
    form.current?.querySelector<HTMLElement>(`[data-storage-field="${focusTarget.current}"]`)?.focus()
    focusTarget.current = null
  }, [busy, focusRequest])

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (busy || done || execution.unsupported || execution.checking) return
    setError(null)
    setSubmitted(true)
    let body: ReturnType<typeof projectCreateBody>
    try {
      body = projectCreateBody(draft)
      if (draft.source === 'conversation' && (sources?.status !== 'loaded' || sources.value.refusal))
        throw new Error(sources?.status === 'loaded' ? sources.value.refusal! : 'The conversation’s files are not listed yet. Wait for them, then create the project.')
    } catch (failure) {
      if (failure instanceof StorageDraftError) {
        if (failure.field.startsWith('option.')) openMountOptions()
        focusField(failure.field)
      } else setError(failureText(failure, 'Check the project.'))
      return
    }
    setBusy(true)
    const created = beginCreation()
    let acknowledged = false
    let location: string | null = null
    let result: ProjectCreated
    try {
      const response = await api<unknown>(codingPaths.projects, jsonRequest(body), receipt => {
        acknowledged = receipt.status === 201
        location = receipt.location
      })
      result = decodeProjectCreated(response)
      if (result.project.name !== body.name || result.project.storageKind !== draft.storage.kind
          || (location !== null && location !== codingPaths.project(result.project.id)))
        throw new Error('The project details do not match this request.')
    } catch (failure) {
      if (acknowledged) {
        // The server has already created a repository. Retire the submitted credentials and
        // read the owned list instead of inviting a second clone or trusting a response URL.
        setDraft(initial)
        setDone('unreadable')
        setBusy(false)
        reloadProjects()
        return
      }
      if (failure instanceof ApiError && failure.code === 'execution_unsupported') {
        execution.refresh?.(failure)
        setBusy(false)
        return
      }
      const field = storageErrorField(failure)
      // A field without an input of the chosen kind (kind, an NFS credential) cannot come from this form; it is shown whole.
      if (field && field !== 'kind' && !(field.startsWith('credential') && draft.storage.kind !== 'smb')) {
        setServerError({ field, message: failureText(failure, 'The share settings were refused.') })
        if (field === 'options') openMountOptions()
        focusField(field)
      } else if (remote && isStorageOffline(failure)) {
        setError(`The share could not be mounted or did not answer, so no project was created. ${failure.message}`)
      } else setError(failureText(failure, 'Project creation could not be confirmed. Check Projects before trying again.'))
      setBusy(false)
      return
    }
    created(result, importSummary(result))
    if (result.project.storageKind === 'local') { close(); return }
    // The share's probed differences and git settings are known only now; the dialog shows them before it closes.
    setDraft(initial)
    setDone({ project: result.project, location: { status: 'loading' } })
    setBusy(false)
    try {
      const share = decodeStorageReport(await api<unknown>(codingPaths.storage(result.project.id))).location
      storageObserved(result.project.id, share)
      setDone({ project: result.project, location: { status: 'loaded', value: share } })
    } catch (failure) {
      setDone({ project: result.project, location: { status: 'failed', error: failureText(failure, 'The share’s details could not be read.') } })
    }
  }
  if (done === 'unreadable') return <Dialog onClose={close} title="Project created" size="small"
    footer={<button className="primary-button" data-autofocus onClick={close} type="button">Done</button>}>
    <p role="status">Harness could not read the project details. Check the refreshed Projects list before creating another repository.</p>
  </Dialog>
  if (done) return <Dialog description={`${done.project.name} · ${done.project.storage ? storageSourceLabel(done.project.storage) : ''}`}
    onClose={close} title="Project created"
    footer={<button className="primary-button" data-autofocus onClick={close} type="button">Done</button>}>
    <p>The share is mounted on the workspace node and holds the new repository. Harness configured git for what the share supports.</p>
    {done.location.status === 'loading' && <p className="muted" role="status">Reading what the share supports…</p>}
    {done.location.status === 'failed' && <p className="coding-notice warning compact" role="alert">{done.location.error} Project settings → Storage shows them later.</p>}
    {done.location.status === 'loaded' && <StorageDifferences location={done.location.value} />}
  </Dialog>
  return <><Dialog busy={busy} description="A git repository that Harness manages. Every coding conversation gets its own branch and worktree."
    onClose={() => leave(close)} title="New project"
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={() => execution.unsupported ? leave(close) : close()} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || execution.checking || execution.unsupported} form={formId} type="submit">
        {busy ? remote ? 'Setting up the share…' : draft.source === 'clone' ? 'Cloning from GitHub…' : 'Creating…'
          : draft.source === 'conversation' ? 'Create project and move conversation' : 'Create project'}</button>
    </>}>
    <form className="dialog-form" id={formId} onSubmit={event => void keepingFocus(submit, { preventScroll: true })(event)} ref={form}>
      {execution.unsupported && <PausedCreation execution={execution} message="Project creation is paused. This installation cannot run Git." />}
      <fieldset className="dialog-form plain" disabled={busy || execution.checking || execution.unsupported}>
        <label>Name
          <input data-autofocus maxLength={MAX_PROJECT_NAME_LENGTH} onChange={event => set({ name: event.target.value })}
            required value={draft.name} /></label>
        <fieldset className="choice-group">
          <legend>Start from</legend>
          <label className="choice-card">
            <input checked={draft.source === 'empty'} name="project-source" onChange={() => set({ source: 'empty' })} type="radio" />
            <span><strong>An empty repository</strong><small>The default branch starts with an empty commit.</small></span>
          </label>
          <label className="choice-card">
            <input checked={draft.source === 'import'} disabled={agents.length === 0} name="project-source" onChange={() => set({ source: 'import' })} type="radio" />
            <span><strong>A copy of an agent workspace</strong>
              <small>{agents.length === 0 ? 'Create an agent in Agents before importing a workspace.'
                : 'Copies a folder into the new repository. The agent workspace is left untouched.'}</small></span>
          </label>
          <label className="choice-card">
            <input checked={draft.source === 'conversation'} disabled={agents.length === 0} name="project-source" onChange={() => set({ source: 'conversation' })} type="radio" />
            <span><strong>One conversation of a chat agent</strong>
              <small>Moves the conversation into the project with its messages, and copies only the files that belong to it.</small></span>
          </label>
          <label className="choice-card">
            <input checked={draft.source === 'clone'} name="project-source" onChange={() => set({ source: 'clone' })} type="radio" />
            <span><strong>A clone of a GitHub repository</strong>
              <small>Starts from the repository’s default branch, with the repository as the project’s upstream for pull requests.</small></span>
          </label>
        </fieldset>
        {draft.source === 'clone' && <div className="dialog-grid">
          <label className="dialog-grid-wide">Repository URL
            <input onChange={event => set({ cloneUrl: event.target.value })} placeholder="https://github.com/OWNER/REPOSITORY"
              required spellCheck={false} type="url" value={draft.cloneUrl} /></label>
          <label className="dialog-grid-wide">Access token (optional for a public repository)
            <input autoComplete="off" onChange={event => set({ cloneToken: event.target.value })} placeholder="github_pat_…"
              spellCheck={false} type="password" value={draft.cloneToken} /></label>
          <small className="dialog-grid-wide">Write-only: stored encrypted for this project and never shown again; agents never see it. Pull requests need a
            fine-grained token for this repository with <strong>Contents</strong> and <strong>Pull requests</strong> read and write.</small>
        </div>}
        {draft.source === 'conversation' && <ConversationProjectSource agents={agents} draft={draft} set={set} setSources={setSources} sources={sources} />}
        {draft.source === 'import' && <div className="dialog-grid">
          <label>Agent workspace
            <select onChange={event => set({ importAgentId: event.target.value })} required value={draft.importAgentId}>
              {!agents.some(agent => agent.id === draft.importAgentId) && <option value="">Choose an agent</option>}
              {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
            </select></label>
          <label>Folder
            <input maxLength={MAX_IMPORT_PATH_LENGTH} onChange={event => set({ importPath: event.target.value })}
              placeholder="Whole workspace" spellCheck={false} value={draft.importPath} /></label>
          <small className="dialog-grid-wide">A path relative to the workspace, such as <code>projects/site</code>. Links are copied as links;
            runtime folders (<code>.home</code>, <code>.tmp</code>, <code>.tools</code>, Harness inboxes), dependency and cache folders
            (<code>node_modules</code>, <code>.venv</code>, <code>__pycache__</code>) and nested repositories are skipped. Files your <code>.gitignore</code> ignores
            and files over 5 MiB are not part of the first commit.</small>
        </div>}
        <StorageChoiceFields draft={draft.storage} errors={shownErrors} leave={field => setTouched(current => new Set([...current, field]))}
          set={setStorage} />
        <label>Default agent
          <select onChange={event => set({ defaultAgentId: event.target.value })} value={draft.defaultAgentId}>
            <option value="">No default (choose per conversation)</option>
            {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
          </select></label>
        {draft.source !== 'clone' && <details className="dialog-more">
          <summary>More options · Default branch and .gitignore</summary>
          <label>Default branch
            <input maxLength={63} onChange={event => set({ defaultBranch: event.target.value })} spellCheck={false}
              value={draft.defaultBranch} /></label>
          <small>The branch conversations start from; Harness never commits to it. A project without a GitHub upstream can rename it later in its settings.</small>
          <label className="checkbox-label dialog-checkbox">
            <input checked={draft.addDefaultIgnores} onChange={event => set({ addDefaultIgnores: event.target.checked })} type="checkbox" />
            <span><strong>Add language-pack ignores to .gitignore</strong>
              <small>Appends the ignore patterns of the installed language packs (build outputs, caches) in the first commit.</small></span>
          </label>
        </details>}
      </fieldset>
      {busy && remote && <CreationProgress kind={draft.storage.kind as RemoteStorageKind} source={draft.source} />}
      {error && <p className="error" key={error} ref={reveal} role="alert">{error}</p>}
    </form>
  </Dialog>{dialog}</>
}

/** The create form is long: its progress and errors are placed under it and brought into view once when they appear. */
function reveal(element: HTMLElement | null) { element?.scrollIntoView({ block: 'nearest' }) }

/**
 * Creation on a share is one request (docs/remote-storage.md "Projects integration"): the steps
 * below run on the server in order and only the outcome is reported, so the dialog names them
 * and counts the time without claiming which one is running.
 */
function CreationProgress({ kind, source }: { kind: RemoteStorageKind; source: ProjectDraft['source'] }) {
  const [seconds, setSeconds] = useState(0)
  useEffect(() => {
    const timer = window.setInterval(() => setSeconds(value => value + 1), 1000)
    return () => window.clearInterval(timer)
  }, [])
  return <div className="storage-progress" ref={reveal} role="status">
    <p><strong>Setting up the {kind === 'nfs' ? 'NFS' : 'SMB'} share</strong> <span className="muted">· {seconds} s</span></p>
    <ol>
      <li>Mount the share on the workspace node{kind === 'smb' ? ' with the credential' : ''}</li>
      <li>Check that git works on it (exclusive create, atomic rename, links, modes, case)</li>
      <li>Check that it is empty</li>
      <li>{source === 'clone' ? 'Clone the repository onto it' : source === 'import' ? 'Initialise the repository and copy the folder'
        : source === 'conversation' ? 'Initialise the repository, copy the files and move the conversation' : 'Initialise the repository'}</li>
    </ol>
    <small>Harness reports the outcome when every step has finished, not each step; a slow share can take up to about a minute.
      If a step fails, Harness removes only what it created there and unmounts the share.</small>
  </div>
}

/**
 * Where this account may create projects on a share (docs/remote-storage.md "Approved roots"). The server refuses any
 * other location; this only explains it before the request.
 */
function ApprovedRoots({ kind }: { kind: RemoteStorageKind }) {
  const [roots, setRoots] = useState<RemoteRoot[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  useEffect(() => {
    const abort = new AbortController()
    api<unknown>(remoteRootPaths.own, { signal: abort.signal })
      .then(value => { if (!abort.signal.aborted) setRoots(decodeRemoteRoots(value)) })
      .catch(failure => { if (!abort.signal.aborted) setError(failureText(failure, 'Your approved share locations could not be read.')) })
    return () => abort.abort()
  }, [])
  const label = kind === 'nfs' ? 'NFS' : 'SMB'
  if (error) return <p role="status"><Icon name="warning" /><span>{error}</span></p>
  if (roots === null) return null
  const matching = roots.filter(root => root.kind === kind)
  return matching.length === 0
    ? <p role="status"><Icon name="warning" /><span>No {label} location is approved for your account. An Administrator
      must assign you one in Settings → Accounts before you can create a project here.</span></p>
    : <p><Icon name="folder" /><span>Approved for your account (the project must be within one):{' '}
      {matching.map((root, index) => <span key={remoteRootLine(root)}>{index > 0 && ', '}<code>{remoteRootLine(root)}</code></span>)}</span></p>
}

/** The Storage choice of a new project and the fields of the chosen share. */
function StorageChoiceFields({ draft, errors, set, leave }: {
  draft: StorageDraft
  errors: StorageErrors
  set: (change: Partial<StorageDraft>, field?: StorageField) => void
  leave: (field: StorageField) => void
}) {
  const labelId = useId()
  const kind = draft.kind
  const field = (name: StorageField, label: ReactNode, value: string, change: (value: string) => Partial<StorageDraft>,
    input: InputHTMLAttributes<HTMLInputElement> = {}, hint?: ReactNode) =>
    <StorageInput error={errors[name]} hint={hint} input={input} label={label} leave={() => leave(name)} name={name}
      onChange={next => set(change(next), name)} value={value} />
  return <section aria-labelledby={labelId} className="storage-choice">
    <h3 className="storage-choice-title" id={labelId}>Storage</h3>
    <SegmentedControl className="storage-kind" label="Storage" onChange={value => set({ kind: value }, 'kind')} options={[
      { value: 'local', label: storageChoiceLabel.local, title: 'The workspace disk of this Harness server' },
      { value: 'nfs', label: storageChoiceLabel.nfs, title: 'An NFS export the workspace node mounts' },
      { value: 'smb', label: storageChoiceLabel.smb, title: 'An SMB (CIFS) share the workspace node mounts' },
    ]} value={kind} />
    {kind === 'local' && <small>The project lives on this server’s workspace disk.</small>}
    {kind !== 'local' && <>
      <div className="dialog-facts storage-facts">
        <p><Icon name="folder" /><span>Harness mounts the share on the workspace node at this project’s directory; the whole project
          (repository, worktrees, plans, caches) lives there.</span></p>
        <p><Icon name="warning" /><span>The {kind === 'nfs' ? 'export' : 'share'} (or its subdirectory) <strong>must be empty</strong>: Harness never
          adopts or overwrites existing files, and refuses a share that git cannot use safely.</span></p>
        <p><Icon name="sliders" /><span>Storage is fixed at creation. Deleting the project unmounts the share and leaves its files there.</span></p>
        <ApprovedRoots kind={kind} />
      </div>
      <div className="dialog-grid">
        {field('server', 'Server', draft.server, value => ({ server: value }),
          { autoComplete: 'off', placeholder: kind === 'nfs' ? 'nas.lan or 10.0.0.5' : 'fileserver.lan or 10.0.0.5', spellCheck: false })}
        {kind === 'nfs'
          ? field('export', 'Export', draft.export, value => ({ export: value }), { placeholder: '/srv/exports/code', spellCheck: false })
          : field('share', 'Share', draft.share, value => ({ share: value }), { placeholder: 'projects', spellCheck: false })}
        {field('subdirectory', 'Subdirectory (optional)', draft.subdirectory, value => ({ subdirectory: value }),
          { placeholder: 'team/site', spellCheck: false },
          <>A relative path below the {kind === 'nfs' ? 'export' : 'share'}; it must exist. Empty uses its root.</>)}
      </div>
      {kind === 'smb' && <fieldset className="token-field storage-credential">
        <legend>Credential</legend>
        <div className="dialog-grid">
          {field('credential.username', 'Username', draft.username, value => ({ username: value }), { autoComplete: 'off', spellCheck: false })}
          {field('credential.domain', 'Domain (optional)', draft.domain, value => ({ domain: value }), { autoComplete: 'off', spellCheck: false })}
          {field('credential.password', 'Password', draft.password, value => ({ password: value }), { autoComplete: 'new-password', type: 'password' })}
        </div>
        {errors.credential && <small className="field-error">{errors.credential}</small>}
        <small>Write-only: kept only on the Harness server to mount the share, never shown again and never given to agents.</small>
      </fieldset>}
      <MountOptions draft={draft} errors={errors} field={field} set={set} />
      <details className="dialog-more">
        <summary>Known differences on a share</summary>
        <ul className="storage-differences">{expectedStorageDifferences(kind).map(item => <li key={item}>{item}</li>)}</ul>
        <small>Harness probes the share before it creates the repository; the project’s Storage settings then list what this share does.</small>
      </details>
    </>}
  </section>
}

type FieldRenderer = (name: StorageField, label: ReactNode, value: string, change: (value: string) => Partial<StorageDraft>,
  input?: InputHTMLAttributes<HTMLInputElement>, hint?: ReactNode) => ReactNode

/** The allowlisted mount options with their types and ranges, and the ones Harness always sets (read-only). */
function MountOptions({ draft, errors, field, set }: { draft: StorageDraft; errors: StorageErrors; field: FieldRenderer
  set: (change: Partial<StorageDraft>, field?: StorageField) => void }) {
  const numeric = (option: IntegerOption): InputHTMLAttributes<HTMLInputElement> =>
    ({ inputMode: 'numeric', placeholder: option.fallback === null ? 'Not set' : String(option.fallback), spellCheck: false })
  const range = (option: IntegerOption, unit: string) => `${option.minimum}–${option.maximum}${unit}`
  if (draft.kind === 'local') return null
  const nfs = draft.nfs, smb = draft.smb
  return <details className="dialog-more storage-options">
    <summary data-storage-field="options">Mount options</summary>
    <div className="dialog-grid">
      {draft.kind === 'nfs' ? <>
        <label>NFS version
          <select onChange={event => set({ nfs: { ...nfs, vers: event.target.value as StorageDraft['nfs']['vers'] } }, 'options')} value={nfs.vers}>
            <option value="">4.2 (default)</option>
            {nfsVersions.filter(version => version !== '4.2').map(version => <option key={version} value={version}>{version}</option>)}
          </select></label>
        {field('option.timeo', 'Retransmit timeout (timeo)', nfs.timeo, value => ({ nfs: { ...nfs, timeo: value } }),
          numeric(nfsIntegerOptions.timeo), `${range(nfsIntegerOptions.timeo, '')} tenths of a second before the first retry.`)}
        {field('option.retrans', 'Retries (retrans)', nfs.retrans, value => ({ nfs: { ...nfs, retrans: value } }),
          numeric(nfsIntegerOptions.retrans), `${range(nfsIntegerOptions.retrans, '')} before the kernel reports “not responding”.`)}
        {field('option.nconnect', 'Connections (nconnect)', nfs.nconnect, value => ({ nfs: { ...nfs, nconnect: value } }),
          numeric(nfsIntegerOptions.nconnect), `${range(nfsIntegerOptions.nconnect, '')} TCP connections; empty uses one.`)}
        {nfs.vers === '3' && <small className="dialog-grid-wide">NFSv3 mounts with <code>nolock</code>: byte-range locks stay on the Harness
          node, so no other machine may write this export.</small>}
      </> : <>
        <label>SMB version
          <select onChange={event => set({ smb: { ...smb, vers: event.target.value as StorageDraft['smb']['vers'] } }, 'options')} value={smb.vers}>
            <option value="">3.1.1 (default)</option>
            {smbVersions.filter(version => version !== '3.1.1').map(version => <option key={version} value={version}>
              {version === '3' ? '3 (any SMB 3 dialect)' : version}</option>)}
          </select></label>
        <label>Caching
          <select onChange={event => set({ smb: { ...smb, cache: event.target.value as StorageDraft['smb']['cache'] } }, 'options')} value={smb.cache}>
            <option value="">strict (default)</option>
            {smbCacheModes.filter(mode => mode !== 'strict').map(mode => <option key={mode} value={mode}>{mode}</option>)}
          </select></label>
        {field('option.echo_interval', 'Echo interval (s)', smb.echoInterval, value => ({ smb: { ...smb, echoInterval: value } }),
          numeric(smbEchoInterval), `${range(smbEchoInterval, ' s')}. A silent server is given up after a few intervals; smaller is sooner.`)}
        <label className="checkbox-label dialog-checkbox">
          <input checked={smb.seal} onChange={event => set({ smb: { ...smb, seal: event.target.checked } }, 'options')} type="checkbox" />
          <span><strong>Encrypt traffic (seal)</strong><small>Needs a server that supports SMB 3 encryption.</small></span>
        </label>
        {field('option.file_mode', 'File mode', smb.fileMode, value => ({ smb: { ...smb, fileMode: value } }),
          { inputMode: 'numeric', placeholder: DEFAULT_SMB_MODE, spellCheck: false }, 'Octal; the workspace user needs read and write.')}
        {field('option.dir_mode', 'Directory mode', smb.dirMode, value => ({ smb: { ...smb, dirMode: value } }),
          { inputMode: 'numeric', placeholder: DEFAULT_SMB_MODE, spellCheck: false }, 'Octal; the workspace user needs read, write and search.')}
      </>}
    </div>
    {errors.options && <p className="field-error" role="alert">{errors.options}</p>}
    <div className="forced-options">
      <span>Always set by Harness</span>
      <ul aria-label="Options Harness always sets">{forcedStorageOptions(draft.kind, nfs.vers || undefined).map(option =>
        <li key={option}><code>{option}</code></li>)}</ul>
      <small>{draft.kind === 'nfs'
        ? 'Hard mounts keep git objects consistent (soft mounts are refused); Harness’s stall watchdog, not timeo, bounds a silent server.'
        : 'Files belong to the workspace user and links are stored as mfsymlinks; Kerberos and guest access are not supported.'}</small>
    </div>
  </details>
}

/** One storage input with its hint and error, described to assistive technology. */
function StorageInput({ name, label, value, onChange, leave, error, hint, input }: {
  name: StorageField
  label: ReactNode
  value: string
  onChange: (value: string) => void
  /** The field was left: its client error shows from now on. */
  leave?: () => void
  error: string | undefined
  hint?: ReactNode
  input: InputHTMLAttributes<HTMLInputElement>
}) {
  const id = useId()
  const described = [hint ? `${id}-hint` : null, error ? `${id}-error` : null].filter(Boolean).join(' ') || undefined
  return <div className="storage-field">
    <label>{label}
      <input {...input} aria-describedby={described} aria-invalid={error ? true : undefined} data-storage-field={name} onBlur={leave}
        onChange={event => onChange(event.target.value)} value={value} /></label>
    {hint && <small id={`${id}-hint`}>{hint}</small>}
    {error && <small className="field-error" id={`${id}-error`}>{error}</small>}
  </div>
}

/** A created share's git settings and known differences, as probed (GET .../storage `location`). */
function StorageDifferences({ location }: { location: StorageLocation }) {
  const facts = location.gitConfig ? gitConfigFacts(location.gitConfig) : []
  return <>
    {facts.length > 0 && <div className="dialog-facts">{facts.map(fact => <p key={fact}><Icon name="branch" /><span>{fact}</span></p>)}</div>}
    {location.differences.length > 0 && <>
      <h3 className="storage-subheading">Known differences on this share</h3>
      <ul className="storage-differences">{location.differences.map(item => <li key={item}>{item}</li>)}</ul>
    </>}
  </>
}

/** The rail notice after a project was created (and, for an import, what was copied). */
function importSummary(result: ProjectCreated): string {
  const report = result.import
  const moved = result.conversation ? `moved “${result.conversation.title}”` : ''
  if (!report) return `Project “${result.project.name}” created${moved && `: ${moved}`}.`
  const skipped = report.skippedRuntime + report.skippedRepositories + report.skippedSpecial
  return `Project “${result.project.name}” created: ${moved && `${moved}, `}copied ${report.files.toLocaleString()} ${report.files === 1 ? 'file' : 'files'}`
    + ` (${compactByteCount(report.bytes)})${report.symbolicLinks ? ` and ${report.symbolicLinks} links` : ''}`
    + (skipped ? `; skipped ${skipped} runtime, dependency, repository or special ${skipped === 1 ? 'entry' : 'entries'}.` : '.')
}

// New coding conversation ----------------------------------------------------------------------

export function CodingConversationDialog({ execution, project, agents, defaultAgentId, fork, beginCreation, close }: {
  execution: CodingExecution
  project: CodingProject
  agents: readonly Agent[]
  defaultAgentId: string
  fork: { checkpoint: CodingCheckpoint; conversationTitle: string } | null
  /** Bind the navigation intent at submission. A null receipt means the creation was acknowledged but unreadable. */
  beginCreation: () => (result: CodingConversationCreated | null) => void
  close: () => void
}) {
  const [title, setTitle] = useState('')
  const [initialAgent] = useState(project.defaultAgentId ?? defaultAgentId)
  const [agentId, setAgentId] = useState(initialAgent)
  const [subagentNumber, setSubagentNumber] = useState<number | null>(null)
  const paused = !fork && (execution.checking || execution.unsupported)
  const agent = agents.find(item => item.id === agentId)
  const hasAgent = agent !== undefined
  const { leave, dialog } = useDialogDraft(() => title !== '' || agentId !== initialAgent || subagentNumber !== null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const formId = useId()
  async function submit(event: FormEvent) {
    event.preventDefault()
    setError(null)
    let body: ReturnType<typeof codingConversationBody>
    if (paused || !hasAgent) return
    try { body = codingConversationBody({ title, agentId, forkFromCheckpointId: fork?.checkpoint.id ?? null, subagentNumber }) }
    catch (failure) { setError(failureText(failure, 'Check the conversation.')); return }
    if (busy) return
    setBusy(true)
    const created = beginCreation()
    let acknowledged = false
    let result: CodingConversationCreated | null = null
    try {
      const response = await api<unknown>(codingPaths.conversations(project.id), jsonRequest(body), () => { acknowledged = true })
      const receipt = decodeCodingConversationCreated(response, project.id)
      if (receipt.conversation.agentId === body.agentId && receipt.conversation.forkedFromCheckpointId === body.forkFromCheckpointId)
        result = receipt
    } catch (failure) {
      if (!acknowledged) {
        if (!fork && failure instanceof ApiError && failure.code === 'execution_unsupported') execution.refresh?.(failure)
        else setError(failureText(failure, 'The conversation could not be confirmed. Check the project before trying again.'))
        setBusy(false)
        return
      }
    }
    // A 201 created a branch. Never offer to resubmit it just because its details were unreadable.
    created(result)
    close()
  }
  return <><Dialog busy={busy} description={`In ${project.name}`} size="small"
    onClose={() => leave(close)}
    title={fork ? 'New conversation with these files' : 'New coding conversation'}
    footer={<>
      <button className="secondary-button" disabled={busy} onClick={() => paused ? leave(close) : close()} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || paused || !hasAgent} form={formId} type="submit">{busy ? 'Creating…' : 'Create conversation'}</button>
    </>}>
    <form className="dialog-form" id={formId} onSubmit={event => void keepingFocus(submit, { preventScroll: true })(event)}>
      {execution.unsupported && (fork
        ? <p className="coding-notice warning compact" role="alert">You can create it, but its files and commands need an installation that can run Git.</p>
        : <PausedCreation execution={execution} message="This installation cannot start a new branch." />)}
      <label>Title
        <input data-autofocus disabled={busy} maxLength={MAX_CODING_TITLE_LENGTH} onChange={event => setTitle(event.target.value)}
          placeholder="New coding conversation" value={title} /></label>
      <small>The branch name is derived from the title.</small>
      <label>Agent
        <select disabled={busy || agents.length === 0} onChange={event => setAgentId(event.target.value)} required value={hasAgent ? agentId : ''}>
          {!hasAgent && <option value="">Choose an agent</option>}
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}{agent.id === project.defaultAgentId ? ' (project default)' : ''}</option>)}
        </select></label>
      {!hasAgent && <p className="muted" role="status">{agents.length === 0
        ? 'Create an agent in Agents before starting a coding conversation.'
        : 'Choose an available agent to create the conversation.'}</p>}
      {/* A fork starts with the number of the original. */}
      {agent && !fork && <><label>Subagents at work at the same time
        <SubagentNumberSelect agentNumber={agent.subagentNumber} disabled={busy} onChange={setSubagentNumber} value={subagentNumber} /></label>
      <small>You can change it in the conversation at any time.</small></>}
      <div className="dialog-facts">
        <p><Icon name="branch" /><span>{fork
          ? <>Starts at checkpoint #{fork.checkpoint.sequence} of “{fork.conversationTitle}”.</>
          : <>Starts from the latest <code>{project.defaultBranch}</code>.</>}</span></p>
        <p><Icon name="sparkles" /><span>{project.defaultModel
          ? <>Uses the project’s pinned model <code>{project.defaultModel}</code>; you can switch it in the conversation.</>
          : project.defaultProviderId ? <>Uses the project provider’s default model. You can switch models in the conversation.</>
            : <>Uses your default chat model. You can switch models in the conversation.</>}</span></p>
      </div>
      {error && <p className="error" role="alert">{error}</p>}
    </form>
  </Dialog>{dialog}</>
}

// Project settings ----------------------------------------------------------------------------

const settingsTabs: readonly { id: ProjectSettingsTab; label: string }[] = [
  { id: 'general', label: 'General' }, { id: 'github', label: 'GitHub' }, { id: 'storage', label: 'Storage' }, { id: 'project', label: 'Delete' },
]

// Only one tab-local editor can be mounted. Keep its values (especially credentials)
// in that editor. The dialog only needs to know when changing tabs would lose work.
type EditorState = 'clean' | 'dirty' | 'busy'
const ProjectEditor = createContext<((state: EditorState) => void) | null>(null)
function useProjectEditor(dirty: boolean, busy: boolean) {
  const report = useContext(ProjectEditor)
  const state = busy ? 'busy' : dirty ? 'dirty' : 'clean'
  useLayoutEffect(() => {
    report?.(state)
    return () => report?.('clean')
  }, [report, state])
}

export function ProjectSettingsDialog({ project, agents, providers, upstream, conversations, initialTab, saved, upstreamChanged, reloadUpstream,
  reloadConversations, conversationsDeleted, deleted, openRules, storageObserved, close }: {
  project: CodingProject
  agents: readonly Agent[]
  /** Enabled chat providers. */
  providers: readonly ProviderRecord[]
  upstream: Loadable<UpstreamView> | undefined
  initialTab: ProjectSettingsTab
  saved: (project: CodingProject) => void
  upstreamChanged: (view: UpstreamView) => void
  reloadUpstream: () => void
  /** The rail's list of the project's conversations (undefined until read), which the Delete tab offers to delete with it. */
  conversations: Loadable<CodingConversationRow[]> | undefined
  reloadConversations: () => void
  /** Conversations the Delete tab deleted on the server: the page forgets them (and stops showing a selected one). */
  conversationsDeleted: (conversations: readonly CodingConversationRow[]) => void
  deleted: (projectId: string) => void
  /** Null for a User, who has no Settings: the project's rules are in Account → Rules instead (all of the account's rules). */
  openRules: ((project: CodingProject) => void) | null
  /** This tab's storage reads update the rail's and the coding bar's state of the share. */
  storageObserved: (projectId: string, location: StorageLocation) => void
  close: () => void
}) {
  const [tab, setTab] = useState(initialTab)
  const [editor, setEditor] = useState<EditorState>('clean')
  const [base, setBase] = useState(project)
  const [draft, setDraft] = useState<ProjectSettingsDraft>(() => projectSettingsDraft(project))
  const [saving, setSaving] = useState(false)
  /** The Delete tab is deleting conversations and the project: the dialog stays open on that tab until it ends. */
  const [deleting, setDeleting] = useState(false)
  const [notice, setNotice] = useState<{ tone: 'success' | 'error'; text: string } | null>(null)
  const baseId = useId()
  // The rail reads a project's upstream only once the project is expanded; settings opened from a
  // collapsed project read it here, else the GitHub tab waits forever. The owner's reload is a
  // per-render closure over this dialog's fixed project, so only the missing value triggers it.
  const upstreamKnown = upstream !== undefined
  useEffect(() => {
    if (!upstreamKnown) reloadUpstream()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [upstreamKnown])
  // A project update replaces every editable setting. Keep the revision the draft
  // came from until a read is safe to adopt, or the server accepts our write.
  const dirty = JSON.stringify(draft) !== JSON.stringify(projectSettingsDraft(base))
  if (base.revision !== project.revision && !dirty) {
    setBase(project)
    setDraft(projectSettingsDraft(project))
  }
  const busy = saving || deleting || editor === 'busy'
  const { leave, confirmDiscard, dialog } = useDialogDraft(() => dirty || editor !== 'clean')
  // The old tab may still be behind a modal discard prompt when the switch is requested.
  const previousTab = useRef(tab)
  useLayoutEffect(() => {
    if (previousTab.current !== tab) document.getElementById(`${baseId}-${tab}`)?.focus()
    previousTab.current = tab
  }, [baseId, tab])
  const selectTab = (next: ProjectSettingsTab) => {
    if (!busy && tab !== next) confirmDiscard(editor === 'dirty', () => setTab(next))
  }
  async function save() {
    setNotice(null)
    let body: ReturnType<typeof projectUpdateBody>
    try { body = projectUpdateBody(draft, base) } catch (failure) {
      setNotice({ tone: 'error', text: failureText(failure, 'Check the settings.') }); return
    }
    setSaving(true)
    try {
      const updated = decodeProject(await api<unknown>(codingPaths.project(project.id), jsonRequest(body, 'PUT')))
      saved(updated)
      setBase(updated)
      setDraft(projectSettingsDraft(updated))
      setNotice({ tone: 'success', text: 'Settings saved.' })
    } catch (failure) {
      setNotice({ tone: 'error', text: failureText(failure, 'The settings were not saved.') })
    } finally {
      setSaving(false)
    }
  }
  const savable = tab === 'general' || tab === 'storage'
  const updateProject = (updated: CodingProject) => {
    // Renaming a branch or replacing credentials advances our own revision without editing the settings.
    if (project.revision === base.revision) setBase(updated)
    saved(updated)
  }
  return <ProjectEditor.Provider value={setEditor}><Dialog busy={busy} className="project-settings" description={project.name}
    onClose={() => leave(close)} size="large" title="Project settings"
    footer={savable ? <>
      {dirty && base.revision !== project.revision && <span className="dialog-footer-error" role="alert">
        These settings changed elsewhere. Reopen the project settings to see the latest version.
      </span>}
      {notice && (notice.tone === 'error' || !dirty) && <span className={notice.tone === 'success' ? 'dialog-footer-success' : 'dialog-footer-error'} role={notice.tone === 'error' ? 'alert' : 'status'}>
        {notice.text}</span>}
      <button className="secondary-button" disabled={busy} onClick={() => leave(close)} type="button">Close</button>
      <button className="primary-button" disabled={busy || !dirty || base.revision !== project.revision} onClick={keepFocusInSection(save)} type="button">{saving ? 'Saving…' : 'Save changes'}</button>
    </> : undefined}>
    <div aria-label="Settings sections" className="dialog-tabs" role="tablist" onKeyDown={event => {
      const index = settingsTabs.findIndex(item => item.id === tab)
      const next = event.key === 'ArrowRight' ? (index + 1) % settingsTabs.length
        : event.key === 'ArrowLeft' ? (index + settingsTabs.length - 1) % settingsTabs.length
          : event.key === 'Home' ? 0 : event.key === 'End' ? settingsTabs.length - 1 : null
      if (next === null) return
      event.preventDefault()
      selectTab(settingsTabs[next]!.id)
    }}>
      {settingsTabs.map(item => <button aria-controls={`${baseId}-panel`} aria-selected={tab === item.id} disabled={busy && tab !== item.id}
        id={`${baseId}-${item.id}`} key={item.id} onClick={() => selectTab(item.id)} role="tab" tabIndex={tab === item.id ? 0 : -1} type="button">{item.label}</button>)}
    </div>
    <div aria-labelledby={`${baseId}-${tab}`} className="dialog-tab-panel" id={`${baseId}-panel`} onClick={catchDroppedFocus} role="tabpanel">
      {tab === 'general' && <GeneralSettings agents={agents} draft={draft} openRules={() => leave(() => {
        if (openRules) openRules(project)
        else { close(); openAccountPanel('rules') }
      })} rulesInAccount={!openRules} project={project}
        providers={providers} saved={updateProject} saving={busy} setDraft={setDraft} upstream={upstream} />}
      {tab === 'github' && <UpstreamSettings changed={upstreamChanged} project={project} reload={reloadUpstream} upstream={upstream} />}
      {tab === 'storage' && <StorageSettings draft={draft} observed={location => storageObserved(project.id, location)} project={project}
        saved={updateProject} saving={saving} setDraft={setDraft} />}
      {tab === 'project' && <DeleteProject conversations={conversations} conversationsDeleted={conversationsDeleted}
        deleted={() => { deleted(project.id); close() }} project={project} reloadConversations={reloadConversations} setDeleting={setDeleting} />}
    </div>
  </Dialog>{dialog}</ProjectEditor.Provider>
}

function GeneralSettings({ project, agents, providers, draft, setDraft, saving, openRules, rulesInAccount, upstream, saved }: {
  project: CodingProject
  agents: readonly Agent[]
  providers: readonly ProviderRecord[]
  draft: ProjectSettingsDraft
  setDraft: (draft: ProjectSettingsDraft) => void
  saving: boolean
  openRules: () => void
  /** A User's rules are in Account → Rules, an Administrator's in Settings → Rules (filtered to this project). */
  rulesInAccount: boolean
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
      <p><Icon name="folder" /><span>Stored on: {storageKindLabel[project.storageKind]}{project.storage
        ? <> <code>{storageSourceLabel(project.storage)}</code></> : null}.</span></p>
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
      <button className="secondary-button" onClick={openRules} type="button">{rulesInAccount ? 'Open in Account → Rules' : 'Open in Settings → Rules'}</button>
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
  const opener = useRef<HTMLButtonElement>(null)
  useProjectEditor(name !== null && name !== project.defaultBranch, busy)
  const mirrored = upstream?.status === 'loaded' && upstream.value.configured
  const known = upstream?.status === 'loaded'
  async function rename() {
    setError(null)
    let body: ReturnType<typeof defaultBranchBody>
    try { body = defaultBranchBody(name ?? '', project.revision) } catch (failure) { setError(failureText(failure, 'Check the name.')); return }
    const restoreFocus = rememberFocus(() => opener.current, { formField: false })
    setBusy(true)
    try {
      saved(decodeProject(await api<unknown>(codingPaths.defaultBranch(project.id), jsonRequest(body, 'PUT'))))
      setName(null)
    } catch (failure) {
      setError(failureText(failure, 'The default branch was not renamed.'))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  if (name === null) return <p><Icon name="branch" /><span>Default branch <code>{project.defaultBranch}</code>{mirrored
    ? ': a read-only mirror of the GitHub repository’s default branch; rename it on GitHub.'
    : ': conversations branch from it; Harness never commits to it.'}
    {known && !mirrored && <> <button className="ghost-button inline-rename" disabled={project.state !== 'ready'} onClick={() => setName(project.defaultBranch)}
      ref={opener} type="button">Rename</button></>}</span></p>
  return <div className="default-branch-rename">
    <label>New default branch name
      <input autoFocus disabled={busy} maxLength={63} onChange={event => setName(event.target.value)}
        spellCheck={false} value={name} /></label>
    <small>Renames <code>{project.defaultBranch}</code> in the repository. Every conversation compares against the new name from its next
      turn; it is refused while a conversation is working.</small>
    <div className="dialog-actions">
      <button className="secondary-button" disabled={busy} onClick={() => { setName(null); setError(null); focusIfDropped(() => opener.current) }} type="button">Cancel</button>
      <button className="primary-button" disabled={busy || name.trim() === project.defaultBranch} onClick={() => void rename()}
        type="button">{busy ? 'Renaming…' : 'Rename branch'}</button>
    </div>
    {error && <p className="error" role="alert">{error}</p>}
  </div>
}

/** docs/language-packs.md#project-settings: which installed packs apply here and the format switch. */
function LanguageSettings({ draft, set }: { draft: ProjectSettingsDraft; set: (change: Partial<ProjectSettingsDraft>) => void }) {
  const [catalog, setCatalog] = useState<Loadable<ClientBootstrap['languagePacks']>>({ status: 'loading' })
  useEffect(() => {
    const controller = new AbortController()
    api<unknown>(CLIENT_BOOTSTRAP_PATH, { signal: controller.signal })
      .then(value => setCatalog({ status: 'loaded', value: decodeClientBootstrap(value).languagePacks }))
      .catch(failure => { if (!controller.signal.aborted) setCatalog({ status: 'failed', error: failureText(failure, 'Language packs could not be listed.') }) })
    return () => controller.abort()
  }, [])
  const packs = catalog.status === 'loaded' ? catalog.value : []
  const installed = packs.map(pack => pack.id)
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
        <small>Diagnostics after edits, code navigation and formatting from every pack this Harness has installed.</small></span>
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
  if (upstream.status === 'failed') return <PaneError message={upstream.error} retry={reload} />
  return <UpstreamForm changed={changed} key={upstream.value.revision ?? 'new'} project={project} view={upstream.value} />
}

function UpstreamForm({ project, view, changed }: { project: CodingProject; view: UpstreamView; changed: (view: UpstreamView) => void }) {
  const [draft, setDraft] = useState<UpstreamDraft>(() => upstreamDraft(view))
  const [busy, setBusy] = useState<'save' | 'remove' | 'sync' | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [sync, setSync] = useState<UpstreamSyncResult | null>(null)
  const baseline = upstreamDraft(view)
  const dirty = (Object.keys(baseline) as (keyof UpstreamDraft)[]).some(key => draft[key] !== baseline[key])
  useProjectEditor(dirty, busy !== null)
  const set = (change: Partial<UpstreamDraft>) => setDraft(current => ({ ...current, ...change }))
  const formId = useId()
  const run = keepingFocus(async (kind: 'save' | 'remove' | 'sync', work: () => Promise<void>) => {
    setError(null); setBusy(kind)
    try { await work() } catch (failure) { setError(failureText(failure, 'GitHub did not accept the change.')) } finally { setBusy(null) }
  }, { preventScroll: true, formField: false })
  const save = (event: FormEvent) => {
    event.preventDefault()
    void run('save', async () => {
      const body = upstreamRequestBody(draft, view.revision, view.credentialConfigured)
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
        : tokenExpired(view.credentialExpiresAt, Date.now())
          ? <span className="tone-badge tone-danger">Token expired {formatDate(view.credentialExpiresAt!)}: replace it</span>
          : <span className="tone-badge tone-positive">Token saved{view.credentialExpiresAt
            ? ` · expires ${formatDate(view.credentialExpiresAt)}` : ''}</span>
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
        {draft.credentialAction === 'replace' && <label>{view.credentialConfigured ? 'New token' : 'Token (optional for a public repository)'}
          <input autoComplete="off" disabled={!view.credentialStorageAvailable} onChange={event => set({ token: event.target.value })}
            placeholder="github_pat_…" spellCheck={false} type="password" value={draft.token} /></label>}
        <small>Write-only: Harness stores it encrypted and never shows it again, and agents never see it. Use a fine-grained token
          for this repository only, with <strong>Contents: Read and write</strong> and <strong>Pull requests: Read and write</strong>.
          A public repository can sync without one; pull requests need it.</small>
      </fieldset>
    </fieldset>
    {error && <p className="error" ref={reveal} role="alert">{error}</p>}
    {view.lastFetch && <p className="muted dialog-note">Last sync <time dateTime={view.lastFetch.at}>{formatDateTime(view.lastFetch.at)}</time>
      {view.lastFetch.status ? ` · ${view.lastFetch.status.replaceAll('_', ' ')}` : ''}{view.lastFetch.error ? ` · ${view.lastFetch.error}` : ''}</p>}
    {sync && <p className={sync.status === 'diverged' ? 'coding-notice danger compact' : 'workspace-success'} role="status">{sync.message}</p>}
    {view.configured && dirty && <p className="muted dialog-note" role="status">Save your changes or reset the form before syncing or removing the upstream.</p>}
    {view.configured && <p className="muted dialog-note">Remove upstream also deletes the saved token and every branch record. Pull requests stay on GitHub.</p>}
    <div className="dialog-actions">
      <button className="primary-button" disabled={busy !== null} type="submit">
        {busy === 'save' ? 'Verifying with GitHub…' : view.configured ? 'Save GitHub settings' : 'Connect repository'}</button>
      {dirty && <button className="secondary-button" disabled={busy !== null} onClick={() => { setDraft(baseline); setError(null) }}
        type="button">Reset GitHub form</button>}
      {view.configured && <button className="secondary-button" disabled={busy !== null || dirty} onClick={syncNow} type="button">
        <Icon name="refresh" />{busy === 'sync' ? 'Syncing…' : 'Sync from GitHub now'}</button>}
      {view.configured && <ConfirmButton className="danger-button" confirmLabel="Confirm remove" disabled={busy !== null || dirty}
        message="Removes the repository settings, the saved token and every branch record. Pull requests stay on GitHub."
        onConfirm={remove}>Remove upstream</ConfirmButton>}
    </div>
  </form>
}

function StorageSettings({ project, draft, setDraft, saving, saved, observed }: {
  project: CodingProject
  draft: ProjectSettingsDraft
  setDraft: (draft: ProjectSettingsDraft) => void
  saving: boolean
  saved: (project: CodingProject) => void
  observed: (location: StorageLocation) => void
}) {
  const [value, setReport] = useState<StorageReport | null>(null)
  /** `check` re-probes the share (Check now), `measure` also schedules a measurement (Measure now), null only reads. */
  const [refresh, setRefresh] = useState<{ attempt: number; kind: 'check' | 'measure' | null }>({ attempt: 0, kind: null })
  /** A read that re-probes the share is in flight. */
  const [probing, setProbing] = useState(false)
  const [refreshError, setRefreshError] = useState<string | null>(null)
  const observedRef = useRef(observed)
  observedRef.current = observed
  useEffect(() => {
    const controller = new AbortController()
    setProbing(refresh.kind !== null)
    setRefreshError(null)
    api<unknown>(codingPaths.storage(project.id, refresh.kind), { signal: controller.signal })
      .then(value => {
        if (controller.signal.aborted) return
        const decoded = decodeStorageReport(value)
        setReport(decoded)
        observedRef.current(decoded.location)
      })
      .catch(failure => {
        if (controller.signal.aborted) return
        // A failed refresh must not tear down an open credential form.
        setRefreshError(failureText(failure, 'Storage could not be read.'))
      })
      .finally(() => { if (!controller.signal.aborted) setProbing(false) })
    return () => controller.abort()
  }, [project.id, refresh])
  const usage = value ? storageUsage(value) : null
  const measurement = value?.measurement ?? null
  const focusAfterProbe = useFocusAfter(probing)
  const reread = (kind: 'check' | 'measure' | null) => {
    if (kind !== null) focusAfterProbe()
    setRefresh(current => ({ attempt: current.attempt + 1, kind }))
  }
  // Both the quota and the SMB credential update the project at the same revision.
  return <fieldset className="dialog-form plain storage-settings" disabled={saving}>
    {project.storageKind === 'local'
      ? <div className="dialog-facts"><p><Icon name="folder" /><span>Location: {storageKindLabel.local} (the existing workspace volume).</span></p></div>
      : value && <ShareLocation checking={probing} check={() => reread('check')}
        location={value.location} project={project} reread={() => reread(null)} saved={saved} />}
    {refreshError ? <PaneError message={value ? `Showing the previous storage report. ${refreshError}` : refreshError} retry={() => reread(null)} />
      : !value && <p className="muted" role="status">Reading storage…</p>}
    {value && <>
      <h3 className="storage-subheading">Usage</h3>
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
        {project.storageKind === 'local' && <div><dt>Workspace disk free</dt>
          <dd>{value.disk ? `${compactByteCount(value.disk.freeBytes)} of ${compactByteCount(value.disk.totalBytes)}` : '—'}</dd></div>}
      </dl>
      <p className="muted dialog-note">{measurement
        ? <>Measured <time dateTime={measurement.measuredAt}>{formatDateTime(measurement.measuredAt)}</time>
          {measurement.truncated ? ' (partial: very large trees are sampled)' : ''}. Dependencies are counted inside worktrees.</>
        : 'Not measured yet.'}{value.refreshRequested ? ' A new measurement is scheduled; refresh in a moment.' : ''}
        {project.storageKind !== 'local' && ' The share’s free space is the file server’s; Harness does not read it.'}</p>
      <div className="dialog-actions">
        <button className="secondary-button" disabled={probing} onClick={() => reread('measure')} type="button"><Icon name="refresh" />Measure now</button>
        <button className="ghost-button" disabled={probing} onClick={() => reread(null)} type="button">Refresh</button>
      </div>
    </>}
    <label>Soft quota (GiB)
      <input inputMode="decimal" onChange={event => setDraft({ ...draft, softQuotaGiB: event.target.value })} value={draft.softQuotaGiB} /></label>
    <small>A warning threshold for history, worktrees and caches together; Harness never deletes work to stay under it.</small>
  </fieldset>
}

/**
 * A remote project's share (docs/remote-storage.md): its settings, live state, the git settings
 * probed at creation, its known differences and, for SMB, the write-only credential. The location
 * itself cannot be edited: storage is fixed at creation.
 */
function ShareLocation({ project, location, check, checking, reread, saved }: {
  project: CodingProject
  location: StorageLocation
  check: () => void
  checking: boolean
  reread: () => void
  saved: (project: CodingProject) => void
}) {
  const settings = location.settings
  const state = storageStateLabel[location.state]
  const facts = location.gitConfig ? gitConfigFacts(location.gitConfig) : []
  const forced = settings ? forcedStorageOptions(settings.kind, settings.options.find(option => option.startsWith('vers='))?.slice(5)) : []
  return <section aria-labelledby={`${project.id}-share`} className="share-location">
    <div className="share-location-header">
      <h3 className="storage-subheading" id={`${project.id}-share`}>{storageKindLabel[location.kind]}</h3>
      <span className={`tone-badge tone-${state.tone}`}>{state.label}</span>
      <button className="secondary-button" disabled={checking} onClick={check} type="button"><Icon name="refresh" />{checking ? 'Checking…' : 'Check now'}</button>
    </div>
    <p className="muted share-state" role="status">{location.state === 'online'
      ? <>The share answers{location.probeMilliseconds !== null ? ` (probe ${location.probeMilliseconds} ms)` : ''}.</>
      : <>{location.reason}</>}
      {location.checkedAt && <> Checked <time dateTime={location.checkedAt}>{formatDateTime(location.checkedAt)}</time>.</>}</p>
    <dl className="share-facts">
      <div><dt>Location</dt><dd><code>{location.source ?? (settings ? storageSourceLabel(settings) : '—')}</code></dd></div>
      <div><dt>Your mount options</dt><dd>{settings && settings.options.length > 0
        ? settings.options.map(option => <code key={option}>{option}</code>) : 'Harness defaults'}</dd></div>
      <div><dt>Always set by Harness</dt><dd>{forced.map(option => <code key={option}>{option}</code>)}</dd></div>
      {facts.length > 0 && <div><dt>Git on this share</dt><dd><ul>{facts.map(fact => <li key={fact}>{fact}</li>)}</ul>
        <small>{Object.entries(location.gitConfig!).map(([key, setting]) => `${key}=${setting}`).join(' · ')}</small></dd></div>}
    </dl>
    {location.differences.length > 0 && <details className="dialog-more">
      <summary>Known differences on this share ({location.differences.length})</summary>
      <ul className="storage-differences">{location.differences.map(item => <li key={item}>{item}</li>)}</ul>
    </details>}
    {location.credential && <ShareCredential credential={location.credential} offline={location.state !== 'online'} project={project}
      reread={reread} saved={saved} />}
    <p className="muted dialog-note">Storage is fixed at creation and cannot be changed here. To move this project, create a new project on the other
      storage (import or clone it), then delete this one; deleting unmounts the share and leaves its files there.</p>
  </section>
}

const isCredentialField = (field: StorageField | null) =>
  field === 'credential.username' || field === 'credential.password' || field === 'credential.domain'

/** Replace the SMB credential (PUT .../{id} `storageCredential: replace`): write-only, an offline share is remounted with it at once. */
function ShareCredential({ project, credential, offline, reread, saved }: {
  project: CodingProject
  credential: StorageCredentialView
  offline: boolean
  reread: () => void
  saved: (project: CodingProject) => void
}) {
  const [draft, setDraft] = useState<CredentialDraft | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<{ field: StorageField | null; message: string } | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [submitted, setSubmitted] = useState(false)
  useProjectEditor(draft !== null && (draft.password !== '' || draft.username !== (credential.username ?? '')
    || draft.domain !== (credential.domain ?? '')), busy)
  const errors = draft ? credentialDraftErrors(draft) : {}
  const shown = (field: StorageField) => error?.field === field ? error.message : submitted ? errors[field] : undefined
  const begin = () => { setDraft({ username: credential.username ?? '', password: '', domain: credential.domain ?? '' }); setNotice(null); setError(null); setSubmitted(false) }
  async function replace(event: FormEvent) {
    event.preventDefault()
    if (!draft) return
    setSubmitted(true)
    setError(null)
    let storageCredential: ReturnType<typeof storageCredentialBody>
    try { storageCredential = storageCredentialBody(draft) } catch (failure) {
      if (failure instanceof StorageDraftError) {
        event.currentTarget.querySelector<HTMLElement>(`[data-storage-field="${failure.field}"]`)?.focus()
      } else setError({ field: null, message: failureText(failure, 'Check the credential.') })
      return
    }
    setBusy(true)
    try {
      const body = { ...projectUpdateBody(projectSettingsDraft(project), project), storageCredential }
      saved(decodeProject(await api<unknown>(codingPaths.project(project.id), jsonRequest(body, 'PUT'))))
      setDraft(null)
      setNotice(offline ? 'Credential replaced; Harness tried to mount the share with it. The state above shows the result.' : 'Credential replaced.')
      reread()
    } catch (failure) {
      setError({ field: storageErrorField(failure), message: failureText(failure, 'The credential was not replaced.') })
    } finally {
      setBusy(false)
    }
  }
  const input = (field: StorageField, label: string, value: string, change: (value: string) => CredentialDraft, props: InputHTMLAttributes<HTMLInputElement>) =>
    <StorageInput error={shown(field)} input={props} label={label} name={field}
      onChange={next => { setDraft(change(next)); if (error?.field === field) setError(null) }} value={value} />
  return <fieldset className="token-field share-credential">
    <legend>Credential <span className={`tone-badge tone-${credential.configured ? 'positive' : 'danger'}`}>
      {credential.configured ? 'Saved' : 'Missing'}</span></legend>
    {credential.configured
      ? <p className="muted">Mounts as <code>{credential.domain ? `${credential.domain}\\` : ''}{credential.username}</code>. The password is
        write-only and never shown.</p>
      : <p className="muted">No credential is stored, so the share cannot be mounted. Enter one to mount it.</p>}
    {draft === null
      ? <div className="dialog-actions"><button className="secondary-button" onClick={begin} type="button">Replace credential</button></div>
      : <form onSubmit={event => void keepingFocus(replace)(event)}>
        <fieldset className="dialog-form plain" disabled={busy}>
          <div className="dialog-grid">
            {input('credential.username', 'Username', draft.username, value => ({ ...draft, username: value }), { autoComplete: 'off', autoFocus: true, spellCheck: false })}
            {input('credential.domain', 'Domain (optional)', draft.domain, value => ({ ...draft, domain: value }), { autoComplete: 'off', spellCheck: false })}
            {input('credential.password', 'New password', draft.password, value => ({ ...draft, password: value }), { autoComplete: 'new-password', type: 'password' })}
          </div>
          <small>{offline ? 'The share is offline: Harness mounts it with the new credential as soon as it is saved.'
            : 'Used from the next mount (after a restart or an outage); the current mount stays.'}</small>
        </fieldset>
        {/* A refusal that names no credential input (the location is no longer approved, the share is offline) is shown whole. */}
        {error && !isCredentialField(error.field) && <p className="error" role="alert">{error.message}</p>}
        <div className="dialog-actions">
          <button className="secondary-button" disabled={busy} onClick={() => { setDraft(null); setError(null) }} type="button">Cancel</button>
          <button className="primary-button" disabled={busy} type="submit">{busy ? 'Saving…' : 'Save credential'}</button>
        </div>
      </form>}
    {notice && <p className="workspace-success" role="status">{notice}</p>}
  </fieldset>
}

/**
 * The Delete tab. A project with conversations is deleted together with them: each conversation through its own settled
 * deletion (DELETE /api/conversations/{id}, as the rail's Delete does), one after another, then the project. A refused
 * conversation stops it there: what was deleted stays deleted, and the project is kept.
 */
function DeleteProject({ project, conversations, reloadConversations, conversationsDeleted, setDeleting, deleted }: {
  project: CodingProject
  conversations: Loadable<CodingConversationRow[]> | undefined
  reloadConversations: () => void
  conversationsDeleted: (conversations: readonly CodingConversationRow[]) => void
  setDeleting: (deleting: boolean) => void
  deleted: () => void
}) {
  const [progress, setProgress] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  // The rail reads a project's conversations only once it is expanded; settings opened from a collapsed project read them
  // here (the owner's reload is a per-render closure over this dialog's fixed project, so only the missing value triggers it).
  const listKnown = conversations !== undefined
  useEffect(() => {
    if (!listKnown) reloadConversations()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [listKnown])
  // A list that could not be read offers the plain deletion: the server refuses a project that still has conversations.
  const rows = conversations?.status === 'loaded' ? conversations.value : []
  const count = rows.length
  const busy = progress !== null
  const remove = async () => {
    setError(null)
    setDeleting(true)
    const removed: CodingConversationRow[] = []
    let refusal: string | null = null
    // All or nothing from the user's view: what would keep the project (a channel binding that targets it) is asked
    // first, so no conversation is deleted for a project that then stays.
    if (rows.length > 0) {
      setProgress('Checking that the project can be deleted…')
      try {
        const blocker = decodeDeletionCheck(await api<unknown>(codingPaths.projectDeletion(project.id)))
        if (blocker !== null) refusal = `${blocker} Nothing was deleted.`
      } catch (failure) {
        refusal = `${failureText(failure, 'Whether the project can be deleted could not be checked.')} Nothing was deleted.`
      }
    }
    for (const row of refusal === null ? rows : []) {
      setProgress(`Deleting conversation ${removed.length + 1} of ${rows.length}…`)
      try { await api<void>(`/api/conversations/${encodeURIComponent(row.conversationId)}`, { method: 'DELETE' }) } catch (failure) {
        // Already deleted elsewhere (another tab, a channel): gone is what was asked for.
        if (failure instanceof ApiError && failure.status === 404) { removed.push(row); continue }
        refusal = `“${row.title ?? 'Untitled conversation'}” was not deleted: ${failureText(failure, 'The conversation could not be deleted.')} `
          + `${removed.length === 0 ? 'Nothing was deleted' : `${removed.length} of ${rows.length} conversations were deleted`} and the project was kept. `
          + 'Finish or stop what that conversation is doing, then delete the project again.'
        break
      }
      removed.push(row)
    }
    if (refusal === null) {
      setProgress('Deleting the project…')
      try { await api<unknown>(codingPaths.project(project.id), { method: 'DELETE' }) } catch (failure) {
        // The conversations are gone and only the project's own deletion failed (a share that would not unmount): that
        // state is whole (a project without conversations), and the plain delete finishes it.
        refusal = removed.length === 0 ? failureText(failure, 'The project was not deleted.')
          : `${removed.length === 1 ? 'The conversation was' : `All ${removed.length} conversations were`} deleted, but the project itself was not: `
            + `${failureText(failure, 'The project was not deleted.')} Nothing else is lost; Delete project again finishes it.`
      }
    }
    // What is gone is forgotten whether or not the rest followed (a selected conversation among them is no longer shown).
    if (removed.length > 0) conversationsDeleted(removed)
    // The dialog closes with the project: no state of this tab is left to reset.
    if (refusal === null) { deleted(); return }
    // Any refusal may mean the list is not what the server has (a conversation started elsewhere): read it again.
    reloadConversations()
    setError(refusal)
    setProgress(null)
    setDeleting(false)
  }
  const stays = project.storageKind === 'local' ? 'Branches and pull requests already on GitHub stay there.'
    : 'Branches and pull requests already on GitHub stay there, and so do the repository and every other file on the share.'
  return <div className="danger-panel">
    <strong>Delete {project.name}</strong>
    <p>{project.storageKind === 'local'
      ? 'Deletes the repository, its worktrees, checkpoints and project rules from this server.'
      : 'Unmounts the share and deletes the project’s checkpoints, rules and credential from Harness.'} {stays}</p>
    {count > 0 && <p><strong>This also deletes {count === 1 ? 'the project’s conversation' : `the project’s ${count} conversations`}:</strong>{' '}
      {count === 1 ? 'its transcript, its branch and worktree with any work that was not merged or pushed, and its checkpoints.'
        : 'their transcripts, their branches and worktrees with any work that was not merged or pushed, and their checkpoints.'}
      {' '}A conversation that is still working is not deleted: the deletion stops there and names it. Its open terminals are closed. While a
      Cloak channel binding targets this project nothing is deleted: remove the project from that binding first.</p>}
    {conversations?.status === 'loading' && <p role="status">Reading the project’s conversations…</p>}
    {conversations?.status === 'failed' && <PaneError message={conversations.error} retry={reloadConversations} />}
    {error && <p className="error" role="alert">{error}</p>}
    {busy && <p role="status">{progress}</p>}
    <ConfirmButton className="danger-button" confirmLabel="Confirm delete" disabled={busy || conversations === undefined || conversations.status === 'loading'}
      message={count > 0
        ? `Delete “${project.name}” and its ${count === 1 ? 'conversation, with its transcript, branch,' : `${count} conversations, with their transcripts, branches,`} unmerged work and checkpoints, and everything else Harness stores for the project? This cannot be undone.`
        : `Delete “${project.name}” and everything Harness stores for it? This cannot be undone.`} onConfirm={keepFocusInSection(remove)}>
      {busy ? 'Deleting…' : count > 1 ? `Delete project and its ${count} conversations` : count === 1 ? 'Delete project and its conversation' : 'Delete project'}</ConfirmButton>
  </div>
}
