import { useEffect, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { readWebSearchSettings, webSearchCodeLabel, webSearchSaveBody, type WebSearchSettingsData } from './webSearchSettings.ts'
import { formatDateTime } from './dateTime.ts'
import { keepFocusInSection } from './focusRestore.ts'

/** Instance-wide tool service; independent of model selection and runtime form saves. */
export function WebSearchSettings({ request = api }: { request?: typeof api }) {
  const [data, setData] = useState<WebSearchSettingsData | null>(null)
  const [enabled, setEnabled] = useState(false)
  const [safeSearch, setSafeSearch] = useState('moderate')
  const [country, setCountry] = useState('US')
  const [language, setLanguage] = useState('en')
  const [apiKey, setApiKey] = useState('')
  // Mounting starts the initial load; never paint the failed-load recovery state first.
  const [busy, setBusy] = useState(true)
  const [message, setMessage] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const active = useRef<AbortController | null>(null)
  const synchronousBusy = useRef(false)

  function adopt(next: WebSearchSettingsData) {
    setData(next); setEnabled(next.settings.enabled); setSafeSearch(next.settings.safeSearch)
    setCountry(next.settings.country); setLanguage(next.settings.language)
  }

  async function perform(action: 'load' | 'save' | 'remove' | 'test') {
    if (synchronousBusy.current) return
    if (action !== 'load' && data === null) return
    let body: object | undefined
    try {
      body = action === 'save' || action === 'remove'
        ? webSearchSaveBody(data!, { enabled, safeSearch, country, language, apiKey }, action === 'remove')
        : action === 'test' ? { expectedRevision: data!.settings.revision } : undefined
    } catch (failure) {
      // Refused before sending: nothing changed on the server, and the key field keeps its text.
      setMessage(null)
      setError(failure instanceof Error ? failure.message : 'Check the Web Search settings.')
      return
    }
    const controller = new AbortController()
    active.current = controller
    synchronousBusy.current = true
    setBusy(true); setError(null); setMessage(null)
    try {
      // Never repopulate the key field from a response or browser storage.
      // Clear submitted text even when acknowledgement is subsequently lost.
      if (action === 'save' || action === 'remove') setApiKey('')
      const result = readWebSearchSettings(await request<unknown>(action === 'test' ? '/api/web-search/test' : '/api/web-search/settings', {
        ...(body === undefined ? {} : jsonRequest(body, action === 'test' ? 'POST' : 'PUT')),
        signal: controller.signal,
      }))
      if (controller.signal.aborted || active.current !== controller) return
      if (action === 'test' && (result.settings.revision !== data!.settings.revision ||
        result.availability.state !== 'available' || result.availability.checkedAt === null))
        throw new Error('The test response did not confirm success for this saved configuration. Reload settings to inspect its current status.')
      adopt(result)
      setMessage(action === 'save' ? 'Web Search settings saved.' : action === 'remove' ? 'API key removed; Web Search disabled.' :
        action === 'test' ? 'The saved credential and search configuration completed one test request successfully.' : null)
    } catch (failure) {
      if (controller.signal.aborted || active.current !== controller) return
      const detail = failure instanceof Error ? failure.message : 'Web Search request failed.'
      if (action === 'test' && data !== null) setData({ ...data, availability: {
        state: 'test_unconfirmed', checkedAt: null, retryAt: null,
        detail: 'The latest test did not return a confirmed success. Reload for server-recorded status.',
      } })
      setError(detail + (action === 'save' || action === 'remove'
        ? ' Reload settings to confirm the saved state before retrying a change. Keys are never returned.' : ''))
    } finally {
      if (active.current === controller) { synchronousBusy.current = false; setBusy(false); active.current = null }
    }
  }

  useEffect(() => {
    void perform('load')
    return () => {
      active.current?.abort(); active.current = null; synchronousBusy.current = false
    }
    // A Settings remount starts a new request generation; request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [request])

  const dirty = data !== null && (apiKey.length > 0 || enabled !== data.settings.enabled ||
    safeSearch !== data.settings.safeSearch || country !== data.settings.country || language !== data.settings.language)
  useReportUnsavedChanges('web-search', dirty)
  return <section aria-labelledby="web-search-title" className={`${workspaceClasses.surface} settings-group`} aria-busy={busy}>
    <WorkspaceSurfaceHeader description="Instance-wide tool service, independent of model selection." meta="Tool service" title="Brave Web Search" titleId="web-search-title" />
    <p>One search service shared by all agents of this Harness. Searches return links and excerpts; they do not automatically browse pages or generate answers.</p>
    <p className="muted">Queries are sent to Brave. Keep secrets and private records out of queries. Harness retains tool results: confirm that your Brave agreement permits storage and the intended downstream use before enabling searches.</p>
    {error && <p className="error" role="alert">{error}</p>}
    {message && <p className="workspace-success" role="status">{message}</p>}
    {busy && <p role="status">{data ? 'Processing Web Search request…' : 'Loading Web Search settings…'}</p>}
    {!data && !busy && <button type="button" onClick={keepFocusInSection(() => perform('load'))}>Reload Web Search settings</button>}
    {data && <form className="settings-form settings-aside" onSubmit={event => { event.preventDefault(); keepFocusInSection(() => perform('save'))() }}>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>Search access and defaults</legend>
        <label><input type="checkbox" checked={enabled} onChange={event => setEnabled(event.target.checked)} /> Enable web_search for all agents</label>
        <label>{data.settings.keyConfigured ? 'Replace Brave API key (optional)' : 'Brave API key'}
          <input id="web-search-key" type="password" maxLength={4096} value={apiKey} autoComplete="new-password"
            autoCapitalize="none" spellCheck={false} onChange={event => setApiKey(event.target.value)} aria-describedby="web-search-key-help" /></label>
        <small id="web-search-key-help">{data.settings.keyConfigured ? 'A key is configured. Leave this blank to retain it.' : 'No key is configured.'} The saved key is never returned to this page or the model.</small>
        <label>SafeSearch
          <select id="web-search-safe" value={safeSearch} onChange={event => setSafeSearch(event.target.value)}>
            <option value="moderate">Moderate</option><option value="strict">Strict</option><option value="off">Off</option>
          </select></label>
        <label>Default result country
          <select id="web-search-country" value={country} onChange={event => setCountry(event.target.value)}>
            {data.settings.countries.map(code => <option key={code} value={code}>{webSearchCodeLabel(code, 'region')}</option>)}
          </select></label>
        <label>Default search language
          <select id="web-search-language" value={language} onChange={event => setLanguage(event.target.value)}>
            {data.settings.languages.map(code => <option key={code} value={code}>{webSearchCodeLabel(code, 'language')}</option>)}
          </select></label>
        <div className="settings-actions">
          <button className="primary-button" type="submit" disabled={!dirty}>Save Web Search settings</button>
          <button type="button" disabled={!data.settings.keyConfigured || dirty} onClick={keepFocusInSection(() => perform('test'))}>Test saved connection</button>
          <ConfirmButton className="danger" confirmLabel="Confirm removal" disabled={!data.settings.keyConfigured}
            message="Remove the saved Brave key and disable Web Search for all agents? Unsaved defaults will not be applied."
            onConfirm={keepFocusInSection(() => perform('remove'))}>Remove key</ConfirmButton>
          {dirty
            ? <ConfirmButton confirmLabel="Confirm discard and reload" className="secondary-button"
              message="Discard your unsaved changes and reload the saved settings?" onConfirm={keepFocusInSection(() => { setApiKey(''); return perform('load') })}>Reload settings</ConfirmButton>
            : <button type="button" onClick={keepFocusInSection(() => perform('load'))}>Reload settings</button>}
        </div>
        <small>Testing makes one fixed search and may consume quota. It uses saved settings and also works while agent search is disabled. Unsaved changes must be saved first.</small>
      </fieldset>
      <p className="muted">Last observed request status: <strong>{data.availability.state.replaceAll('_', ' ')}</strong>
        {data.availability.checkedAt && <> · {formatDateTime(data.availability.checkedAt)}</>}.</p>
      {data.availability.detail && <p className="muted">{data.availability.detail}</p>}
      {data.availability.retryAt && <p className="muted">Reported retry time: {formatDateTime(data.availability.retryAt)}</p>}
      <p className="muted">A configured key is not proof of live access. Status applies only to the saved configuration and is reset after changes or a server restart. Previously admitted requests cannot be unsent when you disable or replace a key.</p>
    </form>}
  </section>
}
