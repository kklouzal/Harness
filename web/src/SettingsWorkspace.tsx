import { lazy, memo, useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type ClipboardEvent, type Dispatch, type FormEvent, type Ref, type RefObject, type SetStateAction } from 'react'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { decodeHttpsAutomationStatus, httpsConfigurationBody } from './httpsAutomation.ts'
import { providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import {
  defaultPushPreferences,
  disablePush,
  enablePush,
  inspectPushState,
  readPushPreferences,
  updatePushPreferences,
  writePushPreferences,
  decodePushConfiguration,
  type PushConfiguration,
  type PushPreferences,
  type PushUiState,
} from './notifications.ts'
import {
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateSummaryTargetCharacters,
} from './runtimeSettings.ts'
import {
  providerDraft,
  decodeRegistryProviderStatus,
  providerStatusRequestIsCurrent,
  providerSupports,
  validateProviderDraft,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderRecord,
  type ProviderPluginDescriptor,
  type ProviderStatusRequestIdentity,
} from './providerRegistry.ts'
import type { ProviderModelCatalog } from './providerSelection.ts'
import type { ProviderDeletionPreview } from './providerDeletion.ts'
import { createProviderRegistryActions, createRuntimeSettingsActions } from './settingsActions.ts'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationCancellation,
  decodeProviderAuthenticationExpiredCancellation,
  decodeProviderAuthenticationRetired,
  decodeProviderAuthenticationPoll,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
  validateProviderAuthorizationCode,
  type ProviderAccount,
  type ProviderAuthenticationChallenge,
} from './providerAuth.ts'
import type { SettingsRegistryId, SettingsSectionId } from './workspaceNavigation.ts'
import { ApiError, api, jsonRequest, providerAuthenticationFailureMessage } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type {
  Agent,
  GoalLedgerDeploymentStatus,
  HttpsAutomationStatus,
  ProviderStatus,
  RegistryProviderStatus,
  RuntimeSettings,
  StorageGovernanceStatus,
} from './appTypes.ts'
import { LazyView } from './ViewLoading.tsx'
import { pollWhileVisible } from './visiblePolling.ts'
import { useSkillModeSetting } from './SkillModeSettings.tsx'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'

const SettingsPanel = lazy(() => import('./SettingsPanel.tsx').then((module) => ({ default: module.SettingsPanel })))

type WorkspaceProviderLogin = ProviderAuthenticationChallenge & { providerType: string; providerName: string }

// A UI transport resource bound, not a promise about native login completion.
// A lost start receipt is reconciled by account refresh and server-owned expiry;
// a cancelled fetch does not establish that the native session has settled.
const providerAuthenticationTransportTimeoutMilliseconds = 60_000
class ProviderAuthenticationTransportTimeout extends Error { }

async function requestProviderAuthentication(path: string, method: 'POST' | 'DELETE', onAcknowledged?: () => void, body?: unknown): Promise<unknown> {
  const controller = new AbortController()
  const timeout = window.setTimeout(() => controller.abort(), providerAuthenticationTransportTimeoutMilliseconds)
  try {
    const request = body === undefined ? { method } : jsonRequest(body, method)
    return await api<unknown>(path, { ...request, signal: controller.signal, keepalive: method === 'DELETE' }, onAcknowledged)
  } catch (error) {
    if (controller.signal.aborted) throw new ProviderAuthenticationTransportTimeout()
    throw error
  } finally {
    window.clearTimeout(timeout)
  }
}

type SettingsSection = SettingsSectionId
type SettingsRegistry = SettingsRegistryId

const SETTINGS_SECTION_PRESENTATION: Record<SettingsSection, { title: string; description: string }> = {
  connections: {
    title: 'Connections',
    description: 'Accounts, browser trust, and attention preferences.',
  },
  channels: {
    title: 'Channels',
    description: 'External accounts, authentication, and default-deny routing.',
  },
  mcp: {
    title: 'MCP servers',
    description: 'Remote MCP servers whose tools your agents can use.',
  },
  runtime: {
    title: 'Runtime',
    description: 'Context allocation and native command limits.',
  },
  'web-search': {
    title: 'Web Search',
    description: 'Owner-wide Brave search, protected credentials, and access defaults.',
  },
  commands: {
    title: 'Commands',
    description: 'Owner-wide slash-command templates for every conversation.',
  },
  'language-packs': {
    title: 'Language packs',
    description: 'Language servers, formatters and toolchains installed onto the shared tools volume.',
  },
  storage: {
    title: 'Storage',
    description: 'Durable data usage and housekeeping policy.',
  },
  rules: {
    title: 'Rules',
    description: 'Deny rules for tools, shell commands and paths, by scope.',
  },
}

export type SettingsWorkspaceHandle = {
  /** Reload runtime, HTTPS and storage status when the Settings view is opened. */
  open(): void
  /** Show Settings → Rules limited to the global rules and one project's rules. */
  openProjectRules(project: RulesProjectFilter): void
}

export type RulesProjectFilter = { id: string; name: string }

type SettingsWorkspaceProps = {
  /** Whether the Settings view is shown. Hidden, the owner keeps provider drafts
   * and sign-in state while its live status requests and polling stop. */
  active: boolean
  channelBindingsActive: boolean
  controls: WorkspaceControls
  agents: Agent[]
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  providersLoading: boolean
  setProvidersLoading: Dispatch<SetStateAction<boolean>>
  providerLoadGenerationRef: RefObject<number>
  loadProviders: (signal?: AbortSignal) => Promise<boolean>
  providerError: string | null
  setProviderError: Dispatch<SetStateAction<string | null>>
  providerStatus: ProviderStatus | null
  runtimeSettings: RuntimeSettings | null
  settingsSection: SettingsSection
  setSettingsSection: Dispatch<SetStateAction<SettingsSection>>
  settingsRegistry: SettingsRegistry
  setSettingsRegistry: Dispatch<SetStateAction<SettingsRegistry>>
  selectedSettingsProviderId: string | null
  setSelectedSettingsProviderId: Dispatch<SetStateAction<string | null>>
  selectedSettingsProviderIdRef: RefObject<string | null>
  ref?: Ref<SettingsWorkspaceHandle>
}

/** Owner of settings drafts, provider registry edits, sign-in, HTTPS, storage and
 * notification state. The view itself is a lazily loaded SettingsPanel. */
export const SettingsWorkspace = memo(function SettingsWorkspace(props: SettingsWorkspaceProps) {
  const settings = useSettingsController(props)
  const visible = props.active || props.channelBindingsActive
  const [visited, setVisited] = useState(visible)
  const initialized = useRef(false)
  useEffect(() => { if (visible) setVisited(true) }, [visible])
  const open = useStableCallback(() => {
    initialized.current = true
    void settings.loadRuntimeSettings()
    void settings.loadHttpsAutomation()
    void settings.loadStorageStatus()
  })
  const openProjectRules = useStableCallback((project: RulesProjectFilter) => settings.openProjectRules(project))
  useImperativeHandle(props.ref, () => ({ open, openProjectRules }), [open, openProjectRules])
  useEffect(() => {
    // A direct/restored Settings route has no navigation click to call open().
    // Normal navigation already initializes synchronously through that handle.
    if (props.active && !initialized.current) open()
  }, [props.active, open])
  if (!visited && !visible) return null
  // Keep the shared channel owner mounted across both configuration surfaces.
  // The wrapper also hides a retained lazy-load failure outside these pages.
  return <div className="configuration-workspaces" hidden={!visible}>
    <LazyView label={props.channelBindingsActive ? 'Channel Bindings' : 'Settings'}>
      <SettingsPanel active={props.active} bindingsActive={props.channelBindingsActive} settings={settings} />
    </LazyView>
  </div>
})

export type SettingsController = ReturnType<typeof useSettingsController>

function useSettingsController({
  active, controls, agents, providers, providerPlugins, providersLoading, setProvidersLoading,
  providerLoadGenerationRef, loadProviders, providerError, setProviderError, providerStatus, runtimeSettings,
  settingsSection, setSettingsSection, settingsRegistry, setSettingsRegistry, selectedSettingsProviderId,
  setSelectedSettingsProviderId, selectedSettingsProviderIdRef,
}: SettingsWorkspaceProps) {
  const {
    selectedAgentIdRef, setConversations, setContextEstimate, setProviderStatus, setRuntimeSettings,
    acknowledgeContextControlChange, openChannelConversation,
  } = controls
  const [rulesProjectFilter, setRulesProjectFilter] = useState<RulesProjectFilter | null>(null)
  // Owned here, not by the runtime form, which unmounts while Settings reloads or shows another section.
  const skillMode = useSkillModeSetting(acknowledgeContextControlChange)
  const [settingsTokens, setSettingsTokens] = useState('')
  const [settingsPercentage, setSettingsPercentage] = useState('')
  const [settingsForegroundExecSeconds, setSettingsForegroundExecSeconds] = useState('')
  const [settingsBackgroundExecSeconds, setSettingsBackgroundExecSeconds] = useState('')
  const [settingsInteractiveSessionLimit, setSettingsInteractiveSessionLimit] = useState('')
  const [settingsArchiveSummaryCharacters, setSettingsArchiveSummaryCharacters] = useState('')
  const [settingsRecentSummaryCharacters, setSettingsRecentSummaryCharacters] = useState('')
  const [settingsGoalLedgerMaxTokens, setSettingsGoalLedgerMaxTokens] = useState('')
  const [settingsGoalLedgerMode, setSettingsGoalLedgerMode] = useState<GoalLedgerDeploymentStatus['mode']>('disabled')
  const [settingsGoalLedgerEnableThinking, setSettingsGoalLedgerEnableThinking] = useState(false)
  const [settingsCompactionEnableThinking, setSettingsCompactionEnableThinking] = useState(false)
  const [settingsGoalLedgerPromptCaching, setSettingsGoalLedgerPromptCaching] = useState(false)
  const [settingsCompactionPromptCaching, setSettingsCompactionPromptCaching] = useState(false)
  const [settingsMemoryPromptCaching, setSettingsMemoryPromptCaching] = useState(false)
  const [settingsSkillLearningPromptCaching, setSettingsSkillLearningPromptCaching] = useState(false)
  const [settingsLoading, setSettingsLoading] = useState(false)
  const [settingsSaving, setSettingsSaving] = useState(false)
  const settingsRequestGenerationRef = useRef(0)
  const settingsWritePendingRef = useRef(false)
  const settingsDraftGenerationRef = useRef(0)
  const settingsDraftPopulatedGenerationRef = useRef(0)
  const [settingsError, setSettingsError] = useState<string | null>(null)
  const [settingsStatus, setSettingsStatus] = useState<string | null>(null)
  const [httpsAutomation, setHttpsAutomation] = useState<HttpsAutomationStatus | null>(null)
  const [httpsHostname, setHttpsHostname] = useState('')
  const [httpsCompanionHostname, setHttpsCompanionHostname] = useState('')
  const [httpsLoading, setHttpsLoading] = useState(false)
  const [httpsSaving, setHttpsSaving] = useState(false)
  const [httpsError, setHttpsError] = useState<string | null>(null)
  const [httpsNotice, setHttpsNotice] = useState<string | null>(null)
  const httpsReadGenerationRef = useRef(0)
  const httpsReadAbortRef = useRef<AbortController | null>(null)
  const httpsWritePendingRef = useRef(false)
  const httpsMountedRef = useRef(true)
  const [pushConfiguration, setPushConfiguration] = useState<PushConfiguration | null>(null)
  const [pushPreferences, setPushPreferences] = useState<PushPreferences>(() => {
    try { return readPushPreferences(localStorage) } catch { return defaultPushPreferences }
  })
  const [pushState, setPushState] = useState<PushUiState>('checking')
  const [pushBusy, setPushBusy] = useState(false)
  const [pushStatus, setPushStatus] = useState<string | null>(null)
  const [storageStatus, setStorageStatus] = useState<StorageGovernanceStatus | null>(null)
  const [storageLoading, setStorageLoading] = useState(false)
  const [storageError, setStorageError] = useState<string | null>(null)
  const storageRequestGenerationRef = useRef(0)
  const storageAbortRef = useRef<AbortController | null>(null)
  const [providerAccount, setProviderAccount] = useState<ProviderAccount | null>(null)
  const [providerAccountLoading, setProviderAccountLoading] = useState(false)
  const [providerAccountError, setProviderAccountError] = useState<string | null>(null)
  const [providerAccountRevision, setProviderAccountRevision] = useState(0)
  const [providerLogin, setProviderLogin] = useState<WorkspaceProviderLogin | null>(null)
  const [providerLoginStarting, setProviderLoginStarting] = useState(false)
  const [providerLoginCancelling, setProviderLoginCancelling] = useState(false)
  const [providerLoginError, setProviderLoginError] = useState<string | null>(null)
  const [providerAuthorizationCode, setProviderAuthorizationCode] = useState('')
  const [providerCodeSubmission, setProviderCodeSubmission] = useState<'idle' | 'submitting' | 'accepted' | 'uncertain'>('idle')
  const providerAuthorizationCodeInputRef = useRef<HTMLInputElement | null>(null)
  const providerCodeGenerationRef = useRef(0)
  const [authenticationPluginType, setAuthenticationPluginType] = useState<string | null>(null)
  const providerAccountGenerationRef = useRef(0)
  const providerAccountRegistryRefreshRef = useRef<Readonly<{ providerType: string }> | null>(null)
  const providerLoginGenerationRef = useRef(0)
  const providerStartGenerationRef = useRef(0)
  const providerCancelGenerationRef = useRef(0)
  const providerLoginRef = useRef<WorkspaceProviderLogin | null>(null)
  const providerAuthenticationMountedRef = useRef(true)
  const providerPollAbortRef = useRef<AbortController | null>(null)
  const activeRef = useRef(active)
  const [providerMutation, setProviderMutation] = useState<string | null>(null)
  const [providerRemovalReview, setProviderRemovalReview] = useState<ProviderDeletionPreview | null>(null)
  const [goalLedgerDeploymentError, setGoalLedgerDeploymentError] = useState<string | null>(null)
  const providerMutationPendingRef = useRef(false)
  const providerEditorGenerationRef = useRef(0)
  const [providerNotice, setProviderNotice] = useState<string | null>(null)
  const [providerFormMode, setProviderFormMode] = useState<'closed' | 'add' | 'edit'>('closed')
  const [editingProviderId, setEditingProviderId] = useState<string | null>(null)
  const [providerForm, setProviderForm] = useState<ProviderDraft>(() => providerDraft(undefined, []))
  const providerFormRef = useRef(providerForm)
  const providerDiscoveryRequestRef = useRef<{ generation: number; source: ProviderDiscoverySource } | null>(null)
  const providerDiscoveryAbortRef = useRef<AbortController | null>(null)
  const [providerFormErrors, setProviderFormErrors] = useState<ProviderDraftErrors>({})
  const [providerModelCatalog, setProviderModelCatalog] = useState<ProviderModelCatalog | null>(null)
  const [providerModelCatalogLoading, setProviderModelCatalogLoading] = useState(false)
  const [providerDiscoveryConnectionStatus, setProviderDiscoveryConnectionStatus] = useState<string | null>(null)
  const providerFormReturnFocusRef = useRef<HTMLElement | null>(null)
  const [goalLedgerDeployment, setGoalLedgerDeployment] = useState<GoalLedgerDeploymentStatus | null>(null)
  const [registryProviderStatus, setRegistryProviderStatus] = useState<RegistryProviderStatus | null>(null)
  const [registryStatusLoading, setRegistryStatusLoading] = useState(false)
  const [registryStatusRefreshRevision, setRegistryStatusRefreshRevision] = useState(0)
  const registryStatusRequestGenerationRef = useRef(0)
  const registryStatusRequestRef = useRef<ProviderStatusRequestIdentity | null>(null)
  const registryStatusAbortRef = useRef<AbortController | null>(null)

  const selectedRegistryProvider = providers.find((provider) => provider.id === selectedSettingsProviderId) ?? null
  const settingsSectionPresentation = SETTINGS_SECTION_PRESENTATION[settingsSection]
  const selectedRegistryPlugin = providerPlugins.find(
    (plugin) => plugin.type === selectedRegistryProvider?.type,
  )
  const authenticationPlugins = providerPlugins.filter((plugin) =>
    providerSupports(plugin, 'interactiveAuthentication'))
  const providerFormPlugin = providerPlugins.find((plugin) => plugin.type === providerForm.type)
  const authenticationScopedToProvider = providerFormMode !== 'closed' || selectedRegistryProvider !== null
  const scopedAuthenticationPlugin = providerFormMode !== 'closed' ? providerFormPlugin : selectedRegistryPlugin
  const authenticationPlugin = authenticationScopedToProvider
    ? authenticationPlugins.find((plugin) => plugin.type === scopedAuthenticationPlugin?.type)
    : authenticationPlugins.find((plugin) => plugin.type === authenticationPluginType) ?? authenticationPlugins[0]
  const selectedProviderFormModel = providerModelCatalog?.models.find((model) => model.id === providerForm.model) ?? null
  const visibleProviderFormErrors = Object.keys(providerFormErrors).length > 0
    ? validateProviderDraft(providerForm, providerPlugins)
    : providerFormErrors
  const settingsTokenError = validateReservedCompletionTokens(
    Number(settingsTokens), providerStatus?.contextMaximum ?? null)
  const settingsForegroundError = validateExecTimeoutSeconds(
    Number(settingsForegroundExecSeconds), 'foreground')
  const settingsBackgroundError = validateExecTimeoutSeconds(
    Number(settingsBackgroundExecSeconds), 'background')
  const settingsInteractiveError = validateInteractiveSessionLimit(
    Number(settingsInteractiveSessionLimit))
  const settingsArchiveError = validateSummaryTargetCharacters(
    Number(settingsArchiveSummaryCharacters), 'archive')
  const settingsRecentError = validateSummaryTargetCharacters(
    Number(settingsRecentSummaryCharacters), 'recent')
    ?? (Number(settingsRecentSummaryCharacters) < Number(settingsArchiveSummaryCharacters)
      ? 'The recent summary target must be greater than or equal to the archive target.'
      : null)
  const settingsGoalLedgerError = validateGoalLedgerMaxTokens(Number(settingsGoalLedgerMaxTokens))
  const settingsValidation = settingsTokenError
    ?? settingsForegroundError
    ?? settingsBackgroundError
    ?? settingsInteractiveError
    ?? settingsArchiveError
    ?? settingsRecentError
    ?? settingsGoalLedgerError
  const settingsValidationTarget = settingsTokenError
    ? 'settings-reserve-tokens'
    : settingsForegroundError
      ? 'settings-foreground-exec-seconds'
      : settingsBackgroundError
        ? 'settings-background-exec-seconds'
        : settingsInteractiveError
          ? 'settings-interactive-session-limit'
          : settingsArchiveError
            ? 'settings-archive-summary-characters'
            : settingsRecentError
              ? 'settings-recent-summary-characters'
              : settingsGoalLedgerError
                ? 'settings-goal-ledger-max-tokens'
                : null
  const providerAuthorizationCodeError = validateProviderAuthorizationCode(providerAuthorizationCode)

  useLayoutEffect(() => {
    // Account/challenge state belongs to the plugin, not a provider draft. End
    // its outstanding requests before a different plugin can render that state.
    const previousLogin = providerLoginRef.current
    providerLoginRef.current = null
    if (previousLogin) void cancelPreviousProviderLogin(previousLogin)
    providerPollAbortRef.current?.abort()
    providerPollAbortRef.current = null
    providerAccountGenerationRef.current += 1
    providerAccountRegistryRefreshRef.current = null
    providerStartGenerationRef.current += 1
    providerCancelGenerationRef.current += 1
    providerLoginGenerationRef.current += 1
    setProviderAccount(null)
    setProviderAccountLoading(Boolean(authenticationPlugin) && activeRef.current)
    setProviderAccountError(null)
    setProviderLogin(null)
    setProviderLoginError(null)
    setProviderLoginStarting(false)
    setProviderLoginCancelling(false)
  }, [authenticationPlugin?.type])

  useLayoutEffect(() => {
    providerLoginRef.current = providerLogin
  }, [providerLogin])

  useLayoutEffect(() => {
    clearProviderAuthorizationCode()
    providerCodeGenerationRef.current += 1
    setProviderCodeSubmission('idle')
  }, [providerLogin?.loginId, providerLogin?.providerType])

  useLayoutEffect(() => {
    clearProviderAuthorizationCode()
    providerCodeGenerationRef.current += 1
    if (!active && providerCodeSubmission === 'submitting') setProviderCodeSubmission('uncertain')
  }, [active])

  useLayoutEffect(() => {
    providerAuthenticationMountedRef.current = true
    return () => {
      providerAuthenticationMountedRef.current = false
      providerStartGenerationRef.current += 1
      providerCancelGenerationRef.current += 1
      providerCodeGenerationRef.current += 1
      if (providerAuthorizationCodeInputRef.current) providerAuthorizationCodeInputRef.current.value = ''
      const login = providerLoginRef.current
      providerLoginRef.current = null
      if (login) void cancelPreviousProviderLogin(login)
    }
  }, [])

  useLayoutEffect(() => {
    providerFormRef.current = providerForm
    activeRef.current = active
  })

  useEffect(() => {
    const request = providerDiscoveryRequestRef.current
    if (request && (providerFormMode === 'closed' || request.generation !== providerEditorGenerationRef.current
        || !providerDiscoverySourceMatches(request.source, providerForm))) {
      providerDiscoveryAbortRef.current?.abort()
      providerDiscoveryAbortRef.current = null
      providerDiscoveryRequestRef.current = null
      setProviderModelCatalogLoading(false)
    }
  }, [providerForm, providerFormMode])

  useEffect(() => () => {
    providerDiscoveryAbortRef.current?.abort()
    providerDiscoveryRequestRef.current = null
    storageAbortRef.current?.abort()
  }, [])

  useEffect(() => {
    let stopped = false
    api<unknown>('/api/push/configuration')
      .then(async (value) => {
        if (stopped) return
        let configuration: PushConfiguration
        try {
          configuration = decodePushConfiguration(value)
        } catch (error) {
          setPushState('error')
          setPushStatus(error instanceof Error ? error.message : 'Desktop notification configuration is invalid.')
          return
        }
        setPushConfiguration(configuration)
        try {
          const state = await inspectPushState(configuration, pushPreferences)
          if (!stopped) setPushState(state)
        } catch {
          if (!stopped) setPushState('error')
        }
      })
      .catch(() => {
        if (!stopped) setPushState('unavailable')
      })
    return () => { stopped = true }
  }, [])

  useEffect(() => {
    if (!active || !selectedSettingsProviderId
        || !providerSupports(selectedRegistryPlugin, 'health')) {
      registryStatusAbortRef.current?.abort()
      registryStatusAbortRef.current = null
      registryStatusRequestRef.current = null
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
      return
    }
    const request = {
      generation: ++registryStatusRequestGenerationRef.current,
      providerId: selectedSettingsProviderId,
    }
    const controller = new AbortController()
    registryStatusRequestRef.current = request
    registryStatusAbortRef.current = controller
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    api<unknown>(`/api/providers/${encodeURIComponent(selectedSettingsProviderId)}/status`, { signal: controller.signal })
      .then((value) => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        // Rejects a response for another provider as well as a malformed one.
        setRegistryProviderStatus(decodeRegistryProviderStatus(value, request.providerId))
      })
      .catch((error) => {
        if (controller.signal.aborted || !providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setProviderError(error instanceof Error ? error.message : 'Provider status could not be loaded.')
      })
      .finally(() => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setRegistryStatusLoading(false)
      })
    return () => {
      controller.abort()
      if (registryStatusRequestRef.current?.generation === request.generation) {
        registryStatusRequestRef.current = null
      }
      if (registryStatusAbortRef.current === controller) registryStatusAbortRef.current = null
    }
  }, [active, selectedSettingsProviderId, selectedRegistryPlugin?.capabilities, registryStatusRefreshRevision])

  useEffect(() => {
    const generation = ++providerAccountGenerationRef.current
    if (!active) {
      providerStartGenerationRef.current += 1
      providerPollAbortRef.current?.abort()
      providerPollAbortRef.current = null
      setProviderAccountLoading(false)
      setProviderLoginStarting(false)
      return
    }
    const controller = new AbortController()
    setProviderAccountLoading(true)
    setProviderAccountError(null)
    if (!authenticationPlugin) {
      setProviderAccountLoading(false)
      setProviderAccount(null)
      return
    }
    // A settled interaction can still have changed native credentials. Refresh
    // registry and account independently; the same controller scopes both reads.
    const registryRefreshOwner = providerAccountRegistryRefreshRef.current
    const refreshRegistry = registryRefreshOwner?.providerType === authenticationPlugin.type
    if (refreshRegistry) {
      void loadProviders(controller.signal).then((published) => {
        if (published && !controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)
          && providerAccountRegistryRefreshRef.current === registryRefreshOwner) providerAccountRegistryRefreshRef.current = null
      }, () => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          setProviderError('The provider registry could not be refreshed after sign-in. Refresh account status to retry.')
        }
      })
    }
    void api<unknown>(`/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication`, { signal: controller.signal })
      .then((response) => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          const account = decodeProviderAccount(response)
          setProviderAccount(account)
          if (account.authenticated && !refreshRegistry) void loadProviders(controller.signal)
        }
      })
      .catch(() => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          setProviderAccount(null)
          setProviderAccountError(`${authenticationPlugin.displayName} account status is temporarily unavailable. Please retry.`)
        }
      })
      .finally(() => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          setProviderAccountLoading(false)
        }
      })
    return () => controller.abort()
  }, [active, providerAccountRevision, authenticationPlugin?.type])

  useEffect(() => {
    const generation = ++providerLoginGenerationRef.current
    if (!active || !providerLogin || providerLoginCancelling || providerLogin.providerType !== authenticationPlugin?.type) return
    const controller = new AbortController()
    providerPollAbortRef.current = controller
    const stopWithError = (message: string, settled = false) => {
      if (!providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      if (settled) {
        refreshSettledProviderAuthentication(providerLogin)
        providerLoginRef.current = null
        setProviderLogin(null)
      }
      setProviderLoginError(message)
    }
    const stopForExpiredCode = () => {
      if (!providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      setProviderLoginError((current) => current ?? `This ${authenticationPlugin?.displayName ?? 'provider'} sign-in code expired. Cancel this sign-in before starting again.`)
      controller.abort()
    }
    // One long-poll of the device sign-in. A terminal outcome aborts the
    // controller, which ends the polling; it never rejects.
    const poll = async () => {
      if (controller.signal.aborted || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      if (providerAuthenticationIsExpired(providerLogin.expiresAt, Date.now())) {
        stopForExpiredCode()
        return
      }
      try {
        const response = await api<unknown>(
          `/api/provider-plugins/${encodeURIComponent(authenticationPlugin?.type ?? '')}/authentication/login/${encodeURIComponent(providerLogin.loginId)}?waitSeconds=${providerLogin.maxWaitSeconds}`,
          { signal: controller.signal },
        )
        if (controller.signal.aborted || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
        const completion = decodeProviderAuthenticationPoll(response)
        if (completion.status === 'succeeded') {
          refreshSettledProviderAuthentication(providerLogin)
          providerLoginRef.current = null
          setProviderLogin(null)
          setProviderLoginError(null)
          controller.abort()
          return
        }
        if (completion.status === 'failed') {
          stopWithError(completion.error ?? `${authenticationPlugin?.displayName ?? 'Provider'} sign-in was not completed. Start again.`, true)
          controller.abort()
          return
        }
        if (providerAuthenticationIsExpired(completion.expiresAt, Date.now())) {
          stopForExpiredCode()
        }
      } catch (error) {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) {
          let retired: 'expired' | 'cancelled' | null = null
          if (error instanceof ApiError && error.status === 410) {
            try { retired = decodeProviderAuthenticationRetired(error.details) } catch { /* Remain uncertain without a valid terminal receipt. */ }
          }
          stopWithError(retired
            ? `${authenticationPlugin?.displayName ?? 'Provider'} sign-in ${retired === 'expired' ? 'code expired' : 'was cancelled'}. Check the refreshed account details before trying again.`
            : `${authenticationPlugin?.displayName ?? 'Provider'} sign-in status could not be checked. Cancel this sign-in before starting again.`, retired !== null)
          controller.abort()
        }
      }
    }
    // Paused while this tab is hidden (the user is usually on the verification
    // page); returning to it polls at once.
    pollWhileVisible(poll, () => providerLogin.pollIntervalSeconds * 1000, controller.signal)
    return () => {
      controller.abort()
      if (providerPollAbortRef.current === controller) providerPollAbortRef.current = null
    }
  }, [active, providerLogin, providerLoginCancelling, authenticationPlugin?.type])

  async function enableDesktopNotifications() {
    if (!pushConfiguration || pushBusy) return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await enablePush(pushConfiguration, pushPreferences)
      setPushState('enabled')
      setPushStatus('Desktop notifications enabled for this browser.')
    } catch (error) {
      setPushState('Notification' in window && Notification.permission === 'denied'
        ? 'denied' : 'error')
      setPushStatus(error instanceof Error ? error.message : 'Desktop notifications could not be enabled.')
    } finally {
      setPushBusy(false)
    }
  }

  async function disableDesktopNotifications() {
    if (pushBusy) return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await disablePush()
      setPushState('disabled')
      setPushStatus('Desktop notifications disabled for this browser.')
    } catch (error) {
      setPushState('error')
      setPushStatus(error instanceof Error ? error.message : 'Desktop notifications could not be disabled.')
    } finally {
      setPushBusy(false)
    }
  }

  async function saveDesktopNotificationPreferences(next: PushPreferences) {
    setPushPreferences(next)
    try { writePushPreferences(localStorage, next) } catch { /* Settings still apply this session. */ }
    if (pushState !== 'enabled') return
    setPushBusy(true)
    setPushStatus(null)
    try {
      await updatePushPreferences(next)
      setPushStatus('Notification preferences saved.')
    } catch (error) {
      setPushState('error')
      setPushStatus(error instanceof Error ? error.message : 'Notification preferences could not be saved.')
    } finally {
      setPushBusy(false)
    }
  }

  async function loadHttpsAutomation() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    httpsReadAbortRef.current?.abort()
    const controller = new AbortController()
    httpsReadAbortRef.current = controller
    const isCurrent = latestRequestGuard(httpsReadGenerationRef, controller.signal)
    setHttpsLoading(true)
    setHttpsError(null)
    try {
      const loaded = decodeHttpsAutomationStatus(await api<unknown>('/api/https', { signal: controller.signal }))
      if (!httpsMountedRef.current || !isCurrent()) return
      setHttpsAutomation(loaded)
      setHttpsNotice(null)
      if (loaded.hostname) setHttpsHostname(loaded.hostname)
      setHttpsCompanionHostname(loaded.companion?.hostname ?? '')
    } catch (error) {
      if (httpsMountedRef.current && isCurrent())
        setHttpsError(error instanceof Error ? error.message : 'Automatic HTTPS status could not be loaded.')
    } finally {
      if (httpsMountedRef.current && isCurrent()) {
        httpsReadAbortRef.current = null
        setHttpsLoading(false)
      }
    }
  }

  function invalidateHttpsRead() {
    httpsReadGenerationRef.current += 1
    httpsReadAbortRef.current?.abort()
    httpsReadAbortRef.current = null
    setHttpsLoading(false)
  }

  useEffect(() => {
    httpsMountedRef.current = true
    return () => {
      httpsMountedRef.current = false
      httpsReadGenerationRef.current += 1
      httpsReadAbortRef.current?.abort()
      httpsReadAbortRef.current = null
    }
  }, [])

  async function configureHttps(event: FormEvent) {
    event.preventDefault()
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    const hostname = httpsHostname.trim()
    if (!hostname) { setHttpsError('Enter a DNS hostname.'); return }
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', jsonRequest(httpsConfigurationBody(hostname, httpsCompanionHostname, httpsAutomation), 'PUT'), () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS configuration request acknowledged. Current configuration and certificate readiness are unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname(updated.hostname ?? hostname)
      setHttpsCompanionHostname(updated.companion?.hostname ?? '')
      setHttpsNotice(updated.state === 'ready'
        ? 'Managed HTTPS is ready.'
        : 'Hostname saved. cert-manager is issuing the certificate; refresh status shortly.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS configuration request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be configured.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function disableHttps() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', { method: 'DELETE' }, () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS disable request acknowledged. Current configuration is unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname('')
      setHttpsCompanionHostname('')
      setHttpsNotice('Managed HTTPS is disabled. The private CA was retained for trust continuity.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS disable request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be disabled.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function loadStorageStatus() {
    storageAbortRef.current?.abort()
    const controller = new AbortController()
    storageAbortRef.current = controller
    const current = latestRequestGuard(storageRequestGenerationRef, controller.signal)
    setStorageLoading(true)
    setStorageError(null)
    try {
      const status = readStorageGovernanceStatus(await api<unknown>('/api/storage', { signal: controller.signal }))
      if (current()) setStorageStatus(status)
    } catch (error) {
      if (!current()) return
      setStorageStatus(null)
      setStorageError(error instanceof Error ? error.message : 'Storage status could not be loaded.')
    } finally {
      if (current()) setStorageLoading(false)
    }
  }

  async function startProviderLogin() {
    if (providerLoginStarting || providerLogin || !authenticationPlugin || !activeRef.current) return
    const generation = ++providerStartGenerationRef.current
    let acknowledged = false
    setProviderLoginStarting(true)
    setProviderLoginError(null)
    try {
      const login = decodeProviderAuthenticationChallenge(await requestProviderAuthentication(
        `/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication/login`, 'POST', () => { acknowledged = true }))
      const ownedLogin = { ...login, providerType: authenticationPlugin.type, providerName: authenticationPlugin.displayName }
      // A changed view must still consume the POST receipt: aborting fetch can
      // lose the public ID of an already-created native login session.
      if (generation !== providerStartGenerationRef.current || !activeRef.current || !providerAuthenticationMountedRef.current) {
        await cancelPreviousProviderLogin(ownedLogin)
        return
      }
      // Publish ownership before scheduling React state. A coalesced plugin
      // switch/unmount can run before the challenge's layout effect commits.
      providerLoginRef.current = ownedLogin
      setProviderLogin(ownedLogin)
    } catch (error) {
      const uncertainMessage = error instanceof ProviderAuthenticationTransportTimeout
        ? `${authenticationPlugin.displayName} sign-in request timed out. It may still be active until its code expires. Refresh account status before trying again.`
        : acknowledged ? `${authenticationPlugin.displayName} sign-in returned an invalid receipt. It may still be active until its code expires. Refresh account status before trying again.`
          : !(error instanceof ApiError) ? `${authenticationPlugin.displayName} sign-in receipt could not be received. It may still be active until its code expires. Refresh account status before trying again.`
            : null
      if (generation === providerStartGenerationRef.current && activeRef.current && providerAuthenticationMountedRef.current) {
        setProviderLoginError(uncertainMessage ?? providerAuthenticationFailureMessage(authenticationPlugin.displayName, error))
      } else if (uncertainMessage && providerAuthenticationMountedRef.current) {
        setProviderError(uncertainMessage)
      }
    } finally {
      if (generation === providerStartGenerationRef.current) {
        if (activeRef.current && providerAuthenticationMountedRef.current) setProviderLoginStarting(false)
      }
    }
  }

  async function requestProviderLoginCancellation(login: WorkspaceProviderLogin) {
    try {
      return decodeProviderAuthenticationCancellation(await requestProviderAuthentication(
        `/api/provider-plugins/${encodeURIComponent(login.providerType)}/authentication/login/${encodeURIComponent(login.loginId)}`,
        'DELETE',
      ))
    } catch (error) {
      if (error instanceof ApiError && error.status === 410) return decodeProviderAuthenticationExpiredCancellation(error.details)
      throw error
    }
  }

  async function cancelPreviousProviderLogin(login: WorkspaceProviderLogin) {
    try {
      await requestProviderLoginCancellation(login)
    } catch {
      if (providerAuthenticationMountedRef.current) setProviderError(
        `The previous ${login.providerName} sign-in could not be cancelled. It may remain active until its code expires.`)
    }
  }

  async function cancelProviderLogin() {
    if (!providerLogin || providerLoginCancelling) return
    const generation = ++providerCancelGenerationRef.current
    providerPollAbortRef.current?.abort()
    providerPollAbortRef.current = null
    providerLoginGenerationRef.current += 1
    providerCodeGenerationRef.current += 1
    clearProviderAuthorizationCode()
    setProviderLoginCancelling(true)
    setProviderLoginError(null)
    try {
      await requestProviderLoginCancellation(providerLogin)
      if (generation !== providerCancelGenerationRef.current || !providerAuthenticationMountedRef.current) return
      refreshSettledProviderAuthentication(providerLogin)
      providerLoginRef.current = null
      setProviderLogin(null)
    } catch {
      if (generation === providerCancelGenerationRef.current && providerAuthenticationMountedRef.current) setProviderLoginError(
        `${providerLogin.providerName} sign-in could not be cancelled. Please retry cancellation before starting another sign-in.`)
    } finally {
      if (generation === providerCancelGenerationRef.current && providerAuthenticationMountedRef.current) setProviderLoginCancelling(false)
    }
  }

  function refreshSettledProviderAuthentication(login: WorkspaceProviderLogin) {
    if (!providerAuthenticationMountedRef.current || providerLoginRef.current !== login) return
    providerAccountRegistryRefreshRef.current = { providerType: login.providerType }
    setProviderAccountRevision((revision) => revision + 1)
  }

  function clearProviderAuthorizationCode() {
    if (providerAuthorizationCodeInputRef.current) providerAuthorizationCodeInputRef.current.value = ''
    setProviderAuthorizationCode('')
  }

  function pasteProviderAuthorizationCode(event: ClipboardEvent<HTMLInputElement>) {
    const error = validateProviderAuthorizationCode(event.clipboardData.getData('text'))
    if (error) {
      event.preventDefault()
      clearProviderAuthorizationCode()
      setProviderLoginError(error)
    }
  }

  async function submitProviderAuthorizationCode(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const login = providerLogin
    if (!login || login.flowKind !== 'browserAuthorizationCode' || providerLoginCancelling || providerCodeSubmission !== 'idle'
      || !activeRef.current || validateProviderAuthorizationCode(providerAuthorizationCode)) return
    const authorizationCode = providerAuthorizationCode
    clearProviderAuthorizationCode()
    const generation = ++providerCodeGenerationRef.current
    setProviderCodeSubmission('submitting')
    setProviderLoginError(null)
    const current = () => generation === providerCodeGenerationRef.current && providerAuthenticationMountedRef.current
      && activeRef.current && providerLoginRef.current === login
    try {
      const completion = decodeProviderAuthenticationPoll(await requestProviderAuthentication(
        `/api/provider-plugins/${encodeURIComponent(login.providerType)}/authentication/login/${encodeURIComponent(login.loginId)}/code`,
        'POST', undefined, { authorizationCode }))
      if (!current()) return
      if (completion.status === 'pending') {
        setProviderCodeSubmission('accepted')
      } else {
        refreshSettledProviderAuthentication(login)
        providerLoginRef.current = null
        setProviderLogin(null)
        if (completion.status === 'failed') setProviderLoginError(completion.error ?? `${login.providerName} sign-in was not completed. Check the refreshed account details before trying again.`)
      }
    } catch (error) {
      if (!current()) return
      if (error instanceof ApiError && error.status === 400) {
        setProviderCodeSubmission('idle')
        setProviderLoginError('The authorization code was rejected. Paste the full code from the provider and try again.')
      } else {
        if (error instanceof ApiError && error.status === 410) {
          try {
            const retired = decodeProviderAuthenticationRetired(error.details)
            refreshSettledProviderAuthentication(login)
            providerLoginRef.current = null
            setProviderLogin(null)
            setProviderLoginError(`${login.providerName} sign-in ${retired === 'expired' ? 'code expired' : 'was cancelled'}. Check the refreshed account details before trying again.`)
            return
          } catch { /* A malformed terminal envelope is still an unknown submission outcome. */ }
        }
        setProviderCodeSubmission('uncertain')
        setProviderLoginError('Authorization code submission could not be confirmed. Wait for sign-in status or cancel this sign-in before starting again.')
      }
    }
  }

  function updateSettingsPercentage(value: string) {
    setSettingsPercentage(value)
    setSettingsError(null)
    setSettingsStatus(null)
    const percentage = Number(value)
    const maximum = providerStatus?.contextMaximum
    if (maximum && Number.isFinite(percentage)) setSettingsTokens(String(tokensFromPercentage(percentage, maximum)))
  }

  const { loadRuntimeSettings, saveRuntimeSettings } = createRuntimeSettingsActions({
    runtimeSettings, providerStatus, settingsSaving, settingsValidation, settingsValidationTarget, settingsTokens,
    settingsForegroundExecSeconds, settingsBackgroundExecSeconds, settingsInteractiveSessionLimit,
    settingsArchiveSummaryCharacters, settingsRecentSummaryCharacters, settingsGoalLedgerMaxTokens,
    settingsGoalLedgerMode, settingsGoalLedgerEnableThinking, settingsCompactionEnableThinking,
    settingsGoalLedgerPromptCaching, settingsCompactionPromptCaching, settingsMemoryPromptCaching,
    settingsSkillLearningPromptCaching, settingsRequestGenerationRef, settingsWritePendingRef, settingsDraftGenerationRef,
    settingsDraftPopulatedGenerationRef, setRuntimeSettings,
    setGoalLedgerDeployment, setProviderStatus, setSettingsLoading, setSettingsSaving, setSettingsError,
    setSettingsStatus, setSettingsPercentage, setSettingsTokens, setSettingsForegroundExecSeconds,
    setSettingsBackgroundExecSeconds, setSettingsInteractiveSessionLimit, setSettingsArchiveSummaryCharacters,
    setSettingsRecentSummaryCharacters, setSettingsGoalLedgerMaxTokens, setSettingsGoalLedgerMode,
    setSettingsGoalLedgerEnableThinking, setSettingsCompactionEnableThinking, setSettingsGoalLedgerPromptCaching,
    setSettingsCompactionPromptCaching, setSettingsMemoryPromptCaching, setSettingsSkillLearningPromptCaching,
    setGoalLedgerDeploymentError, acknowledgeContextControlChange, api, window, document,
  })
  const {
    openProviderForm, closeProviderForm, saveProvider, discoverProviderModels, mutateProvider,
    reviewProviderRemoval, removeReviewedProvider, reorderProvider,
  } = createProviderRegistryActions({
    providers, providerPlugins, providerMutation, providerFormMode, editingProviderId, providerForm,
    providerModelCatalogLoading, providerRemovalReview, providerFormRef, providerDiscoveryRequestRef, providerDiscoveryAbortRef,
    providerMutationPendingRef, providerLoadGenerationRef, providerEditorGenerationRef, providerFormReturnFocusRef,
    selectedSettingsProviderIdRef, selectedAgentIdRef, setProvidersLoading, setProviderError, setProviderNotice,
    setProviderMutation, setProviderForm, setProviderFormErrors, setProviderFormMode, setEditingProviderId,
    setProviderModelCatalog, setProviderModelCatalogLoading, setProviderDiscoveryConnectionStatus,
    setSelectedSettingsProviderId, setSettingsRegistry, setAuthenticationPluginType, setRegistryProviderStatus,
    setRegistryStatusLoading, setGoalLedgerDeployment, setGoalLedgerDeploymentError, setProviderStatus,
    setProviderRemovalReview, setConversations,
    setContextEstimate, acknowledgeContextControlChange, refreshRegistryProviderStatus, loadProviders, api,
    window, document, HTMLElement,
  })

  function refreshRegistryProviderStatus(providerId: string) {
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = providerId
    setSelectedSettingsProviderId(providerId)
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    setRegistryStatusRefreshRevision((current) => current + 1)
  }

  function openProjectRules(project: RulesProjectFilter) {
    openSettingsSection('rules')
    setRulesProjectFilter(project)
  }

  function openSettingsSection(section: SettingsSection) {
    setRulesProjectFilter(null)
    providerEditorGenerationRef.current += 1
    providerFormReturnFocusRef.current = null
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = null
    setSelectedSettingsProviderId(null)
    setRegistryProviderStatus(null)
    setRegistryStatusLoading(false)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    setProviderFormErrors({})
    setProviderError(null)
    setProviderNotice(null)
    setProviderRemovalReview(null)
    setSettingsSection(section)
  }

  function openSettingsRegistry(registry: SettingsRegistry) {
    setSettingsRegistry(registry)
    // Channels and MCP servers each have their own detail section; Providers show in Connections.
    if (registry === 'channels' || registry === 'mcp') {
      openSettingsSection(registry)
    } else if (settingsSection === 'channels' || settingsSection === 'mcp') {
      openSettingsSection('connections')
    }
  }

  return {
    rulesProjectFilter,
    clearRulesProjectFilter: () => setRulesProjectFilter(null),
    openProjectRules,
    loadRuntimeSettings,
    loadStorageStatus,
    skillMode,
    acknowledgeContextControlChange,
    agents,
    authenticationPlugin,
    authenticationPlugins,
    authenticationScopedToProvider,
    closeProviderForm,
    configureHttps,
    removeReviewedProvider,
    reviewProviderRemoval,
    cancelProviderRemoval: () => setProviderRemovalReview(null),
    providerRemovalReview,
    goalLedgerDeploymentError,
    disableDesktopNotifications,
    disableHttps,
    discoverProviderModels,
    enableDesktopNotifications,
    goalLedgerDeployment,
    httpsAutomation,
    httpsCompanionHostname,
    httpsError,
    httpsHostname,
    httpsLoading,
    httpsNotice,
    httpsSaving,
    invalidateHttpsRead,
    loadHttpsAutomation,
    mutateProvider,
    openChannelConversation,
    openProviderForm,
    openSettingsRegistry,
    openSettingsSection,
    providerAccount,
    providerAuthorizationCode,
    providerAuthorizationCodeError,
    providerAuthorizationCodeInputRef,
    providerCodeSubmission,
    providerAccountError,
    providerAccountLoading,
    providerDiscoveryConnectionStatus,
    providerError,
    providerForm,
    providerFormMode,
    providerFormPlugin,
    providerLogin,
    providerLoginCancelling,
    providerLoginError,
    providerLoginStarting,
    providerModelCatalog,
    providerModelCatalogLoading,
    providerMutation,
    providerNotice,
    providerPlugins,
    providerStatus,
    providers,
    providersLoading,
    pushBusy,
    pushPreferences,
    pushState,
    pushStatus,
    refreshRegistryProviderStatus,
    registryProviderStatus,
    registryStatusLoading,
    reorderProvider,
    cancelProviderLogin,
    runtimeSettings,
    saveDesktopNotificationPreferences,
    saveProvider,
    saveRuntimeSettings,
    selectedProviderFormModel,
    selectedRegistryProvider,
    selectedSettingsProviderId,
    setAuthenticationPluginType,
    setHttpsCompanionHostname,
    setHttpsHostname,
    setHttpsNotice,
    setProviderAccountRevision,
    setProviderAuthorizationCode,
    pasteProviderAuthorizationCode,
    submitProviderAuthorizationCode,
    setProviderDiscoveryConnectionStatus,
    setProviderForm,
    setProviderModelCatalog,
    setSettingsArchiveSummaryCharacters,
    setSettingsBackgroundExecSeconds,
    setSettingsCompactionEnableThinking,
    setSettingsCompactionPromptCaching,
    setSettingsError,
    setSettingsForegroundExecSeconds,
    setSettingsGoalLedgerEnableThinking,
    setSettingsGoalLedgerMaxTokens,
    setSettingsGoalLedgerMode,
    setSettingsGoalLedgerPromptCaching,
    setSettingsInteractiveSessionLimit,
    setSettingsMemoryPromptCaching,
    setSettingsPercentage,
    setSettingsRecentSummaryCharacters,
    setSettingsSkillLearningPromptCaching,
    setSettingsStatus,
    setSettingsTokens,
    settingsArchiveError,
    settingsArchiveSummaryCharacters,
    settingsBackgroundError,
    settingsBackgroundExecSeconds,
    settingsCompactionEnableThinking,
    settingsCompactionPromptCaching,
    settingsError,
    settingsForegroundError,
    settingsForegroundExecSeconds,
    settingsGoalLedgerEnableThinking,
    settingsGoalLedgerError,
    settingsGoalLedgerMaxTokens,
    settingsGoalLedgerMode,
    settingsGoalLedgerPromptCaching,
    settingsInteractiveError,
    settingsInteractiveSessionLimit,
    settingsLoading,
    settingsMemoryPromptCaching,
    settingsPercentage,
    settingsRecentError,
    settingsRecentSummaryCharacters,
    settingsRegistry,
    settingsSaving,
    settingsSection,
    settingsSectionPresentation,
    settingsSkillLearningPromptCaching,
    settingsStatus,
    settingsTokenError,
    settingsTokens,
    markRuntimeSettingsDraftChanged: () => { settingsDraftGenerationRef.current += 1 },
    startProviderLogin,
    storageError,
    storageLoading,
    storageStatus,
    updateSettingsPercentage,
    visibleProviderFormErrors,
  }
}
