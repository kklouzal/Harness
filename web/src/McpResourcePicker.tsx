import { useEffect, useId, useRef, useState, type FocusEvent, type FormEvent } from 'react'
import { AcknowledgedResponseError, api, failureText, jsonRequest } from './appApi.ts'
import type { Attachment } from './appTypes.ts'
import { latestRequestGuard } from './appState.ts'
import { useDialogDraft } from './useDialogDraft.ts'
import { Dialog } from './AppPrimitives.tsx'
import { keepingFocus } from './focusRestore.ts'
import { compactByteCount } from './byteCount.ts'
import { keyOf, McpSuggestionList, useMcpCompletion, useSuggestionCursor } from './McpCompletion.tsx'
import {
  mcpCompletionStatus,
  mcpPaths,
  mcpSuggestionKey,
  readMcpAttachResult,
  readMcpResourcePage,
  type McpAttachRequest,
  type McpConversationServer,
  type McpResource,
  type McpResourceTemplate,
} from './mcp.ts'

type Listing = { serverId: string; resources: McpResource[]; templates: McpResourceTemplate[]; nextCursor: string | null; loading: boolean; error: string | null }
type TemplateDraft = { item: McpResourceTemplate; values: Readonly<Record<string, string>> }

/** The server's unreadable acknowledgement still staged the files; the conversation's next read shows them. */
const unreadAttachment = 'The server attached the resource, but its response could not be read. Reopen the conversation to see the staged file.'

/**
 * The composer's "Attach MCP resource" dialog: one of the conversation's enabled servers with resources,
 * its resources and resource templates (paged with "Load more"), and attachment of a resource or of a
 * template with its variables (`POST …/mcp/resources/attach`). The attached files are staged for the next
 * turn through `onAttached`, like uploads. Unmounting stops every request.
 */
export function McpResourcePicker({ conversationId, servers, request = api, onAttached, onClose }: {
  conversationId: string
  /** Enabled servers of this conversation that advertise resources; at least one. */
  servers: readonly McpConversationServer[]
  request?: typeof api
  onAttached: (attachments: Attachment[]) => void
  onClose: () => void
}) {
  const id = useId()
  const [serverId, setServerId] = useState(servers[0]!.serverId)
  const server = servers.find(item => item.serverId === serverId) ?? servers[0]!
  // The shown server: a chosen server that leaves the conversation's list falls back to the first,
  // and the listing, the selector and every attach then follow that same server.
  const shownId = server.serverId
  const [listing, setListing] = useState<Listing | null>(null)
  const [template, setTemplate] = useState<TemplateDraft | null>(null)
  const dirty = template !== null && Object.values(template.values).some(value => value !== '')
  const { leave, dialog, dismiss } = useDialogDraft(() => dirty)
  const [attaching, setAttaching] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const attachmentError = useRef<HTMLParagraphElement>(null)
  useEffect(() => { if (error) attachmentError.current?.scrollIntoView({ block: 'nearest' }) }, [error])
  const lifetime = useRef<AbortController | null>(null)
  const generation = useRef(0)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])

  const load = keepingFocus(async (target: string, cursor: string | null) => {
    const signal = lifetime.current?.signal
    if (!signal) return
    const isCurrent = latestRequestGuard(generation, signal)
    setListing(current => cursor !== null && current?.serverId === target ? { ...current, loading: true, error: null }
      : { serverId: target, resources: [], templates: [], nextCursor: null, loading: true, error: null })
    try {
      const page = readMcpResourcePage(await request<unknown>(mcpPaths.resources(conversationId, target, cursor), { signal }), target)
      if (!isCurrent()) return
      // Each page continues both lists.
      setListing(current => ({ serverId: target, nextCursor: page.nextCursor, loading: false, error: null,
        resources: cursor !== null && current?.serverId === target ? [...current.resources, ...page.resources] : page.resources,
        templates: cursor !== null && current?.serverId === target ? [...current.templates, ...page.templates] : page.templates }))
    } catch (failure) {
      if (isCurrent()) setListing(current => ({ ...(current?.serverId === target ? current : { serverId: target, resources: [], templates: [], nextCursor: cursor }),
        loading: false, error: failureText(failure, 'The resources could not be listed.') }))
    }
  }, { preventScroll: true })

  useEffect(() => {
    dismiss(); setTemplate(null); setError(null)
    void load(shownId, null)
    // A chosen server lists from its first page.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [shownId])

  const attach = keepingFocus(async (body: McpAttachRequest, key: string) => {
    const signal = lifetime.current?.signal
    if (!signal || attaching !== null) return
    setAttaching(key); setError(null)
    try {
      const attachments = readMcpAttachResult(await request<unknown>(mcpPaths.attachResource(conversationId), { ...jsonRequest(body), signal }))
      if (signal.aborted) return
      onAttached(attachments)
      onClose()
    } catch (failure) {
      if (!signal.aborted) setError(failure instanceof AcknowledgedResponseError ? unreadAttachment : failureText(failure, 'The resource could not be attached.'))
    } finally {
      if (!signal.aborted) setAttaching(null)
    }
  }, { preventScroll: true })

  const current = listing?.serverId === shownId ? listing : null
  const busy = attaching !== null
  // The form belongs to the exact row, including when pages repeat a URI template.
  const selected = current && template ? template.item : null
  const formId = `${id}-template`
  const nameId = `${id}-template-name`
  const empty = current !== null && !current.loading && current.error === null && current.resources.length === 0 && current.templates.length === 0
    && current.nextCursor === null
  return <><Dialog busy={busy} className="mcp-resource-dialog" onClose={() => leave(onClose)} size="large" title="Attach MCP resource"
    description="Harness reads the resource from the server and stages it as a file for your next message. Its content is third-party data."
    footer={<>
      {selected && <span className="mcp-template-name" id={nameId}>Template · {selected.title ?? selected.name}</span>}
      <button disabled={busy} onClick={() => leave(onClose)} type="button">Cancel</button>
      {selected && <button aria-describedby={nameId} autoFocus={selected.variables.length === 0} className="primary-button"
        disabled={busy} form={formId} type="submit">{busy ? 'Attaching…' : 'Attach'}</button>}
    </>}>
    {servers.length > 1 && <div className="mcp-field mcp-resource-server">
      <label htmlFor={`${id}-server`}>Server</label>
      <select disabled={busy} id={`${id}-server`} value={shownId} onChange={event => {
        const next = event.target.value
        leave(() => setServerId(next))
      }}>
        {servers.map(item => <option key={item.serverId} value={item.serverId}>{item.name}</option>)}
      </select>
    </div>}
    {servers.length === 1 && <p className="muted">Resources of <strong>{server.name}</strong>.</p>}
    {error && <p className="error" ref={attachmentError} role="alert">{error}</p>}
    {attaching !== null && <p className="muted" role="status">Attaching…</p>}
    {current?.error && current.nextCursor === null && <p className="error" role="alert">{current.error}{' '}
      <button className="link-button" disabled={busy} onClick={() => void load(shownId, null)} type="button">Retry</button></p>}
    {current?.loading && current.resources.length === 0 && current.templates.length === 0 && <p className="muted" role="status">Loading resources…</p>}
    {empty && <p className="muted">{server.name} lists no resources or resource templates.</p>}
    {current && current.resources.length > 0 && <section aria-labelledby={`${id}-resources`} className="mcp-resource-section">
      <h3 id={`${id}-resources`}>Resources</h3>
      <ul aria-label={`${server.name} resources`} className="mcp-resource-list">
        {current.resources.map((resource, index) => <li className="mcp-resource" key={`${index}:${resource.uri}`}>
          <div className="mcp-resource-body">
            <strong>{resource.title ?? resource.name}</strong>
            <code>{resource.uri}</code>
            {(resource.mimeType !== null || resource.size !== null) && <small>{[resource.mimeType, resource.size === null ? null : compactByteCount(resource.size)]
              .filter(Boolean).join(' · ')}</small>}
            {resource.description && <p>{resource.description}</p>}
          </div>
          <button aria-label={`Attach ${resource.title ?? resource.name}`} className="secondary-button" disabled={busy} type="button"
            onClick={() => leave(() => void attach({ serverId: server.serverId, uri: resource.uri }, `uri:${resource.uri}`))}>
            {attaching === `uri:${resource.uri}` ? 'Attaching…' : 'Attach'}</button>
        </li>)}
      </ul>
    </section>}
    {current && current.templates.length > 0 && <section aria-labelledby={`${id}-templates`} className="mcp-resource-section">
      <h3 id={`${id}-templates`}>Resource templates</h3>
      <ul aria-label={`${server.name} resource templates`} className="mcp-resource-list">
        {current.templates.map((item, index) => <li className="mcp-resource mcp-resource-template" key={`${index}:${item.uriTemplate}`}>
          <div className="mcp-resource-body">
            <strong>{item.title ?? item.name}</strong>
            <code>{item.uriTemplate}</code>
            {item.mimeType && <small>{item.mimeType}</small>}
            {item.description && <p>{item.description}</p>}
          </div>
          {template?.item === item
            ? <>
              <button className="secondary-button" disabled={busy} onClick={() => leave(() => setTemplate(null))} type="button">Cancel template</button>
              <TemplateForm busy={busy} conversationId={conversationId} draft={template} formId={formId} onChange={setTemplate}
                onSubmit={values => void attach({ serverId: server.serverId, template: item.uriTemplate, arguments: values }, `template:${item.uriTemplate}`)}
                request={request} server={server} />
            </>
            : <button aria-label={`Fill in ${item.title ?? item.name}`} className="secondary-button" disabled={busy} type="button"
              onClick={() => leave(() => setTemplate({ item, values: {} }))}>Fill in</button>}
        </li>)}
      </ul>
    </section>}
    {current?.nextCursor && <div className="settings-actions">
      {current.error && <p className="error" role="alert">{current.error}</p>}
      <button disabled={current.loading || busy} onClick={() => void load(shownId, current.nextCursor)} type="button">
        {current.loading ? 'Loading…' : current.error ? 'Retry loading more' : 'Load more'}</button>
    </div>}
  </Dialog>{dialog}</>
}

function TemplateForm({ conversationId, server, formId, draft, busy, request, onChange, onSubmit }: {
  conversationId: string
  server: McpConversationServer
  formId: string
  draft: TemplateDraft
  busy: boolean
  request: typeof api
  onChange: (draft: TemplateDraft) => void
  /** Variables left empty are not sent. */
  onSubmit: (values: Record<string, string>) => void
}) {
  const template = draft.item
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onSubmit(Object.fromEntries(template.variables.flatMap(name => (draft.values[name] ?? '') === '' ? [] : [[name, draft.values[name]!]])))
  }
  return <form aria-label={`${template.title ?? template.name} variables`} className="mcp-template-form" id={formId} onSubmit={submit}>
    {template.variables.length === 0 && <p className="muted">This template has no variables.</p>}
    {template.variables.map((variable, index) => <TemplateVariableField autoFocus={index === 0} conversationId={conversationId} disabled={busy}
      key={variable} onChange={value => onChange({ ...draft, values: { ...draft.values, [variable]: value } })} request={request} server={server}
      template={template} values={draft.values} variable={variable} />)}
  </form>
}

/** One template variable; with server completions it is a combobox offering values. */
function TemplateVariableField({ conversationId, server, template, variable, values, disabled, autoFocus, request, onChange }: {
  conversationId: string
  server: McpConversationServer
  template: McpResourceTemplate
  variable: string
  values: Readonly<Record<string, string>>
  disabled: boolean
  autoFocus: boolean
  request: typeof api
  onChange: (value: string) => void
}) {
  const id = useId()
  const listboxId = `${id}-suggestions`
  const input = useRef<HTMLInputElement>(null)
  const [focused, setFocused] = useState(false)
  // Escape or a choice closes the suggestions until the value is edited.
  const [dismissed, setDismissed] = useState(false)
  const value = values[variable] ?? ''
  const completes = server.capabilities?.completions === true
  const context = Object.fromEntries(Object.entries(values).filter(([name, entered]) => name !== variable && entered !== ''))
  const body = completes && focused ? { serverId: server.serverId, ref: { type: 'resource_template' as const, uri: template.uriTemplate }, argument: variable,
    value, context: Object.keys(context).length > 0 ? context : null } : null
  const completion = useMcpCompletion(conversationId, body, request)
  const open = body !== null && !dismissed && completion.values.length > 0
  const cursor = useSuggestionCursor(body ? JSON.stringify([conversationId, body, completion.values]) : null, completion.values.length)
  useEffect(() => { if (autoFocus) input.current?.focus() }, [autoFocus])
  const choose = (index: number) => {
    const chosen = completion.values[index]
    if (chosen !== undefined) { onChange(chosen); setDismissed(true) }
  }
  const status = body ? mcpCompletionStatus(completion) : null
  return <div className="mcp-field mcp-template-variable" onBlur={(event: FocusEvent) => {
    if (!(event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget))) setFocused(false)
  }}>
    <label htmlFor={id}>{variable}</label>
    <input aria-activedescendant={open && cursor.activeIndex >= 0 ? `${listboxId}-${cursor.activeIndex}` : undefined}
      aria-autocomplete={completes ? 'list' : undefined} aria-controls={open ? listboxId : undefined} aria-describedby={status ? `${id}-status` : undefined}
      aria-expanded={completes ? open : undefined} autoCapitalize="none" autoComplete="off" disabled={disabled} id={id} ref={input}
      role={completes ? 'combobox' : undefined} spellCheck={false} value={value}
      onChange={event => { setDismissed(false); onChange(event.target.value) }} onFocus={() => setFocused(true)}
      onKeyDown={event => {
        const outcome = mcpSuggestionKey(open, completion.values.length, cursor.activeIndex, keyOf(event))
        if (!outcome.handled) return
        // Escape closes the suggestions, not the dialog.
        event.preventDefault()
        event.stopPropagation()
        if (outcome.dismiss) setDismissed(true)
        if (outcome.step !== null) cursor.move(outcome.step)
        if (outcome.choose !== null) choose(outcome.choose)
      }} />
    {open && <McpSuggestionList activeIndex={cursor.activeIndex} id={listboxId} label={`Suggestions for ${variable}`} onActivate={cursor.activate}
      onChoose={choose} values={completion.values} />}
    {status && <small id={`${id}-status`} role="status">{status}</small>}
  </div>
}
