import { useEffect, useRef, useState } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { KeyboardScrollable } from './messageBody.ts'
import {
  LANGUAGE_PACK_POLL_MILLISECONDS,
  idleDuration,
  languagePackIdleGrace,
  languagePackInstallLabel,
  languagePackProgress,
  languagePackSessionAgent,
  languagePacksNeedPolling,
  languagePackState,
  readLanguagePack,
  readLanguagePackCatalog,
  readLanguagePackRuntime,
  shortDigest,
  withLanguagePack,
  type LanguagePack,
  type LanguagePackCatalog,
  type LanguagePackRuntime,
} from './languagePacks.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDateTime } from './dateTime.ts'
import { keepFocusInSection, keepingFocus } from './focusRestore.ts'

const when = (timestamp: string) => formatDateTime(timestamp)

/** Installation-wide language packs on the shared tools volume, and the language
 * server sessions currently running from them. Unmounting stops every request. */
export function LanguagePackSettings({ agents, request = api }: { agents: readonly { id: string; name: string }[]; request?: typeof api }) {
  const [catalog, setCatalog] = useState<LanguagePackCatalog | null>(null)
  // Mounting starts the initial load; never paint the failed-load recovery state first.
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [pending, setPending] = useState<string | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)
  const [message, setMessage] = useState<string | null>(null)
  const [runtime, setRuntime] = useState<LanguagePackRuntime | null>(null)
  const [runtimeLoading, setRuntimeLoading] = useState(true)
  const [runtimeError, setRuntimeError] = useState<string | null>(null)
  const lifetime = useRef<AbortController | null>(null)
  // Every catalog read takes the next generation and only the latest may be adopted.
  // An install/uninstall also advances it when it starts and settles, so a read that
  // may predate the acknowledged change cannot overwrite it.
  const catalogGeneration = useRef(0)
  const runtimeGeneration = useRef(0)
  const mutationBusy = useRef(false)

  async function loadCatalog(signal: AbortSignal, announce = false) {
    const isCurrent = latestRequestGuard(catalogGeneration, signal)
    if (announce) setLoading(true)
    try {
      const next = readLanguagePackCatalog(await request<unknown>('/api/language-packs', { signal }))
      if (!isCurrent()) return
      setCatalog(next); setLoadError(null)
    } catch (failure) {
      if (isCurrent()) setLoadError(failureText(failure, 'Language packs could not be loaded.'))
    } finally {
      if (announce && !signal.aborted) setLoading(false)
    }
  }

  async function loadRuntime(signal: AbortSignal) {
    const isCurrent = latestRequestGuard(runtimeGeneration, signal)
    setRuntimeLoading(true)
    try {
      const next = readLanguagePackRuntime(await request<unknown>('/api/language-packs/runtime', { signal }))
      if (!isCurrent()) return
      setRuntime(next); setRuntimeError(null)
    } catch (failure) {
      if (!isCurrent()) return
      setRuntime(null); setRuntimeError(failureText(failure, 'Language server sessions could not be loaded.'))
    } finally {
      if (isCurrent()) setRuntimeLoading(false)
    }
  }

  const change = keepingFocus(async (pack: LanguagePack, kind: 'install' | 'uninstall') => {
    const signal = lifetime.current?.signal
    if (!signal || mutationBusy.current) return
    mutationBusy.current = true
    catalogGeneration.current += 1
    setPending(pack.id); setActionError(null); setMessage(null)
    const path = `/api/language-packs/${encodeURIComponent(pack.id)}`
    try {
      const acknowledged = readLanguagePack(await request<unknown>(kind === 'install' ? `${path}/install` : path,
        { ...(kind === 'install' ? jsonRequest({}) : { method: 'DELETE' }), signal }))
      if (signal.aborted) return
      if (acknowledged.id !== pack.id) throw new Error(`The server acknowledged a different language pack (${acknowledged.id}).`)
      catalogGeneration.current += 1
      setCatalog(current => current && withLanguagePack(current, acknowledged))
      setMessage(`${pack.language}: ${kind === 'install' ? 'installation' : 'removal'} accepted.`)
    } catch (failure) {
      if (signal.aborted) return
      // The request may have been rejected for state this page has not seen yet
      // (another operation, an existing install, the tools volume): show the server's.
      setActionError(`${failureText(failure, 'The language pack request failed.')} Reloading current status.`)
      void loadCatalog(signal)
    } finally {
      if (!signal.aborted) { mutationBusy.current = false; setPending(null) }
    }
  })

  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    void loadCatalog(controller.signal, true)
    void loadRuntime(controller.signal)
    return () => {
      controller.abort(); lifetime.current = null; mutationBusy.current = false
    }
    // A Settings remount starts a new request generation; request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [request])

  const polling = languagePacksNeedPolling(catalog)
  useEffect(() => {
    if (!polling) return
    const controller = new AbortController()
    pollWhileVisible(() => loadCatalog(controller.signal), () => LANGUAGE_PACK_POLL_MILLISECONDS, controller.signal)
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [polling, request])

  const volumeAvailable = catalog?.toolsVolume.available ?? false
  return <div className={`settings-group${catalog?.packs.length ? ' language-packs' : ''}`}>
    <section aria-labelledby="language-packs-title" className={workspaceClasses.surface} aria-busy={loading}>
      <WorkspaceSurfaceHeader description="Installed once for every agent; workspace language tools load them from the shared tools volume."
        meta="Tool service" title="Installed toolchains" titleId="language-packs-title"
        actions={<button type="button" disabled={loading} onClick={keepFocusInSection(async () => { if (lifetime.current) await loadCatalog(lifetime.current.signal, true) })}>Reload</button>} />
      {catalog && !catalog.toolsVolume.available && <p className="storage-warning" role="alert">
        The shared tools volume is unavailable{catalog.toolsVolume.error ? `: ${catalog.toolsVolume.error}` : '.'} Packs cannot be installed until it is mounted.</p>}
      {loadError && <p className="error" role="alert">{catalog ? `Status could not be refreshed: ${loadError}` : loadError}</p>}
      {actionError && <p className="error" role="alert">{actionError}</p>}
      {message && <p className="workspace-success" role="status">{message}</p>}
      {loading && <p className="muted" role="status">Loading language packs…</p>}
      {catalog && catalog.packs.length === 0 && <p className="muted">This server build offers no language packs.</p>}
    </section>
    {catalog?.packs.map(pack => <LanguagePackCard key={pack.id} pack={pack} busy={pending !== null}
      installable={volumeAvailable} defaultIdleSeconds={runtime?.limits?.idleSeconds ?? null} onChange={kind => void change(pack, kind)} />)}
    <section aria-labelledby="language-pack-runtime-title" className={workspaceClasses.surface} aria-busy={runtimeLoading}>
      <WorkspaceSurfaceHeader description="Language servers started on demand for agent workspaces." meta="Runtime"
        title="Language server sessions" titleId="language-pack-runtime-title"
        actions={<button type="button" disabled={runtimeLoading} onClick={keepFocusInSection(async () => { if (lifetime.current) await loadRuntime(lifetime.current.signal) })}>Refresh sessions</button>} />
      {runtimeLoading && <p className="muted" role="status">Loading language server sessions…</p>}
      {runtimeError && <p className="error" role="alert">{runtimeError}</p>}
      {runtime && <LanguagePackRuntimeStatus agents={agents} runtime={runtime} />}
    </section>
  </div>
}

function LanguagePackCard({ pack, busy, installable, defaultIdleSeconds, onChange }: {
  pack: LanguagePack
  busy: boolean
  installable: boolean
  /** The runtime's default idle grace, for packs without their own; null while unknown. */
  defaultIdleSeconds: number | null
  onChange: (kind: 'install' | 'uninstall') => void
}) {
  const installLabel = languagePackInstallLabel(pack)
  const progress = pack.operation && languagePackProgress(pack.operation)
  const titleId = `language-pack-${pack.id}-title`
  const chip = pack.operation ? 'checking' : pack.installed === null ? '' : pack.installed.current ? 'reachable' : 'checking'
  const capabilities = [pack.features.diagnostics && 'Diagnostics', pack.features.navigation && 'Navigation'].filter(Boolean).join(' · ')
  return <article aria-labelledby={titleId} className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title={pack.language} titleId={titleId} description={pack.summary || undefined}
      meta={<span className={`status-chip ${chip}`}>{languagePackState(pack)}</span>}
      actions={<>
        {installLabel && <button type="button" disabled={busy || pack.operation !== null || !installable}
          aria-label={pack.installed ? `Update ${pack.language} to v${pack.version}` : `Install ${pack.language}`}
          title={installable ? undefined : 'The shared tools volume is unavailable.'}
          onClick={() => onChange('install')}>{installLabel}</button>}
        {pack.installed && <ConfirmButton className="danger" confirmLabel="Confirm uninstall" label={`Uninstall ${pack.language}`}
          disabled={busy || pack.operation !== null}
          message={`Remove ${pack.language} v${pack.installed.version} from the shared tools volume? Its language tools stop working for every agent until it is installed again.`}
          onConfirm={() => onChange('uninstall')}>Uninstall</ConfirmButton>}
      </>} />
    {progress && <div className="language-pack-progress">
      <p role="status">{progress.status}</p>
      <progress aria-label={`${pack.language} ${pack.operation!.kind === 'install' ? 'installation' : 'removal'} progress`}
        max={1} {...(progress.fraction === null ? {} : { value: progress.fraction })} />
      {progress.bytes && <small>{progress.bytes}</small>}
    </div>}
    {pack.lastError && <p className="error" role="alert">{pack.lastError.message} ({when(pack.lastError.at)})</p>}
    <dl className="language-pack-facts">
      <div><dt>Offered version</dt><dd>v{pack.version}</dd></div>
      <div><dt>Installed</dt><dd>{pack.installed ? `v${pack.installed.version} · ${pack.installed.installedAt ? when(pack.installed.installedAt) : 'date not recorded'}` : 'No'}</dd></div>
      <div><dt>File types</dt><dd>{pack.fileTypes.length > 0 ? pack.fileTypes.join(', ') : 'None'}</dd></div>
      <div><dt>Language server</dt><dd>{capabilities || 'None'}</dd></div>
      <div><dt>Idle sessions stop after</dt><dd>{languagePackIdleGrace(pack, defaultIdleSeconds)}</dd></div>
      <div><dt>Formatter</dt><dd>{pack.features.formatter ?? 'None'}</dd></div>
      <div><dt>Linters</dt><dd>{pack.features.linters.length > 0 ? pack.features.linters.join(', ') : 'None'}</dd></div>
      <div><dt>Requires in execution image</dt><dd>{pack.requires.length > 0
        ? pack.requires.map(tool => `${tool.name} (${tool.path})`).join(', ') : 'Nothing additional'}</dd></div>
      <div><dt>Download size</dt><dd>{compactByteCount(pack.downloadBytes)}</dd></div>
    </dl>
    <details className="language-pack-details">
      <summary>Components and licences ({pack.components.length})</summary>
      {pack.components.length === 0 ? <p className="muted">No downloaded components.</p> : <KeyboardScrollable as="div" className="language-pack-table"
        label={`${pack.language} components`}>
        <table className="devices-table">
          <thead><tr><th scope="col">Component</th><th scope="col">Version</th><th scope="col">Licence</th><th scope="col">Size</th><th scope="col">SHA-256</th></tr></thead>
          <tbody>{pack.components.map(component => <tr key={component.id}>
            <td data-label="Component"><a href={component.sourceUrl} rel="noopener noreferrer" target="_blank">{component.name}</a></td>
            <td data-label="Version">{component.version}</td>
            <td data-label="Licence"><a href={component.licenceUrl} rel="noopener noreferrer" target="_blank">{component.licence}</a></td>
            <td data-label="Size">{compactByteCount(component.bytes)}</td>
            <td data-label="SHA-256"><details className="language-pack-digest">
              <summary><span className="visually-hidden">{component.name} SHA-256 </span><code title={component.sha256}>{shortDigest(component.sha256)}</code></summary>
              <code>{component.sha256}</code>
            </details></td>
          </tr>)}</tbody>
        </table>
      </KeyboardScrollable>}
    </details>
    <details className="language-pack-details">
      <summary>Default ignores and toolchain notes</summary>
      <p><strong>Ignored by default:</strong> {pack.defaultIgnores.length > 0 ? pack.defaultIgnores.join(', ') : 'Nothing'}</p>
      {pack.notes ? <p className="language-pack-notes">{pack.notes}</p> : <p className="muted">No toolchain notes.</p>}
    </details>
  </article>
}

function LanguagePackRuntimeStatus({ runtime, agents }: { runtime: LanguagePackRuntime; agents: readonly { id: string; name: string }[] }) {
  return <>
    {runtime.status === 'unavailable' && <p className="muted">Language servers are unavailable{runtime.error ? `: ${runtime.error}` : '.'}</p>}
    {runtime.status === 'available' && runtime.error && <p className="muted">{runtime.error}</p>}
    {runtime.status === 'stopped' && <p className="muted">Your execution environment is stopped. It starts when work needs it, and its language servers with it.</p>}
    {runtime.limits && <p className="muted">Up to {runtime.limits.maxSessions.toLocaleString()} sessions within
      {' '}{compactByteCount(runtime.limits.memoryBudgetBytes)} of memory; an idle session stops after its pack’s idle grace
      {' '}(default {idleDuration(runtime.limits.idleSeconds)}).</p>}
    {runtime.sessions.length === 0 ? <p className="muted">No language server sessions are running.</p> : <KeyboardScrollable as="div"
      className="language-pack-table" label="Language server sessions" contentKey={runtime.sessions.length}>
      <table className="devices-table">
        <thead><tr><th scope="col">Pack</th><th scope="col">Agent</th><th scope="col">State</th><th scope="col">Memory</th>
          <th scope="col">Open documents</th><th scope="col">Restarts</th><th scope="col">Started</th><th scope="col">Last used</th></tr></thead>
        <tbody>{runtime.sessions.map(session => <tr key={`${session.agentId}\n${session.root}\n${session.packId}\n${session.startedAt}`}>
          <td data-label="Pack">{session.packId} v{session.packVersion}</td>
          <td data-label="Agent">{languagePackSessionAgent(session, agents)}</td>
          <td data-label="State">{session.state}{session.error && <small className="language-pack-session-error">{session.error}</small>}</td>
          <td data-label="Memory">{session.rssBytes === null ? 'Unknown' : compactByteCount(session.rssBytes)}</td>
          <td data-label="Open documents">{session.openDocuments.toLocaleString()}</td>
          <td data-label="Restarts">{session.restarts.toLocaleString()}</td>
          <td data-label="Started">{when(session.startedAt)}</td>
          <td data-label="Last used">{when(session.lastUsedAt)}</td>
        </tr>)}</tbody>
      </table>
    </KeyboardScrollable>}
  </>
}
