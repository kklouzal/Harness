import { useEffect, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { ebayMarketplaceLabel, ebaySaveBody, readEbaySettings, type EbaySettingsData } from './ebaySettings.ts'
import { formatDateTime } from './dateTime.ts'
import { keepFocusInSection } from './focusRestore.ts'

/** Instance-wide eBay keyset for the ebay_search tool (docs/ebay.md). The Client Secret is write-only. */
export function EbaySettings({ request = api }: { request?: typeof api }) {
  const [data, setData] = useState<EbaySettingsData | null>(null)
  const [enabled, setEnabled] = useState(false)
  const [marketplace, setMarketplace] = useState('EBAY_US')
  const [clientId, setClientId] = useState('')
  const [clientSecret, setClientSecret] = useState('')
  // Mounting starts the initial load; never paint the failed-load recovery state first.
  const [busy, setBusy] = useState(true)
  const [message, setMessage] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const active = useRef<AbortController | null>(null)
  const synchronousBusy = useRef(false)

  function adopt(next: EbaySettingsData) {
    setData(next); setEnabled(next.settings.enabled); setMarketplace(next.settings.marketplace)
  }

  async function perform(action: 'load' | 'save' | 'remove' | 'test') {
    if (synchronousBusy.current) return
    if (action !== 'load' && data === null) return
    let body: object | undefined
    try {
      body = action === 'save' || action === 'remove'
        ? ebaySaveBody(data!, { enabled, marketplace, clientId, clientSecret }, action === 'remove')
        : action === 'test' ? { expectedRevision: data!.settings.revision } : undefined
    } catch (failure) {
      // Refused before sending: nothing changed on the server, and the fields keep their text.
      setMessage(null)
      setError(failure instanceof Error ? failure.message : 'Check the eBay settings.')
      return
    }
    const controller = new AbortController()
    active.current = controller
    synchronousBusy.current = true
    setBusy(true); setError(null); setMessage(null)
    try {
      // The secret is never put back into a field from a response or browser storage, even when the answer is lost.
      if (action === 'save' || action === 'remove') { setClientSecret(''); setClientId('') }
      const result = readEbaySettings(await request<unknown>(action === 'test' ? '/api/ebay/test' : '/api/ebay/settings', {
        ...(body === undefined ? {} : jsonRequest(body, action === 'test' ? 'POST' : 'PUT')),
        signal: controller.signal,
      }))
      if (controller.signal.aborted || active.current !== controller) return
      if (action === 'test' && (result.settings.revision !== data!.settings.revision ||
        result.availability.state !== 'available' || result.availability.checkedAt === null))
        throw new Error('The test response did not confirm success for this saved keyset. Reload settings to see its current status.')
      adopt(result)
      setMessage(action === 'save' ? 'eBay settings saved.' : action === 'remove' ? 'Keyset removed; ebay_search disabled.' :
        action === 'test' ? 'eBay issued a token for the saved keyset and answered a one-result search.' : null)
    } catch (failure) {
      if (controller.signal.aborted || active.current !== controller) return
      const detail = failure instanceof Error ? failure.message : 'The eBay request failed.'
      if (action === 'test' && data !== null) setData({ ...data, availability: {
        state: 'test_unconfirmed', checkedAt: null, retryAt: null,
        detail: 'The latest test did not return a confirmed success. Reload for the server-recorded status.',
      } })
      setError(detail + (action === 'save' || action === 'remove'
        ? ' Reload settings to confirm the saved state before retrying a change. The secret is never returned.' : ''))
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

  const dirty = data !== null && (clientId.length > 0 || clientSecret.length > 0 || enabled !== data.settings.enabled ||
    marketplace !== data.settings.marketplace)
  useReportUnsavedChanges('ebay', dirty)
  return <section aria-labelledby="ebay-title" className={`${workspaceClasses.surface} settings-group`} aria-busy={busy}>
    <WorkspaceSurfaceHeader description="Instance-wide tool service, independent of model selection." meta="Tool service" title="eBay search" titleId="ebay-title" />
    <p>Lets your agents search eBay listings and read one listing's details (price, shipping, condition, auction state, seller feedback, returns) through eBay's Browse API, instead of browsing eBay's site.</p>
    <p className="muted">Create a production keyset at developer.ebay.com and paste its Client ID (App ID) and Client Secret (Cert ID) here; see the eBay page in Help. Queries are sent to eBay. Harness keeps tool results, but no seller names or IDs.</p>
    {error && <p className="error" role="alert">{error}</p>}
    {message && <p className="workspace-success" role="status">{message}</p>}
    {busy && <p role="status">{data ? 'Processing eBay request…' : 'Loading eBay settings…'}</p>}
    {!data && !busy && <button type="button" onClick={keepFocusInSection(() => perform('load'))}>Reload eBay settings</button>}
    {data && <form className="settings-form settings-aside" onSubmit={event => { event.preventDefault(); keepFocusInSection(() => perform('save'))() }}>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>Keyset and marketplace</legend>
        <label><input type="checkbox" checked={enabled} onChange={event => setEnabled(event.target.checked)} /> Enable ebay_search for all agents</label>
        <label>{data.settings.secretConfigured ? 'Replace Client ID (optional)' : 'Client ID (App ID)'}
          <input id="ebay-client-id" type="text" maxLength={256} value={clientId} autoComplete="off" autoCapitalize="none" spellCheck={false}
            placeholder={data.settings.clientId ?? ''} onChange={event => setClientId(event.target.value)} /></label>
        <label>{data.settings.secretConfigured ? 'Replace Client Secret (optional)' : 'Client Secret (Cert ID)'}
          <input id="ebay-client-secret" type="password" maxLength={1024} value={clientSecret} autoComplete="new-password"
            autoCapitalize="none" spellCheck={false} onChange={event => setClientSecret(event.target.value)} aria-describedby="ebay-secret-help" /></label>
        <small id="ebay-secret-help">{data.settings.secretConfigured
          ? <>Saved keyset: <code>{data.settings.clientId}</code>. Leave both fields blank to keep it; to replace it, enter both.</>
          : 'No keyset is saved.'} The Client Secret is stored encrypted and is never shown again or given to agents.</small>
        <label>Marketplace
          <select id="ebay-marketplace" value={marketplace} onChange={event => setMarketplace(event.target.value)}>
            {data.settings.marketplaces.map(id => <option key={id} value={id}>{ebayMarketplaceLabel(id)}</option>)}
          </select></label>
        <div className="settings-actions">
          <button className="primary-button" type="submit" disabled={!dirty}>Save eBay settings</button>
          <button type="button" disabled={!data.settings.secretConfigured || dirty} onClick={keepFocusInSection(() => perform('test'))}>Test connection</button>
          <ConfirmButton className="danger" confirmLabel="Confirm removal" disabled={!data.settings.secretConfigured}
            message="Remove the saved eBay keyset and disable ebay_search for all agents? Unsaved changes will not be applied."
            onConfirm={keepFocusInSection(() => perform('remove'))}>Remove keyset</ConfirmButton>
          {dirty
            ? <ConfirmButton confirmLabel="Confirm discard and reload" className="secondary-button"
              message="Discard your unsaved changes and reload the saved settings?" onConfirm={keepFocusInSection(() => { setClientId(''); setClientSecret(''); return perform('load') })}>Reload settings</ConfirmButton>
            : <button type="button" onClick={keepFocusInSection(() => perform('load'))}>Reload settings</button>}
        </div>
        <small>Testing obtains a new token and makes one one-result search with the saved keyset, enabled or not. Save changes first.</small>
      </fieldset>
      <p className="muted">Last observed status: <strong>{data.availability.state.replaceAll('_', ' ')}</strong>
        {data.availability.checkedAt && <> · {formatDateTime(data.availability.checkedAt)}</>}.</p>
      {data.availability.detail && <p className="muted">{data.availability.detail}</p>}
      {data.availability.retryAt && <p className="muted">eBay allows the next request after {formatDateTime(data.availability.retryAt)}.</p>}
      <p className="muted">A saved keyset is not proof of access. Status applies only to the saved settings and resets after a change or a server restart.</p>
    </form>}
  </section>
}
