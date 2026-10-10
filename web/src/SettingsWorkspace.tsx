import { lazy, memo, useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type Dispatch, type FormEvent, type Ref, type RefObject, type SetStateAction } from 'react'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { decodeHttpsAutomationStatus } from './httpsAutomation.ts'
import { providerDeletionBlocker, providerDeletionConfirmation, providerDeletionPath, type ProviderDeletionPreview } from './providerDeletion.ts'
import { captureProviderDiscoverySource, providerDiscoveryRequestIsCurrent, providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import {
  defaultPushPreferences,
  disablePush,
  enablePush,
  inspectPushState,
  readPushPreferences,
  updatePushPreferences,
  writePushPreferences,
  type PushConfiguration,
  type PushPreferences,
  type PushUiState,
} from './notifications.ts'
import {
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateSummaryTargetCharacters,
} from './runtimeSettings.ts'
import {
  providerDraft,
  providerRequest,
  providerStatusRequestIsCurrent,
  providerSupports,
  reorderedProviderIds,
  validateProviderDraft,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderRecord,
  type ProviderPluginDescriptor,
  type ProviderStatusRequestIdentity,
} from './providerRegistry.ts'
import { decodeProviderModelCatalog, type ProviderModelCatalog } from './providerSelection.ts'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationPoll,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
  type ProviderAccount,
  type ProviderAuthenticationChallenge,
} from './providerAuth.ts'
import type { SettingsRegistryId, SettingsSectionId } from './workspaceNavigation.ts'
import { api, jsonRequest, providerAuthenticationFailureMessage } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type {
  Agent,
  Conversation,
  GoalLedgerDeploymentStatus,
  HttpsAutomationStatus,
  ProviderStatus,
  RegistryProviderStatus,
  RuntimeSettings,
  StorageGovernanceStatus,
} from './appTypes.ts'
import { LazyView } from './ViewLoading.tsx'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'

const SettingsPanel = lazy(() => import('./SettingsPanel.tsx').then((module) => ({ default: module.SettingsPanel })))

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
  runtime: {
    title: 'Runtime',
    description: 'Context allocation and native command limits.',
  },
  'web-search': {
    title: 'Web Search',
    description: 'Owner-wide Brave search, protected credentials, and access defaults.',
  },
  storage: {
    title: 'Storage',
    description: 'Durable data usage and housekeeping policy.',
  },
}

export type SettingsWorkspaceHandle = {
  /** Reload runtime, HTTPS and storage status when the Settings view is opened. */
  open(): void
}

type SettingsWorkspaceProps = {
  /** Whether the Settings view is shown. Hidden, the owner keeps provider drafts
   * and sign-in state while its live status requests and polling stop. */
  active: boolean
  controls: WorkspaceControls
  agents: Agent[]
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  providersLoading: boolean
  setProvidersLoading: Dispatch<SetStateAction<boolean>>
  providerLoadGenerationRef: RefObject<number>
  loadProviders: (signal?: AbortSignal) => Promise<void>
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
  const open = useStableCallback(() => {
    void settings.loadRuntimeSettings()
    void settings.loadHttpsAutomation()
    void settings.loadStorageStatus()
  })
  useImperativeHandle(props.ref, () => ({ open }), [open])
  if (!props.active) return null
  return <LazyView label="Settings"><SettingsPanel settings={settings} /></LazyView>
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
  const [settingsError, setSettingsError] = useState<string | null>(null)
  const [settingsStatus, setSettingsStatus] = useState<string | null>(null)
  const [httpsAutomation, setHttpsAutomation] = useState<HttpsAutomationStatus | null>(null)
  const [httpsHostname, setHttpsHostname] = useState('')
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
  const [providerLogin, setProviderLogin] = useState<ProviderAuthenticationChallenge | null>(null)
  const [providerLoginStarting, setProviderLoginStarting] = useState(false)
  const [providerLoginError, setProviderLoginError] = useState<string | null>(null)
  const [authenticationPluginType, setAuthenticationPluginType] = useState<string | null>(null)
  const providerAccountGenerationRef = useRef(0)
  const providerLoginGenerationRef = useRef(0)
  const providerStartGenerationRef = useRef(0)
  const providerStartAbortRef = useRef<AbortController | null>(null)
  const providerPollAbortRef = useRef<AbortController | null>(null)
  const providerPollTimerRef = useRef<number | null>(null)
  const activeRef = useRef(active)
  const [providerMutation, setProviderMutation] = useState<string | null>(null)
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
  const authenticationPlugin = authenticationPlugins.find((plugin) =>
    plugin.type === authenticationPluginType) ?? authenticationPlugins[0]
  const providerFormPlugin = providerPlugins.find((plugin) => plugin.type === providerForm.type)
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

  useEffect(() => {
    if (authenticationPluginType !== authenticationPlugin?.type) {
      setAuthenticationPluginType(authenticationPlugin?.type ?? null)
      setProviderAccount(null)
      setProviderLogin(null)
      setProviderAccountError(null)
      setProviderLoginError(null)
    }
  }, [authenticationPlugin?.type, authenticationPluginType])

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
    api<PushConfiguration>('/api/push/configuration')
      .then(async (configuration) => {
        if (stopped) return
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
    api<RegistryProviderStatus>(`/api/providers/${encodeURIComponent(selectedSettingsProviderId)}/status`, { signal: controller.signal })
      .then((status) => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        if (status.providerId !== request.providerId) {
          setProviderError('Provider status returned for an unexpected provider.')
          return
        }
        setRegistryProviderStatus(status)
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
      providerStartAbortRef.current?.abort()
      providerStartAbortRef.current = null
      providerPollAbortRef.current?.abort()
      providerPollAbortRef.current = null
      if (providerPollTimerRef.current !== null) window.clearTimeout(providerPollTimerRef.current)
      providerPollTimerRef.current = null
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
    void api<unknown>(`/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication`, { signal: controller.signal })
      .then((response) => {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerAccountGenerationRef.current)) {
          const account = decodeProviderAccount(response)
          setProviderAccount(account)
          if (account.authenticated) void loadProviders(controller.signal)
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
    if (!active || !providerLogin) return
    const controller = new AbortController()
    providerPollAbortRef.current = controller
    let timer: number | null = null
    let polling = false
    const stopWithError = (message: string) => {
      if (!providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      setProviderLogin(null)
      setProviderLoginError(message)
    }
    const poll = async () => {
      if (controller.signal.aborted || polling || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
      if (providerAuthenticationIsExpired(providerLogin.expiresAt, Date.now())) {
        stopWithError(`This ${authenticationPlugin?.displayName ?? 'provider'} sign-in code expired. Start again.`)
        return
      }
      polling = true
      try {
        const response = await api<unknown>(
          `/api/provider-plugins/${encodeURIComponent(authenticationPlugin?.type ?? '')}/authentication/login/${encodeURIComponent(providerLogin.loginId)}?waitSeconds=${providerLogin.maxWaitSeconds}`,
          { signal: controller.signal },
        )
        if (controller.signal.aborted || !providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) return
        const completion = decodeProviderAuthenticationPoll(response)
        if (completion.status === 'succeeded') {
          setProviderLogin(null)
          setProviderLoginError(null)
          setProviderAccountRevision((current) => current + 1)
          return
        }
        if (completion.status === 'failed') {
          stopWithError(completion.error ?? `${authenticationPlugin?.displayName ?? 'Provider'} sign-in was not completed. Start again.`)
          return
        }
        if (providerAuthenticationIsExpired(completion.expiresAt, Date.now())) {
          stopWithError(`This ${authenticationPlugin?.displayName ?? 'provider'} sign-in code expired. Start again.`)
          return
        }
        timer = window.setTimeout(poll, providerLogin.pollIntervalSeconds * 1000)
        providerPollTimerRef.current = timer
      } catch (error) {
        if (!controller.signal.aborted && providerAuthenticationRequestIsCurrent(generation, providerLoginGenerationRef.current)) {
          stopWithError(providerAuthenticationFailureMessage(
            authenticationPlugin?.displayName ?? 'Provider', error, 'poll'))
        }
      } finally {
        polling = false
      }
    }
    void poll()
    return () => {
      controller.abort()
      if (timer !== null) window.clearTimeout(timer)
      if (providerPollTimerRef.current === timer) providerPollTimerRef.current = null
      if (providerPollAbortRef.current === controller) providerPollAbortRef.current = null
    }
  }, [active, providerLogin, authenticationPlugin?.type])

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

  async function loadRuntimeSettings() {
    if (settingsWritePendingRef.current) return
    const generation = ++settingsRequestGenerationRef.current
    setSettingsLoading(true)
    setSettingsError(null)
    try {
      const [settingsResult, ledgerResult] = await Promise.allSettled([
        api<RuntimeSettings>('/api/settings'),
        api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'),
      ])
      if (generation !== settingsRequestGenerationRef.current) return
      if (settingsResult.status === 'rejected') throw settingsResult.reason
      const loaded = settingsResult.value
      setRuntimeSettings(loaded)
      setGoalLedgerDeployment(ledgerResult.status === 'fulfilled' ? ledgerResult.value : null)
      setSettingsTokens(String(loaded.reservedCompletionTokens))
      setSettingsForegroundExecSeconds(String(loaded.foregroundExecTimeoutSeconds))
      setSettingsBackgroundExecSeconds(String(loaded.backgroundExecTimeoutSeconds))
      setSettingsInteractiveSessionLimit(String(loaded.interactiveSessionLimit))
      setSettingsArchiveSummaryCharacters(String(loaded.archiveSummaryTargetCharacters))
      setSettingsRecentSummaryCharacters(String(loaded.recentSummaryTargetCharacters))
      setSettingsGoalLedgerMaxTokens(String(loaded.goalLedgerMaxTokens))
      setSettingsGoalLedgerMode(loaded.goalLedgerMode)
      setSettingsGoalLedgerEnableThinking(loaded.goalLedgerEnableThinking)
      setSettingsCompactionEnableThinking(loaded.compactionEnableThinking)
      setSettingsGoalLedgerPromptCaching(loaded.goalLedgerPromptCaching)
      setSettingsCompactionPromptCaching(loaded.compactionPromptCaching)
      setSettingsMemoryPromptCaching(loaded.memoryPromptCaching)
      setSettingsSkillLearningPromptCaching(loaded.skillLearningPromptCaching)
      const percentage = reservePercentage(loaded.reservedCompletionTokens, providerStatus?.contextMaximum ?? null)
      setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, ''))
    } catch (error) {
      if (generation === settingsRequestGenerationRef.current)
        setSettingsError(error instanceof Error ? error.message : 'Settings could not be loaded.')
    } finally {
      if (generation === settingsRequestGenerationRef.current) setSettingsLoading(false)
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
      const value = await api<unknown>('/api/https', jsonRequest({ hostname }, 'PUT'), () => {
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
    if (!window.confirm('Disable the managed HTTPS route? Existing HTTPS tabs will need the direct HTTP address. The private CA is retained so future certificates remain trusted.')) return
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
    if (providerLoginStarting || providerLogin || !activeRef.current) return
    const generation = ++providerStartGenerationRef.current
    const controller = new AbortController()
    providerStartAbortRef.current?.abort()
    providerStartAbortRef.current = controller
    setProviderLoginStarting(true)
    setProviderLoginError(null)
    try {
      if (!authenticationPlugin) return
      const login = decodeProviderAuthenticationChallenge(await api<unknown>(`/api/provider-plugins/${encodeURIComponent(authenticationPlugin.type)}/authentication/login`, {
        method: 'POST',
        signal: controller.signal,
      }))
      if (controller.signal.aborted || generation !== providerStartGenerationRef.current || !activeRef.current) return
      setProviderLogin(login)
    } catch (error) {
      if (!controller.signal.aborted && generation === providerStartGenerationRef.current && activeRef.current) {
        setProviderLoginError(providerAuthenticationFailureMessage(
          authenticationPlugin?.displayName ?? 'Provider', error, 'start'))
      }
    } finally {
      if (generation === providerStartGenerationRef.current) {
        if (providerStartAbortRef.current === controller) providerStartAbortRef.current = null
        if (activeRef.current) setProviderLoginStarting(false)
      }
    }
  }

  function restartProviderLogin() {
    providerStartAbortRef.current?.abort()
    providerStartAbortRef.current = null
    providerPollAbortRef.current?.abort()
    providerPollAbortRef.current = null
    if (providerPollTimerRef.current !== null) window.clearTimeout(providerPollTimerRef.current)
    providerPollTimerRef.current = null
    providerStartGenerationRef.current += 1
    providerLoginGenerationRef.current += 1
    setProviderLogin(null)
    setProviderLoginError(null)
    setProviderLoginStarting(false)
  }

  async function saveRuntimeSettings(event: FormEvent) {
    event.preventDefault()
    if (!runtimeSettings || settingsSaving || settingsWritePendingRef.current) return
    const tokens = Number(settingsTokens)
    if (settingsValidation) {
      setSettingsError(settingsValidation)
      window.requestAnimationFrame(() => {
        if (settingsValidationTarget) document.getElementById(settingsValidationTarget)?.focus()
      })
      return
    }
    settingsWritePendingRef.current = true
    settingsRequestGenerationRef.current += 1
    setSettingsLoading(false)
    setSettingsSaving(true)
    setSettingsError(null)
    setSettingsStatus(null)
    try {
      const saved = await api<RuntimeSettings>('/api/settings', jsonRequest({
        reservedCompletionTokens: tokens,
        foregroundExecTimeoutSeconds: Number(settingsForegroundExecSeconds),
        backgroundExecTimeoutSeconds: Number(settingsBackgroundExecSeconds),
        interactiveSessionLimit: Number(settingsInteractiveSessionLimit),
        archiveSummaryTargetCharacters: Number(settingsArchiveSummaryCharacters),
        recentSummaryTargetCharacters: Number(settingsRecentSummaryCharacters),
        goalLedgerMaxTokens: Number(settingsGoalLedgerMaxTokens),
        goalLedgerMode: settingsGoalLedgerMode,
        goalLedgerEnableThinking: settingsGoalLedgerEnableThinking,
        compactionEnableThinking: settingsCompactionEnableThinking,
        goalLedgerPromptCaching: settingsGoalLedgerPromptCaching,
        compactionPromptCaching: settingsCompactionPromptCaching,
        memoryPromptCaching: settingsMemoryPromptCaching,
        skillLearningPromptCaching: settingsSkillLearningPromptCaching,
        expectedRevision: runtimeSettings.revision,
      }, 'PUT'))
      acknowledgeContextControlChange()
      setRuntimeSettings(saved)
      setSettingsTokens(String(saved.reservedCompletionTokens))
      setSettingsForegroundExecSeconds(String(saved.foregroundExecTimeoutSeconds))
      setSettingsBackgroundExecSeconds(String(saved.backgroundExecTimeoutSeconds))
      setSettingsInteractiveSessionLimit(String(saved.interactiveSessionLimit))
      setSettingsArchiveSummaryCharacters(String(saved.archiveSummaryTargetCharacters))
      setSettingsRecentSummaryCharacters(String(saved.recentSummaryTargetCharacters))
      setSettingsGoalLedgerMaxTokens(String(saved.goalLedgerMaxTokens))
      setSettingsGoalLedgerMode(saved.goalLedgerMode)
      setSettingsGoalLedgerEnableThinking(saved.goalLedgerEnableThinking)
      setSettingsCompactionEnableThinking(saved.compactionEnableThinking)
      setSettingsGoalLedgerPromptCaching(saved.goalLedgerPromptCaching)
      setSettingsCompactionPromptCaching(saved.compactionPromptCaching)
      setSettingsMemoryPromptCaching(saved.memoryPromptCaching)
      setSettingsSkillLearningPromptCaching(saved.skillLearningPromptCaching)
      setSettingsStatus('Saved. New provider calls, context summaries, exec commands, and interactive terminal starts will use these runtime settings.')
      // The saved override may be null (deployment fallback). Only the status
      // endpoint resolves the effective mode, canary policy and provider state.
      setGoalLedgerDeployment(null)
      const refreshed = await Promise.allSettled([
        api<ProviderStatus>('/api/provider/status'),
        api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'),
      ])
      if (refreshed[0].status === 'fulfilled') setProviderStatus(refreshed[0].value)
      if (refreshed[1].status === 'fulfilled') setGoalLedgerDeployment(refreshed[1].value)
      if (refreshed.some((result) => result.status === 'rejected'))
        setSettingsStatus('Settings saved. Live provider or goal-ledger status could not be refreshed; reopen Settings to retry.')
    } catch (error) {
      setSettingsError(error instanceof Error ? error.message : 'Settings could not be saved.')
    } finally {
      settingsWritePendingRef.current = false
      setSettingsSaving(false)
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

  function openProviderForm(provider?: ProviderRecord) {
    const editorGeneration = ++providerEditorGenerationRef.current
    setSettingsRegistry('providers')
    providerFormReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    const focusOwner = document.activeElement
    if (provider) {
      refreshRegistryProviderStatus(provider.id)
      if (providerSupports(
        providerPlugins.find((plugin) => plugin.type === provider.type),
        'interactiveAuthentication',
      )) setAuthenticationPluginType(provider.type)
    } else {
      selectedSettingsProviderIdRef.current = null
      setSelectedSettingsProviderId(null)
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
    }
    setEditingProviderId(provider?.id ?? null)
    setProviderForm(providerDraft(provider, providerPlugins))
    setProviderFormErrors({})
    setProviderModelCatalog(null)
    setProviderModelCatalogLoading(false)
    setProviderDiscoveryConnectionStatus(null)
    setProviderError(null)
    setProviderNotice(null)
    setProviderFormMode(provider ? 'edit' : 'add')
    window.requestAnimationFrame(() => {
      // Opening owns initial focus only until an actual user focus change or a
      // different editor generation. A delayed frame must not redirect typing.
      if (providerEditorGenerationRef.current === editorGeneration && document.activeElement === focusOwner)
        document.getElementById('provider-name')?.focus()
    })
  }

  function closeProviderForm() {
    const editorGeneration = ++providerEditorGenerationRef.current
    const focusOwner = document.activeElement
    const returnFocus = providerFormReturnFocusRef.current
    providerFormReturnFocusRef.current = null
    selectedSettingsProviderIdRef.current = null
    setSelectedSettingsProviderId(null)
    setRegistryProviderStatus(null)
    setRegistryStatusLoading(false)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    setProviderFormErrors({})
    setProviderModelCatalog(null)
    setProviderModelCatalogLoading(false)
    setProviderDiscoveryConnectionStatus(null)
    window.requestAnimationFrame(() => {
      if (providerEditorGenerationRef.current === editorGeneration && returnFocus?.isConnected
          && (document.activeElement === focusOwner || !focusOwner?.isConnected && document.activeElement === document.body))
        returnFocus.focus()
    })
  }

  async function saveProvider(event: FormEvent) {
    event.preventDefault()
    if (providerMutation !== null || providerMutationPendingRef.current || providerFormMode === 'closed') return
    const validation = validateProviderDraft(providerForm, providerPlugins)
    setProviderFormErrors(validation)
    if (Object.keys(validation).length > 0) {
      const configurationKey = Object.keys(validation.configuration ?? {})[0]
      const targetId = validation.name
        ? 'provider-name'
        : configurationKey
          ? `provider-configuration-${configurationKey}`
          : validation.model
            ? 'provider-model'
            : validation.requestTimeoutSeconds
              ? 'provider-timeout'
              : null
      window.requestAnimationFrame(() => {
        if (targetId) document.getElementById(targetId)?.focus()
      })
      return
    }
    const editing = providers.find((provider) => provider.id === editingProviderId)
    if (editingProviderId !== null && !editing) {
      setProviderError('The provider being edited is no longer in the current registry. Refresh the list before saving; no new provider was created.')
      return
    }
    const editorGeneration = providerEditorGenerationRef.current
    const operation = editing ? `edit:${editing.id}` : 'add'
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      if (editing) {
        await api<void>(`/api/providers/${encodeURIComponent(editing.id)}`, jsonRequest(
          providerRequest(providerForm, editing.displayOrder, providerPlugins), 'PUT',
        ))
      } else {
        await api<unknown>('/api/providers', jsonRequest(
          providerRequest(providerForm, providers.length, providerPlugins),
        ))
      }
      // Acknowledgement belongs to this write; the list read is ancillary.
      acknowledgeContextControlChange()
      // Navigation may have opened another form while the request was pending.
      if (providerEditorGenerationRef.current === editorGeneration) closeProviderForm()
      setProviderNotice(editing ? 'Provider saved.' : 'Provider added.')
      const refreshed = await Promise.allSettled([loadProviders(), refreshGoalLedgerDeployment()])
      if (refreshed.some((result) => result.status === 'rejected'))
        setProviderError('The provider was saved, but its status could not be refreshed. Refresh the registry; do not repeat the creation.')
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Provider could not be saved.'
      setProviderError(providerEditorGenerationRef.current === editorGeneration
        ? message
        : `Earlier save for “${providerForm.name.trim()}” failed: ${message}`)
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  function discoverProviderModels() {
    if (providerMutation !== null || providerModelCatalogLoading || providerForm.type === 'automatic1111') return
    const draft = { ...providerForm, model: 'model-discovery' }
    const validation = validateProviderDraft(draft, providerPlugins)
    delete validation.model
    setProviderFormErrors(validation)
    if (Object.keys(validation).length > 0) return
    providerDiscoveryAbortRef.current?.abort()
    const controller = new AbortController()
    const request = { generation: providerEditorGenerationRef.current, source: captureProviderDiscoverySource(providerForm) }
    providerDiscoveryAbortRef.current = controller
    providerDiscoveryRequestRef.current = request
    const isCurrent = () => providerDiscoveryRequestIsCurrent(request, providerDiscoveryRequestRef.current,
      providerEditorGenerationRef.current, providerFormRef.current, controller.signal)
    setProviderModelCatalogLoading(true)
    setProviderDiscoveryConnectionStatus(null)
    setProviderError(null)
    void api<unknown>('/api/providers/model-catalog', { ...jsonRequest(providerRequest(draft, 0, providerPlugins)), signal: controller.signal })
      .then((value) => {
        if (!isCurrent()) return
        const catalog = decodeProviderModelCatalog(value)
        if (catalog.providerType !== providerForm.type) throw new Error('Provider model catalog returned for an unexpected plugin.')
        setProviderModelCatalog(catalog)
        const status = value && typeof value === 'object'
          ? (value as { connectionStatus?: unknown }).connectionStatus : null
        setProviderDiscoveryConnectionStatus(status === 'reachable' || status === 'unavailable' ? status : null)
        const model = catalog.models.find((item) => item.isDefault === true) ?? catalog.models[0]
        if (model) setProviderForm((current) => providerDiscoverySourceMatches(request.source, current) ? { ...current, model: model.id } : current)
        else setProviderError(catalog.error ?? 'Provider returned no selectable models.')
      })
      .catch((error: unknown) => {
        if (!isCurrent()) return
        setProviderModelCatalog(null)
        setProviderDiscoveryConnectionStatus(null)
        setProviderError(error instanceof Error ? error.message : 'Provider model catalog could not be loaded.')
      })
      .finally(() => {
        if (!isCurrent()) return
        providerDiscoveryRequestRef.current = null
        providerDiscoveryAbortRef.current = null
        setProviderModelCatalogLoading(false)
      })
  }

  async function mutateProvider(path: string, method: 'PUT' | 'DELETE', operation: string, success: string) {
    if (providerMutation !== null || providerMutationPendingRef.current) return false
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      await api<void>(path, { method })
      acknowledgeContextControlChange()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      if (method === 'PUT' && operation.startsWith('default-chat:')) {
        try {
          setProviderStatus(await api<ProviderStatus>('/api/provider/status'))
        } catch {
          // The registry change succeeded; the global status summary is informational.
        }
      }
      setProviderNotice(success)
      return true
    } catch (error) {
      setProviderError(error instanceof Error ? error.message : 'Provider change failed.')
      return false
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  async function refreshGoalLedgerDeployment() {
    try {
      setGoalLedgerDeployment(await api<GoalLedgerDeploymentStatus>('/api/goal-ledger/status'))
    } catch {
      setGoalLedgerDeployment(null)
    }
  }

  async function deleteProvider(provider: ProviderRecord) {
    if (providerMutation !== null || providerMutationPendingRef.current) return
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`delete:${provider.id}`)
    setProviderError(null)
    setProviderNotice(null)
    let removed = false
    try {
      const path = `/api/providers/${encodeURIComponent(provider.id)}`
      const preview = await api<ProviderDeletionPreview>(`${path}/deletion-preview`)
      if (selectedSettingsProviderIdRef.current !== provider.id) return
      if (preview.providerId !== provider.id) throw new Error('Provider removal preview did not match the selected provider.')
      const blocker = providerDeletionBlocker(preview)
      if (blocker) {
        setProviderError(blocker)
        return
      }
      if (!window.confirm(providerDeletionConfirmation(preview))) return
      await api<void>(providerDeletionPath(preview), { method: 'DELETE' })
      acknowledgeContextControlChange()
      removed = true
      if (selectedSettingsProviderIdRef.current === provider.id) closeProviderForm()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      const agentId = selectedAgentIdRef.current
      if (agentId) {
        const updated = await api<Conversation[]>(`/api/agents/${encodeURIComponent(agentId)}/conversations`)
        if (selectedAgentIdRef.current === agentId) {
          const byId = new Map(updated.map((conversation) => [conversation.id, conversation]))
          setConversations((current) => current.map((conversation) => conversation.providerId === provider.id
            ? byId.get(conversation.id) ?? conversation
            : conversation))
          setContextEstimate(null)
        }
      }
      setProviderNotice('Provider removed. Conversations and historical attribution were preserved.')
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Provider removal failed.'
      setProviderError(removed ? `Provider was removed, but refreshing the updated conversations failed: ${message}` : message)
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  async function reorderProvider(providerId: string, direction: -1 | 1) {
    if (providerMutation !== null || providerMutationPendingRef.current) return
    const providerIds = reorderedProviderIds(providers, providerId, direction)
    if (!providerIds) return
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`reorder:${providerId}`)
    setProviderError(null)
    setProviderNotice(null)
    try {
      await api<void>('/api/providers/reorder', jsonRequest({ providerIds }, 'PUT'))
      await loadProviders()
      setProviderNotice('Provider order saved.')
    } catch (error) {
      setProviderError(error instanceof Error ? error.message : 'Provider order could not be saved.')
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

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

  function openSettingsSection(section: SettingsSection) {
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
    setSettingsSection(section)
  }

  function openSettingsRegistry(registry: SettingsRegistry) {
    setSettingsRegistry(registry)
    if (registry === 'channels') {
      openSettingsSection('channels')
    } else if (settingsSection === 'channels') {
      openSettingsSection('connections')
    }
  }

  return {
    loadRuntimeSettings,
    loadStorageStatus,
    acknowledgeContextControlChange,
    agents,
    authenticationPlugin,
    authenticationPlugins,
    closeProviderForm,
    configureHttps,
    deleteProvider,
    disableDesktopNotifications,
    disableHttps,
    discoverProviderModels,
    enableDesktopNotifications,
    goalLedgerDeployment,
    httpsAutomation,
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
    providerAccountError,
    providerAccountLoading,
    providerDiscoveryConnectionStatus,
    providerError,
    providerForm,
    providerFormMode,
    providerFormPlugin,
    providerLogin,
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
    restartProviderLogin,
    runtimeSettings,
    saveDesktopNotificationPreferences,
    saveProvider,
    saveRuntimeSettings,
    selectedProviderFormModel,
    selectedRegistryProvider,
    selectedSettingsProviderId,
    setAuthenticationPluginType,
    setHttpsHostname,
    setHttpsNotice,
    setProviderAccountRevision,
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
    startProviderLogin,
    storageError,
    storageLoading,
    storageStatus,
    updateSettingsPercentage,
    visibleProviderFormErrors,
  }
}
