import { useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { ChannelSettings, type ChannelSettingsView } from './ChannelsView.tsx'
import { SettingsShortcuts } from './SettingsShortcuts.tsx'
import { Icon } from './icons.tsx'
import { ChannelBindingsPanel } from './ChannelBindingsPanel.tsx'
import { WebSearchSettings } from './WebSearchSettings.tsx'
import { EbaySettings } from './EbaySettings.tsx'
import { LanguagePackSettings } from './LanguagePackSettings.tsx'
import { SubagentSettingsForm } from './SubagentSettingsForm.tsx'
import { McpServerRegistry, type McpRegistryView } from './McpServerSettings.tsx'
import { RulesSettings } from './RulesSettings.tsx'
import { CommandTemplateSettings } from './CommandTemplateSettings.tsx'
import { SkillModeSettings } from './SkillModeSettings.tsx'
import {
  defaultProviderPath,
  isNativeProviderKind,
  MAX_PROVIDER_PASSWORD,
  MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS,
  MAX_PROVIDER_USERNAME,
  providerCredentialAction,
  providerCredentialOriginChanged,
  defaultProviderTimeoutSeconds,
  providerDefaultRoleBadges,
  providerDefaultRoles,
  defaultRoleEmptyState,
  providerEligibleForRole,
  providerFormFieldGroups,
  registryProviderStatusText,
  initialProviderConfiguration,
  providerModelValue,
  providerSupports,
  providerServesConversations,
  providerSupportsPurpose,
  providerTakesCredential,
  type ProviderCredentialDraft,
  type ProviderCredentialKind,
  type ProviderRecord,
  fixedProviderModels,
  providerEmbeddingChange,
  providerEmbeddingRebuild,
  providerModelFor,
  providerPurposeModelFields,
  providerPurposeNotes,
} from './providerRegistry.ts'
import { CredentialHeaderRows, StoredCredentialActions } from './CredentialFields.tsx'
import { MAX_CREDENTIAL_TOKEN } from './httpCredential.ts'
import { providerModelLabel } from './providerSelection.ts'
import { providerDeletionBlocker, providerDeletionConsequences } from './providerDeletion.ts'
import { timeoutReading } from './providerTimeout.ts'
import { reservePercentage } from './runtimeSettings.ts'
import type { HttpsCompanionStatus, HttpsTrustStatus } from './appTypes.ts'
import { rootCertificatePath, transitionRootGeneration, trustPhaseLabels } from './httpsAutomation.ts'
import { api } from './appApi.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import {
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
  WorkspaceSurfaceHeader,
  ConfirmButton,
  Dialog,
  CountBadge,
} from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { describeHousekeeping } from './storageGovernance.ts'
import { AccountsSettings } from './AccountsSettings.tsx'
import { FeedbackAdmin } from './FeedbackViews.tsx'
import { useFeedbackShell } from './FeedbackDialog.tsx'
import { sessionResourceUrl } from './sessionTransport.ts'
import { filterPaletteItems } from './commandPalette.ts'
import { settingsPaletteSections, settingsRailSections } from './settingsSections.ts'
import type { SettingsController } from './SettingsWorkspace.tsx'
import { formatDate, formatDateTime, formatTime } from './dateTime.ts'
import { keepFocusInSection } from './focusRestore.ts'

/** Lazily loaded configuration surfaces share exactly one channel owner. */
export function SettingsPanel({ active, bindingsActive, settings }: {
  active: boolean
  bindingsActive: boolean
  settings: SettingsController
}) {
  const { agents, openConversation, openSettingsSection, providerPlugins, providers, settingsRegistry } = settings
  return (
    <ChannelSettings
      active={bindingsActive || active && settingsRegistry === 'channels' && settings.settingsSection === 'channels'}
      bindingsActive={bindingsActive}
      agents={agents}
      agentListState={settings.agentListState}
      onOpenConversation={(_agentId, conversationId) => openConversation(conversationId)}
      onSelectAccount={proceed => { if (!bindingsActive) openSettingsSection('channels', proceed); else proceed() }}
      providerPlugins={providerPlugins}
      providers={providers}
      request={api}
    >
      {(channelSettings) => bindingsActive ? <ChannelBindingsPanel channels={channelSettings} /> : active ? <McpServerRegistry
        active={settingsRegistry === 'mcp'} onSelect={proceed => openSettingsSection('mcp', proceed)}>
        {(mcp) => <WorkspaceFrame
          contentRevision={settings.sectionRevision}
          feedback={settings.settingsSection === 'channels' && settings.providerFormMode === 'closed' && !settings.selectedRegistryProvider && channelSettings.feedback}
          labelledBy="settings-title"
          railLabel="Settings"
          view="settings"
          rail={<SettingsRail channelSettings={channelSettings} mcp={mcp} settings={settings} />}
        >
          <SettingsContent channelSettings={channelSettings} mcp={mcp} settings={settings} />
        </WorkspaceFrame>}
      </McpServerRegistry> : null}
    </ChannelSettings>
  )
}

const addProviderAction = { id: 'new-provider', group: 'Actions', label: 'Add provider', keywords: 'register new connection' } as const
const sectionSearch = settingsPaletteSections.map(entry => ({
  ...entry, id: entry.section, group: 'Settings' as const, detail: entry.hint,
}))

function SettingsRail({ settings, channelSettings, mcp }: { settings: SettingsController; channelSettings: ChannelSettingsView; mcp: McpRegistryView }) {
  const { openProviderForm, openSettingsRegistry, openSettingsSection, providerFormMode, providerMutation,
    providerPlugins, providers, providersLoading, providersReadFailed, reorderProvider, selectedSettingsProviderId, settingsRegistry,
    settingsSection } = settings
  const [query, setQuery] = useState('')
  const tabs = useRef<HTMLElement>(null)
  function showRegistry() {
    const current = tabs.current?.querySelector<HTMLButtonElement>('button[aria-current="true"]')
    current?.focus({ preventScroll: true })
    tabs.current?.scrollIntoView({ block: 'start' })
  }
  // Clear only after any discard prompt was accepted. The result button goes
  // away, so on desktop move focus to the registry it opened.
  function revealRegistry() {
    setQuery('')
    window.requestAnimationFrame(() => {
      if (document.activeElement === document.body) showRegistry()
    })
  }
  const searching = query.trim() !== ''
  const sections = searching ? filterPaletteItems(sectionSearch, query) : settingsRailSections
  const showAdd = searching && filterPaletteItems([addProviderAction], query).length > 0
  const matches = searching ? filterPaletteItems(providers.map(provider => ({
    id: provider.id, group: 'Settings' as const, label: provider.name,
    detail: fixedProviderModels[provider.type]?.summary ?? provider.model,
    keywords: `providers ${provider.model} ${provider.type} ${providerPlugins.find(plugin => plugin.type === provider.type)?.displayName ?? ''}`,
    provider,
  })), query, providers.length) : []
  const resultCount = sections.length + matches.length + Number(showAdd)
  const newFeedback = useFeedbackShell()?.newCount ?? 0
  const outages = new Map(settings.providerOutages.map((outage) => [outage.providerId, outage]))
  return (
    <WorkspaceRail className="settings-rail" label="Settings navigation">
      <WorkspaceHeader
        actions={<button className="secondary-button settings-services" type="button"
          aria-label="Jump to providers, channels and MCP servers" title="Go to providers, channels and MCP servers" onClick={() => {
            if (searching) {
              setQuery('')
              requestAnimationFrame(showRegistry)
            } else showRegistry()
          }}>
          {settingsRegistry === 'providers' ? 'Providers' : settingsRegistry === 'channels' ? 'Channels' : 'MCP servers'}
          {settingsRegistry === 'providers'
          ? <CountBadge count={providers.length} label={`${providers.length} ${providers.length === 1 ? 'provider' : 'providers'}`} />
          : settingsRegistry === 'mcp' ? <CountBadge count={mcp.count} label={`${mcp.count} MCP ${mcp.count === 1 ? 'server' : 'servers'}`} />
          : <CountBadge count={channelSettings.accountCount}
            label={`${channelSettings.accountCount} channel ${channelSettings.accountCount === 1 ? 'account' : 'accounts'}`} />}
          <span aria-hidden="true">↓</span>
        </button>}
        title="Settings"
        titleId="settings-title"
      />
      <label className="rail-search">
        <span className="visually-hidden">Find settings and providers</span>
        <input type="search" placeholder="Find a setting…" maxLength={128} autoComplete="off"
          value={query} onChange={event => setQuery(event.target.value)} />
      </label>
      <div className={`${workspaceClasses.list} settings-rail-scroll`}>
        {searching && <p role="status" className={resultCount ? 'visually-hidden' : 'muted'}>
          {resultCount ? `${resultCount} ${resultCount === 1 ? 'result' : 'results'}` : 'No results. Try a different name or clear the search.'}
        </p>}
        <nav aria-label="Settings sections" className="settings-navigation" data-browse={!searching || undefined}>
          {sections.map((entry) => <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === entry.section ? 'true' : undefined}
            key={entry.section} title={entry.hint} onClick={() => {
              if (entry.section === 'channels' || entry.section === 'mcp') openSettingsRegistry(entry.section, revealRegistry)
              else openSettingsSection(entry.section)
            }} type="button">
            <span><strong>{entry.label}</strong><small>{entry.hint}</small></span>
            {entry.section === 'feedback' && newFeedback > 0 && <CountBadge count={newFeedback} label={`${newFeedback} feedback awaiting review`} />}
            <span className="row-arrow" aria-hidden="true">›</span>
          </button>)}
          {showAdd && <button type="button" onClick={() => openProviderForm()}>
            <strong>{addProviderAction.label}</strong><Icon name="plus" />
          </button>}
          {matches.map(({ provider, detail }) => <button key={`provider:${provider.id}`} type="button"
            aria-current={selectedSettingsProviderId === provider.id ? 'true' : undefined} onClick={() => openProviderForm(provider)}>
            <span><strong>{provider.name}</strong><small>Provider · {detail}</small></span>
            <span className="row-arrow" aria-hidden="true">›</span>
          </button>)}
        </nav>
        {/* Keep registry forms and their focus targets mounted while narrowing destinations. */}
        <div hidden={searching}>
          <nav aria-label="Settings registries" className="settings-registry-tabs" ref={tabs}>
            <button aria-current={settingsRegistry === 'providers' ? 'true' : undefined} onClick={() => openSettingsRegistry('providers')} type="button">Providers</button>
            <button aria-current={settingsRegistry === 'channels' ? 'true' : undefined} onClick={() => openSettingsRegistry('channels')} type="button">Channels</button>
            <button aria-current={settingsRegistry === 'mcp' ? 'true' : undefined} onClick={() => openSettingsRegistry('mcp')} type="button">MCP servers</button>
          </nav>
          {settingsRegistry === 'providers' ? <>
            <button className="rail-action" onClick={() => openProviderForm()} type="button">
              <span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
              <span><strong>Add provider</strong><small>Register a new connection</small></span>
              <span className="row-arrow" aria-hidden="true">›</span>
            </button>
            <div className="provider-rail-list settings-registry-list" aria-busy={providersLoading}>
            {providersLoading && <p className="muted" role="status">Loading providers…</p>}
            {!providersLoading && providers.length === 0 && <p className="muted">{providersReadFailed ? 'The provider list could not be read.' : 'No providers registered.'}</p>}
            {providers.map((provider, index) => (
              <article className={`provider-rail-card ${selectedSettingsProviderId === provider.id ? 'selected' : ''}`} key={provider.id}>
                <button aria-current={selectedSettingsProviderId === provider.id ? 'true' : undefined} className="provider-card-select" onClick={() => openProviderForm(provider)} type="button">
                  <span><strong>{provider.name}</strong><small>{fixedProviderModels[provider.type]?.summary ?? provider.model}</small></span>
                  <span className={`status-chip ${provider.enabled && !outages.has(provider.id) ? 'reachable' : 'unavailable'}`}>{!provider.enabled ? 'disabled' : outages.has(provider.id) ? 'not responding' : 'enabled'}</span>
                </button>
                <div className="provider-badges">
                  <span>{providerPlugins.find((plugin) => plugin.type === provider.type)?.displayName ?? provider.type}</span>
                  {providerDefaultRoleBadges(provider).map((badge) => <span key={badge}>{badge}</span>)}
                </div>
                {!searching && providers.length > 1 && <div className="provider-row-actions">
                  <button aria-label={`Move ${provider.name} up`} disabled={index === 0 || providersLoading || providersReadFailed || providerMutation !== null} onClick={() => void reorderProvider(provider.id, -1)} type="button">↑</button>
                  <button aria-label={`Move ${provider.name} down`} disabled={index === providers.length - 1 || providersLoading || providersReadFailed || providerMutation !== null} onClick={() => void reorderProvider(provider.id, 1)} type="button">↓</button>
                </div>}
              </article>
            ))}
            </div>
          </> : settingsRegistry === 'mcp' ? mcp.rail : channelSettings.rail}
        </div>
      </div>
    </WorkspaceRail>
  )
}

// A provider error, or a removal's blocker or impact, can appear out of sight on a long provider
// page. Module-level, so it runs when the result appears and not on every render.
const showWhenItAppears = (element: HTMLElement | null) => element?.scrollIntoView({ block: 'nearest' })

function SettingsContent({ settings, channelSettings, mcp }: { settings: SettingsController; channelSettings: ChannelSettingsView; mcp: McpRegistryView }) {
  const { providerError, providerFormMode, providerNotice, selectedRegistryProvider,
    selectedSettingsProviderId, settingsSection, settingsSectionPresentation } = settings
  const providerGroupShown = providerFormMode !== 'closed' || Boolean(selectedRegistryProvider) || settingsSection === 'connections'
  const providerMessages = <>
    {providerError && <p className="error" ref={showWhenItAppears} role="alert">{providerError}</p>}
    {providerNotice && <p className="workspace-success" role="status">{providerNotice}</p>}
  </>
  return (
    <WorkspaceContent label={providerFormMode !== 'closed' || selectedSettingsProviderId
      ? 'Provider details' : `${settingsSectionPresentation.title} settings`}>
      <WorkspaceHeader
        actions={providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'channels'
          ? channelSettings.actions
          : undefined}
        eyebrow={providerFormMode !== 'closed' || selectedSettingsProviderId
          ? 'Provider configuration'
          : settingsSection === 'channels' ? 'Channel configuration' : settingsSection === 'mcp' ? 'MCP configuration' : 'Workspace settings'}
        meta={providerFormMode === 'add'
          ? 'Register one installed provider plugin.'
          : selectedRegistryProvider
            ? 'Edit this provider, inspect its health, and assign its roles.'
            : settingsSection === 'channels'
              ? channelSettings.description
              : settingsSection === 'mcp' ? mcp.description : settingsSectionPresentation.description}
        title={providerFormMode === 'add'
          ? 'Add provider'
          : selectedRegistryProvider?.name
            ?? (settingsSection === 'channels'
              ? channelSettings.title
              : settingsSection === 'mcp' ? mcp.title : settingsSectionPresentation.title)}
        titleId="settings-content-title"
      />
      <WorkspaceBody key={settingsSection} className="settings-body">
        {/* Registry results (e.g. "Provider added.") stay visible in every section. */}
        {!providerGroupShown && providerMessages}
        {selectedRegistryProvider && <SettingsShortcuts targets={{ 'provider-health-title': 'Health and roles', 'provider-removal-title': 'Removal' }} />}
        {providerGroupShown && <section aria-label={providerFormMode !== 'closed' || selectedRegistryProvider ? 'Provider configuration' : undefined} className="settings-group">
        {providerMessages}
        {providerFormMode !== 'closed' && <ProviderFormCard settings={settings} />}
        {selectedRegistryProvider && <ProviderDetailCard key={selectedRegistryProvider.id} provider={selectedRegistryProvider} settings={settings} />}
        </section>}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'connections' && <>
        <SettingsShortcuts targets={{ 'managed-https-title': 'HTTPS and certificates' }} />
        <ProviderRolesCard settings={settings} />
        <ManagedHttpsForm settings={settings} />
        </>}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'channels' && channelSettings.detail}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'mcp' && mcp.detail}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'accounts' && <AccountsSettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'web-search' && <WebSearchSettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'ebay' && <EbaySettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'language-packs' && <LanguagePackSettings agents={settings.agents} />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'rules' && <RulesSettings agents={settings.agents}
          clearProjectFilter={settings.clearRulesProjectFilter} projectFilter={settings.rulesProjectFilter} />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'commands' && <CommandTemplateSettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'runtime' && <><RuntimeSettingsForm settings={settings} /><SubagentSettingsForm /></>}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'storage' && <StorageGovernanceCard settings={settings} />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'feedback' && <FeedbackAdmin />}
      </WorkspaceBody>
    </WorkspaceContent>
  )
}

function ProviderFormCard({ settings }: { settings: SettingsController }) {
  const { closeProviderFormAsking: closeProviderForm, discoverProviderModels, providerDiscoveryConnectionStatus, providerForm,
    providerFormMode, providerFormPlugin, providerModelCatalog, providerModelCatalogLoading, providerMutation,
    providerPlugins, saveProvider, selectedProviderFormModel, setProviderDiscoveryConnectionStatus,
    setProviderForm, setProviderModelCatalog, visibleProviderFormErrors } = settings
  const { primary, advanced } = providerFormFieldGroups(providerFormPlugin)
  const discovers = providerSupports(providerFormPlugin, 'modelCatalog')
  const embeddingRebuild = providerEmbeddingRebuild(providerForm, settings.editingProvider, providerFormPlugin)
  // An opaque identity, not a retained copy of the form or a closure over its secrets.
  const version = useMemo(() => Symbol(), [settings.editingProvider, providerForm, providerPlugins])
  const [review, setReview] = useState<{ version: symbol; baseUrl: string | null; model: string } | null>(null)
  if (review && version !== review.version) setReview(null)
  function submit(event: Pick<FormEvent, 'preventDefault'>, confirmed = false) {
    void saveProvider(event, (baseUrl, model) => {
      if (confirmed && review?.version === version && review.baseUrl === baseUrl && review.model === model) {
        setReview(null)
        return true
      }
      setReview({ version, baseUrl, model })
      return false
    })
  }
  return <>
    {review && review.version === version && <Dialog size="small" title="Change the feedback destination?"
      description="This provider receives the text and screenshots of every feedback submission from every account. Changing it may send feedback outside your network."
      onClose={() => setReview(null)} footer={<>
        <button type="button" data-autofocus onClick={() => setReview(null)}>Cancel</button>
        <button type="button" className="primary-button" disabled={providerMutation !== null || settings.providersLoading || settings.providersReadFailed}
          onClick={event => submit(event, true)}>Confirm and save</button>
      </>}>
      <p>Currently using <strong>{settings.editingProvider?.model}</strong> at <strong>{settings.editingProvider?.baseUrl ?? 'Hosted service'}</strong></p>
      <p>After saving <strong>{review.model}</strong> at <strong>{review.baseUrl ?? 'Hosted service'}</strong></p>
    </Dialog>}
    <form aria-labelledby="provider-form-title" className={`${workspaceClasses.surface} ${workspaceClasses.form}`} noValidate onSubmit={event => submit(event)}>
      <WorkspaceSurfaceHeader
        actions={<button aria-label="Close provider form" className="icon-button" onClick={closeProviderForm} type="button">×</button>}
        description={providerFormMode === 'edit' ? 'Connection, model and options of this provider.' : 'Connect one model server or generation service.'}
        title={providerFormMode === 'edit' ? 'Edit provider' : 'Add provider'}
        titleId="provider-form-title"
      />
      <div className="provider-form-grid">
        <label htmlFor="provider-name">Name<input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.name ? 'provider-name-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.name)} id="provider-name" maxLength={100} required value={providerForm.name} onChange={(event) => setProviderForm({ ...providerForm, name: event.target.value })} />{visibleProviderFormErrors.name && <small className="field-error" id="provider-name-error">{visibleProviderFormErrors.name}</small>}</label>
        <label>Type<select aria-describedby={providerFormMode === 'edit' ? 'provider-type-help' : undefined} aria-label="Type" disabled={providerFormMode === 'edit' || providerMutation !== null} value={providerForm.type} onChange={(event) => {
          const type = event.target.value
          const plugin = providerPlugins.find((item) => item.type === type)
          setProviderForm({
            ...providerForm,
            type,
            model: providerModelValue(type, fixedProviderModels[providerForm.type] ? '' : providerForm.model),
            // The timeout follows the type's default until someone has typed another.
            requestTimeoutSeconds: providerForm.requestTimeoutSeconds === defaultProviderTimeoutSeconds(providerFormPlugin)
              ? defaultProviderTimeoutSeconds(plugin) : providerForm.requestTimeoutSeconds,
            configuration: initialProviderConfiguration(plugin),
          })
          setProviderModelCatalog(null)
          setProviderDiscoveryConnectionStatus(null)
        }}>{providerPlugins.filter((plugin) => !isNativeProviderKind(plugin.type) || plugin.type === providerForm.type).map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select>{providerFormMode === 'edit' && <small id="provider-type-help">The type cannot change. Add another provider to use a different type.</small>}</label>
        {primary.map((field) => <ProviderConfigurationField field={field} key={field.key} settings={settings} />)}
        {providerTakesCredential(providerFormPlugin) && <ProviderCredentialFieldset settings={settings} />}
        {providerFormPlugin && providerFormPlugin.configurationFields.length === 0 && <div className="provider-wide-field"><strong>Provider-managed configuration</strong><small>This type needs no further configuration.</small></div>}
        {fixedProviderModels[providerForm.type]
          ? <div className="provider-wide-field"><strong>{providerForm.type === 'automatic1111' ? 'Settings from A1111' : fixedProviderModels[providerForm.type]!.summary}</strong><small>{fixedProviderModels[providerForm.type]!.detail}</small></div>
          : <label>Model<div className="provider-model-control">{providerModelCatalog?.availability === 'available' && providerModelCatalog.models.length > 0 ? <select aria-describedby="provider-model-help" aria-label="Model" disabled={providerMutation !== null} id="provider-model" required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })}>{providerModelCatalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select> : <input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.model ? 'provider-model-help provider-model-error' : 'provider-model-help'} aria-invalid={Boolean(visibleProviderFormErrors.model)} aria-label="Model" id="provider-model" maxLength={500} required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })} />}{discovers && <button className="secondary-button" disabled={providerMutation !== null || providerModelCatalogLoading} onClick={discoverProviderModels} type="button">{providerModelCatalogLoading ? 'Discovering…' : 'Discover models'}</button>}</div><small id="provider-model-help">{discovers
            ? 'Enter the connection settings, then Discover models to choose from what the server offers. You can also type the model name.'
            : 'The model name this server expects in its requests. This type cannot list its models.'}</small>{providerDiscoveryConnectionStatus && <small className={providerDiscoveryConnectionStatus === 'reachable' ? 'provider-discovery-success' : 'field-error'}>{providerDiscoveryConnectionStatus === 'reachable' ? 'Connection verified.' : 'Model catalog loaded, but the provider health check was unavailable.'}</small>}{selectedProviderFormModel && <small className="provider-model-metadata">{selectedProviderFormModel.contextMaximum ? `Context window: ${selectedProviderFormModel.contextMaximum.toLocaleString()} tokens.` : 'Context window was not advertised.'}{selectedProviderFormModel.supportedReasoningEfforts?.length ? ` Reasoning: ${selectedProviderFormModel.supportedReasoningEfforts.join(', ')}.` : ''}</small>}{visibleProviderFormErrors.model && <small className="field-error" id="provider-model-error">{visibleProviderFormErrors.model}</small>}</label>}
        {providerPurposeModelFields(providerFormPlugin, providerForm.configuration).map((field) => <ProviderPurposeModelField field={field} key={field.key} settings={settings} />)}
        <label>Timeout (seconds)<input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.requestTimeoutSeconds ? 'provider-timeout-help provider-timeout-error' : 'provider-timeout-help'} aria-invalid={Boolean(visibleProviderFormErrors.requestTimeoutSeconds)} id="provider-timeout" min="1" max={MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS} required type="number" value={providerForm.requestTimeoutSeconds} onChange={(event) => setProviderForm({ ...providerForm, requestTimeoutSeconds: event.target.value })} /><small id="provider-timeout-help">{timeoutReading(providerForm.requestTimeoutSeconds)}How long the server may send nothing, not how long a reply may take: any sign of life starts the time again. Requests without a stream (summaries, embeddings, speech, images, audio) must finish within it, queueing included. At most {MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS.toLocaleString()} (24 hours).</small>{visibleProviderFormErrors.requestTimeoutSeconds && <small className="field-error" id="provider-timeout-error">{visibleProviderFormErrors.requestTimeoutSeconds}</small>}</label>
      </div>
      {advanced.length > 0 && <ProviderAdvancedFields fields={advanced} key={`${providerFormMode}:${settings.editingProvider?.id ?? ''}:${providerForm.type}`} settings={settings} />}
      <label className="provider-checkbox"><input disabled={providerMutation !== null} checked={providerForm.enabled} onChange={(event) => setProviderForm({ ...providerForm, enabled: event.target.checked })} type="checkbox" /> Enabled</label>
      {embeddingRebuild && <p className="provider-network-warning" role="status">{embeddingRebuild}</p>}
      <div className="form-actions"><button disabled={providerMutation !== null} type="submit">{settings.providerFormSaving ? 'Saving…' : 'Save provider'}</button><button className="secondary-button" onClick={closeProviderForm} type="button">Cancel</button></div>
    </form>
  </>
}

type ProviderFormField = ReturnType<typeof providerFormFieldGroups>['primary'][number]

/** One descriptor-driven configuration field: its control, help text and error. */
function ProviderConfigurationField({ settings, field }: { settings: SettingsController; field: ProviderFormField }) {
  const { providerForm, providerMutation, setProviderDiscoveryConnectionStatus, setProviderForm, setProviderModelCatalog,
    visibleProviderFormErrors } = settings
  const id = `provider-configuration-${field.key}`
  const error = visibleProviderFormErrors.configuration?.[field.key]
  const described = [field.helpText ? `${id}-help` : null, error ? `${id}-error` : null].filter(Boolean).join(' ') || undefined
  const value = providerForm.configuration[field.key]
  const set = (next: string | boolean | string[]) => setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: next } })
  // A connection setting makes a discovered catalog stale; the Use for choice does not.
  const setConnection = (next: string | boolean) => { set(next); setProviderModelCatalog(null); setProviderDiscoveryConnectionStatus(null) }
  const notes = <>
    {field.helpText && <small id={`${id}-help`}>{field.helpText}</small>}
    {error && <small className="field-error" id={`${id}-error`}>{error}</small>}
  </>
  if (field.kind === 'choices') {
    const options = field.options ?? []
    const chosen = Array.isArray(value) ? value : []
    return <fieldset aria-describedby={described} className="provider-use-for" disabled={providerMutation !== null} id={id} tabIndex={-1}>
      <legend>{field.label}</legend>
      <div>{options.map((option) => <label className="provider-checkbox" key={option.value}>
        <input aria-invalid={Boolean(error)} checked={chosen.includes(option.value)} type="checkbox" onChange={(event) =>
          set(options.map((item) => item.value).filter((item) => item === option.value ? event.target.checked : chosen.includes(item)))} /> {option.label}</label>)}</div>
      {notes}
    </fieldset>
  }
  if (field.kind === 'boolean') return <div className="provider-boolean-field">
    <label className="provider-checkbox"><input disabled={providerMutation !== null} aria-describedby={described} aria-label={field.label}
      checked={value === true} id={id} onChange={(event) => setConnection(event.target.checked)} type="checkbox" /> {field.label}</label>{notes}</div>
  return <label className={field.projectionName === 'baseUrl' ? 'provider-wide-field' : undefined}>{field.label}<input disabled={providerMutation !== null}
    aria-describedby={described} aria-invalid={Boolean(error)} aria-label={field.label} id={id} inputMode={field.kind === 'httpUrl' ? 'url' : undefined}
    max={field.kind === 'integer' ? field.maximum ?? undefined : undefined} maxLength={field.kind === 'integer' ? undefined : field.maximumLength ?? undefined}
    min={field.kind === 'integer' ? field.minimum ?? undefined : undefined} required={field.required} type={field.kind === 'integer' ? 'number' : 'text'}
    value={typeof value === 'string' ? value : ''} onChange={(event) => setConnection(event.target.value)} />{notes}</label>
}

/** The model of one purpose, when it is not the main model: typed, or chosen from the catalog Discover models read. */
function ProviderPurposeModelField({ settings, field }: { settings: SettingsController; field: ProviderFormField }) {
  const { providerForm, providerModelCatalog, providerMutation, setProviderForm, visibleProviderFormErrors } = settings
  const id = `provider-configuration-${field.key}`
  const error = visibleProviderFormErrors.configuration?.[field.key]
  const stored = providerForm.configuration[field.key]
  const value = typeof stored === 'string' ? stored : ''
  const models = providerModelCatalog?.availability === 'available' ? providerModelCatalog.models : []
  const control = {
    'aria-describedby': error ? `${id}-help ${id}-error` : `${id}-help`, 'aria-invalid': Boolean(error), 'aria-label': field.label,
    disabled: providerMutation !== null, id, value,
    onChange: (event: { target: { value: string } }) =>
      setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.value } }),
  }
  return <label>{field.label}{models.length > 0
    ? <select {...control}>
      <option value="">Same as Model</option>
      {value && !models.some((model) => model.id === value) && <option value={value}>{value}</option>}
      {models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}
    </select>
    : <input {...control} maxLength={field.maximumLength ?? undefined} placeholder="Same as Model" />}
    <small id={`${id}-help`}>{field.helpText}</small>
    {error && <small className="field-error" id={`${id}-error`}>{error}</small>}</label>
}

/** The optional fields of a type, collapsed until one is set: most providers need none of them. An invalid one opens them. */
function ProviderAdvancedFields({ settings, fields }: { settings: SettingsController; fields: ProviderFormField[] }) {
  const { providerForm, visibleProviderFormErrors } = settings
  const isSet = (field: ProviderFormField) => {
    const value = providerForm.configuration[field.key]
    return value === true || typeof value === 'string' && value.trim().length > 0
  }
  const [open, setOpen] = useState(() => fields.some(isSet))
  const invalid = fields.some((field) => visibleProviderFormErrors.configuration?.[field.key])
  const setCount = fields.filter(isSet).length
  return <details className="provider-advanced" open={open || invalid} onToggle={(event) => setOpen(event.currentTarget.open)}>
    <summary>Advanced settings<small>{setCount === 0 ? `${fields.length} optional, none set` : `${setCount} of ${fields.length} set`}</small></summary>
    <div className="provider-form-grid">{fields.map((field) => <ProviderConfigurationField field={field} key={field.key} settings={settings} />)}</div>
  </details>
}

const credentialKindLabels: Record<ProviderCredentialKind, string> = {
  none: 'None', basic: 'Basic (username and password)', bearer: 'Bearer token', headers: 'Headers',
}

/** Authentication of an HTTP provider: a write-only credential, shown as configured (with the basic username) but never
 * with its values; kept, replaced or removed on save. */
function ProviderCredentialFieldset({ settings }: { settings: SettingsController }) {
  const { editingProvider, providerForm, providerMutation, providerPlugins, setProviderDiscoveryConnectionStatus, setProviderForm,
    setProviderModelCatalog, visibleProviderFormErrors } = settings
  const draft = providerForm.credential
  const stored = editingProvider?.credential?.configured ? editingProvider.credential : null
  const storedForKind = stored !== null && stored.kind === draft.kind
  const originChanged = stored !== null && providerCredentialOriginChanged(providerForm, editingProvider, providerPlugins)
  const action = providerCredentialAction(providerForm, editingProvider, providerPlugins)
  const error = visibleProviderFormErrors.credential
  const invalid = error ? true : undefined
  const described = (help?: string) => [error ? 'provider-credential-error' : null, help ?? null].filter(Boolean).join(' ') || undefined
  // A credential change makes a discovered catalog stale, like a configuration change.
  const set = (change: Partial<ProviderCredentialDraft>) => {
    setProviderForm({ ...providerForm, credential: { ...draft, ...change } })
    setProviderModelCatalog(null)
    setProviderDiscoveryConnectionStatus(null)
  }
  const storedSummary = stored && (stored.kind === 'basic' ? (stored.username === null
    ? 'Configured: basic credentials that cannot be read with the current credential key; replace them.'
    : `Configured: basic credentials for the username “${stored.username}”.`)
    : stored.kind === 'bearer' ? 'Configured: a bearer token.' : 'Configured: custom headers.')
  return (
    <fieldset className="provider-wide-field provider-credential" disabled={providerMutation !== null}>
      <legend>Authentication</legend>
      <label htmlFor="provider-credential-kind">Method<select aria-describedby="provider-credential-kind-help" id="provider-credential-kind" value={draft.kind}
        onChange={(event) => set({ kind: event.target.value as ProviderCredentialKind })}>
        {(Object.keys(credentialKindLabels) as ProviderCredentialKind[]).map((kind) => <option key={kind} value={kind}>{credentialKindLabels[kind]}</option>)}
      </select><small id="provider-credential-kind-help">{draft.kind === 'none'
        ? `Requests carry no credential.${stored ? ' Saving removes the stored credential.' : ''}`
        : 'Sent with every request to this provider. Stored encrypted; never shown again, logged or given to the model.'}
        {stored && !storedForKind && draft.kind !== 'none' ? ' The stored credential of the previous method is replaced.' : ''}</small></label>
      {storedForKind && <StoredCredentialActions id="provider-auth" value={action} onChange={(value) => set({ action: value })}
        choices={originChanged ? ['replace', 'remove'] : undefined}
        summary={<>{storedSummary} Values are write-only and never shown.</>}>
        {originChanged && <small>The base URL now points to another server, so the stored credential is not sent there: replace or remove it.</small>}
        {action === 'remove' && <small>Requests then carry no credential.</small>}
      </StoredCredentialActions>}
      {action === 'replace' && draft.kind === 'basic' && <>
        <label htmlFor="provider-credential">{storedForKind ? 'New username' : 'Username'}<input aria-describedby={described()} aria-invalid={invalid}
          autoCapitalize="none" autoComplete="off" id="provider-credential" maxLength={MAX_PROVIDER_USERNAME} spellCheck={false} value={draft.username}
          onChange={(event) => set({ username: event.target.value })} /></label>
        <label htmlFor="provider-credential-password">{storedForKind ? 'New password' : 'Password'}<input aria-describedby={described()} aria-invalid={invalid}
          autoCapitalize="none" autoComplete="new-password" id="provider-credential-password" maxLength={MAX_PROVIDER_PASSWORD} spellCheck={false} type="password"
          value={draft.password} onChange={(event) => set({ password: event.target.value })} /></label>
      </>}
      {action === 'replace' && draft.kind === 'bearer' && <label htmlFor="provider-credential">{storedForKind ? 'New bearer token' : 'Bearer token'}<input
        aria-describedby={described('provider-credential-token-help')} aria-invalid={invalid} autoCapitalize="none" autoComplete="new-password" id="provider-credential"
        maxLength={MAX_CREDENTIAL_TOKEN} spellCheck={false} type="password" value={draft.token} onChange={(event) => set({ token: event.target.value })} />
        <small id="provider-credential-token-help">Sent as <code>Authorization: Bearer …</code>.</small></label>}
      {action === 'replace' && draft.kind === 'headers' && <fieldset aria-describedby={described()} className="mcp-headers">
        <legend>{storedForKind ? 'New headers (replace all stored headers)' : 'Headers'}</legend>
        <CredentialHeaderRows firstNameId="provider-credential" headers={draft.headers} id="provider-auth" invalid={Boolean(error)}
          onChange={(headers) => set({ headers })} />
      </fieldset>}
      {error && <small className="field-error" id="provider-credential-error">{error}</small>}
    </fieldset>
  )
}

// Both entry points assign the saved record, never the current editor draft.
// A refreshed catalog invalidates an open review even if the id was reused.
function useFeedbackAssignment(settings: SettingsController) {
  const [review, setReview] = useState<ProviderRecord | null>(null)
  const blocked = settings.providerMutation !== null || settings.providersLoading || settings.providersReadFailed
  const current = review && !blocked && settings.providers.includes(review)
  if (review && !current) setReview(null)
  function assign({ id, name, type, model, baseUrl, leavesNetwork }: ProviderRecord) {
    void settings.mutateProvider(defaultProviderPath('feedback-curation', id), 'PUT', `default-feedback-curation:${id}`,
      `Feedback curation: ${name}.`, { name, type, model, baseUrl, leavesNetwork })
  }
  function choose(provider: ProviderRecord) {
    if (blocked || !provider.enabled || !settings.providers.includes(provider)) return
    if (provider.leavesNetwork) setReview(provider)
    else assign(provider)
  }
  const cancel = () => setReview(null)
  const dialog = current && review && <Dialog size="small" title="Send feedback outside your network?" onClose={cancel}
    description="This provider will receive the text and screenshots of every feedback submission from every account."
    footer={<>
      <button data-autofocus type="button" onClick={cancel}>Cancel</button>
      <button type="button" className="primary-button" onClick={() => { cancel(); assign(review) }}>Confirm provider</button>
    </>}>
    <p>Saved provider <strong>{review.name}</strong> · {review.model}</p>
    <p>{review.baseUrl ?? 'Hosted service'}</p>
  </Dialog>
  return { blocked, choose, dialog }
}

function ProviderDetailCard({ settings, provider }: { settings: SettingsController; provider: ProviderRecord }) {
  const { cancelProviderRemoval, mutateProvider, providerMutation, providerPlugins, providerRemovalReview, refreshRegistryProviderStatus,
    registryProviderStatus, registryStatusLoading, removeReviewedProvider, reviewProviderRemoval } = settings
  const feedback = useFeedbackAssignment(settings)
  // A review belongs to the provider it was read for.
  const review = providerRemovalReview?.providerId === provider.id ? providerRemovalReview : null
  const blocker = review ? providerDeletionBlocker(review) : null
  const plugin = providerPlugins.find((item) => item.type === provider.type)
  const hasHealth = providerSupports(plugin, 'health')
  const supports = (purpose: Parameters<typeof providerSupportsPurpose>[1]) => providerSupportsPurpose(plugin, purpose, provider.useFor)
  const supportsChat = supports('chat')
  const supportsSkillLearning = supports('skillLearning')
  const supportsCompaction = supports('compaction')
  const supportsMemoryCurator = supports('memoryCurator')
  const supportsEmbeddings = supports('embedding')
  const supportsSpeechToText = supports('speechToText')
  const supportsTextToSpeech = supports('textToSpeech')
  const supportsImageGeneration = supports('imageGeneration')
  const supportsMusicGeneration = supports('musicGeneration')
  const supportsSoundEffectGeneration = supports('soundEffectGeneration')
  const supportsReranking = supports('reranking')
  const supportsFeedbackCuration = supports('feedbackCuration')
  const roleBadges = providerDefaultRoleBadges(provider)
  const outage = settings.providerOutages.find((item) => item.providerId === provider.id) ?? null
  const liveStatus = registryProviderStatus ? registryProviderStatusText(registryProviderStatus, providerServesConversations(provider.useFor)) : null
  const embeddingChange = providerEmbeddingChange(provider)
  return (
  <article className={`${workspaceClasses.surface} provider-detail-card`} key={provider.id}>
    <WorkspaceSurfaceHeader
      actions={<span className={`status-chip ${provider.enabled && !outage ? 'reachable' : 'unavailable'}`}>{!provider.enabled ? 'disabled' : outage ? 'not responding' : 'enabled'}</span>}
      description="Check current reachability and assign this provider to supported workloads."
      title="Health and roles" titleId="provider-health-title"
    />
    {roleBadges.length > 0 && <div className="provider-badges provider-detail-badges">
      {roleBadges.map((badge) => <span key={badge}>{badge}</span>)}
    </div>}
    {outage && <p className="provider-network-warning" role="status">
      <strong>Not responding since {formatDateTime(outage.since)}.</strong> {outage.failure ? `${outage.failure}. ` : ''}Work that needs
      this provider is paused and resumes by itself when it answers{outage.pausedConversationIds.length > 0
        ? `; ${outage.pausedConversationIds.length} of your conversations ${outage.pausedConversationIds.length === 1 ? 'is' : 'are'} waiting` : ''}. Harness
      tries again at {formatTime(outage.nextAttemptAt)}; Refresh status checks now.
    </p>}
    <div className="provider-live-status" aria-live="polite">
      <strong>Live status</strong>
      {!hasHealth && <span>This provider type has no health check; a failed request is the first sign of a problem.</span>}
      {hasHealth && registryStatusLoading && <span>Checking…</span>}
      {hasHealth && !registryStatusLoading && liveStatus && <span>{liveStatus.summary}</span>}
      {hasHealth && !registryStatusLoading && !liveStatus && <span>Could not be checked. Use Refresh status to try again.</span>}
      {hasHealth && !registryStatusLoading && liveStatus?.detail && <span className="provider-live-status-detail">{liveStatus.detail}</span>}
      {!registryStatusLoading && providerPurposeNotes(provider, registryProviderStatus).map((note) =>
        <span className={`provider-live-status-detail${note.problem ? ' provider-purpose-problem' : ''}`} key={note.purpose}>
          {note.problem ? <><strong>{note.text}.</strong> {note.detail}</> : note.text}</span>)}
    </div>
    {embeddingChange && <p className="provider-network-warning" role="note">
      <strong>Since {formatDateTime(provider.embeddingSpaceChangedAt!)}.</strong> {embeddingChange}
    </p>}
    <div className="provider-detail-actions">
      {hasHealth && <button aria-label={`Refresh status for ${provider.name}`} disabled={providerMutation !== null} onClick={() => void refreshRegistryProviderStatus(provider.id)} type="button">Refresh status</button>}
      {supportsChat && <button disabled={!provider.enabled || provider.isDefaultChat || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('chat', provider.id), 'PUT', `default-chat:${provider.id}`, 'Default chat provider saved.')} type="button">Set chat default</button>}
      {supportsSkillLearning && (provider.isDefaultSkillLearning
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('skill-learning'), 'DELETE', 'clear-skill-learning', 'Skill-learning provider cleared.')} type="button">Clear skill learning</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('skill-learning', provider.id), 'PUT', `default-skill-learning:${provider.id}`, 'Skill-learning provider saved.')} type="button">Set skill learning</button>)}
      {supportsCompaction && (provider.isDefaultCompaction
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('compaction'), 'DELETE', 'clear-compaction', 'Compaction now follows the chat default.')} type="button">Use chat fallback</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('compaction', provider.id), 'PUT', `default-compaction:${provider.id}`, 'Explicit compaction provider saved.')} type="button">Set compaction default</button>)}
      {supportsMemoryCurator && (provider.isDefaultMemoryCurator
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('memory-curator'), 'DELETE', 'clear-memory-curator', 'Memory curation now follows its fallback chain.')} type="button">Use curator fallback</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('memory-curator', provider.id), 'PUT', `default-memory-curator:${provider.id}`, 'Explicit memory curator provider saved.')} type="button">Set memory curator default</button>)}
      {supportsEmbeddings && <button disabled={!provider.enabled || provider.isDefaultEmbedding || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('embedding', provider.id), 'PUT', `default-embedding:${provider.id}`, 'Default embedding provider saved.')} type="button">Set embedding default</button>}
      {supportsSpeechToText && (provider.isDefaultSpeechToText
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('speech-to-text'), 'DELETE', 'clear-speech-to-text', 'Speech-to-text default cleared.')} type="button">Clear STT default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('speech-to-text', provider.id), 'PUT', `default-speech-to-text:${provider.id}`, 'Default speech-to-text provider saved.')} type="button">Set STT default</button>)}
      {supportsTextToSpeech && (provider.isDefaultTextToSpeech
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('text-to-speech'), 'DELETE', 'clear-text-to-speech', 'Text-to-speech default cleared.')} type="button">Clear TTS default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('text-to-speech', provider.id), 'PUT', `default-text-to-speech:${provider.id}`, 'Default text-to-speech provider saved.')} type="button">Set TTS default</button>)}
      {supportsImageGeneration && (provider.isDefaultImageGeneration
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('image-generation'), 'DELETE', 'clear-image-generation', 'Image-generation default cleared.')} type="button">Clear image default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('image-generation', provider.id), 'PUT', `default-image-generation:${provider.id}`, 'Default image-generation provider saved.')} type="button">Set image default</button>)}
      {supportsMusicGeneration && (provider.isDefaultMusicGeneration
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('music-generation'), 'DELETE', 'clear-music-generation', 'Music default cleared.')} type="button">Clear music default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('music-generation', provider.id), 'PUT', `default-music-generation:${provider.id}`, 'Default music provider saved.')} type="button">Set music default</button>)}
      {supportsSoundEffectGeneration && (provider.isDefaultSoundEffectGeneration
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('sound-effect-generation'), 'DELETE', 'clear-sound-effect-generation', 'Sound-effect default cleared; sound effects use the music default when it can make them.')} type="button">Clear sound-effect default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('sound-effect-generation', provider.id), 'PUT', `default-sound-effect-generation:${provider.id}`, 'Default sound-effect provider saved.')} type="button">Set sound-effect default</button>)}
      {supportsReranking && (provider.isDefaultReranking
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('reranking'), 'DELETE', 'clear-reranking', 'Reranking default cleared.')} type="button">Clear reranking default</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('reranking', provider.id), 'PUT', `default-reranking:${provider.id}`, 'Default reranking provider saved.')} type="button">Set reranking default</button>)}
      {supportsFeedbackCuration && (provider.isDefaultFeedbackCuration
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('feedback-curation'), 'DELETE', 'clear-feedback-curation', 'Feedback curation provider cleared; curation stops until another is chosen.')} type="button">Clear feedback curation</button>
        : <button disabled={!provider.enabled || feedback.blocked} aria-describedby={provider.leavesNetwork ? 'feedback-network-warning' : undefined}
          onClick={() => feedback.choose(provider)} type="button">Set feedback curation</button>)}
    </div>
    {feedback.dialog}
    {supportsFeedbackCuration && provider.leavesNetwork && <p id="feedback-network-warning" className="provider-network-warning" role="note">
      <strong>Outside your network.</strong> {provider.isDefaultFeedbackCuration ? 'As the Feedback curation provider, it receives' : 'As the Feedback curation provider, it would receive'} the
      text and screenshots of every feedback submission, so they leave this deployment.
    </p>}
    <section aria-label={`Remove ${provider.name}`} className="provider-danger-zone" id="provider-removal-title" data-confirm-scope>
      <div>
        <div><strong>Remove provider</strong><p>{supportsChat
          ? 'Its conversations move to the chat default; history is kept.'
          : 'A default role it holds must move to another provider first; history is kept.'}</p></div>
        <ConfirmButton key={provider.id} className="danger-button" confirmLabel="Confirm removal" disabled={providerMutation !== null}
          message={`${review && !blocker ? `${providerDeletionConsequences(review).join(' ')} ` : ''}This cannot be undone.`}
          onCancel={cancelProviderRemoval} onConfirm={() => void removeReviewedProvider()} prepare={() => reviewProviderRemoval(provider)}>
          {providerMutation === `review-removal:${provider.id}` ? 'Checking…' : providerMutation === `delete:${provider.id}` ? 'Removing…' : `Remove ${provider.name}`}
        </ConfirmButton>
      </div>
      {review && <div aria-label={`Removal review for ${provider.name}`} className="provider-removal-review" ref={showWhenItAppears} role="group">
        {blocker
          ? <p className="error" role="alert">{blocker}</p>
          : <div>{providerDeletionConsequences(review).map((paragraph) => <p key={paragraph}>{paragraph}</p>)}</div>}
      </div>}
    </section>
  </article>
  )
}

/**
 * Every instance default role with the provider that holds it, changed in place: the one view of "which provider does
 * what". A provider's own page keeps its Set and Clear buttons for the same routes.
 */
function ProviderRolesCard({ settings }: { settings: SettingsController }) {
  const { mutateProvider, openProviderForm, providerMutation, providerPlugins, providers, providersLoading, providersReadFailed, unavailableDefaultRoles } = settings
  const feedback = useFeedbackAssignment(settings)
  const plugin = (provider: ProviderRecord) => providerPlugins.find((item) => item.type === provider.type)
  return (
    <section aria-labelledby="provider-roles-title" className={`${workspaceClasses.surface} provider-roles`}>
      <WorkspaceSurfaceHeader actions={providers.length > 0 && <button className="settings-mobile-add primary-button" type="button"
        onClick={() => openProviderForm()}><Icon name="plus" />Add provider</button>}
        description="Changes save immediately. External feedback sharing asks for confirmation." title="Default providers" titleId="provider-roles-title" />
      {providersLoading && providers.length === 0 && <p className="muted" role="status">Loading providers…</p>}
      {!providersLoading && providersReadFailed && <div className="settings-actions">
        <p className="muted">{providers.length === 0 ? 'The provider list could not be read, so the roles cannot be shown.' : 'The provider list may be out of date.'}</p>
        <button type="button" disabled={providerMutation !== null} onClick={keepFocusInSection(() => settings.loadProviders())}>Retry provider list</button>
      </div>}
      {!providersLoading && providers.length === 0 && !providersReadFailed && <div className="provider-roles-empty">
        <p>No shared providers yet. Add a model server to make it available to accounts on this Harness.</p>
        <button className="primary-button" onClick={() => openProviderForm()} type="button"><Icon name="plus" />Add provider</button>
      </div>}
      {feedback.dialog}
      {providers.length > 0 && <ul className="provider-roles-list">
        {providerDefaultRoles.map((definition) => {
          const current = providers.find((provider) => provider[definition.flag]) ?? null
          const eligible = providers.filter(provider => providerEligibleForRole(provider, plugin(provider), definition))
          const invalid = current && !eligible.includes(current)
          const empty = defaultRoleEmptyState(definition, unavailableDefaultRoles)
          const blocked = !current && empty.blocked
          const id = `provider-role-${definition.role}`
          const outside = definition.role === 'feedback-curation' && eligible.some(provider => provider.leavesNetwork)
          const note = invalid ? `${current.name} is ${current.enabled ? 'ineligible' : 'disabled'}. Choose another provider.`
            : !current ? empty.note + (eligible.length ? '' : ' No enabled provider can do this yet.')
              : null
          const locked = providerMutation !== null || providersLoading || providersReadFailed
          const clear = () => void mutateProvider(defaultProviderPath(definition.role), 'DELETE', `clear-${definition.role}`, empty.cleared)
          return <li key={definition.role}>
            <label htmlFor={id}>{definition.label}</label>
            <select aria-describedby={note || outside ? `${id}-note` : undefined}
              disabled={locked || !eligible.length && !(current && definition.clearable)} id={id} value={current?.id ?? ''}
              onChange={event => {
                const value = event.target.value
                if (!value && current && definition.clearable) return clear()
                const chosen = eligible.find(provider => provider.id === value)
                if (!chosen || chosen === current) return
                if (definition.role === 'feedback-curation') feedback.choose(chosen)
                else void mutateProvider(defaultProviderPath(definition.role, chosen.id), 'PUT', `default-${definition.role}:${chosen.id}`, `${definition.label}: ${chosen.name}.`)
              }}>
              {(!current || definition.clearable) && <option value="" disabled={blocked || !definition.clearable}>
                {blocked || definition.clearable ? empty.label : eligible.length ? 'Choose a provider' : 'No eligible provider'}
              </option>}
              {invalid && <option disabled value={current.id}>{current.name} ({current.enabled ? 'ineligible' : 'disabled'})</option>}
              {eligible.map(provider => <option key={provider.id} value={provider.id}>{provider.name} · {fixedProviderModels[provider.type]?.summary ?? providerModelFor(provider, plugin(provider), definition.purpose)}{definition.role === 'feedback-curation' && provider.leavesNetwork ? ' (outside your network)' : ''}</option>)}
            </select>
            {(note || outside) && <small className={outside || invalid || !current && empty.warning ? 'provider-role-warning' : undefined} id={`${id}-note`}>
              {note}
              {outside && (current?.leavesNetwork
                ? ' Feedback text and screenshots are sent outside your network.'
                : ' External providers receive feedback text and screenshots outside your network.')}
            </small>}
            {blocked && definition.clearable && definition.fallbackLabel &&
              <button type="button" className="secondary-button" disabled={locked} onClick={clear}>{definition.fallbackLabel}</button>}
          </li>
        })}
      </ul>}
    </section>
  )
}

function ManagedHttpsForm({ settings }: { settings: SettingsController }) {
  const { configureHttps, disableHttps, discardHttpsDraft, httpsDirty, httpsAutomation, httpsCompanionHostname, httpsError, httpsHostname, httpsLoading, httpsNotice,
    httpsSaving, invalidateHttpsRead, loadHttpsAutomation, setHttpsCompanionHostname, setHttpsHostname, setHttpsNotice } = settings
  const companion = httpsAutomation?.companion ?? null
  const clearingCompanion = Boolean(companion?.hostname) && httpsCompanionHostname.trim().length === 0
  return (
    <form aria-busy={httpsLoading} aria-labelledby="managed-https-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} https-settings`} onSubmit={configureHttps}>
        <WorkspaceSurfaceHeader description="Private CA · automatic leaf renewal" meta="Browser trust" title="Managed HTTPS" titleId="managed-https-title" />
        {httpsLoading && !httpsAutomation && <p className="muted" role="status">Loading HTTPS status…</p>}
        {httpsError && <p className="error" role="alert">{httpsError}</p>}
        {httpsNotice && <p className="workspace-success" role="status">{httpsNotice}</p>}
        {!httpsLoading && httpsError && !httpsAutomation && <button onClick={keepFocusInSection(loadHttpsAutomation)} type="button">Retry HTTPS status</button>}
        {httpsAutomation && !httpsAutomation.supported && !httpsAutomation.configured
          ? <>
            <p className="muted">{httpsAutomation.message ?? 'Managed HTTPS is unavailable in this deployment.'}</p>
            <button type="button" disabled={httpsLoading || httpsSaving} onClick={keepFocusInSection(loadHttpsAutomation)}>{httpsLoading ? 'Refreshing…' : 'Refresh status'}</button>
          </>
          : httpsAutomation && <>
          <div className="https-status-line">
            <strong>{httpsAutomation.state === 'ready' ? 'HTTPS ready' : httpsAutomation.state === 'provisioning' ? 'Certificate provisioning' : httpsAutomation.supported ? 'HTTPS disabled' : 'Unavailable in this deployment'}</strong>
            <span className={`status-chip ${httpsAutomation.state === 'ready' ? 'reachable' : httpsAutomation.state === 'provisioning' ? 'checking' : 'unavailable'}`}>{httpsAutomation.state}</span>
          </div>
          <p>Set one DNS hostname to create an 825-day server certificate. cert-manager renews it with a new leaf key when 95 days remain; the stable Harness private CA keeps that renewal transparent to trusted clients.</p>
          {httpsAutomation.externalAddress && <p className="muted">Point the hostname’s DNS record to <strong>{httpsAutomation.externalAddress}</strong>.</p>}
          <label htmlFor="settings-https-hostname">Hostname</label>
          <input autoCapitalize="none" autoComplete="off" disabled={!httpsAutomation.supported || httpsSaving} id="settings-https-hostname" maxLength={253} placeholder="harness.example.internal" spellCheck={false} type="text" value={httpsHostname} onChange={(event) => { invalidateHttpsRead(); setHttpsHostname(event.target.value); setHttpsNotice(null) }} />
          <label htmlFor="settings-https-companion-hostname">Companion hostname</label>
          <input aria-describedby="settings-https-companion-help" autoCapitalize="none" autoComplete="off" disabled={!httpsAutomation.supported || httpsSaving} id="settings-https-companion-hostname" maxLength={253} placeholder="harness-companion.example.internal" spellCheck={false} type="text" value={httpsCompanionHostname} onChange={(event) => { invalidateHttpsRead(); setHttpsCompanionHostname(event.target.value); setHttpsNotice(null) }} />
          <p className="muted" id="settings-https-companion-help">The DNS name companions connect to. It must differ from the hostname above{companion?.externalAddress ? <>: point its DNS record to the companion proxy address <strong>{companion.externalAddress}</strong></> : ''}. Changing it moves connected companions after each one has verified the new name; the old name keeps working until then, for at most 30 days.</p>
          {clearingCompanion && <p className="warning-notice" role="alert">Saving with this field empty clears the companion hostname. Devices become unavailable, and registered computers cannot reach Harness until a name is saved again.</p>}
          {httpsAutomation.configured && <dl className="https-certificate-details">
            <div><dt>HTTPS address</dt><dd>{httpsAutomation.httpsUrl}</dd></div>
            <div><dt>Certificate expires</dt><dd>{httpsAutomation.notAfter ? formatDateTime(httpsAutomation.notAfter) : 'Issuing…'}</dd></div>
            <div><dt>Automatic renewal</dt><dd>{httpsAutomation.renewAt ? formatDateTime(httpsAutomation.renewAt) : `At ${httpsAutomation.certificateRenewBeforeDays} days remaining`}</dd></div>
            <div><dt>CA trust expires</dt><dd>{httpsAutomation.caNotAfter ? formatDateTime(httpsAutomation.caNotAfter) : 'Issuing…'}</dd></div>
          </dl>}
          <CompanionHttpsStatus companion={companion} trust={httpsAutomation.trust ?? null} />
          {httpsAutomation.message && httpsAutomation.state !== 'ready' && <p className="muted">{httpsAutomation.message}</p>}
          <p className="muted">Browsers must trust the Harness CA before this HTTPS origin—and closed-browser Web Push—will be trusted. Install the downloaded CA as a trusted root; bypassing a browser warning is not equivalent.</p>
          {httpsAutomation.configured && <p className="muted">Disabling managed HTTPS can lock you out. Confirm that you have another working HTTPS address or server access to restore it. Registered devices will lose access.</p>}
          <div className="form-actions">
            <button disabled={!httpsAutomation.supported || httpsSaving || httpsHostname.trim().length === 0} type="submit">{httpsSaving ? 'Saving…' : httpsAutomation.configured ? 'Update hostname' : 'Enable HTTPS'}</button>
            {httpsDirty && <button className="secondary-button" disabled={httpsSaving} onClick={discardHttpsDraft} type="button">Discard hostname changes</button>}
            <button disabled={httpsLoading || httpsSaving} onClick={keepFocusInSection(loadHttpsAutomation)} type="button">{httpsLoading ? 'Refreshing…' : 'Refresh status'}</button>
            {httpsAutomation.caCertificateAvailable && <a className="button-link" download href={sessionResourceUrl('/api/https/ca-certificate')}>Download Harness CA</a>}
            {httpsAutomation.configured && <ConfirmButton className="danger-button" confirmLabel="Confirm disable" disabled={httpsSaving}
              message="Disable the managed HTTPS route? Your browser and registered devices may lose access. You may need server access to restore HTTPS and the companion hostname. The private CA is retained so future certificates remain trusted."
              onConfirm={() => void disableHttps()}>Disable HTTPS</ConfirmButton>}
          </div>
        </>}
    </form>
  )
}

const shownDate = (value: string | null, none: string) => value ? formatDateTime(value) : none

/** Spec 10.2/10.3: the companion endpoint's certificate, and the root's lifecycle with any failure. */
function CompanionHttpsStatus({ companion, trust }: { companion: HttpsCompanionStatus | null; trust: HttpsTrustStatus | null }) {
  if (!companion && !trust) return null
  const transition = transitionRootGeneration(trust)
  return <>
    {companion?.proxyCertificateStale && <p className="warning-notice" role="alert">The companion proxy has not loaded its renewed certificate: devices still report the previous one. Check the harness-companion-proxy Pod’s log.</p>}
    {trust?.phase === 'blocked' && <p className="warning-notice" role="alert">The root replacement is blocked, and the current root stays in use: {trust.failure ?? 'the reason was not reported.'}</p>}
    {trust?.rotatorFailure && <p className="warning-notice" role="alert">The root rotator’s last run failed: {trust.rotatorFailure}</p>}
    {trust?.rootExpiryWarning && <p className="warning-notice" role="alert">The Harness root expires {shownDate(trust.rootNotAfter, 'soon')} and its replacement has not started. The root rotator should have started it.</p>}
    <dl aria-label="Companion and root status" className="https-certificate-details">
      {companion?.hostname && <div><dt>Companion address</dt><dd>{companion.url ?? companion.hostname}{companion.state === 'provisioning' ? ' · certificate provisioning' : ''}{companion.message && companion.state !== 'ready' ? ` · ${companion.message}` : ''}</dd></div>}
      {companion?.previousHostname && <div><dt>Devices moving from</dt><dd>{companion.previousHostname}</dd></div>}
      {companion?.hostname && <div><dt>Companion certificate expires</dt><dd>{shownDate(companion.notAfter, 'Issuing…')}</dd></div>}
      {companion && <div><dt>Device CA</dt><dd>{companion.deviceCaReady ? `Ready · expires ${shownDate(companion.deviceCaNotAfter, 'unknown')}` : 'Not ready yet'}</dd></div>}
      {trust && <div><dt>Root</dt><dd>Generation {trust.generation} · {trustPhaseLabels[trust.phase]} · expires {shownDate(trust.rootNotAfter, 'unknown')}</dd></div>}
      {trust && transition !== null && <div><dt>Replacement</dt><dd>Generation {transition}{trust.transitionStartedAt ? ` · started ${shownDate(trust.transitionStartedAt, '')}` : ''}{trust.transitionCutoverAt ? ` · cutover ${shownDate(trust.transitionCutoverAt, '')}` : ''}</dd></div>}
      {trust?.rotatorLastRunAt && <div><dt>Root rotator last ran</dt><dd>{shownDate(trust.rotatorLastRunAt, '')}</dd></div>}
    </dl>
    {trust && trust.downloadableGenerations.length > 1 && <div className="form-actions">
      {trust.downloadableGenerations.map((generation) => <a className="button-link" download href={rootCertificatePath(generation)} key={generation}>Download root generation {generation}</a>)}
    </div>}
  </>
}

function RuntimeSettingsForm({ settings }: { settings: SettingsController }) {
  const { providerStatus, runtimeSettings,
    saveRuntimeSettings, setSettingsArchiveSummaryCharacters, setSettingsBackgroundExecSeconds,
    setSettingsCompactionEnableThinking, setSettingsCompactionPromptCaching, setSettingsError,
    setSettingsForegroundExecSeconds, setSettingsInteractiveSessionLimit,
    setSettingsMemoryPromptCaching, setSettingsPercentage, setSettingsRecentSummaryCharacters,
    setSettingsSkillLearningPromptCaching, setSettingsStatus, setSettingsTokens, settingsArchiveError,
    settingsArchiveSummaryCharacters, settingsBackgroundError, settingsBackgroundExecSeconds,
    settingsCompactionEnableThinking, settingsCompactionPromptCaching, settingsError, settingsForegroundError,
    settingsForegroundExecSeconds, settingsInteractiveError, settingsInteractiveSessionLimit, settingsLoading, settingsMemoryPromptCaching,
    settingsPercentage, settingsRecentError, settingsRecentSummaryCharacters, settingsSaving,
    settingsSkillLearningPromptCaching, settingsStatus, settingsTokenError, settingsTokens,
    updateSettingsPercentage, markRuntimeSettingsDraftChanged, settingsDirty, discardRuntimeSettingsDraft,
    settingsDeviceCaptureRetentionDays, setSettingsDeviceCaptureRetentionDays, settingsDeviceCaptureError,
    settingsTaskLedgerEnabled, setSettingsTaskLedgerEnabled, settingsTaskLedgerContinuations, setSettingsTaskLedgerContinuations,
    settingsTaskLedgerError, settingsGoalFollowUps, setSettingsGoalFollowUps, settingsGoalError } = settings
  return (
    <form aria-busy={settingsLoading} aria-labelledby="runtime-settings-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} settings-form${runtimeSettings ? ' settings-columns' : ''}`} noValidate onSubmit={saveRuntimeSettings}>
      <WorkspaceSurfaceHeader description="For every account. Saved values apply to new model calls, summaries, commands and terminals." meta="Instance-wide" title="Runtime settings" titleId="runtime-settings-title" />
    {settingsLoading && !runtimeSettings && <p className="muted" role="status">Loading settings…</p>}
    {settingsError && <p className="error" role="alert">{settingsError}</p>}
    {settingsError && !settingsLoading && !runtimeSettings && <button type="button" onClick={keepFocusInSection(() => settings.loadRuntimeSettings())}>Retry runtime settings</button>}
    {runtimeSettings && <>
      <SettingsShortcuts targets={{
        'runtime-summary': 'Summaries', 'runtime-command': 'Commands and terminals',
        ...(runtimeSettings.deviceCaptureRetentionDays !== undefined && { 'runtime-devices': 'Device captures' }),
        'runtime-task-ledger': 'Task ledger', 'runtime-goals': 'Goals', 'runtime-cache': 'Prompt cache', 'runtime-actions': 'Save or discard',
        'runtime-skills': 'Dynamic skills', 'subagent-settings-title': 'Subagent limits',
      }} />
      <div onChangeCapture={markRuntimeSettingsDraftChanged} style={{ display: 'contents' }}>
      <fieldset className="settings-timeouts">
        <legend>Context headroom</legend>
        <small>Kept free in the context window for each new assistant response. Enter it as a share of the chat default’s window or as tokens; the two follow each other.</small>
        <label htmlFor="settings-reserve-percentage">Headroom percentage</label>
        <div className="settings-input-suffix"><input disabled={!providerStatus?.contextMaximum} id="settings-reserve-percentage" min="0.01" max="99.99" step="0.01" type="number" value={settingsPercentage} onChange={(event) => updateSettingsPercentage(event.target.value)} /><span>%</span></div>
        {!providerStatus?.contextMaximum && <small>The percentage needs the chat default’s live context window, which is not known right now. Enter tokens instead.</small>}
        <label htmlFor="settings-reserve-tokens">Exact token headroom</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsTokenError ? 'settings-reserve-tokens-error' : undefined} aria-invalid={Boolean(settingsTokenError)} id="settings-reserve-tokens" min="1" max="131072" step="1" type="number" value={settingsTokens} onChange={(event) => { setSettingsTokens(event.target.value); setSettingsError(null); setSettingsStatus(null); const percentage = reservePercentage(Number(event.target.value), providerStatus?.contextMaximum ?? null); setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, '')) }} /><span>tokens</span></div>
        {settingsTokenError && <small className="field-error" id="settings-reserve-tokens-error">{settingsTokenError}</small>}
        <p className="settings-conversion"><strong>{Number(settingsTokens || 0).toLocaleString()} tokens</strong>{providerStatus?.contextMaximum ? ` of ${providerStatus.contextMaximum.toLocaleString()} (${reservePercentage(Number(settingsTokens), providerStatus.contextMaximum)?.toFixed(2) ?? '–'}%)` : ' · live percentage unavailable'}. Default: 4,096 tokens.</p>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend id="runtime-summary">Conversation summary slots</legend>
        <label><input checked={settingsCompactionEnableThinking} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionEnableThinking(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Request thinking for summarization and compaction</label>
        <small>Used when the selected provider supports thinking; it can increase latency and consume response capacity.</small>
        <label htmlFor="settings-archive-summary-characters">Archive summary target</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsArchiveError ? 'settings-archive-summary-characters-error' : undefined} aria-invalid={Boolean(settingsArchiveError)} id="settings-archive-summary-characters" min="512" max="32768" step="1" type="number" value={settingsArchiveSummaryCharacters} onChange={(event) => { setSettingsArchiveSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
        {settingsArchiveError && <small className="field-error" id="settings-archive-summary-characters-error">{settingsArchiveError}</small>}
        <small>Older summaries roll into this bounded slot. Default: 4,096 characters.</small>
        <label htmlFor="settings-recent-summary-characters">Recent summary target</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsRecentError ? 'settings-recent-summary-characters-error' : undefined} aria-invalid={Boolean(settingsRecentError)} id="settings-recent-summary-characters" min="512" max="32768" step="1" type="number" value={settingsRecentSummaryCharacters} onChange={(event) => { setSettingsRecentSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
        {settingsRecentError && <small className="field-error" id="settings-recent-summary-characters-error">{settingsRecentError}</small>}
        <small>Newly compacted verbatim context enters this slot. Default: 8,192 characters. Both targets guide the model: a longer summary is kept while it fits its slot (100,000 characters) and the context still shrinks.</small>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend id="runtime-command">Command and terminal limits</legend>
        <label htmlFor="settings-foreground-exec-seconds">Foreground command limit</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsForegroundError ? 'settings-foreground-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsForegroundError)} id="settings-foreground-exec-seconds" min="1" max="86400" step="1" type="number" value={settingsForegroundExecSeconds} onChange={(event) => { setSettingsForegroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
        {settingsForegroundError && <small className="field-error" id="settings-foreground-exec-seconds-error">{settingsForegroundError}</small>}
        <small>The longest an agent’s command may run while the agent waits for it. Default: 900 seconds (15 minutes).</small>
        <label htmlFor="settings-background-exec-seconds">Background job limit</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsBackgroundError ? 'settings-background-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsBackgroundError)} id="settings-background-exec-seconds" min="1" max="604800" step="1" type="number" value={settingsBackgroundExecSeconds} onChange={(event) => { setSettingsBackgroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
        {settingsBackgroundError && <small className="field-error" id="settings-background-exec-seconds-error">{settingsBackgroundError}</small>}
        <small>The longest a command started as a background job may run, unless the agent asks for no limit. Default: 3,600 seconds (1 hour).</small>
        <label htmlFor="settings-interactive-session-limit">Concurrent interactive terminals</label>
        <input aria-describedby={settingsInteractiveError ? 'settings-interactive-session-limit-error' : undefined} aria-invalid={Boolean(settingsInteractiveError)} id="settings-interactive-session-limit" min="1" max="8" step="1" type="number" value={settingsInteractiveSessionLimit} onChange={(event) => { setSettingsInteractiveSessionLimit(event.target.value); setSettingsError(null); setSettingsStatus(null) }} />
        {settingsInteractiveError && <small className="field-error" id="settings-interactive-session-limit-error">{settingsInteractiveError}</small>}
        <small>Maximum active interactive terminals in one run. Default: 3. Lower values affect new starts without stopping existing terminals.</small>
      </fieldset>
      {runtimeSettings.deviceCaptureRetentionDays !== undefined && <fieldset className="settings-timeouts">
        <legend id="runtime-devices">Devices</legend>
        <label htmlFor="settings-device-capture-retention-days">Keep device captures for</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsDeviceCaptureError ? 'settings-device-capture-retention-days-help settings-device-capture-retention-days-error' : 'settings-device-capture-retention-days-help'} aria-invalid={Boolean(settingsDeviceCaptureError)} id="settings-device-capture-retention-days" min="1" max="365" step="1" type="number" value={settingsDeviceCaptureRetentionDays} onChange={(event) => { setSettingsDeviceCaptureRetentionDays(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>days</span></div>
        {settingsDeviceCaptureError && <small className="field-error" id="settings-device-capture-retention-days-error">{settingsDeviceCaptureError}</small>}
        <small id="settings-device-capture-retention-days-help">Screenshots and recordings an agent takes of a registered computer, and their previews, are deleted after this long. 1–365 days. Default: 7.</small>
      </fieldset>}
      <fieldset className="settings-timeouts">
        <legend id="runtime-task-ledger">Task ledger</legend>
        <label><input aria-describedby="settings-task-ledger-help" checked={settingsTaskLedgerEnabled} disabled={settingsSaving} onChange={(event) => { setSettingsTaskLedgerEnabled(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Task ledger</label>
        <small id="settings-task-ledger-help">In coding conversations, the main agent keeps a list of the task’s parts: what is done, who works on what and what comes next. You see it above the messages.</small>
        <label htmlFor="settings-task-ledger-continuations">Send the lead on, times in a row</label>
        <input aria-describedby={settingsTaskLedgerError ? 'settings-task-ledger-continuations-help settings-task-ledger-continuations-error' : 'settings-task-ledger-continuations-help'} aria-invalid={Boolean(settingsTaskLedgerError)} id="settings-task-ledger-continuations" min="0" max="20" step="1" type="number" value={settingsTaskLedgerContinuations} onChange={(event) => { setSettingsTaskLedgerContinuations(event.target.value); setSettingsError(null); setSettingsStatus(null) }} />
        {settingsTaskLedgerError && <small className="field-error" id="settings-task-ledger-continuations-error">{settingsTaskLedgerError}</small>}
        <small id="settings-task-ledger-continuations-help">The lead is that main agent. When it stops with parts it could go on with and nobody is working, Harness sends it back to work, at most this many times in a row without progress. This uses tokens without a new message from you. 0 never does it. 0–20. Default: 3.</small>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend id="runtime-goals">Goals</legend>
        <label htmlFor="settings-goal-follow-ups">Send the agent on, times for one goal</label>
        <input aria-describedby={settingsGoalError ? 'settings-goal-follow-ups-help settings-goal-follow-ups-error' : 'settings-goal-follow-ups-help'} aria-invalid={Boolean(settingsGoalError)} id="settings-goal-follow-ups" min="1" max="500" step="1" type="number" value={settingsGoalFollowUps} onChange={(event) => { setSettingsGoalFollowUps(event.target.value); setSettingsError(null); setSettingsStatus(null) }} />
        {settingsGoalError && <small className="field-error" id="settings-goal-follow-ups-error">{settingsGoalError}</small>}
        <small id="settings-goal-follow-ups-help">With /goal, Harness sends the agent on when it stops before the goal is met. After this many times the goal pauses, and you can resume it. Each time uses tokens without a new message from you. 1–500. Default: 50.</small>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend id="runtime-cache">Background prompt-prefix reuse</legend>
        <p className="muted">Main conversation requests always request prefix reuse. On a llama.cpp server with exactly two advertised slots, Harness pins main conversations to slot 0 and background generation to slot 1; with more, llama.cpp chooses the slot. These controls affect reuse within the background lane; disabling one does not reserve or protect a server slot. Providers with engine-wide automatic prefix caching, such as vLLM and TensorFold, may not support a per-request opt-out.</p>
        <label><input checked={settingsCompactionPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse summarization and compaction prefixes</label>
        <small>Includes conversation and tool-pair summaries.</small>
        <label><input checked={settingsMemoryPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsMemoryPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse Memory Wiki prefixes</label>
        <small>Includes curation, durable-memory extraction, and wiki maintenance.</small>
        <label><input checked={settingsSkillLearningPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsSkillLearningPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse skill-learning prefixes</label>
        <small>Enabled by default for repeated skill-learning work.</small>
      </fieldset>
      </div>
      {settingsStatus && <p className="workspace-success" role="status">{settingsStatus}</p>}
      <div className="form-actions" id="runtime-actions" role="group" aria-label="Runtime changes">
        <button disabled={settingsLoading || settingsSaving || !settingsDirty} type="submit">{settingsSaving ? 'Saving…' : 'Save runtime settings'}</button>
        <button aria-describedby="runtime-settings-title" className="secondary-button" disabled={settingsLoading || settingsSaving || !settingsDirty} onClick={discardRuntimeSettingsDraft} type="button">Discard changes</button>
      </div>
      <SkillModeSettings setting={settings.skillMode} />
    </>}
    </form>
  )
}

function StorageGovernanceCard({ settings }: { settings: SettingsController }) {
  const { storageError, storageLoading, storageStatus, loadStorageStatus } = settings
  // Measured when the section is shown (and on Refresh), not with every visit to Settings.
  useEffect(() => {
    void loadStorageStatus()
    // `loadStorageStatus` is a fresh closure per render of its owner; each mount reads once.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])
  const housekeeping = storageStatus?.housekeeping ? describeHousekeeping(storageStatus.housekeeping, formatDateTime) : null
  const due = (count: number, what: string) => count > 0 ? <small className="storage-due">{count.toLocaleString()} {what}</small> : null
  return (
    <section aria-busy={storageLoading} aria-labelledby="storage-governance-title" className={`${workspaceClasses.surface} storage-governance`}>
        <WorkspaceSurfaceHeader description="What Harness keeps for you, and what it cleans up by itself." title="Storage" titleId="storage-governance-title"
          actions={<button disabled={storageLoading} onClick={keepFocusInSection(loadStorageStatus)} type="button">{storageLoading ? 'Refreshing…' : 'Refresh'}</button>} />
        {storageLoading && !storageStatus && <p className="muted" role="status">Measuring storage…</p>}
        {storageError && <p className="error" role="alert">{storageError}</p>}
        {storageStatus && <>
          <p>Conversations, their attached files and Memory Wiki pages are never deleted automatically; they go only when you delete them. Housekeeping removes leftovers, and only once they are older than <strong>{storageStatus.minimumAgeDays} days</strong> (from before {formatDate(storageStatus.eligibleBefore)}).</p>
          {housekeeping && <p>{housekeeping.schedule} {housekeeping.last}</p>}
          {housekeeping?.failure && <p className="storage-warning" role="status">{housekeeping.failure}</p>}
          <dl className="storage-metrics">
            <div><dt>Messages</dt><dd>{storageStatus.messageCount.toLocaleString()} · {compactByteCount(storageStatus.messageBytes)}</dd></div>
            <div><dt>Attached files</dt><dd>{storageStatus.attachedFileCount.toLocaleString()} · {compactByteCount(storageStatus.attachedFileBytes)}</dd></div>
            <div><dt>Memory Wiki</dt><dd>{storageStatus.wikiPageCount.toLocaleString()} pages · {compactByteCount(storageStatus.wikiBytes)}</dd></div>
            <div>
              <dt>Waiting for Dreaming</dt><dd>{storageStatus.dreamBacklog.toLocaleString()} messages
                <small>Not yet read into the Memory Wiki.</small>
              </dd>
            </div>
            <div>
              <dt>Memory search index</dt><dd>{storageStatus.semanticIndexCount.toLocaleString()} entries · {compactByteCount(storageStatus.semanticIndexBytes)}
                <small>What memory search looks through. An entry is retired once the Memory Wiki covers its message.</small>
                {due(storageStatus.eligibleSemanticIndexCount, 'due to retire')}
                {due(storageStatus.retiredSemanticIndexCount, 'retired so far')}
              </dd>
            </div>
            <div>
              <dt>Unsent files</dt><dd>{storageStatus.stagedFileCount.toLocaleString()} · {compactByteCount(storageStatus.stagedFileBytes)}
                <small>Uploaded or produced, never sent in a message.</small>
                {due(storageStatus.eligibleStagedFileCount, `due for removal (${compactByteCount(storageStatus.eligibleStagedFileBytes)})`)}
              </dd>
            </div>
            {storageStatus.pendingManagedCopyRetirements !== undefined && storageStatus.blockedManagedCopyRetirements !== undefined && storageStatus.pendingManagedCopyRetirements > 0 &&
              <div>
                <dt>File copies awaiting deletion</dt><dd>{storageStatus.pendingManagedCopyRetirements.toLocaleString()}
                  <small>Removed unsent files whose copy on disk is still to be deleted.</small>
                  {due(storageStatus.blockedManagedCopyRetirements, 'could not be deleted automatically; the server log names them')}
                </dd>
              </div>}
            <div>
              <dt>Channel message copies</dt><dd>{storageStatus.channelPayloadCount.toLocaleString()} · {compactByteCount(storageStatus.channelPayloadBytes)}
                <small>Incoming channel messages as they arrived; each message also stays in its conversation.</small>
                {due(storageStatus.eligibleChannelPayloadCount, 'due for removal')}
              </dd>
            </div>
            {storageStatus.databaseBytes !== null && <div>
              <dt>Database</dt><dd>{compactByteCount(storageStatus.databaseBytes)}
                <small>The whole server, every account.</small>
              </dd>
            </div>}
          </dl>
          <p className="storage-policy-note">Learned skills follow their own rule: one nobody has used for {storageStatus.minimumAgeDays} days is removed, and the Skill Library shows each skill’s date. Database backups and volume snapshots are not managed here.</p>
        </>}
    </section>
  )
}
