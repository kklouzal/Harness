import { memo, useEffect, useRef, useState, type KeyboardEvent } from 'react'
import { BrandMark, Icon, workspaceViewIcons } from './icons.tsx'
import type { CurrentUser, Health, ProviderOutage, ProviderStatus } from './appTypes.ts'
import { notificationText, type HarnessNotification } from './notifications.ts'
import { chatSetupCopy, type ChatSetupNeed, type ChatSetupTarget } from './chatSetup.ts'
import { compactModelName, providerRuntimeRows, shellHealthLabel } from './shellStatus.ts'
import type { summarizeUnsentWork } from './unsentWork.ts'
import { workspaceViews, type WorkspaceViewId } from './viewArchitecture.ts'
import { ConfirmButton } from './AppPrimitives.tsx'
import { FeedbackButton, useFeedbackShell } from './FeedbackDialog.tsx'
import { formatDateTime, formatTime } from './dateTime.ts'
import { providerStatusName } from './providerRegistry.ts'
import { focusIfDropped, focusableByScript, keepFocusInSection } from './focusRestore.ts'

/** An unsent-work entry; orphaned ones carry their inline removal warning. */
type UnsentWorkItem = ReturnType<typeof summarizeUnsentWork>[number] & { removalWarning: string | null }

type ShellHeaderProps = {
  activeView: WorkspaceViewId
  /** What this account's role may open; a role's views never appear in another's navigation. */
  views: readonly WorkspaceViewId[]
  /** What needs the owner: questions waiting for an answer and device calls waiting for an approval (attentionSummary). */
  attention: { count: number, label: string }
  apiStatus: Health
  databaseStatus: Health
  providerStatus: ProviderStatus | null
  /** The providers this account can use, to name the default provider (the status reports only its type). */
  providers: readonly { id: string; name: string }[]
  /** What a conversation still needs before it can start (chatSetup.ts); the menu says so in place of provider facts. */
  setup: ChatSetupNeed | null
  administrator: boolean
  openSetup: (target: ChatSetupTarget) => void
  /** Shared providers down now (GET /api/provider-outages); null before the first read. */
  providerOutages: ProviderOutage[] | 'unavailable' | null
  currentUser: CurrentUser
  selectView: (view: WorkspaceViewId) => void
  /** The pointer or the focus is on a view's button, which may open it next. */
  prepareView: (view: WorkspaceViewId) => void
  /** Opening the status menu rereads provider status, whose server load is volatile. */
  refreshProviderStatus: () => void
  /** Opening the status menu reads the current provider outages. */
  refreshProviderOutages: () => void
  /** Opens the "Go to" palette. */
  openPalette: () => void
  /** The palette's key, for the button's tooltip ("Ctrl+K"). */
  paletteShortcut: string
}

/** One outage in the status menu: its failure, start, next probe and the user's conversations waiting for it. */
function providerOutageSummary(outage: ProviderOutage): string {
  const paused = outage.pausedConversationIds.length
  return `${outage.failure ? `${outage.failure} · ` : ''}down since ${formatDateTime(outage.since)} · next attempt ${
    formatTime(outage.nextAttemptAt)} · ${paused} of your conversations paused`
}

/** Escape closes the open status disclosure and returns focus to its summary. */
function closeStatusOnEscape(event: KeyboardEvent<HTMLDetailsElement>) {
  const details = event.currentTarget
  if (event.key !== 'Escape' || !details.open) return
  event.preventDefault()
  details.open = false
  details.querySelector('summary')?.focus()
}

/** Brand, primary navigation, the system status menu and, right-most, the Feedback button. On phones the navigation
 * collapses behind a menu button naming the current view; choosing a view, Escape or
 * a press outside the header closes it. */
export const ShellHeader = memo(function ShellHeader({
  activeView, views, attention, apiStatus, databaseStatus, providerStatus, providers, setup, administrator, openSetup, providerOutages, currentUser, prepareView, selectView,
  refreshProviderStatus, refreshProviderOutages, openPalette, paletteShortcut,
}: ShellHeaderProps) {
  // No provider is chosen for new conversations: not an outage, a setup step. The menu names it and where to do it.
  const unconfigured = providerStatus?.notConfigured === true
  const systemReady = apiStatus === 'ready' && databaseStatus === 'ready'
  const providerIssue = unconfigured ? null : providerStatus?.status === 'unavailable' ? 'Default unavailable'
    : providerStatus?.status === 'sign_in_required' ? 'Sign-in required' : null
  const statusTone = apiStatus === 'unavailable' || databaseStatus === 'unavailable' ? 'unavailable'
    : !systemReady || unconfigured || !providerStatus ? 'checking'
    : providerIssue ? 'unavailable' : 'ready'
  const providerSetup = unconfigured && (setup === 'provider' || setup === 'provider-choice') ? chatSetupCopy(setup, administrator) : null
  const [menuOpen, setMenuOpen] = useState(false)
  // An Administrator's untriaged feedback, on the Settings entry that leads to it.
  const newFeedback = useFeedbackShell()?.newCount ?? 0
  // A view change from any route (a menu choice, Back/Forward, a notification) closes the menu.
  const [menuView, setMenuView] = useState(activeView)
  if (menuView !== activeView) {
    setMenuView(activeView)
    setMenuOpen(false)
  }
  const navigation = useRef<HTMLElement>(null)
  const status = useRef<HTMLDetailsElement>(null)
  const menuToggle = useRef<HTMLButtonElement>(null)
  const visitSetup = (target: ChatSetupTarget) => {
    if (status.current) {
      status.current.open = false
      status.current.querySelector('summary')?.focus()
    }
    openSetup(target)
  }
  useEffect(() => {
    // Header disclosures share space on small screens. Dismiss either
    // when the other opens, or when keyboard focus leaves it.
    const dismiss = (event: Event) => {
      const target = event.target
      if (!(target instanceof Node)) return
      if (status.current?.open && !status.current.contains(target)) status.current.open = false
      if (menuOpen && !navigation.current?.contains(target) && !menuToggle.current?.contains(target)) setMenuOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    document.addEventListener('focusin', dismiss)
    return () => {
      document.removeEventListener('pointerdown', dismiss)
      document.removeEventListener('focusin', dismiss)
    }
  }, [menuOpen])
  return (
    <header className="topbar" onKeyDown={(event) => {
      if (event.key !== 'Escape' || !menuOpen) return
      event.preventDefault()
      setMenuOpen(false)
      menuToggle.current?.focus()
    }}>
      <div className="brand">
        <BrandMark />
        <h1>Harness</h1>
        <span>Agent workspace</span>
      </div>
      <button
        aria-controls="primary-navigation"
        aria-expanded={menuOpen}
        aria-label={`Navigation: ${workspaceViews[activeView].label}${attention.count > 0 ? `, ${attention.label}` : ''}`}
        className="nav-menu-toggle"
        onClick={() => setMenuOpen((open) => !open)}
        ref={menuToggle}
        type="button"
      >
        <Icon name="menu" />
        <span>{workspaceViews[activeView].label}</span>
        {attention.count > 0 && <span aria-hidden="true" className="nav-attention-count">{attention.count}</span>}
        <Icon className="nav-menu-chevron" name="chevronDown" />
      </button>
      <nav
        aria-label="Primary navigation"
        className={`primary-navigation${menuOpen ? ' open' : ''}`}
        data-counts={attention.count > 0 || newFeedback > 0 || undefined}
        id="primary-navigation"
        ref={navigation}
      >
        {views.map((viewId) => (
          <button
            aria-current={activeView === viewId ? 'page' : undefined}
            aria-description={workspaceViews[viewId].hint}
            key={viewId}
            onClick={() => {
              // The phone menu closes on a choice, which hides the pressed button: focus goes to the view it opened
              // instead of falling to <body>. The wide bar keeps its buttons, and focus stays on the one pressed.
              if (menuOpen) window.requestAnimationFrame(() => document.getElementById('workspace')?.focus())
              setMenuOpen(false)
              selectView(viewId)
            }}
            onFocus={() => prepareView(viewId)}
            onPointerEnter={() => prepareView(viewId)}
            title={workspaceViews[viewId].label}
            type="button"
          >
            <Icon name={workspaceViewIcons[viewId]} />
            <span className="nav-label">{workspaceViews[viewId].label}<small aria-hidden="true" className="nav-hint">{workspaceViews[viewId].hint}</small></span>
            {workspaceViews[viewId].compactLabel && <span aria-hidden="true" className="nav-short-label">{workspaceViews[viewId].compactLabel}</span>}
            {viewId === 'chat' && attention.count > 0 &&
              <span className="nav-attention-count" aria-label={attention.label}>{attention.count}</span>}
            {viewId === 'settings' && newFeedback > 0 &&
              <span className="nav-attention-count" aria-label={`${newFeedback} feedback awaiting review`}>{newFeedback}</span>}
          </button>
        ))}
      </nav>
      <button aria-haspopup="dialog" aria-keyshortcuts={paletteShortcut === '⌘K' ? 'Meta+K' : 'Control+K'} aria-label="Go to" className="icon-button palette-button"
        onClick={openPalette} title={`Go to a view, conversation, agent or setting (${paletteShortcut})`} type="button">
        <Icon name="search" />
        <span>Go to</span>
        <kbd>{paletteShortcut}</kbd>
      </button>
      <details className="system-status" ref={status} onKeyDown={closeStatusOnEscape}
        onToggle={(event) => {
          if (!event.currentTarget.open) return
          refreshProviderStatus()
          refreshProviderOutages()
        }}>
        <summary>
          {/* Narrow layouts hide the summary's spans and model; this name stays. */}
          <small className="visually-hidden">System status: </small>
          <span className={`health-dot ${statusTone}`} aria-hidden="true">
            <Icon name={statusTone === 'ready' ? 'checkCircle' : statusTone === 'unavailable' ? 'warning' : unconfigured ? 'sliders' : 'clock'} />
          </span>
          {(!systemReady || !unconfigured) && <span>{systemReady && providerIssue ? providerIssue : shellHealthLabel(apiStatus, databaseStatus)}</span>}
          {/* The workspace default chat provider, not the open conversation's. */}
          {unconfigured
            ? <strong className="status-setup">{providerSetup?.statusLabel ?? 'No provider'}</strong>
            : <>
              <span className="status-provider" title="Default provider">{providerStatus ? providerStatusName(providerStatus, providers) : 'Provider checking'}</span>
              <strong title={providerStatus?.model}>{compactModelName(providerStatus?.model)}</strong>
            </>}
        </summary>
        <dl className="status-list" aria-label="System status" tabIndex={0}>
          <div><dt>API</dt><dd className={apiStatus}>{apiStatus}</dd></div>
          <div><dt>Database</dt><dd className={databaseStatus}>{databaseStatus}</dd></div>
          {unconfigured ? <div className="status-setup-row"><dt>Default provider</dt><dd>
            <span>{providerSetup?.description ?? 'No provider is chosen for new conversations yet.'}</span>
            {providerSetup?.actions.map((action) => <button className="link-button" key={action.target} type="button"
              onClick={() => visitSetup(action.target)}>{action.label}</button>)}
          </dd></div> : <>
            <div><dt>Default provider</dt><dd className={providerStatus?.status ?? 'checking'}>{providerStatus ? `${providerStatusName(providerStatus, providers)} · ${providerStatus.status.replaceAll('_', ' ')}` : 'checking'}</dd></div>
            <div><dt>Default model</dt><dd>{providerStatus?.model ?? 'checking'}</dd></div>
            <div><dt>Context</dt><dd>{providerStatus
            ? providerStatus.contextMaximum === null
              ? providerStatus.contextCapabilityStatus
              : `${providerStatus.contextMaximum.toLocaleString()} · ${providerStatus.contextCapabilityStatus}`
            : 'checking'}</dd></div>
            <div><dt>Compatibility</dt><dd>{providerStatus?.compatibilityStatus.replaceAll('_', ' ') ?? 'checking'}</dd></div>
            <div><dt>Context headroom</dt><dd>{providerStatus ? providerStatus.reservedCompletionTokens.toLocaleString() : 'checking'}</dd></div>
          </>}
          {providerIssue && <div className="status-setup-row"><dt>Provider options</dt><dd>
            <button className="link-button" onClick={() => visitSetup('account')} type="button">Your providers</button>
            {administrator && <button className="link-button" onClick={() => visitSetup('connections')} type="button">Shared providers</button>}
          </dd></div>}
          {providerStatus?.providerRuntime && providerRuntimeRows(providerStatus.providerRuntime).map((row) =>
            <div key={row.label}><dt>{row.label}</dt><dd>{row.value}</dd></div>)}
          {providerOutages === 'unavailable'
            ? <div className="status-outage"><dt>Provider outages</dt><dd className="unavailable">unavailable</dd></div>
            : providerOutages?.map((outage) => <div className="status-outage" key={outage.providerId}>
              <dt>Provider outage · {outage.providerName}</dt>
              <dd className="unavailable">{providerOutageSummary(outage)}</dd>
            </div>)}
          <div><dt>User</dt><dd>{currentUser.displayName}</dd></div>
        </dl>
      </details>
      <FeedbackButton />
    </header>
  )
})

type ToastActions = {
  openToast: (notification: HarnessNotification) => void
  dismiss: (id: number) => void
}

/** Expiry belongs to a visible toast, so eviction, dismissal and sign-out all release its timer. */
function NotificationToast({ notification, openToast, dismiss }: ToastActions & { notification: HarnessNotification }) {
  const [hovered, setHovered] = useState(false)
  const [focused, setFocused] = useState(false)
  const copy = notificationText(notification)
  useEffect(() => {
    if (hovered || focused) return
    const timer = window.setTimeout(() => dismiss(notification.id), notification.kind.startsWith('needs_input') ? 15_000 : 8_000)
    return () => window.clearTimeout(timer)
  }, [notification, dismiss, focused, hovered])
  return <div className="notification-toast" onFocus={() => setFocused(true)} onBlur={() => setFocused(false)}
    onMouseEnter={() => setHovered(true)} onMouseLeave={() => setHovered(false)}>
    <button className="notification-open" onClick={() => openToast(notification)} title="Open conversation" type="button">
      <strong>{copy.title}</strong><span>{copy.body}</span>
    </button>
    <button aria-label={`Dismiss notification for ${copy.body}`} className="icon-button" onClick={() => {
      dismiss(notification.id)
      document.getElementById('workspace')?.focus()
    }} title="Dismiss notification" type="button"><Icon name="close" /></button>
  </div>
}

export const NotificationToasts = memo(function NotificationToasts({ toasts, openToast, dismiss }: ToastActions & {
  toasts: HarnessNotification[]
}) {
  if (toasts.length === 0) return null
  return (
    <aside aria-label="Notifications" className="notification-toasts">
      {toasts.map(notification => <NotificationToast key={notification.id} notification={notification} openToast={openToast} dismiss={dismiss} />)}
    </aside>
  )
})

/** Shell-level error channels relevant to the current selection. */
export const ShellErrors = memo(function ShellErrors({
  bootstrapError, retryAgents, directoryError, retryDirectory, conversationProblem, retryConversation, dismissConversationProblem, conversationError, conversationErrorReloadable, mutationError, composerStorageWarning, reloadConversation,
}: {
  bootstrapError: string | null
  retryAgents: () => void
  directoryError: string | null
  retryDirectory: () => void
  /** A conversation that could not be opened: read again unless the server said that it does not exist. */
  conversationProblem: { message: string; missing: boolean } | null
  retryConversation: () => void
  dismissConversationProblem: () => void
  conversationError: string | null
  /** Whether the conversation error belongs to the selected conversation and may be retried by reloading it. */
  conversationErrorReloadable: boolean
  mutationError: string | null
  composerStorageWarning: string | null
  reloadConversation: () => void
}) {
  const list = useRef<HTMLDivElement>(null)
  const pressed = useRef(false)
  // A banner goes with the button that was pressed in it, when its read starts or once it has ended.
  useEffect(() => {
    if (!pressed.current) return
    pressed.current = false
    focusIfDropped(() => focusableByScript(list.current), { preventScroll: true })
  }, [bootstrapError, directoryError, conversationProblem, conversationError])
  return (
    <div className="error-list" onClick={(event) => { if (event.target instanceof Element && event.target.closest('button')) pressed.current = true }} ref={list}>
      {bootstrapError && (
        <div className="error" role="alert">
          <span>Harness could not load your agents: {bootstrapError}</span>
          <button onClick={retryAgents} type="button">Retry loading agents</button>
        </div>
      )}
      {directoryError && <div className="error" role="alert">
        <span>{directoryError}</span>
        <div className="directory-error-actions">
          <button onClick={retryDirectory} title="Retry loading conversations" type="button">Retry</button>
        </div>
      </div>}
      {conversationProblem && <div className="error" role="alert">
        <span>{conversationProblem.message}</span>
        <div className="directory-error-actions">
          {!conversationProblem.missing && <button onClick={retryConversation} title="Try to open the conversation again" type="button">Retry</button>}
          <button className="secondary-button" onClick={dismissConversationProblem} type="button">Dismiss</button>
        </div>
      </div>}
      {conversationError && (
        <div className="error" role="alert">
          <span>{conversationError}</span>
          {conversationErrorReloadable && (
            <button type="button" onClick={reloadConversation}>Reload conversation</button>
          )}
        </div>
      )}
      {mutationError && <p className="error" role="alert">{mutationError}</p>}
      {composerStorageWarning && <p className="storage-warning" role="status">{composerStorageWarning}</p>}
    </div>
  )
})

/** Navigation to drafts and queued turns in other conversations. */
export const UnsentWorkNavigation = memo(function UnsentWorkNavigation({
  unsentWork, openUnsentWork, removeOrphanedUnsentWork,
}: {
  unsentWork: UnsentWorkItem[]
  openUnsentWork: (conversationId: string) => void
  removeOrphanedUnsentWork: (conversationId: string) => void
}) {
  if (unsentWork.length === 0) return null
  return (
    <nav className="unsent-work" aria-label="Unsent work in other conversations">
      <strong>Unsent work</strong>
      <div>
        {unsentWork.map((item) => {
          const unread = item.routeStatus === 'unresolved'
          const navigable = item.routeStatus !== 'missing'
          // A queue can start dispatching when its conversation is opened. Keep local removal
          // available without making the person open one that could not be read first.
          const removable = item.routeStatus !== 'routable'
          return <span className={item.headStatus !== 'ready' ? 'attention' : ''} key={item.conversationId}>
            <button disabled={!navigable} onClick={() => openUnsentWork(item.conversationId)} type="button">
              {item.title}{item.draft && ' · Draft'}{item.queuedCount > 0 && ` · ${item.queuedCount} queued`}
              {item.queuedCount > 0 && item.headStatus === 'ready' && navigable ? ' (sends when opened)' : ''}
              {item.headStatus === 'failed' ? ' · First message failed' : item.headStatus === 'ambiguous' ? ' · Delivery unknown' : ''}
              {unread ? ' · Check conversation' : !navigable ? ' · Conversation unavailable' : ''}
            </button>
            {removable && item.removalWarning !== null && <ConfirmButton className="danger" confirmLabel="Confirm remove" label={`Remove ${unread ? 'local' : 'orphaned'} unsent work for ${item.title}`}
              message={item.removalWarning} onConfirm={keepFocusInSection(async () => removeOrphanedUnsentWork(item.conversationId))}>Remove</ConfirmButton>}
          </span>
        })}
      </div>
    </nav>
  )
}, (previous, next) => previous.openUnsentWork === next.openUnsentWork
  && previous.removeOrphanedUnsentWork === next.removeOrphanedUnsentWork
  && JSON.stringify(previous.unsentWork) === JSON.stringify(next.unsentWork))
