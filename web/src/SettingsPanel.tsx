import { useEffect } from 'react'
import { ChannelSettings, type ChannelSettingsView } from './ChannelsView.tsx'
import { Icon } from './icons.tsx'
import { ChannelBindingsPanel } from './ChannelBindingsPanel.tsx'
import { WebSearchSettings } from './WebSearchSettings.tsx'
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
} from './providerRegistry.ts'
import { CredentialHeaderRows, StoredCredentialActions } from './CredentialFields.tsx'
import { MAX_CREDENTIAL_TOKEN } from './httpCredential.ts'
import { providerModelLabel } from './providerSelection.ts'
import { providerDeletionBlocker, providerDeletionConsequences } from './providerDeletion.ts'
import { reservePercentage } from './runtimeSettings.ts'
import { goalLedgerDeploymentSummary } from './goalLedgerStatus.ts'
import type { GoalLedgerDeploymentStatus, HttpsCompanionStatus, HttpsTrustStatus } from './appTypes.ts'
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
  CountBadge,
} from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { describeHousekeeping } from './storageGovernance.ts'
import { AccountsSettings } from './AccountsSettings.tsx'
import { FeedbackAdmin } from './FeedbackViews.tsx'
import { useFeedbackShell } from './FeedbackDialog.tsx'
import { sessionResourceUrl } from './sessionTransport.ts'
import type { SettingsController } from './SettingsWorkspace.tsx'

/** Lazily loaded configuration surfaces share exactly one channel owner. */
export function SettingsPanel({ active, bindingsActive, settings }: {
  active: boolean
  bindingsActive: boolean
  settings: SettingsController
}) {
  const { agents, openChannelConversation, openSettingsSection, providerPlugins, providers, settingsRegistry } = settings
  return (
    <ChannelSettings
      active={bindingsActive || active && settingsRegistry === 'channels' && settings.settingsSection === 'channels'}
      bindingsActive={bindingsActive}
      agents={agents}
      onOpenConversation={openChannelConversation}
      onSelectAccount={() => { if (!bindingsActive) openSettingsSection('channels') }}
      providerPlugins={providerPlugins}
      providers={providers}
      request={api}
    >
      {(channelSettings) => bindingsActive ? <ChannelBindingsPanel channels={channelSettings} /> : active ? <McpServerRegistry
        active={settingsRegistry === 'mcp'} onSelect={() => openSettingsSection('mcp')}>
        {(mcp) => <WorkspaceFrame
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

function SettingsRail({ settings, channelSettings, mcp }: { settings: SettingsController; channelSettings: ChannelSettingsView; mcp: McpRegistryView }) {
  const { openProviderForm, openSettingsRegistry, openSettingsSection, providerFormMode, providerMutation,
    providers, providersLoading, reorderProvider, selectedSettingsProviderId, settingsRegistry,
    settingsSection } = settings
  const newFeedback = useFeedbackShell()?.newCount ?? 0
  return (
      <WorkspaceRail label="Settings navigation">
    <WorkspaceHeader
      actions={settingsRegistry === 'providers'
        ? <CountBadge count={providers.length} label={`${providers.length} ${providers.length === 1 ? 'provider' : 'providers'}`} />
        : settingsRegistry === 'mcp' ? <CountBadge count={mcp.count} label={`${mcp.count} MCP ${mcp.count === 1 ? 'server' : 'servers'}`} />
        : <CountBadge count={channelSettings.accountCount}
          label={`${channelSettings.accountCount} channel ${channelSettings.accountCount === 1 ? 'account' : 'accounts'}`} />}
      eyebrow="Configure"
      title="Settings"
      titleId="settings-title"
    />
    <nav aria-label="Settings sections" className="settings-navigation">
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'connections' ? 'true' : undefined} onClick={() => openSettingsSection('connections')} type="button">
        <span><strong>Connections</strong><small>Provider accounts and HTTPS</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'accounts' ? 'true' : undefined} onClick={() => openSettingsSection('accounts')} type="button">
        <span><strong>Accounts</strong><small>Sign-ins, roles and audit</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'runtime' ? 'true' : undefined} onClick={() => openSettingsSection('runtime')} type="button">
        <span><strong>Runtime</strong><small>Context and command limits</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'web-search' ? 'true' : undefined} onClick={() => openSettingsSection('web-search')} type="button">
        <span><strong>Web Search</strong><small>Brave API key and search defaults</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'rules' ? 'true' : undefined} onClick={() => openSettingsSection('rules')} type="button">
        <span><strong>Rules</strong><small>Tool, shell and path deny rules</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'commands' ? 'true' : undefined} onClick={() => openSettingsSection('commands')} type="button">
        <span><strong>Commands</strong><small>Slash-command templates</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'language-packs' ? 'true' : undefined} onClick={() => openSettingsSection('language-packs')} type="button">
        <span><strong>Language packs</strong><small>Language servers and toolchains</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'storage' ? 'true' : undefined} onClick={() => openSettingsSection('storage')} type="button">
        <span><strong>Storage</strong><small>Durability and housekeeping</small></span>
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
      <button aria-current={selectedSettingsProviderId === null && providerFormMode === 'closed' && settingsSection === 'feedback' ? 'true' : undefined} onClick={() => openSettingsSection('feedback')} type="button">
        <span><strong>Feedback</strong><small>Review and overview</small></span>
        {newFeedback > 0 && <CountBadge count={newFeedback} label={`${newFeedback} feedback awaiting review`} />}
        <span className="row-arrow" aria-hidden="true">›</span>
      </button>
    </nav>
    <nav aria-label="Settings registries" className="settings-registry-tabs">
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
      {!providersLoading && providers.length === 0 && <p className="muted">No providers registered.</p>}
      {providers.map((provider, index) => (
        <article className={`provider-rail-card ${selectedSettingsProviderId === provider.id ? 'selected' : ''}`} key={provider.id}>
          <button aria-current={selectedSettingsProviderId === provider.id ? 'true' : undefined} className="provider-card-select" onClick={() => openProviderForm(provider)} type="button">
            <span><strong>{provider.name}</strong><small>{fixedProviderModels[provider.type]?.summary ?? provider.model}</small></span>
            <span className={`status-chip ${provider.enabled ? 'reachable' : 'unavailable'}`}>{provider.enabled ? 'enabled' : 'disabled'}</span>
          </button>
          <div className="provider-badges">
            <span>{provider.type}</span>
            {provider.isDefaultChat && <span>Chat default</span>}
            {provider.isDefaultCompaction && <span>Compaction default</span>}
            {provider.isDefaultMemoryCurator && <span>Default memory curator</span>}
            {provider.isDefaultEmbedding && <span>Embedding default</span>}
            {provider.isDefaultImageGeneration && <span>Image default</span>}
            {provider.isDefaultMusicGeneration && <span>Music default</span>}
            {provider.isDefaultSoundEffectGeneration && <span>Sound-effect default</span>}
            {provider.isDefaultReranking && <span>Reranking default</span>}
            {provider.isDefaultFeedbackCuration && <span>Feedback curation</span>}
            {provider.isDefaultGoalLedger && <span>Goal ledger</span>}
            {provider.isDefaultSkillLearning && <span>Skill learning</span>}
          </div>
          <div className="provider-row-actions">
            <button aria-label={`Move ${provider.name} up`} disabled={index === 0 || providerMutation !== null} onClick={() => void reorderProvider(provider.id, -1)} type="button">↑</button>
            <button aria-label={`Move ${provider.name} down`} disabled={index === providers.length - 1 || providerMutation !== null} onClick={() => void reorderProvider(provider.id, 1)} type="button">↓</button>
          </div>
        </article>
      ))}
      </div>
    </> : settingsRegistry === 'mcp' ? mcp.rail : channelSettings.rail}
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
    <WorkspaceContent labelledBy="settings-content-title">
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
      <WorkspaceBody className="settings-body">
        {/* Registry results (e.g. "Provider added.") stay visible in every section. */}
        {!providerGroupShown && providerMessages}
        {providerGroupShown && <section aria-label={providerFormMode !== 'closed' || selectedRegistryProvider ? 'Provider configuration' : undefined} className="settings-group">
        {providerMessages}
        {providerFormMode !== 'closed' && <ProviderFormCard settings={settings} />}
        {selectedRegistryProvider && <ProviderDetailCard key={selectedRegistryProvider.id} provider={selectedRegistryProvider} settings={settings} />}
        </section>}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'connections' && <>
        <ManagedHttpsForm settings={settings} />
        </>}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'channels' && channelSettings.detail}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'mcp' && mcp.detail}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'accounts' && <AccountsSettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'web-search' && <WebSearchSettings />}
        {providerFormMode === 'closed' && !selectedRegistryProvider && settingsSection === 'language-packs' && <LanguagePackSettings />}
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
  const { closeProviderForm, discoverProviderModels, providerDiscoveryConnectionStatus, providerForm,
    providerFormMode, providerFormPlugin, providerModelCatalog, providerModelCatalogLoading, providerMutation,
    providerPlugins, saveProvider, selectedProviderFormModel, setProviderDiscoveryConnectionStatus,
    setProviderForm, setProviderModelCatalog, visibleProviderFormErrors } = settings
  return (
    <form aria-labelledby="provider-form-title" className={`${workspaceClasses.surface} ${workspaceClasses.form}`} noValidate onSubmit={saveProvider}>
      <WorkspaceSurfaceHeader
        actions={<button aria-label="Close provider form" className="icon-button" onClick={closeProviderForm} type="button">×</button>}
        description="Configure an installed provider plugin."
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
            configuration: initialProviderConfiguration(plugin),
          })
          setProviderModelCatalog(null)
          setProviderDiscoveryConnectionStatus(null)
        }}>{providerPlugins.filter((plugin) => !isNativeProviderKind(plugin.type) || plugin.type === providerForm.type).map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select>{providerFormMode === 'edit' && <small id="provider-type-help">Create a new provider to use a different plugin type.</small>}</label>
        {providerFormPlugin?.configurationFields.map((field) => field.kind === 'choice'
          ? <label key={field.key}>{field.label}<select disabled={providerMutation !== null} aria-describedby={[field.helpText ? `provider-configuration-${field.key}-help` : null, visibleProviderFormErrors.configuration?.[field.key] ? `provider-configuration-${field.key}-error` : null].filter(Boolean).join(' ') || undefined} aria-invalid={Boolean(visibleProviderFormErrors.configuration?.[field.key])} aria-label={field.label} id={`provider-configuration-${field.key}`} value={typeof providerForm.configuration[field.key] === 'string' ? providerForm.configuration[field.key] as string : ''} onChange={(event) => setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.value } })}>{(field.options ?? []).map((option) => <option key={option.value} value={option.value}>{option.label}</option>)}</select>{field.helpText && <small id={`provider-configuration-${field.key}-help`}>{field.helpText}</small>}{visibleProviderFormErrors.configuration?.[field.key] && <small className="field-error" id={`provider-configuration-${field.key}-error`}>{visibleProviderFormErrors.configuration[field.key]}</small>}</label>
          : field.kind === 'boolean'
          ? <label className="provider-checkbox" key={field.key}><input disabled={providerMutation !== null} aria-describedby={field.helpText ? `provider-configuration-${field.key}-help` : undefined} aria-label={field.label} checked={providerForm.configuration[field.key] === true} onChange={(event) => { setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.checked } }); setProviderModelCatalog(null); setProviderDiscoveryConnectionStatus(null) }} type="checkbox" /> {field.label}{field.helpText && <small id={`provider-configuration-${field.key}-help`}>{field.helpText}</small>}</label>
          : <label className={field.projectionName === 'baseUrl' ? 'provider-wide-field' : undefined} key={field.key}>{field.label}<input disabled={providerMutation !== null} aria-describedby={[field.helpText ? `provider-configuration-${field.key}-help` : null, visibleProviderFormErrors.configuration?.[field.key] ? `provider-configuration-${field.key}-error` : null].filter(Boolean).join(' ') || undefined} aria-invalid={Boolean(visibleProviderFormErrors.configuration?.[field.key])} aria-label={field.label} id={`provider-configuration-${field.key}`} inputMode={field.kind === 'httpUrl' ? 'url' : undefined} max={field.kind === 'integer' ? field.maximum ?? undefined : undefined} maxLength={field.kind === 'integer' ? undefined : field.maximumLength ?? undefined} min={field.kind === 'integer' ? field.minimum ?? undefined : undefined} required={field.required} type={field.kind === 'integer' ? 'number' : 'text'} value={typeof providerForm.configuration[field.key] === 'string' ? providerForm.configuration[field.key] as string : ''} onChange={(event) => { setProviderForm({ ...providerForm, configuration: { ...providerForm.configuration, [field.key]: event.target.value } }); setProviderModelCatalog(null); setProviderDiscoveryConnectionStatus(null) }} />{field.helpText && <small id={`provider-configuration-${field.key}-help`}>{field.helpText}</small>}{visibleProviderFormErrors.configuration?.[field.key] && <small className="field-error" id={`provider-configuration-${field.key}-error`}>{visibleProviderFormErrors.configuration[field.key]}</small>}</label>)}
        {providerTakesCredential(providerFormPlugin) && <ProviderCredentialFieldset settings={settings} />}
        {providerFormPlugin && providerFormPlugin.configurationFields.length === 0 && <div className="provider-wide-field"><strong>Provider-managed configuration</strong><small>This plugin does not require additional configuration.</small></div>}
        {fixedProviderModels[providerForm.type]
          ? <div className="provider-wide-field"><strong>{providerForm.type === 'automatic1111' ? 'Settings from A1111' : fixedProviderModels[providerForm.type]!.summary}</strong><small>{fixedProviderModels[providerForm.type]!.detail}</small></div>
          : <label>Model<div className="provider-model-control">{providerModelCatalog?.availability === 'available' && providerModelCatalog.models.length > 0 ? <select aria-label="Model" disabled={providerMutation !== null} id="provider-model" required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })}>{providerModelCatalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select> : <input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.model ? 'provider-model-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.model)} aria-label="Model" id="provider-model" maxLength={500} required value={providerForm.model} onChange={(event) => setProviderForm({ ...providerForm, model: event.target.value })} />}<button className="secondary-button" disabled={providerMutation !== null || providerModelCatalogLoading} onClick={discoverProviderModels} type="button">{providerModelCatalogLoading ? 'Discovering…' : 'Discover models'}</button></div><small id="provider-model-help">Discover models from this provider after entering its connection settings. Manual entry remains available when discovery is unavailable.</small>{providerDiscoveryConnectionStatus && <small className={providerDiscoveryConnectionStatus === 'reachable' ? 'provider-discovery-success' : 'field-error'}>{providerDiscoveryConnectionStatus === 'reachable' ? 'Connection verified.' : 'Model catalog loaded, but the provider health check was unavailable.'}</small>}{selectedProviderFormModel && <small className="provider-model-metadata">{selectedProviderFormModel.contextMaximum ? `Context window: ${selectedProviderFormModel.contextMaximum.toLocaleString()} tokens.` : 'Context window was not advertised.'}{selectedProviderFormModel.supportedReasoningEfforts?.length ? ` Reasoning: ${selectedProviderFormModel.supportedReasoningEfforts.join(', ')}.` : ''}</small>}{visibleProviderFormErrors.model && <small className="field-error" id="provider-model-error">{visibleProviderFormErrors.model}</small>}</label>}
        <label>Timeout (seconds)<input disabled={providerMutation !== null} aria-describedby={visibleProviderFormErrors.requestTimeoutSeconds ? 'provider-timeout-error' : undefined} aria-invalid={Boolean(visibleProviderFormErrors.requestTimeoutSeconds)} id="provider-timeout" min="1" max={MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS} required type="number" value={providerForm.requestTimeoutSeconds} onChange={(event) => setProviderForm({ ...providerForm, requestTimeoutSeconds: event.target.value })} />{visibleProviderFormErrors.requestTimeoutSeconds && <small className="field-error" id="provider-timeout-error">{visibleProviderFormErrors.requestTimeoutSeconds}</small>}</label>
      </div>
      <label className="provider-checkbox"><input disabled={providerMutation !== null} checked={providerForm.enabled} onChange={(event) => setProviderForm({ ...providerForm, enabled: event.target.checked })} type="checkbox" /> Enabled</label>
      <div className="form-actions"><button disabled={providerMutation !== null} type="submit">{providerMutation ? 'Saving…' : 'Save provider'}</button><button className="secondary-button" onClick={closeProviderForm} type="button">Cancel</button></div>
    </form>
  )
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

function ProviderDetailCard({ settings, provider }: { settings: SettingsController; provider: ProviderRecord }) {
  const { cancelProviderRemoval, mutateProvider, providerMutation, providerPlugins, providerRemovalReview, refreshRegistryProviderStatus,
    registryProviderStatus, registryStatusLoading, removeReviewedProvider, reviewProviderRemoval } = settings
  // A review belongs to the provider it was read for.
  const review = providerRemovalReview?.providerId === provider.id ? providerRemovalReview : null
  const blocker = review ? providerDeletionBlocker(review) : null
  const plugin = providerPlugins.find((item) => item.type === provider.type)
  const hasHealth = providerSupports(plugin, 'health')
  const supports = (purpose: Parameters<typeof providerSupportsPurpose>[1]) => providerSupportsPurpose(plugin, purpose, provider.useFor)
  const supportsChat = supports('chat')
  const supportsGoalLedger = supports('goalLedger')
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
  return (
  <article className={`${workspaceClasses.surface} provider-detail-card`} key={provider.id}>
    <WorkspaceSurfaceHeader
      actions={<span className={`status-chip ${provider.enabled ? 'reachable' : 'unavailable'}`}>{provider.enabled ? 'enabled' : 'disabled'}</span>}
      description="Check current reachability and assign this provider to supported workloads."
      title="Health and roles"
    />
    <div className="provider-badges provider-detail-badges">
      {provider.isDefaultChat && <span>Default chat</span>}
      {provider.isDefaultCompaction && <span>Default compaction</span>}
      {provider.isDefaultMemoryCurator && <span>Default memory curator</span>}
      {provider.isDefaultEmbedding && <span>Default embedding</span>}
      {provider.isDefaultSpeechToText && <span>Default speech to text</span>}
      {provider.isDefaultTextToSpeech && <span>Default text to speech</span>}
      {provider.isDefaultImageGeneration && <span>Default image generation</span>}
      {provider.isDefaultMusicGeneration && <span>Default music generation</span>}
      {provider.isDefaultSoundEffectGeneration && <span>Default sound effects</span>}
      {provider.isDefaultReranking && <span>Default reranking</span>}
      {provider.isDefaultFeedbackCuration && <span>Feedback curation</span>}
      {provider.isDefaultGoalLedger && <span>Goal ledger observer</span>}
      {provider.isDefaultSkillLearning && <span>Skill learning</span>}
    </div>
    <div className="provider-live-status" aria-live="polite">
      <strong>Live status</strong>
      {!hasHealth && <span>This plugin does not expose health information.</span>}
      {hasHealth && registryStatusLoading && <span>Checking…</span>}
      {hasHealth && !registryStatusLoading && registryProviderStatus && <span>{registryProviderStatus.status}{registryProviderStatus.metadata && <> · context {registryProviderStatus.metadata.capability.contextMaximum?.toLocaleString() ?? registryProviderStatus.metadata.capability.status}{providerServesConversations(provider.useFor) && <> · compatibility {registryProviderStatus.metadata.compatibility.status}</>}</>}</span>}
    </div>
    <div className="provider-detail-actions">
      {hasHealth && <button aria-label={`Refresh status for ${provider.name}`} disabled={providerMutation !== null} onClick={() => void refreshRegistryProviderStatus(provider.id)} type="button">Refresh status</button>}
      {supportsChat && <button disabled={!provider.enabled || provider.isDefaultChat || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('chat', provider.id), 'PUT', `default-chat:${provider.id}`, 'Default chat provider saved.')} type="button">Set chat default</button>}
      {supportsGoalLedger && (provider.isDefaultGoalLedger
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('goal-ledger'), 'DELETE', 'clear-goal-ledger', 'Goal-ledger observer provider cleared.')} type="button">Clear goal ledger</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('goal-ledger', provider.id), 'PUT', `default-goal-ledger:${provider.id}`, 'Goal-ledger observer provider saved.')} type="button">Set goal ledger</button>)}
      {supportsSkillLearning && (provider.isDefaultSkillLearning
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('skill-learning'), 'DELETE', 'clear-skill-learning', 'Skill-learning provider cleared.')} type="button">Clear skill learning</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('skill-learning', provider.id), 'PUT', `default-skill-learning:${provider.id}`, 'Skill-learning provider saved.')} type="button">Set skill learning</button>)}
      {supportsCompaction && (provider.isDefaultCompaction
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('compaction'), 'DELETE', 'clear-compaction', 'Compaction now follows the chat default.')} type="button">Use chat fallback</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('compaction', provider.id), 'PUT', `default-compaction:${provider.id}`, 'Explicit compaction provider saved.')} type="button">Set compaction default</button>)}
      {supportsMemoryCurator && (provider.isDefaultMemoryCurator
        ? <button disabled={providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('memory-curator'), 'DELETE', 'clear-memory-curator', 'Memory curation now follows its fallback chain.')} type="button">Use curator fallback</button>
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('memory-curator', provider.id), 'PUT', `default-memory-curator:${provider.id}`, 'Explicit memory curator provider saved.')} type="button">Set memory curator default</button>)}
      {supportsEmbeddings && <button disabled={!provider.enabled || (plugin?.configurationFields.some((field) => field.projectionName === 'embeddingDimensions') && provider.embeddingDimensions === null) || provider.isDefaultEmbedding || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('embedding', provider.id), 'PUT', `default-embedding:${provider.id}`, 'Default embedding provider saved.')} type="button">Set embedding default</button>}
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
        : <button disabled={!provider.enabled || providerMutation !== null} onClick={() => void mutateProvider(defaultProviderPath('feedback-curation', provider.id), 'PUT', `default-feedback-curation:${provider.id}`, 'Feedback curation provider saved.')} type="button">Set feedback curation</button>)}
    </div>
    {supportsFeedbackCuration && provider.leavesNetwork && <p className="provider-network-warning" role="note">
      <strong>Outside your network.</strong> {provider.isDefaultFeedbackCuration ? 'As the Feedback curation provider, it receives' : 'As the Feedback curation provider, it would receive'} the
      text and screenshots of every feedback submission, so they leave this deployment.
    </p>}
    <section aria-label={`Remove ${provider.name}`} className="provider-danger-zone" data-confirm-scope>
      <div>
        <div><strong>Remove provider</strong><p>Its conversations move to the chat default; history is kept.</p></div>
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

function ManagedHttpsForm({ settings }: { settings: SettingsController }) {
  const { configureHttps, disableHttps, httpsAutomation, httpsCompanionHostname, httpsError, httpsHostname, httpsLoading, httpsNotice,
    httpsSaving, invalidateHttpsRead, loadHttpsAutomation, setHttpsCompanionHostname, setHttpsHostname, setHttpsNotice } = settings
  const companion = httpsAutomation?.companion ?? null
  const clearingCompanion = Boolean(companion?.hostname) && httpsCompanionHostname.trim().length === 0
  return (
    <form aria-labelledby="managed-https-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} https-settings`} onSubmit={configureHttps}>
        <WorkspaceSurfaceHeader description="Private CA · automatic leaf renewal" meta="Browser trust" title="Managed HTTPS" titleId="managed-https-title" />
        {httpsLoading && <p className="muted" role="status">Loading HTTPS status…</p>}
        {httpsError && <p className="error" role="alert">{httpsError}</p>}
        {httpsNotice && <p className="workspace-success" role="status">{httpsNotice}</p>}
        {!httpsLoading && httpsError && !httpsAutomation && <button onClick={() => void loadHttpsAutomation()} type="button">Retry HTTPS status</button>}
        {!httpsLoading && httpsAutomation && <>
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
            <div><dt>Certificate expires</dt><dd>{httpsAutomation.notAfter ? new Date(httpsAutomation.notAfter).toLocaleString() : 'Issuing…'}</dd></div>
            <div><dt>Automatic renewal</dt><dd>{httpsAutomation.renewAt ? new Date(httpsAutomation.renewAt).toLocaleString() : `At ${httpsAutomation.certificateRenewBeforeDays} days remaining`}</dd></div>
            <div><dt>CA trust expires</dt><dd>{httpsAutomation.caNotAfter ? new Date(httpsAutomation.caNotAfter).toLocaleString() : 'Issuing…'}</dd></div>
          </dl>}
          <CompanionHttpsStatus companion={companion} trust={httpsAutomation.trust ?? null} />
          {httpsAutomation.message && httpsAutomation.state !== 'ready' && <p className="muted">{httpsAutomation.message}</p>}
          <p className="muted">Browsers must trust the Harness CA before this HTTPS origin—and closed-browser Web Push—will be trusted. Install the downloaded CA as a trusted root; bypassing a browser warning is not equivalent.</p>
          {httpsAutomation.configured && <p className="muted">Disabling HTTPS cuts off tabs on the HTTPS address; they must reopen at the direct HTTP address.</p>}
          <div className="form-actions">
            <button disabled={!httpsAutomation.supported || httpsSaving || httpsHostname.trim().length === 0} type="submit">{httpsSaving ? 'Saving…' : httpsAutomation.configured ? 'Update hostname' : 'Enable HTTPS'}</button>
            <button disabled={httpsLoading || httpsSaving} onClick={() => void loadHttpsAutomation()} type="button">Refresh status</button>
            {httpsAutomation.caCertificateAvailable && <a className="button-link" download href={sessionResourceUrl('/api/https/ca-certificate')}>Download Harness CA</a>}
            {httpsAutomation.configured && <ConfirmButton className="danger-button" confirmLabel="Confirm disable" disabled={httpsSaving}
              message="Disable the managed HTTPS route? Existing HTTPS tabs will need the direct HTTP address, and registered devices cannot reach Harness until HTTPS and a companion hostname are saved again. The private CA is retained so future certificates remain trusted."
              onConfirm={() => void disableHttps()}>Disable HTTPS</ConfirmButton>}
          </div>
        </>}
    </form>
  )
}

const shownDate = (value: string | null, none: string) => value ? new Date(value).toLocaleString() : none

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
  const { goalLedgerDeployment, goalLedgerDeploymentError, providerStatus, runtimeSettings,
    saveRuntimeSettings, setSettingsArchiveSummaryCharacters, setSettingsBackgroundExecSeconds,
    setSettingsCompactionEnableThinking, setSettingsCompactionPromptCaching, setSettingsError,
    setSettingsForegroundExecSeconds, setSettingsGoalLedgerEnableThinking, setSettingsGoalLedgerMaxTokens,
    setSettingsGoalLedgerMode, setSettingsGoalLedgerPromptCaching, setSettingsInteractiveSessionLimit,
    setSettingsMemoryPromptCaching, setSettingsPercentage, setSettingsRecentSummaryCharacters,
    setSettingsSkillLearningPromptCaching, setSettingsStatus, setSettingsTokens, settingsArchiveError,
    settingsArchiveSummaryCharacters, settingsBackgroundError, settingsBackgroundExecSeconds,
    settingsCompactionEnableThinking, settingsCompactionPromptCaching, settingsError, settingsForegroundError,
    settingsForegroundExecSeconds, settingsGoalLedgerEnableThinking, settingsGoalLedgerError,
    settingsGoalLedgerMaxTokens, settingsGoalLedgerMode, settingsGoalLedgerPromptCaching,
    settingsInteractiveError, settingsInteractiveSessionLimit, settingsLoading, settingsMemoryPromptCaching,
    settingsPercentage, settingsRecentError, settingsRecentSummaryCharacters, settingsSaving,
    settingsSkillLearningPromptCaching, settingsStatus, settingsTokenError, settingsTokens,
    updateSettingsPercentage, markRuntimeSettingsDraftChanged } = settings
  return (
    <form aria-labelledby="completion-headroom-title" className={`${workspaceClasses.surface} ${workspaceClasses.form} settings-form`} noValidate onSubmit={saveRuntimeSettings}>
      <WorkspaceSurfaceHeader description="Reserved in the context window for each new assistant response." meta="Generation capacity" title="Context headroom" titleId="completion-headroom-title" />
    {!goalLedgerDeployment && goalLedgerDeploymentError && <p className="muted" role="status">Goal-ledger deployment status is unavailable: {goalLedgerDeploymentError}</p>}
    {goalLedgerDeployment && <GoalLedgerDeployment status={goalLedgerDeployment} />}
    {settingsLoading && <p className="muted" role="status">Loading settings…</p>}
    {settingsError && <p className="error" role="alert">{settingsError}</p>}
    {!settingsLoading && runtimeSettings && <>
      <div onChangeCapture={markRuntimeSettingsDraftChanged} style={{ display: 'contents' }}>
      <label htmlFor="settings-reserve-percentage">Headroom percentage</label>
      <div className="settings-input-suffix"><input disabled={!providerStatus?.contextMaximum} id="settings-reserve-percentage" min="0.01" max="99.99" step="0.01" type="number" value={settingsPercentage} onChange={(event) => updateSettingsPercentage(event.target.value)} /><span>%</span></div>
      {!providerStatus?.contextMaximum && <small>Percentage editing requires a live context maximum. Exact tokens remain editable.</small>}
      <label htmlFor="settings-reserve-tokens">Exact token headroom</label>
      <input aria-describedby={settingsTokenError ? 'settings-reserve-tokens-error' : undefined} aria-invalid={Boolean(settingsTokenError)} id="settings-reserve-tokens" min="1" max="131072" step="1" type="number" value={settingsTokens} onChange={(event) => { setSettingsTokens(event.target.value); setSettingsError(null); setSettingsStatus(null); const percentage = reservePercentage(Number(event.target.value), providerStatus?.contextMaximum ?? null); setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, '')) }} />
      {settingsTokenError && <small className="field-error" id="settings-reserve-tokens-error">{settingsTokenError}</small>}
      <p className="settings-conversion"><strong>{Number(settingsTokens || 0).toLocaleString()} tokens</strong>{providerStatus?.contextMaximum ? ` of ${providerStatus.contextMaximum.toLocaleString()} (${reservePercentage(Number(settingsTokens), providerStatus.contextMaximum)?.toFixed(2)}%)` : ' · live percentage unavailable'}</p>
      <fieldset className="settings-timeouts">
        <legend>Conversation summary slots</legend>
        <label><input checked={settingsCompactionEnableThinking} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionEnableThinking(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Request thinking for summarization and compaction</label>
        <small>Also applies to goal-progress summaries. Used when the selected provider supports thinking; it can increase latency and consume response capacity.</small>
        <label htmlFor="settings-archive-summary-characters">Archive summary target</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsArchiveError ? 'settings-archive-summary-characters-error' : undefined} aria-invalid={Boolean(settingsArchiveError)} id="settings-archive-summary-characters" min="512" max="32768" step="1" type="number" value={settingsArchiveSummaryCharacters} onChange={(event) => { setSettingsArchiveSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
        {settingsArchiveError && <small className="field-error" id="settings-archive-summary-characters-error">{settingsArchiveError}</small>}
        <small>Older summaries roll into this bounded slot. Default: 4,096 characters.</small>
        <label htmlFor="settings-recent-summary-characters">Recent summary target</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsRecentError ? 'settings-recent-summary-characters-error' : undefined} aria-invalid={Boolean(settingsRecentError)} id="settings-recent-summary-characters" min="512" max="32768" step="1" type="number" value={settingsRecentSummaryCharacters} onChange={(event) => { setSettingsRecentSummaryCharacters(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>chars</span></div>
        {settingsRecentError && <small className="field-error" id="settings-recent-summary-characters-error">{settingsRecentError}</small>}
        <small>Newly compacted verbatim context enters this slot. Default: 8,192 characters. Each target permits up to 15% model spill before trimming.</small>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend>Native exec runtime limits</legend>
        <label htmlFor="settings-foreground-exec-seconds">Foreground command limit</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsForegroundError ? 'settings-foreground-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsForegroundError)} id="settings-foreground-exec-seconds" min="1" max="86400" step="1" type="number" value={settingsForegroundExecSeconds} onChange={(event) => { setSettingsForegroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
        {settingsForegroundError && <small className="field-error" id="settings-foreground-exec-seconds-error">{settingsForegroundError}</small>}
        <small>Applies to an exec call that waits for completion. Default: 900 seconds (15 minutes).</small>
        <label htmlFor="settings-background-exec-seconds">Background job limit</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsBackgroundError ? 'settings-background-exec-seconds-error' : undefined} aria-invalid={Boolean(settingsBackgroundError)} id="settings-background-exec-seconds" min="1" max="604800" step="1" type="number" value={settingsBackgroundExecSeconds} onChange={(event) => { setSettingsBackgroundExecSeconds(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>sec</span></div>
        {settingsBackgroundError && <small className="field-error" id="settings-background-exec-seconds-error">{settingsBackgroundError}</small>}
        <small>Applies when exec queues a durable background job. Default: 3,600 seconds (1 hour).</small>
        <label htmlFor="settings-interactive-session-limit">Concurrent interactive terminals</label>
        <input aria-describedby={settingsInteractiveError ? 'settings-interactive-session-limit-error' : undefined} aria-invalid={Boolean(settingsInteractiveError)} id="settings-interactive-session-limit" min="1" max="8" step="1" type="number" value={settingsInteractiveSessionLimit} onChange={(event) => { setSettingsInteractiveSessionLimit(event.target.value); setSettingsError(null); setSettingsStatus(null) }} />
        {settingsInteractiveError && <small className="field-error" id="settings-interactive-session-limit-error">{settingsInteractiveError}</small>}
        <small>Maximum active interactive terminals in one run. Default: 3. Lower values affect new starts without stopping existing terminals.</small>
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend>Goal ledger</legend>
        <label htmlFor="settings-goal-ledger-mode">Goal-ledger mode</label>
        <select id="settings-goal-ledger-mode" disabled={settingsSaving} value={settingsGoalLedgerMode} onChange={(event) => { setSettingsGoalLedgerMode(event.target.value as GoalLedgerDeploymentStatus['mode']); setSettingsError(null); setSettingsStatus(null) }}>
          <option value="disabled">Disabled</option>
          <option value="shadow">Shadow: observe without new guidance</option>
          <option value="active">Active: observe and guide</option>
          {runtimeSettings.goalLedgerMode === 'activeCanary' && <option value="activeCanary">Active for configured canaries</option>}
        </select>
        <small>Applies across this Harness installation after saving. Disabling or returning to Shadow stops new guidance; it does not erase guidance already present in conversation history.</small>
        <label><input checked={settingsGoalLedgerEnableThinking} disabled={settingsSaving} onChange={(event) => { setSettingsGoalLedgerEnableThinking(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Request thinking for goal-ledger analysis</label>
        <small>Used when the goal provider supports thinking. It can increase latency and consume response capacity.</small>
        <label htmlFor="settings-goal-ledger-max-tokens">Goal ledger token target</label>
        <div className="settings-input-suffix"><input aria-describedby={settingsGoalLedgerError ? 'settings-goal-ledger-max-tokens-help settings-goal-ledger-max-tokens-error' : 'settings-goal-ledger-max-tokens-help'} aria-invalid={Boolean(settingsGoalLedgerError)} id="settings-goal-ledger-max-tokens" min="1" max="131072" step="1" type="number" value={settingsGoalLedgerMaxTokens} onChange={(event) => { setSettingsGoalLedgerMaxTokens(event.target.value); setSettingsError(null); setSettingsStatus(null) }} /><span>tokens</span></div>
        <small id="settings-goal-ledger-max-tokens-help">Target for the rendered ledger, with 25% spillover. Supported main providers count the actual guidance carrier; native providers without exact counting use the same numeric bound as explicitly labeled UTF-8 safety bytes. Corrections preserve evidence if they fail. Delivery and retained context have separate limits.</small>
        {settingsGoalLedgerError && <small className="field-error" id="settings-goal-ledger-max-tokens-error">{settingsGoalLedgerError}</small>}
      </fieldset>
      <fieldset className="settings-timeouts">
        <legend>Background prompt-prefix reuse</legend>
        <p className="muted">Main conversation requests always request prefix reuse. On a llama.cpp server with at least two advertised slots, Harness pins main conversations to slot 0 and background generation to slot 1. These controls affect reuse within the background lane; disabling one does not reserve or protect a server slot. Providers with engine-wide automatic prefix caching, such as vLLM and TensorFold, may not support a per-request opt-out.</p>
        <label><input checked={settingsCompactionPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsCompactionPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse summarization and compaction prefixes</label>
        <small>Includes conversation, tool-pair, and goal-progress summaries.</small>
        <label><input checked={settingsGoalLedgerPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsGoalLedgerPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse goal-ledger prefixes</label>
        <small>Enabled by default; llama.cpp background work remains on its dedicated lane.</small>
        <label><input checked={settingsMemoryPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsMemoryPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse Memory Wiki prefixes</label>
        <small>Includes curation, durable-memory extraction, and wiki maintenance.</small>
        <label><input checked={settingsSkillLearningPromptCaching} disabled={settingsSaving} onChange={(event) => { setSettingsSkillLearningPromptCaching(event.target.checked); setSettingsError(null); setSettingsStatus(null) }} type="checkbox" /> Reuse skill-learning prefixes</label>
        <small>Enabled by default for repeated skill-learning work.</small>
      </fieldset>
      </div>
      <SkillModeSettings setting={settings.skillMode} />
      {settingsStatus && <p className="workspace-success" role="status">{settingsStatus}</p>}
      <button disabled={settingsSaving} type="submit">{settingsSaving ? 'Saving…' : 'Save runtime settings'}</button>
    </>}
    </form>
  )
}

const storageTime = (time: number) => new Date(time).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })

function StorageGovernanceCard({ settings }: { settings: SettingsController }) {
  const { storageError, storageLoading, storageStatus, loadStorageStatus } = settings
  // Measured when the section is shown (and on Refresh), not with every visit to Settings.
  useEffect(() => {
    void loadStorageStatus()
    // `loadStorageStatus` is a fresh closure per render of its owner; each mount reads once.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])
  const housekeeping = storageStatus?.housekeeping ? describeHousekeeping(storageStatus.housekeeping, storageTime) : null
  const due = (count: number, what: string) => count > 0 ? <small className="storage-due">{count.toLocaleString()} {what}</small> : null
  return (
    <section aria-busy={storageLoading} aria-labelledby="storage-governance-title" className={`${workspaceClasses.surface} storage-governance`}>
        <WorkspaceSurfaceHeader description="What Harness keeps for you, and what it cleans up by itself." title="Storage" titleId="storage-governance-title"
          actions={<button disabled={storageLoading} onClick={() => void loadStorageStatus()} type="button">{storageLoading ? 'Refreshing…' : 'Refresh'}</button>} />
        {storageLoading && !storageStatus && <p className="muted" role="status">Measuring storage…</p>}
        {storageError && <p className="error" role="alert">{storageError}</p>}
        {storageStatus && <>
          <p>Conversations, their attached files and Memory Wiki pages are never deleted automatically; they go only when you delete them. Housekeeping removes leftovers, and only once they are older than <strong>{storageStatus.minimumAgeDays} days</strong> (from before {new Date(storageStatus.eligibleBefore).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })}).</p>
          {housekeeping && <p>{housekeeping.schedule} {housekeeping.last}</p>}
          {housekeeping?.failure && <p className="storage-warning" role="status">{housekeeping.failure}</p>}
          <dl className="storage-metrics">
            <div><dt>Messages</dt><dd>{storageStatus.messageCount.toLocaleString()} · {compactByteCount(storageStatus.messageBytes)}</dd></div>
            <div><dt>Attached files</dt><dd>{storageStatus.attachedFileCount.toLocaleString()} · {compactByteCount(storageStatus.attachedFileBytes)}</dd></div>
            <div><dt>Memory Wiki</dt><dd>{storageStatus.wikiPageCount.toLocaleString()} pages · {compactByteCount(storageStatus.wikiBytes)}</dd></div>
            <div>
              <dt>Waiting for Dreaming</dt><dd>{storageStatus.dreamBacklog.toLocaleString()} messages</dd>
              <small>Not yet read into the Memory Wiki.</small>
            </div>
            <div>
              <dt>Memory search index</dt><dd>{storageStatus.semanticIndexCount.toLocaleString()} entries · {compactByteCount(storageStatus.semanticIndexBytes)}</dd>
              <small>What memory search looks through. An entry is retired once the Memory Wiki covers its message.</small>
              {due(storageStatus.eligibleSemanticIndexCount, 'due to retire')}
              {due(storageStatus.retiredSemanticIndexCount, 'retired so far')}
            </div>
            <div>
              <dt>Unsent files</dt><dd>{storageStatus.stagedFileCount.toLocaleString()} · {compactByteCount(storageStatus.stagedFileBytes)}</dd>
              <small>Uploaded or produced, never sent in a message.</small>
              {due(storageStatus.eligibleStagedFileCount, `due for removal (${compactByteCount(storageStatus.eligibleStagedFileBytes)})`)}
            </div>
            {storageStatus.pendingManagedCopyRetirements !== undefined && storageStatus.blockedManagedCopyRetirements !== undefined && storageStatus.pendingManagedCopyRetirements > 0 &&
              <div>
                <dt>File copies awaiting deletion</dt><dd>{storageStatus.pendingManagedCopyRetirements.toLocaleString()}</dd>
                <small>Removed unsent files whose copy on disk is still to be deleted.</small>
                {due(storageStatus.blockedManagedCopyRetirements, 'could not be deleted automatically; the server log names them')}
              </div>}
            <div>
              <dt>Channel message copies</dt><dd>{storageStatus.channelPayloadCount.toLocaleString()} · {compactByteCount(storageStatus.channelPayloadBytes)}</dd>
              <small>Incoming channel messages as they arrived; each message also stays in its conversation.</small>
              {due(storageStatus.eligibleChannelPayloadCount, 'due for removal')}
            </div>
            <div>
              <dt>Database</dt><dd>{compactByteCount(storageStatus.databaseBytes)}</dd>
              <small>The whole server, every account.</small>
            </div>
          </dl>
          <p className="storage-policy-note">Learned skills follow their own rule: one nobody has used for {storageStatus.minimumAgeDays} days is removed, and the Skill Library shows each skill’s date. Database backups and volume snapshots are not managed here.</p>
        </>}
    </section>
  )
}

function GoalLedgerDeployment({ status }: { status: GoalLedgerDeploymentStatus }) {
  const summary = goalLedgerDeploymentSummary(status)
  return <section className="goal-ledger-deployment" aria-labelledby="goal-ledger-deployment-title">
    <div>
      <strong id="goal-ledger-deployment-title">Goal ledger</strong>
      <span className={`status-chip${status.mode === 'disabled' ? '' : status.providerEligible ? ' reachable' : ' unavailable'}`}>{summary.chip}</span>
    </div>
    <p>{summary.description}</p>
    <small className={summary.blocked ? 'goal-ledger-blocked' : undefined} role={summary.blocked ? 'alert' : undefined}>{summary.provider}</small>
  </section>
}
