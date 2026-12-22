// Devices → SSH: the rail group, keys, and host details with the Test action (docs/design/ssh-implementation.md sections 4 and 6).
import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { ConfirmButton, WorkspaceEmptyState, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { Icon } from './icons.tsx'
import {
  decodeSshHost,
  decodeSshInventory,
  decodeSshKey,
  decodeSshTestResult,
  sshAlgorithmLabel,
  sshAuthorizedKeysLine,
  sshDraftClearsPin,
  sshHostBody,
  sshHostDraft,
  sshHostDraftErrors,
  sshHostKeyFile,
  sshHostStatus,
  sshHostTarget,
  sshLinuxInstallCommands,
  sshPlatformLabels,
  sshPlatforms,
  sshPublicKeyFileName,
  sshPublicKeyLine,
  sshRefusal,
  sshStatusLabel,
  SSH_NOTES_MAXIMUM,
  type SshHost,
  type SshHostDraft,
  type SshHostField,
  type SshInventory,
  type SshKey,
  type SshPlatform,
  type SshTestResult,
} from './ssh.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDateTime } from './dateTime.ts'
import { copyText } from './copyText.ts'
import { keepFocusInSection, rememberFocus } from './focusRestore.ts'

export type SshPane = { kind: 'ssh-keys' } | { kind: 'ssh-add' } | { kind: 'ssh-host'; id: string }
type Request = typeof api

// Host status changes only when a call or a Test records it; the list never connects.
const SSH_POLL_MS = 15_000

/** A new key joins the list above its form, which pushes the form and its outcome down: keep the outcome in view. */
const showOutcome = (form: HTMLFormElement) => requestAnimationFrame(() => form.querySelector('.workspace-success')?.scrollIntoView({ block: 'nearest' }))
const when = (value: string | null, none = 'Never'): string => value ? formatDateTime(value) : none

export type SshInventoryState = {
  inventory: SshInventory | null
  error: string | null
  reload: () => Promise<boolean>
  /** Publishes a host a write or Test returned, unless the list already holds a newer revision. */
  applyHost: (host: SshHost) => void
}

export function useSshInventory(request: Request): SshInventoryState {
  const [inventory, setInventory] = useState<SshInventory | null>(null)
  const [error, setError] = useState<string | null>(null)
  const generation = useRef(0)

  const load = useCallback(async (signal?: AbortSignal) => {
    const isCurrent = latestRequestGuard(generation, signal)
    try {
      const loaded = decodeSshInventory(await request<unknown>('/api/devices/ssh', signal ? { signal } : {}))
      if (!isCurrent()) return false
      // A Test can return a newer host than a read that was already on its way; status alone keeps the revision.
      setInventory((current) => {
        const known = new Map(current?.hosts.map((host) => [host.id, host]))
        return { ...loaded, hosts: loaded.hosts.map((host) => { const seen = known.get(host.id); return seen && seen.revision > host.revision ? seen : host }) }
      })
      setError(null)
      return true
    } catch (failure) {
      if (isCurrent()) setError(failureText(failure, 'SSH hosts could not be read.'))
      return false
    }
  }, [request])

  useEffect(() => {
    const controller = new AbortController()
    pollWhileVisible(async () => { await load(controller.signal) }, () => SSH_POLL_MS, controller.signal)
    return () => controller.abort()
  }, [load])

  const applyHost = useCallback((host: SshHost) => setInventory((current) => {
    if (!current) return current
    const existing = current.hosts.find((item) => item.id === host.id)
    if (existing && existing.revision > host.revision) return current
    return { ...current, hosts: existing ? current.hosts.map((item) => item.id === host.id ? host : item) : [...current.hosts, host] }
  }), [])

  const reload = useCallback(() => load(), [load])
  return { inventory, error, reload, applyHost }
}

export function SshRail({ inventory, pane, select }: { inventory: SshInventory | null; pane: { kind: string; id?: string }; select: (pane: SshPane) => void }) {
  const keys = inventory?.keys.length ?? 0
  return <div aria-labelledby="devices-ssh-rail-title" className="devices-rail-group" role="group">
    <h3 className="devices-rail-heading" id="devices-ssh-rail-title">SSH</h3>
    <button aria-current={pane.kind === 'ssh-add' ? 'true' : undefined} className="rail-action" onClick={() => select({ kind: 'ssh-add' })} type="button">
      <span aria-hidden="true" className="rail-action-icon"><Icon name="plus" /></span>
      <span><strong>Add SSH host</strong><small>A server or network device</small></span>
      <span aria-hidden="true" className="row-arrow">›</span>
    </button>
    <div className={workspaceClasses.list}>
      <button aria-current={pane.kind === 'ssh-keys' ? 'true' : undefined} className={workspaceClasses.row} onClick={() => select({ kind: 'ssh-keys' })} type="button">
        <span><strong>SSH keys</strong><small>{inventory ? `${keys} ${keys === 1 ? 'key' : 'keys'}` : 'Loading…'}</small></span>
      </button>
      {inventory?.hosts.map((host) => <button aria-current={pane.kind === 'ssh-host' && pane.id === host.id ? 'true' : undefined} className={workspaceClasses.row} key={host.id} onClick={() => select({ kind: 'ssh-host', id: host.id })} type="button">
        <span><strong>{host.name}</strong><small>{sshHostStatus(host).label} · {sshPlatformLabels[host.platform]}</small></span>
      </button>)}
    </div>
  </div>
}

export const sshPaneTitle = (pane: SshPane, inventory: SshInventory | null): string =>
  pane.kind === 'ssh-keys' ? 'SSH keys' : pane.kind === 'ssh-add' ? 'Add SSH host' : inventory?.hosts.find((host) => host.id === pane.id)?.name ?? 'SSH host'

/**
 * The content for an SSH pane. `setDirty` tells the owner whether a host form holds unsaved edits, so it can ask before
 * a change of pane discards them; `select` is the owner's guarded change of pane.
 */
export function SshContent({ pane, state, request, select, setDirty }: {
  pane: SshPane; state: SshInventoryState; request: Request; select: (pane: SshPane) => void; setDirty: (dirty: boolean) => void
}) {
  const { inventory, error, reload } = state
  const loadError = error && <div className="error" role="alert"><span>{error}</span><button onClick={keepFocusInSection(reload)} type="button">Retry</button></div>
  if (!inventory) return <>{loadError}{!error && <p className="muted" role="status">Loading SSH hosts…</p>}</>
  const notice = !inventory.available && <section aria-labelledby="ssh-unavailable-title" className={`${workspaceClasses.surface} devices-notice`}>
    <WorkspaceSurfaceHeader description={inventory.unavailableReason ?? 'SSH is not available on this Harness.'} title="SSH connections are unavailable" titleId="ssh-unavailable-title" />
    <p className="muted">Keys and hosts can still be listed and edited, but keys cannot be created and hosts cannot be tested.</p>
  </section>
  if (pane.kind === 'ssh-keys') return <>{loadError}{notice}<SshKeys setDirty={setDirty} inventory={inventory} reload={reload} request={request} select={select} /></>
  if (pane.kind === 'ssh-add') return <>{loadError}{notice}<SshAddHost inventory={inventory} request={request} select={select} setDirty={setDirty} state={state} /></>
  const host = inventory.hosts.find((item) => item.id === pane.id)
  if (!host) return <>{loadError}<WorkspaceEmptyState description="It was deleted. Choose another from the list." title="SSH host not found" /></>
  return <>{loadError}{notice}<SshHostDetails available={inventory.available} host={host} key={host.id} keys={inventory.keys} request={request} select={select} setDirty={setDirty} state={state} /></>
}

function CopyField({ label, value }: { label: string; value: string }) {
  const [copied, setCopied] = useState<string | null>(null)
  async function copy() {
    setCopied(await copyText(value) ? 'Copied.' : 'This browser would not copy it. Select the text and copy it by hand.')
  }
  return <div className="ssh-copy">
    <label>{label}<textarea onFocus={(event) => event.target.select()} readOnly rows={2} spellCheck={false} value={value} /></label>
    <div className="form-actions"><button aria-label={`Copy ${label}`} onClick={() => void copy()} type="button">Copy</button>{copied && <small className="muted" role="status">{copied}</small>}</div>
  </div>
}

/** A labelled control with its help and error outside the label, so they describe the control instead of naming it. */
function SshField({ id, label, help, error, children }: { id: string; label: string; help?: ReactNode; error?: string | null | undefined; children: ReactNode }) {
  return <div className="ssh-field">
    <label htmlFor={id}>{label}</label>
    {children}
    {help && <small className="muted" id={`${id}-help`}>{help}</small>}
    {error && <span className="field-error" id={`${id}-error`}>{error}</span>}
  </div>
}

const fieldAttributes = (id: string, help: boolean, error: string | null | undefined) => ({
  id,
  'aria-invalid': error ? true : undefined,
  'aria-describedby': [error ? `${id}-error` : null, help ? `${id}-help` : null].filter(Boolean).join(' ') || undefined,
})

// Keys -----------------------------------------------------------------------------------------------------------------

// Generate, import and several inline renames can all hold drafts at once. The
// pane needs only their identities, never their key material or passphrases.
type TrackKeyDraft = (id: string, dirty: boolean) => void

function useKeyDraft(track: TrackKeyDraft, id: string, dirty: boolean) {
  useLayoutEffect(() => {
    if (!dirty) return
    track(id, true)
    return () => track(id, false)
  }, [track, id, dirty])
}

function SshKeys({ inventory, request, reload, select, setDirty }: { setDirty: (dirty: boolean) => void; inventory: SshInventory; request: Request; reload: () => Promise<boolean>; select: (pane: SshPane) => void }) {
  const [notice, setNotice] = useState<string | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const drafts = useRef(new Set<string>())
  const track = useCallback<TrackKeyDraft>((id, dirty) => {
    if (dirty) drafts.current.add(id)
    else drafts.current.delete(id)
    setDirty(drafts.current.size > 0)
  }, [setDirty])
  const hostIds = new Map(inventory.hosts.map((host) => [host.name, host.id]))

  const keysSection = useRef<HTMLElement>(null)
  async function remove(key: SshKey) {
    // A deleted key's row goes with its button: focus then stays with the list.
    const restoreFocus = rememberFocus(() => keysSection.current)
    setBusy(true)
    setActionError(null)
    setNotice(null)
    try {
      await request<void>(`/api/devices/ssh/keys/${encodeURIComponent(key.id)}`, { method: 'DELETE' })
      setNotice(`Key ${key.name} deleted.`)
    } catch (failure) {
      const refusal = sshRefusal(failure, 'The key could not be deleted.')
      setActionError(refusal.code === 'key_in_use' && refusal.hosts.length > 0
        ? `${key.name} is still used by ${refusal.hosts.join(', ')}. Give ${refusal.hosts.length === 1 ? 'that host' : 'those hosts'} another key first.`
        : refusal.message)
    } finally {
      setBusy(false)
      await reload()
      restoreFocus()
    }
  }

  return <>
    {actionError && <p className="error" role="alert">{actionError}</p>}
    {notice && <p className="workspace-success" role="status">{notice}</p>}
    <section aria-labelledby="ssh-keys-title" className={workspaceClasses.surface} ref={keysSection} tabIndex={-1}>
      <WorkspaceSurfaceHeader description="Harness keeps each private key encrypted and uses it only to connect to your hosts. Install the public key on every host that uses it." title="Your SSH keys" titleId="ssh-keys-title" />
      {inventory.keys.length === 0
        ? <WorkspaceEmptyState description="Generate one below, or import a key you already use." headingLevel="h3" title="No SSH keys yet" />
        : <ul className="ssh-key-list">
          {inventory.keys.map((key) => <SshKeyRow track={track} busy={busy} hostIds={hostIds} key={key.id} remove={() => void remove(key)} reload={reload} request={request} select={select} sshKey={key} />)}
        </ul>}
    </section>
    <SshGenerateKey track={track} available={inventory.available} reload={reload} request={request} />
    <SshImportKey track={track} available={inventory.available} reload={reload} request={request} />
  </>
}

function SshKeyRow({ sshKey: key, hostIds, busy, request, reload, remove, select, track }: {
  track: TrackKeyDraft
  sshKey: SshKey
  hostIds: Map<string, string>
  busy: boolean
  request: Request
  reload: () => Promise<boolean>
  remove: () => void
  select: (pane: SshPane) => void
}) {
  const [renaming, setRenaming] = useState<string | null>(null)
  const [renameError, setRenameError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  const renameId = useId()
  useKeyDraft(track, renameId, renaming !== null && renaming !== key.name)

  // The inline form opens under the cursor and closes back to the button that opened it.
  const renameButton = useRef<HTMLButtonElement>(null)
  const backToRename = () => requestAnimationFrame(() => setTimeout(() => renameButton.current?.focus(), 0))
  const cancelRename = () => { setRenaming(null); backToRename() }
  async function rename(event: FormEvent) {
    event.preventDefault()
    if (renaming === null || saving) return
    const restoreFocus = rememberFocus()
    setSaving(true)
    setRenameError(null)
    try {
      decodeSshKey(await request<unknown>(`/api/devices/ssh/keys/${encodeURIComponent(key.id)}`, jsonRequest({ name: renaming }, 'PATCH')))
      setRenaming(null)
      await reload()
      backToRename()
    } catch (failure) {
      setRenameError(sshRefusal(failure, 'The key could not be renamed.').message)
      restoreFocus()
    } finally {
      setSaving(false)
    }
  }

  return <li className="ssh-key">
    <div className="ssh-key-heading">
      <span><strong>{key.name}</strong><small className="muted">{sshAlgorithmLabel(key.algorithm)} · {key.origin === 'generated' ? 'generated by Harness' : 'imported'} · created {when(key.createdAt)}</small></span>
      <span className="devices-pending-actions">
        <button aria-label={`Rename ${key.name}`} disabled={busy || renaming !== null} onClick={() => { setRenaming(key.name); setRenameError(null) }} ref={renameButton} type="button">Rename</button>
        <ConfirmButton className="danger-button" confirmLabel={`Confirm delete ${key.name}`} disabled={busy || renaming !== null} label={`Delete ${key.name}`}
          message={`Delete the key ${key.name}? Harness forgets its private key; hosts where its public key is installed keep that line until you remove it there.`}
          onConfirm={remove}>Delete</ConfirmButton>
      </span>
    </div>
    {renaming !== null && <form className="ssh-inline-form" onSubmit={(event) => void rename(event)}>
      <label htmlFor={renameId}>New name</label>
      <input aria-describedby={renameError ? `${renameId}-error` : undefined} aria-invalid={renameError ? true : undefined} autoFocus disabled={saving} id={renameId} maxLength={64} onChange={(event) => setRenaming(event.target.value)}
        onKeyDown={(event) => { if (event.key === 'Escape' && !saving) { event.preventDefault(); cancelRename() } }} required value={renaming} />
      {renameError && <span className="field-error" id={`${renameId}-error`}>{renameError}</span>}
      <div className="form-actions"><button disabled={saving} type="submit">{saving ? 'Saving…' : 'Save name'}</button><button className="secondary-button" disabled={saving} onClick={cancelRename} type="button">Cancel</button></div>
    </form>}
    <dl className="https-certificate-details">
      <div><dt>Fingerprint</dt><dd><code>{key.fingerprint}</code></dd></div>
      <div><dt>Used by</dt><dd>{key.hosts.length === 0 ? 'No hosts' : key.hosts.map((name, index) => {
        const id = hostIds.get(name)
        return <span key={name}>{index > 0 && ', '}{id ? <button className="devices-name" onClick={() => select({ kind: 'ssh-host', id })} type="button">{name}</button> : name}</span>
      })}</dd></div>
    </dl>
    <CopyField label={`Public key for ${key.name}`} value={sshPublicKeyLine(key)} />
    <details className="ssh-install">
      <summary>Install it on a host</summary>
      <h4>Linux and other OpenSSH servers</h4>
      <p>As the user Harness signs in as, append it to <code>~/.ssh/authorized_keys</code>. The <code>restrict,pty</code> prefix turns off forwarding for this key and still allows a terminal:</p>
      <pre className="devices-commands"><code>{sshLinuxInstallCommands(key).join('\n')}</code></pre>
      <h4>RouterOS</h4>
      <p>Upload the public key file to the router (Files, or <code>scp</code>), then import it for the user. RouterOS before 7.12 accepts only RSA keys.</p>
      <div className="form-actions"><a className="button-link" download={sshPublicKeyFileName(key)} href={`data:text/plain;charset=utf-8,${encodeURIComponent(`${sshPublicKeyLine(key)}\n`)}`}>Download {sshPublicKeyFileName(key)}</a></div>
      <pre className="devices-commands"><code>{`/user ssh-keys import public-key-file=${sshPublicKeyFileName(key)} user=<user>`}</code></pre>
      <h4>Windows (OpenSSH Server)</h4>
      <p>For a member of Administrators, Windows reads <code>C:\ProgramData\ssh\administrators_authorized_keys</code>, not the user’s own file, and ignores it unless only Administrators and SYSTEM can change it:</p>
      <pre className="devices-commands"><code>{`Add-Content -Path C:\\ProgramData\\ssh\\administrators_authorized_keys -Value '${sshPublicKeyLine(key).replaceAll("'", "''")}'\nicacls C:\\ProgramData\\ssh\\administrators_authorized_keys /inheritance:r /grant "Administrators:F" /grant "SYSTEM:F"`}</code></pre>
      <p>Other users add the line to <code>%USERPROFILE%\.ssh\authorized_keys</code>.</p>
      <CopyField label={`authorized_keys line for ${key.name}`} value={sshAuthorizedKeysLine(key)} />
    </details>
  </li>
}

function SshGenerateKey({ available, request, reload, track }: { track: TrackKeyDraft; available: boolean; request: Request; reload: () => Promise<boolean> }) {
  const [name, setName] = useState('')
  const [algorithm, setAlgorithm] = useState<'ed25519' | 'rsa'>('ed25519')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<{ message: string; field: string | null } | null>(null)
  const [created, setCreated] = useState<string | null>(null)
  const id = useId()
  useKeyDraft(track, id, name !== '' || algorithm !== 'ed25519')

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (saving) return
    const form = event.currentTarget as HTMLFormElement
    const restoreFocus = rememberFocus()
    setSaving(true)
    setError(null)
    setCreated(null)
    try {
      const key = decodeSshKey(await request<unknown>('/api/devices/ssh/keys', jsonRequest({ name, generate: { algorithm } })))
      setCreated(`Key ${key.name} generated. Install its public key on your hosts.`)
      setName('')
      setAlgorithm('ed25519')
      await reload()
      showOutcome(form)
    } catch (failure) {
      const refusal = sshRefusal(failure, 'The key could not be generated.')
      setError({ message: refusal.message, field: refusal.field })
      // Once the error is rendered: the field the server named, if it named one.
      requestAnimationFrame(() => setTimeout(() => form.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(), 0))
    } finally {
      setSaving(false)
      restoreFocus()
    }
  }

  const nameError = error?.field === 'name' ? error.message : null
  return <section aria-labelledby={`${id}-title`} className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Harness creates the key pair and keeps the private key. Only the public key is ever shown." title="Generate a key" titleId={`${id}-title`} />
    <form className="ssh-form" onSubmit={(event) => void submit(event)}>
      <SshField error={nameError} id={`${id}-name`} label="Key name">
        <input {...fieldAttributes(`${id}-name`, false, nameError)} disabled={!available || saving} maxLength={64} onChange={(event) => setName(event.target.value)} placeholder="homelab" required value={name} />
      </SshField>
      <SshField id={`${id}-type`} label="Type">
        <select disabled={!available || saving} id={`${id}-type`} onChange={(event) => setAlgorithm(event.target.value === 'rsa' ? 'rsa' : 'ed25519')} value={algorithm}>
          <option value="ed25519">Ed25519 (recommended)</option>
          <option value="rsa">RSA 3072, for older devices such as RouterOS before 7.12</option>
        </select>
      </SshField>
      {error && !nameError && <p className="error" role="alert">{error.message}</p>}
      {created && <p className="workspace-success" role="status">{created}</p>}
      <div className="form-actions"><button disabled={!available || saving} type="submit">{saving ? 'Generating…' : 'Generate key'}</button></div>
    </form>
  </section>
}

function SshImportKey({ available, request, reload, track }: { track: TrackKeyDraft; available: boolean; request: Request; reload: () => Promise<boolean> }) {
  const [name, setName] = useState('')
  const [privateKey, setPrivateKey] = useState('')
  const [keyFile, setKeyFile] = useState<File | null>(null)
  const [replacementRejected, setReplacementRejected] = useState(false)
  const fileInput = useRef<HTMLInputElement>(null)
  const [passphrase, setPassphrase] = useState('')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<{ message: string; field: string | null } | null>(null)
  const [created, setCreated] = useState<string | null>(null)
  const id = useId()
  useKeyDraft(track, id, name !== '' || privateKey !== '' || passphrase !== '' || keyFile !== null)

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (saving || replacementRejected) return
    const form = event.currentTarget as HTMLFormElement
    const restoreFocus = rememberFocus()
    setSaving(true)
    setError(null)
    setCreated(null)
    try {
      let keyText = privateKey
      if (keyFile) {
        try { keyText = await keyFile.text() }
        catch {
          setError({ message: 'The .ppk file could not be read. Choose the file again.', field: 'privateKey' })
          return
        }
      }
      const key = decodeSshKey(await request<unknown>('/api/devices/ssh/keys', jsonRequest({ name, import: { privateKey: keyText, ...(passphrase ? { passphrase } : {}) } })))
      setCreated(`Key ${key.name} imported (${key.fingerprint}).`)
      setName('')
      setPrivateKey('')
      setKeyFile(null)
      setPassphrase('')
      await reload()
      showOutcome(form)
    } catch (failure) {
      const refusal = sshRefusal(failure, 'The key could not be imported.')
      setError({ message: refusal.message, field: refusal.field })
      // Once the error is rendered: the field the server named, if it named one.
      requestAnimationFrame(() => setTimeout(() => form.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(), 0))
    } finally {
      setSaving(false)
      restoreFocus()
    }
  }

  const fieldError = (field: string) => error?.field === field ? error.message : null
  return <section aria-labelledby={`${id}-title`} className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Paste an OpenSSH, PEM or PuTTY key, or choose a PuTTY .ppk file. Harness encrypts it, with its passphrase, and never shows either again." title="Import a key" titleId={`${id}-title`} />
    <form autoComplete="off" className="ssh-form" onSubmit={(event) => void submit(event)}>
      <SshField error={fieldError('name')} id={`${id}-name`} label="Key name">
        <input {...fieldAttributes(`${id}-name`, false, fieldError('name'))} disabled={!available || saving} maxLength={64} onChange={(event) => setName(event.target.value)} required value={name} />
      </SshField>
      <SshField error={fieldError('privateKey')} id={keyFile ? `${id}-privateKey-file-button` : `${id}-privateKey`} label="Private key">
        <div className="form-actions">
          <button {...fieldAttributes(`${id}-privateKey-file-button`, false, keyFile ? fieldError('privateKey') : null)} aria-label="Import .ppk file" className="secondary-button" disabled={!available || saving} onClick={() => fileInput.current?.click()} type="button">Import .ppk file</button>
          <input accept=".ppk" aria-label="PuTTY private key file" hidden onChange={(event) => {
            const file = event.currentTarget.files?.[0]
            event.currentTarget.value = ''
            if (!file) return
            // The import endpoint allows 16,384 UTF-16 code units. UTF-8 needs
            // at most 3 bytes per unit, plus an optional three-byte BOM.
            setCreated(null)
            if (file.size > 3 * 16_384 + 3) {
              // A failed replacement neither erases the old draft nor authorizes
              // submitting it when the operator meant to use a different key.
              setReplacementRejected(Boolean(keyFile || privateKey))
              setError({ message: 'The .ppk file is too large to import.', field: 'privateKey' })
              return
            }
            setReplacementRejected(false)
            setError(null)
            setKeyFile(file)
            setPrivateKey('')
            setPassphrase('')
            setName((current) => current.trim() ? current : file.name.replace(/\.ppk$/i, '').slice(0, 64))
          }} ref={fileInput} type="file" />
          {keyFile && <button className="secondary-button" disabled={saving} onClick={() => {
            setKeyFile(null)
            setReplacementRejected(false)
            setPassphrase('')
            setError(null)
          }} type="button">Use pasted key</button>}
          {replacementRejected && <button className="secondary-button" onClick={() => {
            setReplacementRejected(false)
            setError(null)
          }} type="button">{keyFile ? 'Keep selected file' : 'Keep pasted key'}</button>}
        </div>
        {keyFile
          ? <p aria-live="polite" className="muted">{keyFile.name}</p>
          : <textarea {...fieldAttributes(`${id}-privateKey`, false, fieldError('privateKey'))} className="ssh-private-key" disabled={!available || saving} onChange={(event) => {
            setPrivateKey(event.target.value)
            if (replacementRejected) { setReplacementRejected(false); setError(null) }
          }} placeholder="-----BEGIN OPENSSH PRIVATE KEY-----" required rows={6} spellCheck={false} value={privateKey} />}
      </SshField>
      <SshField error={fieldError('passphrase')} id={`${id}-passphrase`} label="Passphrase (if the key has one)">
        <input {...fieldAttributes(`${id}-passphrase`, false, fieldError('passphrase'))} autoComplete="new-password" disabled={!available || saving} onChange={(event) => setPassphrase(event.target.value)} type="password" value={passphrase} />
      </SshField>
      {error && !['name', 'privateKey', 'passphrase'].includes(error.field ?? '') && <p className="error" role="alert">{error.message}</p>}
      {created && <p className="workspace-success" role="status">{created}</p>}
      <div className="form-actions"><button disabled={!available || saving || replacementRejected} type="submit">{saving ? 'Importing…' : 'Import key'}</button></div>
    </form>
  </section>
}

// Hosts ----------------------------------------------------------------------------------------------------------------

type FieldErrors = Partial<Record<SshHostField, string>>
const hostFields: readonly SshHostField[] = ['name', 'address', 'port', 'username', 'keyId', 'platform', 'tags', 'notes']
const editableEqual = (a: SshHost, b: SshHost, keys: SshKey[]) => JSON.stringify(sshHostDraft(a, keys)) === JSON.stringify(sshHostDraft(b, keys))

/**
 * The host form. `host` is the saved host when editing. A newer revision that changed only the pin or status (a Test)
 * becomes the base without touching the draft; one that changed the settings replaces an untouched draft and
 * otherwise leaves the old revision, so the save reports the conflict instead of overwriting.
 */
function SshHostForm({ host, keys, submitLabel, submit, select, setDirty, locked = false }: {
  locked?: boolean
  host: SshHost | null
  keys: SshKey[]
  submitLabel: string
  submit: (draft: SshHostDraft, expectedRevision: number | undefined) => Promise<FieldErrors | null>
  select: (pane: SshPane) => void
  setDirty: (dirty: boolean) => void
}) {
  const [base, setBase] = useState(host)
  const [draft, setDraft] = useState(() => sshHostDraft(host, keys))
  const [edited, setEdited] = useState(false)
  const [attempted, setAttempted] = useState(false)
  const [serverErrors, setServerErrors] = useState<FieldErrors>({})
  const [saving, setSaving] = useState(false)
  const id = useId()
  // Unsaved edits are the owner's to protect when the pane changes; a form that is gone holds none.
  useEffect(() => {
    setDirty(edited)
    return () => setDirty(false)
  }, [edited, setDirty])
  if (host && base && host !== base && host.revision > base.revision) {
    if (editableEqual(host, base, keys)) setBase(host)
    else if (!edited) { setBase(host); setDraft(sshHostDraft(host, keys)) }
  }
  // A new host's key defaults to the first one created after the form opened.
  if (!host && !draft.keyId && keys[0]) setDraft({ ...draft, keyId: keys[0].id })

  const localErrors = sshHostDraftErrors(draft)
  const errors: FieldErrors = { ...(attempted ? localErrors : {}), ...serverErrors }
  const change = (patch: Partial<SshHostDraft>) => {
    setDraft({ ...draft, ...patch })
    setEdited(true)
    const cleared = { ...serverErrors }
    for (const field of Object.keys(patch) as SshHostField[]) delete cleared[field]
    setServerErrors(cleared)
  }

  async function onSubmit(event: FormEvent) {
    event.preventDefault()
    if (saving || locked || !keys.length) return
    setAttempted(true)
    const form = event.currentTarget as HTMLFormElement
    // Once the errors are rendered: the first field that carries one.
    const focusFirstInvalid = () => requestAnimationFrame(() => setTimeout(() => form.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus(), 0))
    if (Object.keys(localErrors).length > 0) { focusFirstInvalid(); return }
    const restoreFocus = rememberFocus()
    setSaving(true)
    try {
      const refused = await submit(draft, base?.revision)
      if (refused) { setServerErrors(refused); if (Object.keys(refused).length > 0) focusFirstInvalid() }
      else { setEdited(false); setAttempted(false) }
    } finally {
      setSaving(false)
      restoreFocus()
    }
  }

  const field = (name: SshHostField) => ({ ...fieldAttributes(`${id}-${name}`, true, errors[name]), disabled: saving || locked })
  const shown = (name: SshHostField, label: string, help: ReactNode, control: ReactNode) =>
    <SshField error={errors[name]} help={help} id={`${id}-${name}`} label={label}>{control}</SshField>
  const clearsPin = host?.hostKey && sshDraftClearsPin(host, draft)
  const keyMissing = draft.keyId !== '' && !keys.some((key) => key.id === draft.keyId)
  return <form className="ssh-form ssh-host-form" noValidate onSubmit={(event) => void onSubmit(event)}>
    {keys.length === 0 && <p className="muted">Create or import a key first. <button className="devices-name" onClick={() => select({ kind: 'ssh-keys' })} type="button">Open SSH keys</button></p>}
    {shown('name', 'Name', 'What the agent calls it: lowercase letters, digits, “.”, “_” and “-”.',
      <input {...field('name')} autoCapitalize="none" maxLength={63} onChange={(event) => change({ name: event.target.value })} placeholder="mikrotik-core" spellCheck={false} value={draft.name} />)}
    <div className="ssh-form-row">
      {shown('address', 'Address', 'A hostname or IP address, reached from your execution environment.',
        <input {...field('address')} autoCapitalize="none" maxLength={253} onChange={(event) => change({ address: event.target.value })} placeholder="172.16.8.1 or router.lan" spellCheck={false} value={draft.address} />)}
      {shown('port', 'Port', 'Usually 22.',
        <input {...field('port')} inputMode="numeric" onChange={(event) => change({ port: event.target.value })} value={draft.port} />)}
    </div>
    {clearsPin && <p className="warning-notice" role="status">Changing the address or port forgets the confirmed host key. Test the host again after saving.</p>}
    {shown('username', 'User name', 'The account Harness signs in as.',
      <input {...field('username')} autoCapitalize="none" maxLength={64} onChange={(event) => change({ username: event.target.value })} placeholder="admin" spellCheck={false} value={draft.username} />)}
    {shown('keyId', 'Key', 'Its public key must be installed for this user on the host.',
      <select {...field('keyId')} disabled={saving || locked || keys.length === 0} onChange={(event) => change({ keyId: event.target.value })} value={draft.keyId}>
        {keys.length === 0 && <option value="">No keys yet</option>}
        {keyMissing && <option value={draft.keyId}>{host?.keyName || 'Deleted key'}</option>}
        {keys.map((key) => <option key={key.id} value={key.id}>{key.name} ({sshAlgorithmLabel(key.algorithm)})</option>)}
      </select>)}
    {shown('platform', 'Platform', 'Tells the agent which command language the host speaks.',
      <select {...field('platform')} onChange={(event) => change({ platform: event.target.value as SshPlatform })} value={draft.platform}>
        {sshPlatforms.map((platform) => <option key={platform} value={platform}>{sshPlatformLabels[platform]}</option>)}
      </select>)}
    {shown('tags', 'Tags', 'Separated by commas or spaces. The agent can run one command on every host with a tag.',
      <input {...field('tags')} autoCapitalize="none" onChange={(event) => change({ tags: event.target.value })} placeholder="mikrotik, core" spellCheck={false} value={draft.tags} />)}
    {shown('notes', 'Notes', <>Describe the host’s purpose and any precautions. The agent sees these notes when it lists hosts. {draft.notes.length}/{SSH_NOTES_MAXIMUM}</>,
      <textarea {...field('notes')} maxLength={SSH_NOTES_MAXIMUM} onChange={(event) => change({ notes: event.target.value })} rows={4} value={draft.notes} />)}
    <label className="checkbox-label"><input checked={draft.enabled} disabled={saving || locked} onChange={(event) => change({ enabled: event.target.checked })} type="checkbox" /><span>Enabled<small className="muted">A disabled host stays listed but nothing connects to it.</small></span></label>
    <div className="form-actions"><button disabled={saving || locked || keys.length === 0} type="submit">{saving ? 'Saving…' : submitLabel}</button></div>
  </form>
}

/** Field errors for a refusal that names one; anything else throws for the pane to show. */
function hostRefusalErrors(failure: unknown, fallback: string): FieldErrors {
  const refusal = sshRefusal(failure, fallback)
  const field = hostFields.find((name) => name === refusal.field)
  if (field && (refusal.code === 'invalid_host' || refusal.code === 'name_taken')) return { [field]: refusal.message }
  throw new Error(refusal.code === 'revision_conflict'
    ? 'This host changed since you opened it. Reload to see the current settings, then make your change again.'
    : refusal.message, { cause: failure })
}

function SshAddHost({ inventory, request, state, select, setDirty }: { inventory: SshInventory; request: Request; state: SshInventoryState; select: (pane: SshPane) => void; setDirty: (dirty: boolean) => void }) {
  const [error, setError] = useState<string | null>(null)
  async function submit(draft: SshHostDraft): Promise<FieldErrors | null> {
    setError(null)
    try {
      const host = decodeSshHost(await request<unknown>('/api/devices/ssh/hosts', jsonRequest(sshHostBody(draft))))
      state.applyHost(host)
      // Saved: nothing is left to discard when the page moves to the new host.
      setDirty(false)
      select({ kind: 'ssh-host', id: host.id })
      void state.reload()
      return null
    } catch (failure) {
      try { return hostRefusalErrors(failure, 'The host could not be added.') } catch (shown) { setError(failureText(shown, 'The host could not be added.')); return {} }
    }
  }
  return <>
    <section aria-labelledby="ssh-add-consequences-title" className={`${workspaceClasses.surface} devices-notice`}>
      <WorkspaceSurfaceHeader title="What adding an SSH host means" titleId="ssh-add-consequences-title" />
      <ul className="devices-consequences">
        <li><strong>Your agents can run any command on it</strong> as this user, from any conversation of yours, including channel bindings that have not switched the SSH tool off.</li>
        <li><strong>Connections leave from your execution environment,</strong> so your account’s network allowlist must include the address.</li>
        <li><strong>Nothing runs until you confirm its host key</strong> with Test on the host’s page.</li>
      </ul>
    </section>
    {error && <p className="error" role="alert">{error}</p>}
    <section aria-labelledby="ssh-add-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader title="Host" titleId="ssh-add-title" />
      <SshHostForm host={null} keys={inventory.keys} select={select} setDirty={setDirty} submit={submit} submitLabel="Add host" />
    </section>
  </>
}

function SshHostDetails({ host, keys, available, request, state, select, setDirty }: {
  host: SshHost
  keys: SshKey[]
  available: boolean
  request: Request
  state: SshInventoryState
  select: (pane: SshPane) => void
  setDirty: (dirty: boolean) => void
}) {
  const [error, setError] = useState<{ message: string; conflict: boolean } | null>(null)
  const [saved, setSaved] = useState<string | null>(null)
  const [deleting, setDeleting] = useState(false)
  const [formKey, setFormKey] = useState(0)
  const [reloading, setReloading] = useState(false)
  const [updating, setUpdating] = useState(false)
  const status = sshHostStatus(host)
  const key = keys.find((item) => item.id === host.keyId) ?? null

  async function submit(draft: SshHostDraft, expectedRevision: number | undefined): Promise<FieldErrors | null> {
    setError(null)
    setSaved(null)
    setUpdating(true)
    try {
      const updated = decodeSshHost(await request<unknown>(`/api/devices/ssh/hosts/${encodeURIComponent(host.id)}`, jsonRequest(sshHostBody(draft, expectedRevision ?? host.revision), 'PUT')))
      state.applyHost(updated)
      setSaved('Host saved.')
      void state.reload()
      return null
    } catch (failure) {
      try { return hostRefusalErrors(failure, 'The host could not be saved.') } catch (shown) {
        setError({ message: failureText(shown, 'The host could not be saved.'), conflict: sshRefusal(failure, '').code === 'revision_conflict' })
        return {}
      }
    } finally {
      setUpdating(false)
    }
  }

  async function reloadForm() {
    const restoreFocus = rememberFocus(() => document.querySelector<HTMLElement>('.ssh-host-form input'))
    setReloading(true)
    try {
      // An unsuccessful or superseded read must leave the conflict and the draft intact.
      if (await state.reload()) {
        setError(null)
        setFormKey((value) => value + 1)
      }
    } finally {
      setReloading(false)
      restoreFocus()
    }
  }

  async function remove() {
    // The deleted host's pane is replaced by SSH keys: focus goes to that section.
    const restoreFocus = rememberFocus(() => document.querySelector<HTMLElement>('section[aria-labelledby="ssh-keys-title"]'))
    setDeleting(true)
    setError(null)
    try {
      await request<void>(`/api/devices/ssh/hosts/${encodeURIComponent(host.id)}`, { method: 'DELETE' })
      // The host is gone, and edits to it with it.
      setDirty(false)
      select({ kind: 'ssh-keys' })
    } catch (failure) {
      setError({ message: sshRefusal(failure, 'The host could not be deleted.').message, conflict: false })
    } finally {
      setDeleting(false)
      await state.reload()
      restoreFocus()
    }
  }

  return <>
    <section aria-labelledby="ssh-host-status-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader actions={<span className={`status-chip ${status.tone}`}>{status.label}</span>} description={`${sshHostTarget(host)} · ${sshPlatformLabels[host.platform]}`} title="Status" titleId="ssh-host-status-title" />
      {host.mismatch && <p className="warning-notice ssh-mismatch" role="alert">
        <strong>The host presented a different key.</strong> {host.mismatch.at ? `On ${when(host.mismatch.at)}` : 'Recently'} a connection to {host.name} saw <code>{host.mismatch.fingerprint}</code> instead of the confirmed key, so nothing was run. If the host was reinstalled or its keys were replaced on purpose, use Test and confirm the new key. Otherwise someone may be intercepting the connection.
      </p>}
      <dl className="https-certificate-details">
        <div><dt>Host key</dt><dd>{host.hostKey
          ? <><code>{host.hostKey.fingerprint}</code> · {sshAlgorithmLabel(host.hostKey.algorithm)} · confirmed {when(host.hostKey.pinnedAt)}</>
          : 'Not confirmed. Use Test to confirm it before anything can run.'}</dd></div>
        <div><dt>Last check</dt><dd>{host.lastStatus ? `${sshStatusLabel(host.lastStatus)} · ${when(host.lastCheckedAt)}` : 'Never'}</dd></div>
        <div><dt>Key</dt><dd>{host.keyName}{key ? <> · <code>{key.fingerprint}</code></> : null}</dd></div>
        {host.tags.length > 0 && <div><dt>Tags</dt><dd>{host.tags.join(', ')}</dd></div>}
      </dl>
    </section>
    {/* What a test found holds for the address and key it used. */}
    <SshTest available={available} host={host} key={`${host.id} ${sshHostTarget(host)} ${host.keyId}`} request={request} select={select} sshKey={key} state={state} />
    {error && <div className="error" role="alert"><span>{error.message}</span>{error.conflict && <ConfirmButton disabled={reloading || deleting || updating}
      message="Reload the host settings and discard your unsaved changes?" confirmLabel="Confirm host reload" onConfirm={() => void reloadForm()}>Reload</ConfirmButton>}</div>}
    {saved && <p className="workspace-success" role="status">{saved}</p>}
    <section aria-labelledby="ssh-host-edit-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader title="Settings" titleId="ssh-host-edit-title" />
      <SshHostForm host={host} key={formKey} locked={reloading || deleting} keys={keys} select={select} setDirty={setDirty} submit={submit} submitLabel="Save host" />
    </section>
    <section className="danger-zone">
      <div><strong>Delete host</strong><p>Agents can no longer reach it. The key stays, and so does its public key on the host.</p></div>
      <ConfirmButton className="danger-button" confirmLabel={`Confirm delete ${host.name}`} disabled={deleting || updating || reloading} label={`Delete ${host.name}`}
        message={`Delete ${host.name}? Agents can no longer run commands on it. Its confirmed host key is forgotten.`} onConfirm={() => void remove()}>Delete host</ConfirmButton>
    </section>
  </>
}

function SshTest({ host, sshKey, available, request, state, select }: {
  host: SshHost
  sshKey: SshKey | null
  available: boolean
  request: Request
  state: SshInventoryState
  select: (pane: SshPane) => void
}) {
  const [phase, setPhase] = useState<'idle' | 'testing' | 'trusting'>('idle')
  const [result, setResult] = useState<SshTestResult | null>(null)
  const [failure, setFailure] = useState<string | null>(null)

  const testButton = useRef<HTMLButtonElement>(null)
  async function run(acceptFingerprint?: string) {
    // Trust this key goes once the key is pinned: focus then returns to Test connection.
    const restoreFocus = rememberFocus(() => testButton.current)
    setPhase(acceptFingerprint ? 'trusting' : 'testing')
    setFailure(null)
    try {
      const path = `/api/devices/ssh/hosts/${encodeURIComponent(host.id)}/test`
      const value = decodeSshTestResult(await request<unknown>(path, acceptFingerprint ? jsonRequest({ acceptFingerprint }) : { method: 'POST' }))
      setResult(value)
      if (value.host) state.applyHost(value.host)
    } catch (caught) {
      setResult(null)
      setFailure(sshRefusal(caught, 'The test could not be run.').message)
    } finally {
      setPhase('idle')
      restoreFocus()
    }
  }

  return <section aria-labelledby="ssh-host-test-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader
      actions={<button disabled={!available || phase !== 'idle'} onClick={() => void run()} ref={testButton} type="button">{phase === 'testing' ? 'Testing…' : 'Test connection'}</button>}
      description="Connects from your execution environment, checks the host key and signs in. It runs no command."
      title="Test" titleId="ssh-host-test-title"
    />
    {failure && <p className="error" role="alert">{failure}</p>}
    {result && <SshTestOutcome busy={phase !== 'idle'} dismiss={() => setResult(null)} host={host} result={result} select={select} sshKey={sshKey} trust={(fingerprint) => void run(fingerprint)} />}
  </section>
}

function SshTestOutcome({ result, host, sshKey, busy, trust, dismiss, select }: {
  result: SshTestResult
  host: SshHost
  sshKey: SshKey | null
  busy: boolean
  trust: (fingerprint: string) => void
  dismiss: () => void
  select: (pane: SshPane) => void
}): ReactNode {
  if (result.status === 'host_key_unconfirmed' && result.hostKey) {
    const presented = result.hostKey
    const previous = result.pinned ? (result.host ?? host).hostKey : null
    return <div className="ssh-test-outcome" role="status">
      <h4>Confirm the host key</h4>
      {previous
        ? <p className="warning-notice" role="alert">This is not the key confirmed on {when(previous.pinnedAt)} (<code>{previous.fingerprint}</code>). Trust the new key only if you know why it changed, such as a reinstall.</p>
        : <p>Harness has not connected to {host.name} before. Make sure this is really its key before trusting it.</p>}
      <dl className="https-certificate-details">
        <div><dt>Presented key</dt><dd><code>{presented.fingerprint}</code> · {sshAlgorithmLabel(presented.algorithm)}</dd></div>
      </dl>
      <p>Compare it with the fingerprint the host itself reports, read at its console or over a connection you already trust:</p>
      <pre className="devices-commands"><code>{host.platform === 'routeros' ? '/ip ssh print' : host.platform === 'windows'
        ? `ssh-keygen -lf C:\\ProgramData\\ssh\\${sshHostKeyFile(presented.algorithm)}`
        : `ssh-keygen -lf /etc/ssh/${sshHostKeyFile(presented.algorithm)}`}</code></pre>
      <div className="form-actions">
        <button disabled={busy} onClick={() => trust(presented.fingerprint)} type="button">{busy ? 'Trusting…' : 'Trust this key'}</button>
        <button className="secondary-button" disabled={busy} onClick={dismiss} type="button">Not now</button>
      </div>
    </div>
  }
  if (result.status === 'auth_refused' || result.auth === 'refused') return <div className="ssh-test-outcome">
    <p className="error" role="alert">{host.name} refused the key {sshKey?.name ?? host.keyName}{result.error ? `: ${result.error}` : '.'}</p>
    <p>Install its public key for {host.username} on {host.name}, then test again.</p>
    {sshKey && <CopyField label={`Public key for ${sshKey.name}`} value={sshPublicKeyLine(sshKey)} />}
    <p className="muted">Steps for each platform are under <button className="devices-name" onClick={() => select({ kind: 'ssh-keys' })} type="button">SSH keys</button>.</p>
  </div>
  if (result.status === 'ok') return <p className="workspace-success" role="status">{result.auth === 'ok' ? `Connected and authenticated as ${sshHostTarget(host)}.` : 'Connected.'}</p>
  return <p className="error" role="alert">{sshStatusLabel(result.status)}: {result.error ?? 'The test did not complete.'}</p>
}
