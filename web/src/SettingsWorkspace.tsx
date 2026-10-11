import { lazy, memo, useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type Dispatch, type FormEvent, type Ref, type RefObject, type SetStateAction } from 'react'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { decodeHttpsAutomationStatus } from './httpsAutomation.ts'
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
    settingsSkillLearningPromptCaching, settingsRequestGenerationRef, settingsWritePendingRef, setRuntimeSettings,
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
    setProviderRemovalReview(null)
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
    removeReviewedProvider,
    reviewProviderRemoval,
    providerRemovalReview,
    goalLedgerDeploymentError,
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
