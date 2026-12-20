import type { Dispatch, FormEvent, SetStateAction } from 'react'
import { AcknowledgedResponseError, ApiError, api as defaultApi, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type { Conversation, GoalLedgerDeploymentStatus, ProviderStatus, RegistryProviderStatus, RuntimeSettings } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'
import { decodeProviderDeletionPreview, providerDeletionBlocker, providerDeletionPath, type ProviderDeletionPreview } from './providerDeletion.ts'
import { captureProviderDiscoverySource, providerDiscoveryRequestIsCurrent, providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import {
  decodeProviderStatus,
  defaultProviderPath,
  providerDraft,
  providerDraftServesChat,
  providerModelValue,
  providerSupportsPurpose,
  providerRequest,
  reorderedProviderIds,
  validateProviderDraft,
  withoutProviderCredentialSecrets,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderPluginDescriptor,
  type ProviderRecord,
  fixedProviderModels,
} from './providerRegistry.ts'
import { decodeProviderModelCatalog, type ProviderModelCatalog } from './providerSelection.ts'
import { decodeRuntimeSettings, reservePercentage } from './runtimeSettings.ts'
import { decodeGoalLedgerDeploymentStatus } from './goalLedgerStatus.ts'
import { decodeConversations } from './workspaceContracts.ts'
import type { SettingsRegistryId } from './workspaceNavigation.ts'

type Setter<T> = Dispatch<SetStateAction<T>>
type Ref<T> = { current: T }

/**
 * Browser seams of the settings actions (focus restoration and animation
 * frames). Production passes the real globals; tests pass fakes.
 */
export type SettingsDom = {
  window: Pick<Window, 'requestAnimationFrame'>
  document: Pick<Document, 'activeElement' | 'body' | 'getElementById'>
  HTMLElement: typeof HTMLElement
}

/** Shell-owned provider list state. A newer read or any admitted write advances
 * the generation, so an older list response can never replace newer state.
 * The loader reports true only when a validated current snapshot was published;
 * aborted, superseded and failed reads preserve their existing diagnostics. */
export type ProviderListEnvironment<List = ProviderRecord[]> = {
  providerPlugins: ProviderPluginDescriptor[]
  providerLoadGenerationRef: Ref<number>
  providerListPath: string
  decodeProviderList: (value: unknown, plugins: ProviderPluginDescriptor[]) => List
  /** Publishes a current, validated list (never a superseded one). */
  setProviders: (list: List) => void
  /** The providers of a list, when it carries more than them (the shared catalog and its unavailable roles). */
  selectableProviders?: (list: List) => ProviderRecord[]
  setProvidersLoading: Setter<boolean>
  setProviderError: Setter<string | null>
  /** Whether the latest current read failed (true) or published a list (false), so an empty list is not shown as "none". */
  setProvidersReadFailed?: (failed: boolean) => void
  setSelectedSettingsProviderId: Setter<string | null>
  api: typeof defaultApi
}

export function createProviderListLoader<List = ProviderRecord[]>(environment: ProviderListEnvironment<List>) {
  const {
    providerPlugins, providerLoadGenerationRef, providerListPath, decodeProviderList, setProviders, setProvidersLoading, setProviderError,
    setSelectedSettingsProviderId, api,
  } = environment
  const selectable = environment.selectableProviders ?? ((list: List) => list as ProviderRecord[])
  async function loadProviders(
    signal?: AbortSignal,
    plugins: ProviderPluginDescriptor[] = providerPlugins,
  ): Promise<boolean> {
    if (signal?.aborted) return false
    const isCurrent = latestRequestGuard(providerLoadGenerationRef, signal)
    setProvidersLoading(true)
    setProviderError(null)
    try {
      const loaded = decodeProviderList(await api<unknown>(
        providerListPath, signal ? { signal } : undefined), plugins)
      if (!isCurrent()) return false
      setProviders(loaded)
      environment.setProvidersReadFailed?.(false)
      const providers = selectable(loaded)
      setSelectedSettingsProviderId((current) => providers.some((provider) => provider.id === current)
        ? current
        : null)
      return true
    } catch (error) {
      if (isCurrent()) environment.setProvidersReadFailed?.(true)
      // A refusal or a network failure speaks for itself; an answer the page cannot read needs a next step.
      if (isCurrent()) setProviderError(error instanceof ApiError || !(error instanceof Error) || error.name !== 'Error'
        ? error instanceof Error ? error.message : 'Providers could not be loaded.'
        : `The provider list could not be read (${error.message.replace(/\.$/, '')}). Reload the page; if it keeps happening, the web app and the server are different versions.`)
      return false
    } finally {
      if (isCurrent()) setProvidersLoading(false)
    }
  }
  return loadProviders
}

/** Settings-owner state used by provider registry edits. One write is admitted
 * at a time (providerMutationPendingRef, checked synchronously), and each editor
 * opening is a new generation that late completions must not close or refocus. */
export type ProviderRegistryEnvironment = SettingsDom & {
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  providerMutation: string | null
  providerFormMode: 'closed' | 'add' | 'edit'
  editingProviderId: string | null
  providerForm: ProviderDraft
  providerModelCatalogLoading: boolean
  /** The removal preview currently shown for the selected provider. */
  providerRemovalReview: ProviderDeletionPreview | null
  providerFormRef: Ref<ProviderDraft>
  providerDiscoveryRequestRef: Ref<{ generation: number; source: ProviderDiscoverySource } | null>
  providerDiscoveryAbortRef: Ref<AbortController | null>
  providerMutationPendingRef: Ref<boolean>
  providerLoadGenerationRef: Ref<number>
  providerEditorGenerationRef: Ref<number>
  providerFormReturnFocusRef: Ref<HTMLElement | null>
  selectedSettingsProviderIdRef: Ref<string | null>
  selectedAgentIdRef: { readonly current: string | null }
  setProvidersLoading: Setter<boolean>
  setProviderError: Setter<string | null>
  setProviderNotice: Setter<string | null>
  setProviderMutation: Setter<string | null>
  setProviderForm: Setter<ProviderDraft>
  setProviderFormErrors: Setter<ProviderDraftErrors>
  setProviderFormMode: Setter<'closed' | 'add' | 'edit'>
  setEditingProviderId: Setter<string | null>
  setProviderModelCatalog: Setter<ProviderModelCatalog | null>
  setProviderModelCatalogLoading: Setter<boolean>
  setProviderDiscoveryConnectionStatus: Setter<string | null>
  setSelectedSettingsProviderId: Setter<string | null>
  setSettingsRegistry: Setter<SettingsRegistryId>
  setRegistryProviderStatus: Setter<RegistryProviderStatus | null>
  setRegistryStatusLoading: Setter<boolean>
  setGoalLedgerDeployment: Setter<GoalLedgerDeploymentStatus | null>
  setGoalLedgerDeploymentError: Setter<string | null>
  setProviderStatus: Setter<ProviderStatus | null>
  setProviderRemovalReview: Setter<ProviderDeletionPreview | null>
  setConversations: Setter<Conversation[]>
  setContextEstimate: (value: null) => void
  acknowledgeContextControlChange: (editedProviderId?: string) => void
  refreshRegistryProviderStatus: (providerId: string) => void
  loadProviders: (signal?: AbortSignal) => Promise<boolean>
  api: typeof defaultApi
}

export function createProviderRegistryActions(environment: ProviderRegistryEnvironment) {
  const {
    providers, providerPlugins, providerMutation, providerFormMode, editingProviderId, providerForm,
    providerModelCatalogLoading, providerRemovalReview, providerFormRef, providerDiscoveryRequestRef, providerDiscoveryAbortRef,
    providerMutationPendingRef, providerLoadGenerationRef, providerEditorGenerationRef, providerFormReturnFocusRef,
    selectedSettingsProviderIdRef, selectedAgentIdRef, setProvidersLoading, setProviderError, setProviderNotice,
    setProviderMutation, setProviderForm, setProviderFormErrors, setProviderFormMode, setEditingProviderId,
    setProviderModelCatalog, setProviderModelCatalogLoading, setProviderDiscoveryConnectionStatus,
    setSelectedSettingsProviderId, setSettingsRegistry, setRegistryProviderStatus,
    setRegistryStatusLoading, setGoalLedgerDeployment, setGoalLedgerDeploymentError, setProviderStatus, setProviderRemovalReview, setConversations, setContextEstimate,
    acknowledgeContextControlChange, refreshRegistryProviderStatus, loadProviders, api,
    window, document, HTMLElement,
  } = environment
  function openProviderForm(provider?: ProviderRecord) {
    const editorGeneration = ++providerEditorGenerationRef.current
    setSettingsRegistry('providers')
    providerFormReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    const focusOwner = document.activeElement
    if (provider) {
      refreshRegistryProviderStatus(provider.id)
    } else {
      selectedSettingsProviderIdRef.current = null
      setSelectedSettingsProviderId(null)
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
    }
    setProviderRemovalReview(null)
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
    setProviderRemovalReview(null)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    // Typed secrets do not outlive the form (a successful save closes it too).
    setProviderForm(withoutProviderCredentialSecrets)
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

  /**
   * After a provider is added it stays open as the provider being edited, so its live status and its default-role
   * buttons are the next thing shown. The list reload that follows supplies its record; typed secrets are dropped and
   * a stored credential is kept, as when a saved provider is opened.
   */
  function showCreatedProvider(providerId: string) {
    providerEditorGenerationRef.current += 1
    setEditingProviderId(providerId)
    setProviderFormMode('edit')
    setProviderForm((draft) => {
      const cleared = withoutProviderCredentialSecrets(draft)
      return { ...cleared, name: cleared.name.trim(), credential: { ...cleared.credential, action: 'keep' } }
    })
    setProviderFormErrors({})
    setProviderModelCatalog(null)
    setProviderModelCatalogLoading(false)
    setProviderDiscoveryConnectionStatus(null)
    refreshRegistryProviderStatus(providerId)
  }

  async function saveProvider(event: Pick<FormEvent, 'preventDefault'>,
    reviewChange?: (baseUrl: string | null, model: string) => boolean) {
    event.preventDefault()
    if (providerMutation !== null || providerMutationPendingRef.current || providerFormMode === 'closed') return
    const editing = providers.find((provider) => provider.id === editingProviderId)
    const validation = validateProviderDraft(providerForm, providerPlugins, editing)
    setProviderFormErrors(validation)
    if (Object.keys(validation).length > 0) {
      const configurationKey = Object.keys(validation.configuration ?? {})[0]
      const targetId = validation.name
        ? 'provider-name'
        : configurationKey
          ? `provider-configuration-${configurationKey}`
          : validation.credential
            ? 'provider-credential'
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
    if (editingProviderId !== null && !editing) {
      setProviderError('The provider being edited is no longer in the current registry. Refresh the list before saving; no new provider was created.')
      return
    }
    if (editing?.isDefaultFeedbackCuration) {
      // Only validated fields are shown. Do not construct or retain the credential
      // payload for a review. The server adds a trailing slash to the base path.
      const field = providerPlugins.find(plugin => plugin.type === providerForm.type)
        ?.configurationFields.find(item => item.projectionName === 'baseUrl')
      const value = field && providerForm.configuration[field.key]
      const baseUrl = typeof value === 'string' ? value.trim() || null : null
      const model = providerModelValue(providerForm.type, providerForm.model)
      const withSlash = (value: string | null) => value && !value.endsWith('/') ? value + '/' : value
      if (model !== editing.model || withSlash(baseUrl) !== withSlash(editing.baseUrl)) {
        if (!reviewChange?.(baseUrl, model)) return
      }
    }
    const editorGeneration = providerEditorGenerationRef.current
    const operation = editing ? `edit:${editing.id}` : 'add'
    // The first provider that can chat is what new conversations need, and nothing else could be meant: it becomes
    // their default with the save, so a new installation can chat without a second, undiscovered step. A later
    // provider never takes the role by itself (having none chosen is a state an Administrator may want).
    const firstChatProvider = !editing && providerForm.enabled && providerDraftServesChat(providerForm, providerPlugins)
      && !providers.some((provider) => provider.isDefaultChat || provider.enabled
        && providerSupportsPurpose(providerPlugins.find((plugin) => plugin.type === provider.type), 'chat', provider.useFor))
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      let unreadableReceipt = false
      let createdId: string | null = null
      try {
        if (editing) {
          const expectedFeedbackCuration = editing.scope !== 'instance' ? undefined
            : editing.isDefaultFeedbackCuration ? { assigned: true, baseUrl: editing.baseUrl, model: editing.model }
            : { assigned: false }
          await api<void>(`/api/providers/${encodeURIComponent(editing.id)}`, jsonRequest(
            { ...providerRequest(providerForm, editing.displayOrder, providerPlugins, editing), expectedFeedbackCuration }, 'PUT',
          ))
        } else {
          const response = await api<unknown>('/api/providers', jsonRequest(
            providerRequest(providerForm, providers.length, providerPlugins),
          ))
          if (isRecord(response) && typeof response.id === 'string' && response.id) createdId = response.id
        }
      } catch (error) {
        if (!(error instanceof AcknowledgedResponseError)) throw error
        unreadableReceipt = true
      }
      let madeChatDefault = false
      if (createdId && firstChatProvider) {
        try {
          await api<void>(defaultProviderPath('chat', createdId), { method: 'PUT' })
          madeChatDefault = true
        } catch {
          // The provider exists; the notice below says how to choose it.
        }
      }
      // Acknowledgement belongs to this write; the list read is ancillary.
      acknowledgeContextControlChange(editing?.id)
      // Navigation may have opened another form while the request was pending.
      if (providerEditorGenerationRef.current === editorGeneration) {
        if (createdId) showCreatedProvider(createdId)
        else closeProviderForm()
      }
      setProviderNotice(unreadableReceipt
        ? `${editing ? 'Provider update' : 'Provider creation'} for “${providerForm.name.trim()}” was acknowledged, but its response could not be read. Inspect the registry before making another change.`
        : editing ? 'Provider saved.'
          : madeChatDefault ? 'Provider added. New conversations use it: it is the first provider that can chat. Connections → Default providers changes that.'
            : firstChatProvider && createdId ? 'Provider added. Choose it for new conversations with Set chat default below.'
              : 'Provider added.')
      const refreshed = await Promise.allSettled([loadProviders(), refreshGoalLedgerDeployment()])
      if (madeChatDefault) {
        try {
          setProviderStatus(decodeProviderStatus(await api<unknown>('/api/provider/status')))
        } catch {
          // Informational: the shell rereads it with the provider list.
        }
      }
      if (refreshed.some((result) => result.status === 'rejected'))
        setProviderError('The provider was saved, but its status could not be refreshed. Refresh the registry; do not repeat the creation.')
    } catch (error) {
      if (editing && error instanceof ApiError && error.status === 409 && error.code === 'feedback_destination_changed') {
        const refreshed = await loadProviders()
        setProviderError(refreshed
          ? 'The feedback role or destination changed. Your edits are still here. Review the current destination before saving again.'
          : 'The feedback role or destination changed. Your edits were not saved and the list could not be refreshed. Reload providers before saving again.')
        return
      }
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
    if (providerMutation !== null || providerModelCatalogLoading || fixedProviderModels[providerForm.type]) return
    const draft = { ...providerForm, model: 'model-discovery' }
    // Editing: the server may use the stored credential, but only for an unchanged base URL origin.
    const editing = editingProviderId === null ? undefined : providers.find((provider) => provider.id === editingProviderId)
    const validation = validateProviderDraft(draft, providerPlugins, editing)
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
    const body = { ...providerRequest(draft, 0, providerPlugins, editing), ...(editing ? { providerId: editing.id } : {}) }
    void api<unknown>('/api/providers/model-catalog', { ...jsonRequest(body), signal: controller.signal })
      .then((value) => {
        if (!isCurrent()) return
        const catalog = decodeProviderModelCatalog(value)
        if (catalog.providerType !== providerForm.type) throw new Error('Provider model catalog returned for an unexpected plugin.')
        setProviderModelCatalog(catalog)
        const status = value && typeof value === 'object'
          ? (value as { connectionStatus?: unknown }).connectionStatus : null
        setProviderDiscoveryConnectionStatus(status === 'reachable' || status === 'unavailable' ? status : null)
        const model = catalog.models.find((item) => item.isDefault === true) ?? catalog.models[0]
        // A listed model the draft already names stays selected; the catalog
        // default replaces only a model the provider does not offer.
        if (model) setProviderForm((current) => !providerDiscoverySourceMatches(request.source, current) ? current
          : catalog.models.some((item) => item.id === current.model) ? current : { ...current, model: model.id })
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

  async function mutateProvider(path: string, method: 'PUT' | 'DELETE', operation: string, success: string,
    destination?: Pick<ProviderRecord, 'name' | 'type' | 'model' | 'baseUrl' | 'leavesNetwork'>) {
    if (providerMutation !== null || providerMutationPendingRef.current) return false
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(operation)
    setProviderError(null)
    setProviderNotice(null)
    try {
      await api<void>(path, destination ? jsonRequest(destination, method) : { method })
      acknowledgeContextControlChange()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      if (method === 'PUT' && operation.startsWith('default-chat:')) {
        try {
          setProviderStatus(decodeProviderStatus(await api<unknown>('/api/provider/status')))
        } catch {
          // The registry change succeeded; the global status summary is informational.
        }
      }
      setProviderNotice(success)
      return true
    } catch (error) {
      if (destination && error instanceof ApiError && error.status === 409 && error.code === 'feedback_destination_changed') {
        // The server refused this precise target. Read again without retrying the assignment.
        const refreshed = await loadProviders()
        setProviderError(refreshed
          ? 'The feedback destination changed. Nothing was assigned. Review the refreshed provider before choosing again.'
          : 'The feedback destination changed. Nothing was assigned and the provider list could not be refreshed. Reload the list before choosing again.')
      } else setProviderError(error instanceof Error ? error.message : 'Provider change failed.')
      return false
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  async function refreshGoalLedgerDeployment() {
    try {
      setGoalLedgerDeployment(decodeGoalLedgerDeploymentStatus(await api<unknown>('/api/goal-ledger/status')))
      setGoalLedgerDeploymentError(null)
    } catch (error) {
      setGoalLedgerDeployment(null)
      setGoalLedgerDeploymentError(error instanceof Error ? error.message : 'Goal-ledger status is unavailable.')
    }
  }

  // Removal is two steps: this read admits like a write (so no other registry
  // change interleaves with it) and shows the preview's consequences inline;
  // removeReviewedProvider then sends that preview's expectations once.
  // True when the removal can be confirmed; a blocker is shown instead.
  async function reviewProviderRemoval(provider: ProviderRecord): Promise<boolean> {
    if (providerMutation !== null || providerMutationPendingRef.current) return false
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`review-removal:${provider.id}`)
    setProviderError(null)
    setProviderNotice(null)
    setProviderRemovalReview(null)
    try {
      const preview = decodeProviderDeletionPreview(await api<unknown>(
        `/api/providers/${encodeURIComponent(provider.id)}/deletion-preview`), provider.id)
      if (selectedSettingsProviderIdRef.current !== provider.id) return false
      setProviderRemovalReview(preview)
      return providerDeletionBlocker(preview) === null
    } catch (error) {
      setProviderError(error instanceof Error ? error.message : 'Provider removal could not be reviewed.')
      return false
    } finally {
      providerMutationPendingRef.current = false
      setProviderMutation(null)
    }
  }

  // The DELETE carries the reviewed conversation count and replacement, so the
  // server refuses it if the consequences shown are no longer accurate.
  async function removeReviewedProvider() {
    const preview = providerRemovalReview
    if (!preview || providerDeletionBlocker(preview) !== null
        || selectedSettingsProviderIdRef.current !== preview.providerId
        || providerMutation !== null || providerMutationPendingRef.current) return
    const provider = { id: preview.providerId }
    providerMutationPendingRef.current = true
    providerLoadGenerationRef.current += 1
    setProvidersLoading(false)
    setProviderMutation(`delete:${provider.id}`)
    setProviderError(null)
    setProviderNotice(null)
    let removed = false
    try {
      const removal = await api<unknown>(providerDeletionPath(preview), { method: 'DELETE' })
      acknowledgeContextControlChange()
      removed = true
      setProviderRemovalReview(null)
      if (selectedSettingsProviderIdRef.current === provider.id) closeProviderForm()
      await Promise.all([loadProviders(), refreshGoalLedgerDeployment()])
      const agentId = selectedAgentIdRef.current
      if (agentId) {
        const updated = decodeConversations(await api<unknown>(`/api/agents/${encodeURIComponent(agentId)}/conversations`), agentId)
        if (selectedAgentIdRef.current === agentId) {
          const byId = new Map(updated.map((conversation) => [conversation.id, conversation]))
          setConversations((current) => current.map((conversation) => conversation.providerId === provider.id
            ? byId.get(conversation.id) ?? conversation
            : conversation))
          setContextEstimate(null)
        }
      }
      setProviderNotice(isRecord(removal) && removal.status === 'retiring'
        ? 'Provider disabled. Its removal finishes when other accounts\' work on it settles; conversations and historical attribution are preserved.'
        : 'Provider removed. Conversations and historical attribution were preserved.')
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
  return {
    openProviderForm, closeProviderForm, saveProvider, discoverProviderModels, mutateProvider,
    refreshGoalLedgerDeployment, reviewProviderRemoval, removeReviewedProvider, reorderProvider,
  }
}

/** Runtime settings form fields as entered (strings) and their setters. */
export type RuntimeSettingsEnvironment = Pick<SettingsDom, 'window' | 'document'> & {
  runtimeSettings: RuntimeSettings | null
  providerStatus: ProviderStatus | null
  settingsSaving: boolean
  settingsValidation: string | null
  settingsValidationTarget: string | null
  settingsTokens: string
  settingsForegroundExecSeconds: string
  settingsBackgroundExecSeconds: string
  settingsInteractiveSessionLimit: string
  settingsArchiveSummaryCharacters: string
  settingsRecentSummaryCharacters: string
  settingsGoalLedgerMaxTokens: string
  settingsDeviceCaptureRetentionDays: string
  settingsGoalLedgerMode: GoalLedgerDeploymentStatus['mode']
  settingsGoalLedgerEnableThinking: boolean
  settingsCompactionEnableThinking: boolean
  settingsGoalLedgerPromptCaching: boolean
  settingsCompactionPromptCaching: boolean
  settingsMemoryPromptCaching: boolean
  settingsSkillLearningPromptCaching: boolean
  /** Reads advance it; a write invalidates every older read. */
  settingsRequestGenerationRef: Ref<number>
  /** Held for the whole write; reads started meanwhile are skipped. */
  settingsWritePendingRef: Ref<boolean>
  /** User edits advance independently from HTTP read/write generations. */
  settingsDraftGenerationRef: Ref<number>
  /** The draft generation the fields were last filled from the server at; a
   * different current generation means the fields hold unsaved edits. */
  settingsDraftPopulatedGenerationRef: Ref<number>
  setRuntimeSettings: Setter<RuntimeSettings | null>
  setGoalLedgerDeployment: Setter<GoalLedgerDeploymentStatus | null>
  /** Why the effective goal-ledger status is unknown (shown with the form). */
  setGoalLedgerDeploymentError: Setter<string | null>
  setProviderStatus: Setter<ProviderStatus | null>
  setSettingsLoading: Setter<boolean>
  setSettingsSaving: Setter<boolean>
  setSettingsError: Setter<string | null>
  setSettingsStatus: Setter<string | null>
  setSettingsPercentage: Setter<string>
  setSettingsTokens: Setter<string>
  setSettingsForegroundExecSeconds: Setter<string>
  setSettingsBackgroundExecSeconds: Setter<string>
  setSettingsInteractiveSessionLimit: Setter<string>
  setSettingsArchiveSummaryCharacters: Setter<string>
  setSettingsRecentSummaryCharacters: Setter<string>
  setSettingsGoalLedgerMaxTokens: Setter<string>
  setSettingsDeviceCaptureRetentionDays: Setter<string>
  setSettingsGoalLedgerMode: Setter<GoalLedgerDeploymentStatus['mode']>
  setSettingsGoalLedgerEnableThinking: Setter<boolean>
  setSettingsCompactionEnableThinking: Setter<boolean>
  setSettingsGoalLedgerPromptCaching: Setter<boolean>
  setSettingsCompactionPromptCaching: Setter<boolean>
  setSettingsMemoryPromptCaching: Setter<boolean>
  setSettingsSkillLearningPromptCaching: Setter<boolean>
  acknowledgeContextControlChange: () => void
  api: typeof defaultApi
}

export function createRuntimeSettingsActions(environment: RuntimeSettingsEnvironment) {
  const {
    runtimeSettings, providerStatus, settingsSaving, settingsValidation, settingsValidationTarget, settingsTokens,
    settingsForegroundExecSeconds, settingsBackgroundExecSeconds, settingsInteractiveSessionLimit,
    settingsArchiveSummaryCharacters, settingsRecentSummaryCharacters, settingsGoalLedgerMaxTokens, settingsDeviceCaptureRetentionDays,
    settingsGoalLedgerMode, settingsGoalLedgerEnableThinking, settingsCompactionEnableThinking,
    settingsGoalLedgerPromptCaching, settingsCompactionPromptCaching, settingsMemoryPromptCaching,
    settingsSkillLearningPromptCaching, settingsRequestGenerationRef, settingsWritePendingRef, settingsDraftGenerationRef,
    settingsDraftPopulatedGenerationRef, setRuntimeSettings,
    setGoalLedgerDeployment, setGoalLedgerDeploymentError, setProviderStatus, setSettingsLoading, setSettingsSaving, setSettingsError,
    setSettingsStatus, setSettingsPercentage, setSettingsTokens, setSettingsForegroundExecSeconds,
    setSettingsBackgroundExecSeconds, setSettingsInteractiveSessionLimit, setSettingsArchiveSummaryCharacters,
    setSettingsRecentSummaryCharacters, setSettingsGoalLedgerMaxTokens, setSettingsDeviceCaptureRetentionDays, setSettingsGoalLedgerMode,
    setSettingsGoalLedgerEnableThinking, setSettingsCompactionEnableThinking, setSettingsGoalLedgerPromptCaching,
    setSettingsCompactionPromptCaching, setSettingsMemoryPromptCaching, setSettingsSkillLearningPromptCaching,
    acknowledgeContextControlChange, api, window, document,
  } = environment
  async function loadRuntimeSettings() {
    if (settingsWritePendingRef.current) return
    const generation = ++settingsRequestGenerationRef.current
    setSettingsLoading(true)
    setSettingsError(null)
    try {
      const [settingsResult, ledgerResult] = await Promise.allSettled([
        api<unknown>('/api/settings').then(decodeRuntimeSettings),
        api<unknown>('/api/goal-ledger/status').then(decodeGoalLedgerDeploymentStatus),
      ])
      if (generation !== settingsRequestGenerationRef.current) return
      if (settingsResult.status === 'rejected') throw settingsResult.reason
      const loaded = settingsResult.value
      setRuntimeSettings(loaded)
      setGoalLedgerDeployment(ledgerResult.status === 'fulfilled' ? ledgerResult.value : null)
      setGoalLedgerDeploymentError(ledgerResult.status === 'fulfilled' ? null : ledgerResult.reason instanceof Error
        ? ledgerResult.reason.message : 'Goal-ledger status is unavailable.')
      // Reopening Settings reloads it. Unsaved edits survive while the saved
      // revision they were made against is still current; a newer revision
      // replaces them, as a save would be refused with a conflict anyway.
      const draftGeneration = settingsDraftGenerationRef.current
      const unsavedEdits = draftGeneration !== settingsDraftPopulatedGenerationRef.current
      if (unsavedEdits && runtimeSettings?.revision === loaded.revision) return
      if (unsavedEdits) setSettingsStatus('Runtime settings were changed elsewhere since your unsaved edits; the current saved values are shown.')
      settingsDraftPopulatedGenerationRef.current = draftGeneration
      setSettingsTokens(String(loaded.reservedCompletionTokens))
      setSettingsForegroundExecSeconds(String(loaded.foregroundExecTimeoutSeconds))
      setSettingsBackgroundExecSeconds(String(loaded.backgroundExecTimeoutSeconds))
      setSettingsInteractiveSessionLimit(String(loaded.interactiveSessionLimit))
      setSettingsArchiveSummaryCharacters(String(loaded.archiveSummaryTargetCharacters))
      setSettingsRecentSummaryCharacters(String(loaded.recentSummaryTargetCharacters))
      setSettingsGoalLedgerMaxTokens(String(loaded.goalLedgerMaxTokens))
      setSettingsDeviceCaptureRetentionDays(loaded.deviceCaptureRetentionDays === undefined ? '' : String(loaded.deviceCaptureRetentionDays))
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
    const draftGeneration = settingsDraftGenerationRef.current
    settingsRequestGenerationRef.current += 1
    setSettingsLoading(false)
    setSettingsSaving(true)
    setSettingsError(null)
    setSettingsStatus(null)
    let acknowledged = false
    try {
      const saved = decodeRuntimeSettings(await api<unknown>('/api/settings', jsonRequest({
        reservedCompletionTokens: tokens,
        foregroundExecTimeoutSeconds: Number(settingsForegroundExecSeconds),
        backgroundExecTimeoutSeconds: Number(settingsBackgroundExecSeconds),
        interactiveSessionLimit: Number(settingsInteractiveSessionLimit),
        archiveSummaryTargetCharacters: Number(settingsArchiveSummaryCharacters),
        recentSummaryTargetCharacters: Number(settingsRecentSummaryCharacters),
        goalLedgerMaxTokens: Number(settingsGoalLedgerMaxTokens),
        // Sent only by a form that shows it: omitted, the server keeps the stored value.
        ...(runtimeSettings.deviceCaptureRetentionDays === undefined ? {} : { deviceCaptureRetentionDays: Number(settingsDeviceCaptureRetentionDays) }),
        goalLedgerMode: settingsGoalLedgerMode,
        goalLedgerEnableThinking: settingsGoalLedgerEnableThinking,
        compactionEnableThinking: settingsCompactionEnableThinking,
        goalLedgerPromptCaching: settingsGoalLedgerPromptCaching,
        compactionPromptCaching: settingsCompactionPromptCaching,
        memoryPromptCaching: settingsMemoryPromptCaching,
        skillLearningPromptCaching: settingsSkillLearningPromptCaching,
        expectedRevision: runtimeSettings.revision,
      }, 'PUT'), () => { acknowledged = true }))
      acknowledgeContextControlChange()
      setRuntimeSettings(saved)
      if (settingsDraftGenerationRef.current === draftGeneration) {
        settingsDraftPopulatedGenerationRef.current = draftGeneration
        setSettingsTokens(String(saved.reservedCompletionTokens))
        setSettingsForegroundExecSeconds(String(saved.foregroundExecTimeoutSeconds))
        setSettingsBackgroundExecSeconds(String(saved.backgroundExecTimeoutSeconds))
        setSettingsInteractiveSessionLimit(String(saved.interactiveSessionLimit))
        setSettingsArchiveSummaryCharacters(String(saved.archiveSummaryTargetCharacters))
        setSettingsRecentSummaryCharacters(String(saved.recentSummaryTargetCharacters))
        setSettingsGoalLedgerMaxTokens(String(saved.goalLedgerMaxTokens))
        setSettingsDeviceCaptureRetentionDays(saved.deviceCaptureRetentionDays === undefined ? '' : String(saved.deviceCaptureRetentionDays))
        setSettingsGoalLedgerMode(saved.goalLedgerMode)
        setSettingsGoalLedgerEnableThinking(saved.goalLedgerEnableThinking)
        setSettingsCompactionEnableThinking(saved.compactionEnableThinking)
        setSettingsGoalLedgerPromptCaching(saved.goalLedgerPromptCaching)
        setSettingsCompactionPromptCaching(saved.compactionPromptCaching)
        setSettingsMemoryPromptCaching(saved.memoryPromptCaching)
        setSettingsSkillLearningPromptCaching(saved.skillLearningPromptCaching)
        setSettingsStatus('Saved. New provider calls, context summaries, exec commands, and interactive terminal starts will use these runtime settings.')
      } else {
        setSettingsStatus('Submitted runtime settings saved. Newer edits remain unsaved.')
      }
      // The saved override may be null (deployment fallback). Only the status
      // endpoint resolves the effective mode, canary policy and provider state.
      setGoalLedgerDeployment(null)
      const refreshed = await Promise.allSettled([
        api<unknown>('/api/provider/status').then(decodeProviderStatus),
        api<unknown>('/api/goal-ledger/status').then(decodeGoalLedgerDeploymentStatus),
      ])
      if (refreshed[0].status === 'fulfilled') setProviderStatus(refreshed[0].value)
      if (refreshed[1].status === 'fulfilled') setGoalLedgerDeployment(refreshed[1].value)
      setGoalLedgerDeploymentError(refreshed[1].status === 'fulfilled' ? null : refreshed[1].reason instanceof Error
        ? refreshed[1].reason.message : 'Goal-ledger status is unavailable.')
      if (refreshed.some((result) => result.status === 'rejected'))
        setSettingsStatus(settingsDraftGenerationRef.current === draftGeneration
          ? 'Settings saved. Live provider or goal-ledger status could not be refreshed; reopen Settings to retry.'
          : 'Submitted runtime settings saved. Newer edits remain unsaved. Live provider or goal-ledger status could not be refreshed.')
    } catch (error) {
      // A 2xx whose body is invalid was still saved: never report it as unsaved.
      if (acknowledged) acknowledgeContextControlChange()
      setSettingsError(acknowledged
        ? 'Runtime settings were saved, but the server returned invalid values. Reopen Settings to reload them; do not save again automatically.'
        : error instanceof Error ? error.message : 'Settings could not be saved.')
    } finally {
      settingsWritePendingRef.current = false
      setSettingsSaving(false)
    }
  }
  return { loadRuntimeSettings, saveRuntimeSettings }
}
