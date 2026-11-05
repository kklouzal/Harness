import { useEffect, useLayoutEffect, useRef, useState, type ClipboardEvent, type FormEvent } from 'react'
import { accountProviderPaths } from './accountApi.ts'
import { ApiError, api, jsonRequest, providerAuthenticationFailureMessage } from './appApi.ts'
import {
  decodeProviderAccount,
  decodeProviderAuthenticationCancellation,
  decodeProviderAuthenticationChallenge,
  decodeProviderAuthenticationExpiredCancellation,
  decodeProviderAuthenticationPoll,
  decodeProviderAuthenticationRetired,
  providerAuthenticationIsExpired,
  providerAuthenticationRequestIsCurrent,
  validateProviderAuthorizationCode,
  type ProviderAccount,
  type ProviderAuthenticationChallenge,
} from './providerAuth.ts'
import type { ProviderPluginDescriptor } from './providerRegistry.ts'
import { pollWhileVisible } from './visiblePolling.ts'

// One native sign-in (spec 9.2.3): its challenge, polling, code submission and cancellation, shared by Account and
// Settings. The server binds the flow to this browser session and to the signed-in owner.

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

export type ProviderSignInOptions = {
  active: boolean
  authenticationPlugin: ProviderPluginDescriptor | undefined
  /** Whether activating reads live account status. Account passes false: only an explicit action may wake the native client (spec 9.2.4). */
  readAccountOnActivate: boolean
  loadProviders: (signal?: AbortSignal) => Promise<boolean>
  setProviderError: (message: string | null) => void
}

export function useProviderSignIn({ active, authenticationPlugin, readAccountOnActivate, loadProviders, setProviderError }: ProviderSignInOptions) {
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
  const providerAccountGenerationRef = useRef(0)
  const providerAccountRegistryRefreshRef = useRef<Readonly<{ providerType: string }> | null>(null)
  const providerLoginGenerationRef = useRef(0)
  const providerStartGenerationRef = useRef(0)
  const providerCancelGenerationRef = useRef(0)
  const providerLoginRef = useRef<WorkspaceProviderLogin | null>(null)
  const providerAuthenticationMountedRef = useRef(true)
  const providerPollAbortRef = useRef<AbortController | null>(null)
  const activeRef = useRef(active)
  const providerAuthorizationCodeError = validateProviderAuthorizationCode(providerAuthorizationCode)

  useLayoutEffect(() => { activeRef.current = active })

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
    setProviderAccountLoading(Boolean(authenticationPlugin) && readAccountOnActivate && activeRef.current)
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
    if (!authenticationPlugin || (!readAccountOnActivate && providerAccountRevision === 0)) {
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

  // The owner asked for a live check, which may start their environment. Reading the account afterward stays passive.
  function verifyProviderAccount() {
    if (!authenticationPlugin) return
    setProviderAccountLoading(true)
    void api<unknown>(accountProviderPaths.refresh(authenticationPlugin.type), { method: 'POST' })
      .catch(() => undefined)
      .finally(() => setProviderAccountRevision((revision) => revision + 1))
  }

  return {
    providerAccount, providerAccountError, providerAccountLoading, providerLogin, providerLoginCancelling, providerLoginError, providerLoginStarting,
    cancelProviderLogin, providerAuthorizationCode, providerAuthorizationCodeError, providerAuthorizationCodeInputRef, providerCodeSubmission,
    pasteProviderAuthorizationCode, setProviderAuthorizationCode, verifyProviderAccount, startProviderLogin, submitProviderAuthorizationCode,
  }
}

export type ProviderSignIn = ReturnType<typeof useProviderSignIn>
