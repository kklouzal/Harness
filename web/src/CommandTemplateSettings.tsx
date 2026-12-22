import { useEffect, useId, useRef, useState } from 'react'
import { api, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import {
  COMMAND_TEMPLATES_PATH,
  MAX_COMMAND_TEMPLATE_BYTES,
  commandTemplateDeletePath,
  commandTemplateFailure,
  commandTemplatePath,
  commandTemplateSaveBody,
  commandTemplateTarget,
  decodeCommandTemplate,
  decodeCommandTemplates,
  upsertCommandTemplate,
  type CommandTemplate,
} from './commandTemplates.ts'
import { keepFocusInSection, keepingFocus } from './focusRestore.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'

const contentExample = `---
description: Review the current changes
argument-hint: [focus]
---
Review the uncommitted changes. Focus on: $ARGUMENTS`

/** `null` while closed; `template` is null when creating. */
type Editor = { template: CommandTemplate | null; name: string; content: string } | null

/** Shared templates, listed as `global` slash commands in every account's conversations. */
export function CommandTemplateSettings({ request = api }: { request?: typeof api }) {
  const id = useId()
  const [templates, setTemplates] = useState<CommandTemplate[] | null>(null)
  const [editor, setEditor] = useState<Editor>(null)
  // Mounting starts the initial load; never paint the failed-load recovery state first.
  const [busy, setBusy] = useState(true)
  const [message, setMessage] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const active = useRef<AbortController | null>(null)
  const opener = useRef<HTMLButtonElement | null>(null)
  function open(button: HTMLButtonElement, template: CommandTemplate | null) {
    opener.current = button
    setError(null)
    setMessage(null)
    setEditor({ template, name: template?.name ?? '', content: template?.content ?? '' })
  }
  function close() {
    setEditor(null)
    setError(null)
    const button = opener.current
    opener.current = null
    requestAnimationFrame(() => {
      if (document.activeElement === document.body) {
        const target = button?.isConnected ? button : document.getElementById(`${id}-new`)
        target?.focus()
      }
    })
  }

  async function perform(action: (signal: AbortSignal) => Promise<string | null>, fallback: string) {
    if (active.current) return
    const controller = new AbortController()
    active.current = controller
    setBusy(true); setError(null); setMessage(null)
    try {
      const result = await action(controller.signal)
      if (!controller.signal.aborted) setMessage(result)
    } catch (failure) {
      if (!controller.signal.aborted) setError(commandTemplateFailure(failure, fallback))
    } finally {
      if (active.current === controller) { active.current = null; setBusy(false) }
    }
  }

  const load = () => perform(async (signal) => {
    const loaded = decodeCommandTemplates(await request<unknown>(COMMAND_TEMPLATES_PATH, { signal }))
    if (!signal.aborted) setTemplates(loaded)
    return null
  }, 'Command templates could not be loaded.')

  useEffect(() => {
    void load()
    return () => { active.current?.abort(); active.current = null }
    // A Settings remount starts a new request generation; request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [request])

  const save = (draft: NonNullable<Editor>) => perform(async (signal) => {
    const body = commandTemplateSaveBody(draft, draft.template?.revision ?? null)
    const saved = decodeCommandTemplate(await request<unknown>(
      draft.template ? commandTemplatePath(draft.template.id) : COMMAND_TEMPLATES_PATH,
      { ...jsonRequest(body, draft.template ? 'PUT' : 'POST'), signal },
    ))
    if (signal.aborted) return null
    setTemplates((current) => upsertCommandTemplate(current ?? [], saved))
    close()
    return `Template /${saved.name} saved.`
  }, 'The template could not be saved.')

  const remove = (template: CommandTemplate) => perform(async (signal) => {
    await request<void>(commandTemplateDeletePath(template), { method: 'DELETE', signal })
    if (signal.aborted) return null
    setTemplates((current) => current?.filter((item) => item.id !== template.id) ?? null)
    return `Template /${template.name} deleted.`
  }, 'The template could not be deleted.')

  // An open editor is dirty only when it differs from the template it was opened for (or, when new, has text).
  const dirty = editor !== null && (editor.name !== (editor.template?.name ?? '') || editor.content !== (editor.template?.content ?? ''))
  useReportUnsavedChanges('command-templates', dirty)
  // Refreshing the list must never silently advance the revision an edit replaces.
  const editing = editor?.template
  const latest = editing && templates?.find(template => template.id === editing.id)
  const stale = editor?.template && latest?.revision !== editor.template.revision
  return <section aria-busy={busy} aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} settings-group`}>
    <WorkspaceSurfaceHeader description="Shared templates, available as slash commands in every account's conversations." meta="Slash commands"
      title="Command templates" titleId={`${id}-title`} />
    <p>Type <code>/name</code> at the start of a message to run a template; its arguments replace <code>$ARGUMENTS</code> (or <code>$1</code>, <code>$2</code>, …). These take precedence over a repository’s <code>.harness/commands/</code> files of the same name.</p>
    {error && <p className="error" role="alert">{error}</p>}
    {message && <p className="workspace-success" role="status">{message}</p>}
    {busy && <p role="status">{templates ? 'Processing template request…' : 'Loading command templates…'}</p>}
    <div className="settings-actions">
      <button className="primary-button" id={`${id}-new`} disabled={busy || editor !== null || templates === null} onClick={event => open(event.currentTarget, null)} type="button">New template</button>
      <button disabled={busy} onClick={keepFocusInSection(load)} type="button">Reload templates</button>
    </div>
    {editor && <form className="settings-form" onSubmit={(event) => { event.preventDefault(); if (!stale) void keepingFocus(save)(editor) }}>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>{editor.template ? `Edit /${editor.template.name}` : 'New template'}</legend>
        {stale && (latest ? <div className="warning-notice">
          <p role="alert">Someone saved a newer version. Compare it with your draft before saving.</p>
          <details key={latest.revision}>
            <summary>Review the saved version</summary>
            <p>/{latest.name} · Revision {latest.revision}</p>
            <pre className="command-template-example">{latest.content}</pre>
            <button type="button" onClick={() => {
              setEditor({ ...editor, template: latest })
              document.getElementById(`${id}-name`)?.focus()
            }}>Keep my draft and edit revision {latest.revision}</button>
          </details>
        </div> : <p className="warning-notice" role="alert">This template was deleted. Copy any edits you want to keep before closing.</p>)}
        <label htmlFor={`${id}-name`}>Name</label>
        <input autoFocus aria-describedby={`${id}-name-help`} autoCapitalize="none" autoComplete="off" id={`${id}-name`} maxLength={32}
          onChange={(event) => setEditor({ ...editor, name: event.target.value })} spellCheck={false} value={editor.name} />
        <small id={`${id}-name-help`}>Invoked as /name: 1 to 32 lowercase letters, digits, hyphens or underscores. Built-in command names are reserved.</small>
        <label htmlFor={`${id}-content`}>Content (Markdown)</label>
        <textarea aria-describedby={`${id}-content-help`} className="command-template-content" id={`${id}-content`}
          onChange={(event) => setEditor({ ...editor, content: event.target.value })} rows={12} spellCheck={false} value={editor.content} />
        <div className="muted" id={`${id}-content-help`}>
          <p>Optional frontmatter between <code>---</code> lines sets <code>description</code>, <code>argument-hint</code>, <code>agent</code> (an agent name), <code>model</code> (an exact model id) and <code>subagent</code> (true runs it in a new conversation). The prompt body follows. Up to {MAX_COMMAND_TEMPLATE_BYTES.toLocaleString()} bytes. Example:</p>
          <pre className="command-template-example">{contentExample}</pre>
        </div>
        <div className="settings-actions">
          <button className="primary-button" disabled={Boolean(stale)} type="submit">{editor.template ? 'Save template' : 'Create template'}</button>
          <button onClick={close} type="button">Cancel</button>
        </div>
      </fieldset>
    </form>}
    {templates?.length === 0 && <p className="muted">No command templates yet.</p>}
    {templates && templates.length > 0 && <ul className="command-template-list">{templates.map((template) => <li key={template.id}>
      <div>
        <h3><code>/{template.name}</code>{template.argumentHint && <span className="muted"> {template.argumentHint}</span>}</h3>
        {template.description && <p>{template.description}</p>}
        <p className="muted">{commandTemplateTarget(template)} · Revision {template.revision}</p>
      </div>
      <div className={workspaceClasses.toolbar}>
        <button aria-label={`Edit /${template.name}`} disabled={busy || editor !== null}
          onClick={event => open(event.currentTarget, template)} type="button">Edit</button>
        <ConfirmButton className="danger" confirmLabel="Confirm delete" disabled={busy || editor?.template?.id === template.id} label={`Delete /${template.name}`}
          message={`Delete the /${template.name} template? Conversations can no longer run it.`}
          onConfirm={() => void keepingFocus(remove)(template)}>Delete</ConfirmButton>
      </div>
    </li>)}</ul>}
  </section>
}
