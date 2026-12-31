import { useEffect, useRef, useState } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { focusableByScript, keepFocusInSection, rememberFocus } from './focusRestore.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import {
  canEditRule, emptyRuleDraft, evaluationRequestBody, groupRules, readDenyRule, readDenyRuleList, readRuleAgents, readRuleEvaluation, readRuleProjects,
  ruleDraft, ruleKindLabel, ruleRequestBody, ruleScopeChoices, type DenyRule, type DenyRuleList, type EvaluationDraft, type RuleDraft, type RuleEvaluation,
} from './denyRules.ts'

type AgentOption = { id: string; name: string }

/** Deny rules for tools, shell commands and paths, by scope: Settings → Rules for an Administrator and Account → Rules
 * for everyone else. The server says whether the viewer may write Global rules (`canEditGlobal`); without that the
 * Global group is read-only and the editor offers only the viewer's own agents and projects. Without `agents`
 * (Account → Rules) the page reads the viewer's agents itself. With `projectFilter` (opened from a coding project's
 * settings) only the global rules and that project's rules are listed. */
export function RulesSettings({ agents: givenAgents, request = api, projectFilter = null, clearProjectFilter }: {
  agents?: readonly AgentOption[]
  request?: typeof api
  projectFilter?: { id: string; name: string } | null
  clearProjectFilter?: () => void
}) {
  const [data, setData] = useState<DenyRuleList | null>(null)
  // Project names for the project scope. They only label and offer scopes: without them a project is entered by ID.
  const [projects, setProjects] = useState<AgentOption[]>([])
  const [ownAgents, setOwnAgents] = useState<AgentOption[]>([])
  const agents = givenAgents ?? ownAgents
  const [busy, setBusy] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [editing, setEditing] = useState<DenyRule | 'new' | null>(null)
  const [draft, setDraft] = useState<RuleDraft>(emptyRuleDraft)
  // What the open editor started from: an untouched editor holds nothing to lose.
  const [draftBaseline, setDraftBaseline] = useState<RuleDraft>(emptyRuleDraft)
  useReportUnsavedChanges('rules', editing !== null && JSON.stringify(draft) !== JSON.stringify(draftBaseline))
  const [formError, setFormError] = useState<string | null>(null)
  const [test, setTest] = useState<EvaluationDraft>({ subject: 'command', text: '', access: 'read', agentId: '' })
  const testInputs = useRef({ command: '', path: '', tool: '' })
  const testRequest = useRef<AbortController | null>(null)
  const [evaluation, setEvaluation] = useState<RuleEvaluation | null>(null)
  const [testError, setTestError] = useState<string | null>(null)
  const [testing, setTesting] = useState(false)
  // What the busy state is doing, for its status line: a reload is not a save.
  const [busyLabel, setBusyLabel] = useState('Loading rules…')
  const active = useRef<AbortController | null>(null)
  /** The Edit or Add rule button behind the open editor, which goes away with the focus in it. */
  const opener = useRef<HTMLElement | null>(null)

  function resetResult() {
    testRequest.current?.abort()
    testRequest.current = null
    setTesting(false)
    setTestError(null)
    setEvaluation(null)
  }

  useEffect(() => {
    resetResult()
    return () => testRequest.current?.abort()
  }, [projectFilter?.id])

  async function run<T>(work: (signal: AbortSignal) => Promise<T>, label = 'Saving rules…'): Promise<T | undefined> {
    resetResult()
    active.current?.abort()
    const controller = new AbortController()
    active.current = controller
    setBusyLabel(label)
    setBusy(true)
    try {
      return await work(controller.signal)
    } finally {
      if (active.current === controller) { active.current = null; setBusy(false) }
    }
  }

  async function load(): Promise<DenyRuleList | undefined> {
    setError(null)
    try {
      return await run(async signal => {
        // The agents name the rule groups and fill the editor, so the list waits for them where the page reads them.
        const [next, listed] = await Promise.all([
          request<unknown>('/api/rules', { signal }).then(readDenyRuleList),
          givenAgents ? null : request<unknown>('/api/agents', { signal }).then(readRuleAgents),
        ])
        if (signal.aborted) return undefined
        if (listed) setOwnAgents(listed)
        setData(next)
        return next
      }, 'Loading rules…')
    } catch (failure) {
      if (!(failure instanceof DOMException && failure.name === 'AbortError')) setError(failureText(failure, 'Rules could not be loaded.'))
      return undefined
    }
  }

  /** Reload rules, also for the open editor: its next save is then made against the rule as it is now, so a save
   * refused because the rule had changed can be repeated without losing what was typed. */
  async function reload() {
    const next = await load()
    setEditing(current => current === null || current === 'new' ? current : next?.rules.find(rule => rule.id === current.id) ?? current)
  }

  useEffect(() => {
    void load()
    const projectRead = new AbortController()
    request<unknown>('/api/projects', { signal: projectRead.signal })
      .then(value => { if (!projectRead.signal.aborted) setProjects(readRuleProjects(value)) })
      .catch(() => undefined)
    return () => { projectRead.abort(); active.current?.abort(); active.current = null }
    // A Settings remount starts a new load; request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [request])

  function openEditor(rule: DenyRule | 'new') {
    opener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
    setFormError(null); setNotice(null)
    setEditing(rule)
    const opened = rule === 'new'
      ? projectFilter ? { ...emptyRuleDraft(), scope: 'project' as const, projectId: projectFilter.id } : emptyRuleDraft(data?.canEditGlobal ?? true)
      : ruleDraft(rule)
    setDraft(opened)
    setDraftBaseline(opened)
  }

  async function save() {
    if (editing === null) return
    setFormError(null); setNotice(null)
    let body: ReturnType<typeof ruleRequestBody>
    try {
      body = ruleRequestBody(draft, editing === 'new' ? undefined : editing.revision)
    } catch (failure) {
      setFormError(failureText(failure, 'Check the rule.'))
      return
    }
    const restoreFocus = rememberFocus(() => opener.current)
    try {
      await run(async signal => {
        const saved = readDenyRule(await request<unknown>(editing === 'new' ? '/api/rules' : `/api/rules/${editing.id}`,
          { ...jsonRequest(body, editing === 'new' ? 'POST' : 'PUT'), signal }))
        setEditing(null)
        setNotice(editing === 'new' ? `Rule '${saved.pattern}' added.` : `Rule '${saved.pattern}' saved.`)
      })
      await load()
    } catch (failure) {
      setFormError(failureText(failure, 'The rule was not saved.'))
    } finally {
      restoreFocus()
    }
  }

  function closeEditor() {
    const restoreFocus = rememberFocus(() => opener.current)
    setEditing(null)
    restoreFocus()
  }

  async function toggle(rule: DenyRule) {
    setError(null); setNotice(null)
    try {
      const body = ruleRequestBody({ ...ruleDraft(rule), enabled: !rule.enabled }, rule.revision)
      await run(signal => request<unknown>(`/api/rules/${rule.id}`, { ...jsonRequest(body, 'PUT'), signal }))
      await load()
    } catch (failure) {
      setError(failureText(failure, 'The rule was not changed.') + ' Reload to see the saved state.')
    }
  }

  async function remove(rule: DenyRule) {
    setError(null); setNotice(null)
    try {
      await run(signal => request<unknown>(`/api/rules/${rule.id}?expectedRevision=${rule.revision}`, { method: 'DELETE', signal }))
      setNotice(`Rule '${rule.pattern}' deleted.`)
      await load()
    } catch (failure) {
      setError(failureText(failure, 'The rule was not deleted.') + ' Reload to see the saved state.')
    }
  }

  async function evaluate() {
    if (busy || testing) return
    resetResult()
    let body: ReturnType<typeof evaluationRequestBody>
    try {
      body = evaluationRequestBody(test, projectFilter?.id ?? null)
    } catch (failure) {
      setTestError(failureText(failure, 'Check the test input.'))
      return
    }
    const controller = new AbortController()
    testRequest.current = controller
    setTesting(true)
    try {
      const result = await request<unknown>('/api/rules/evaluate', { ...jsonRequest(body), signal: controller.signal })
      if (!controller.signal.aborted) setEvaluation(readRuleEvaluation(result))
    } catch (failure) {
      if (!controller.signal.aborted) setTestError(failureText(failure, 'The rules could not be evaluated.'))
    } finally {
      if (testRequest.current === controller) {
        testRequest.current = null
        setTesting(false)
      }
    }
  }

  const editingId = editing && editing !== 'new' ? editing.id : undefined
  const groups = (data ? groupRules(data.rules, agents, projects) : [])
    .filter(group => !projectFilter || group.scope === 'global' || group.key === `project:${projectFilter.id}`)
    .map(group => projectFilter && group.key === `project:${projectFilter.id}` ? { ...group, title: `Project: ${projectFilter.name}` } : group)
  if (projectFilter && data && !groups.some(group => group.scope === 'project'))
    groups.push({ key: `project:${projectFilter.id}`, scope: 'project', title: `Project: ${projectFilter.name}`,
      description: 'Coding conversations in this project.', rules: [] })
  return <section aria-labelledby="rules-title" className={`${workspaceClasses.surface} settings-group`} aria-busy={busy}>
    <WorkspaceSurfaceHeader description="Guardrails checked before each tool call runs." meta="Deny rules" title="Rules" titleId="rules-title" />
    <p>Rules refuse matching tool calls before they run; the agent receives the reason and the rule's note. Within a scope the last matching rule wins; a deny in any scope wins over an allow elsewhere. Shell commands are fully parsed, including pipes, substitutions, wrappers and workspace scripts; commands that build other commands at run time are refused while shell or path rules apply.</p>
    {data && (data.canEditGlobal
      ? <p><strong>Who a rule applies to.</strong> A Global rule applies to every account on this Harness. An Agent or Project rule applies to one of your own agents or projects. Every account sees the Global rules and adds rules for its own agents and projects under Account → Rules; only an Administrator changes Global rules, and nobody sees another account’s own rules.</p>
      : <p><strong>Who a rule applies to.</strong> A Global rule applies to every account on this Harness, yours included; an Administrator manages those. A rule you add applies to one of your own agents or projects and to nobody else’s. Your rules can refuse more, never less: none of them lifts a Global deny.</p>)}
    {/* Folded so the rules themselves are near the top, on a phone above all; the summary still says the limits exist. */}
    <details className="rules-limits">
      <summary>What rules do not cover: they are guardrails, not a security boundary</summary>
    <p className="muted">The sandbox and credential separation remain the boundary. Interactive terminal input after a session starts is not checked.</p>
    <p className="muted">Shell and path rules apply only to tools running on Harness. On a device only tool rules apply, so a rule such as the seeded force-push refusal does not cover commands run there. Devices have their own protections instead: deletes outside a device’s approved folders, writes to system or protected files and commands that could break the system ask you first (Devices → device → Approved folders).</p>
    </details>
    {projectFilter && <div className="rules-filter-banner" role="status">
      <p>Showing the global rules and the rules of project <strong>{projectFilter.name}</strong>. Rules of the agent running a
        conversation apply as well.</p>
      {clearProjectFilter && <button className="secondary-button" onClick={clearProjectFilter} type="button">Show all rules</button>}
    </div>}
    {data && !data.parser.available && <p className="error" role="alert">The shell parser is unavailable ({data.parser.error}). Every exec call is refused while shell or path rules apply.</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {notice && <p className="workspace-success" role="status">{notice}</p>}
    {busy && <p role="status">{busyLabel}</p>}
    {!data && !busy && <button type="button" onClick={keepFocusInSection(load)}>Reload rules</button>}
    {data && <>
      <div className="settings-actions">
        <button className="primary-button" type="button" disabled={busy || editing !== null} onClick={() => openEditor('new')}>Add rule</button>
        <button type="button" onClick={() => focusableByScript(document.getElementById('rule-test-heading'))?.focus()}>Jump to rule test</button>
        <button type="button" disabled={busy} onClick={keepFocusInSection(reload)}>Reload rules</button>
      </div>
      {editing !== null && <RuleEditor key={editing === 'new' ? 'new' : editing.id} agents={agents} scopes={ruleScopeChoices(data.canEditGlobal)} projects={projectFilter && !projects.some(project => project.id === projectFilter.id) ? [...projects, projectFilter] : projects} busy={busy} draft={draft} error={formError} isNew={editing === 'new'}
        knownTools={data.knownTools} onCancel={closeEditor} onChange={setDraft} onSave={() => void save()} />}
      {!data.canEditGlobal && !groups.some(group => group.scope !== 'global') &&
        <p className="muted">You have no rules of your own yet. Add rule makes one for one of your agents or projects.</p>}
      {groups.map(group => <div className="deny-rule-group" key={group.key}>
        <h3>{group.title} <small>{group.description}</small></h3>
        {group.scope === 'global' && !data.canEditGlobal && <p className="muted">An Administrator manages the Global rules. You can read them here and test against them below.</p>}
        {group.rules.length === 0 ? <p className="muted">No rules in this scope.</p> : <ol className="deny-rule-list">
          {group.rules.map(rule => <li className={`deny-rule${rule.enabled ? '' : ' disabled'}`} key={rule.id ?? `${rule.source}-${rule.position}`}>
            <div className="deny-rule-header">
              <span className={`status-chip ${rule.effect === 'deny' ? 'unavailable' : 'reachable'}`}>{rule.effect}</span>
              <span className="count-badge">{ruleKindLabel(rule)}</span>
              <code>{rule.pattern}</code>
              {!rule.enabled && <span className="count-badge">disabled</span>}
              {rule.defaultKey && <span className="count-badge">default</span>}
              {rule.source === 'project_file' && <span className="count-badge">.harness/rules</span>}
            </div>
            {rule.note && <p>{rule.note}</p>}
            {rule.validationError && <p className="error">This rule no longer applies: {rule.validationError}</p>}
            {canEditRule(rule, data.canEditGlobal) && <div className="settings-actions">
              <button type="button" disabled={busy || editing !== null} onClick={() => openEditor(rule)}>Edit</button>
              <button type="button" disabled={busy || editingId === rule.id} onClick={keepFocusInSection(() => toggle(rule))}>{rule.enabled ? 'Disable' : 'Enable'}</button>
              <ConfirmButton className="danger" confirmLabel="Confirm deletion" disabled={busy || editingId === rule.id}
                message={`Delete the ${rule.effect} rule '${rule.pattern}'?${rule.defaultKey ? ' Deleted defaults are not recreated.' : ''}`}
                onConfirm={keepFocusInSection(() => remove(rule))}>Delete</ConfirmButton>
            </div>}
          </li>)}
        </ol>}
      </div>)}
      <form className={`settings-form rule-test${testError || testing ? ' settings-aside' : ''}`} onSubmit={event => { event.preventDefault(); keepFocusInSection(evaluate)() }}>
        <fieldset className="settings-timeouts" disabled={testing || busy} onChangeCapture={resetResult}>
          <legend id="rule-test-heading">Test a command, tool or path</legend>
          {editing && <small>Tests use saved rules. Save your changes first to include them.</small>}
          <label>Check
            <select value={test.subject} onChange={event => {
              const subject = event.target.value as EvaluationDraft['subject']
              testInputs.current[test.subject] = test.text
              setTest({ ...test, subject, text: testInputs.current[subject] })
            }}>
              <option value="command">Shell command</option><option value="tool">Tool</option><option value="path">Path</option>
            </select></label>
          <label>As agent
            <select value={test.agentId} onChange={event => setTest({ ...test, agentId: event.target.value })}>
              <option value="">No agent (global rules only)</option>
              {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
            </select></label>
          {test.subject === 'command' && <label>Command
            <textarea rows={3} maxLength={16384} spellCheck={false} value={test.text} onChange={event => setTest({ ...test, text: event.target.value })} /></label>}
          {test.subject === 'tool' && <label>Tool
            <select value={test.text} onChange={event => setTest({ ...test, text: event.target.value })}>
              <option value="">Choose a tool</option>
              {data.knownTools.map(tool => <option key={tool} value={tool}>{tool}</option>)}
            </select></label>}
          {test.subject === 'path' && <>
            <label>Path <input maxLength={4096} spellCheck={false} value={test.text} onChange={event => setTest({ ...test, text: event.target.value })} /></label>
            <label>Access
              <select value={test.access} onChange={event => setTest({ ...test, access: event.target.value as EvaluationDraft['access'] })}>
                <option value="read">Read</option><option value="write">Write</option><option value="read_write">Read and write</option>
              </select></label>
          </>}
          <small>Nothing is run. Scripts named by the command are read from the chosen agent's workspace.{projectFilter
            ? ` Rules of project ${projectFilter.name} are included.` : ''}</small>
          <div className="settings-actions"><button type="submit">Test against rules</button></div>
        </fieldset>
        {testError && <p className="error" role="alert">{testError}</p>}
        {testing && <p role="status">Evaluating…</p>}
        {evaluation && <RuleEvaluationResult evaluation={evaluation} />}
      </form>
    </>}
  </section>
}

function RuleEditor({ agents, scopes, projects, busy, draft, error, isNew, knownTools, onCancel, onChange, onSave }: {
  agents: readonly AgentOption[]; scopes: ReturnType<typeof ruleScopeChoices>; projects: readonly AgentOption[]; busy: boolean; draft: RuleDraft; error: string | null; isNew: boolean
  knownTools: readonly string[]; onCancel: () => void; onChange: (draft: RuleDraft) => void; onSave: () => void
}) {
  const set = (change: Partial<RuleDraft>) => onChange({ ...draft, ...change })
  // The editor opens above the list, which can be far from the rule's Edit button: bring it into view with the
  // keyboard in its first field. It is keyed by the rule, so this runs once for each rule opened.
  const scope = useRef<HTMLSelectElement>(null)
  useEffect(() => {
    scope.current?.closest('form')?.scrollIntoView({ block: 'start' })
    scope.current?.focus({ preventScroll: true })
  }, [])
  return <form className="settings-form" onSubmit={event => { event.preventDefault(); onSave() }}>
    <fieldset className="settings-timeouts" disabled={busy}>
      <legend>{isNew ? 'New rule' : 'Edit rule'}</legend>
      <label>Scope
        <select ref={scope} value={draft.scope} onChange={event => set({ scope: event.target.value as RuleDraft['scope'] })}>
          {scopes.map(scope => <option key={scope.value} value={scope.value}>{scope.label}</option>)}
        </select></label>
      {draft.scope === 'agent' && <label>Agent
        <select value={draft.agentId} onChange={event => set({ agentId: event.target.value })} aria-describedby={agents.length === 0 ? 'rule-agent-help' : undefined}>
          <option value="">Choose an agent</option>
          {agents.map(agent => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
        </select>
        {agents.length === 0 && <small id="rule-agent-help">You have no agents yet. Create one under Agents, then add its rule here.</small>}</label>}
      {draft.scope === 'project' && (projects.length > 0
        ? <label>Project
          <select value={draft.projectId} onChange={event => set({ projectId: event.target.value })}>
            <option value="">Choose a project</option>
            {draft.projectId && !projects.some(project => project.id === draft.projectId) && <option value={draft.projectId}>Unknown project {draft.projectId.slice(0, 8)}</option>}
            {projects.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
          </select></label>
        : <label>Project ID
          <input value={draft.projectId} spellCheck={false} onChange={event => set({ projectId: event.target.value })} aria-describedby="rule-project-help" />
          <small id="rule-project-help">Your projects could not be listed, so enter the project’s ID.</small></label>)}
      <label>Kind
        <select value={draft.kind} onChange={event => set({ kind: event.target.value as RuleDraft['kind'] })}>
          <option value="shell">Shell command</option><option value="path">Path</option><option value="tool">Tool</option>
        </select></label>
      <label>Effect
        <select value={draft.effect} onChange={event => set({ effect: event.target.value as RuleDraft['effect'] })}>
          <option value="deny">Deny</option><option value="allow">Allow (exception to earlier denies in this scope)</option>
        </select></label>
      {draft.kind === 'path' && <label>Access
        <select value={draft.access} onChange={event => set({ access: event.target.value as RuleDraft['access'] })}>
          <option value="read_write">Read and write</option><option value="read">Read</option><option value="write">Write</option>
        </select></label>}
      {draft.kind === 'tool'
        ? <><label>Tool
          <input value={draft.pattern} maxLength={100} spellCheck={false} autoCapitalize="none" autoComplete="off"
            list="rule-known-tools" onChange={event => set({ pattern: event.target.value })} aria-describedby="rule-pattern-help" /></label>
          <datalist id="rule-known-tools">{knownTools.map(tool => <option key={tool} value={tool} />)}</datalist></>
        : <label>Pattern
          <input value={draft.pattern} maxLength={1000} spellCheck={false} onChange={event => set({ pattern: event.target.value })}
            aria-describedby="rule-pattern-help" /></label>}
      <small id="rule-pattern-help">{draft.kind === 'shell'
        ? "Words of the command, quoting removed: a lone * matches any words ('git push *' also matches 'git push'); inside a word * ? [...] and {a,b} match text; \\ escapes."
        : draft.kind === 'path'
          ? "Gitignore-style, relative to the workspace root: '.env*' matches at any depth, 'secrets/**' only at the root; a match also covers everything inside it."
          : "A Harness tool's exact name, or MCP tools as '<server>__<tool>', where * matches any characters ('github__*', '*__delete_*')."}</small>
      <label>Note <textarea rows={2} maxLength={2000} value={draft.note} onChange={event => set({ note: event.target.value })} /></label>
      <small>Shown to the agent when the rule refuses a call.</small>
      <label>Order in scope (optional)
        <input inputMode="numeric" value={draft.position} onChange={event => set({ position: event.target.value })} /></label>
      <small>Rules are checked in order; the last match in a scope decides. New rules go last.</small>
      <label><input type="checkbox" checked={draft.enabled} onChange={event => set({ enabled: event.target.checked })} /> Enabled</label>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="settings-actions">
        <button type="submit">{isNew ? 'Add rule' : 'Save rule'}</button>
        <button type="button" onClick={onCancel}>Cancel</button>
      </div>
    </fieldset>
  </form>
}

function RuleEvaluationResult({ evaluation }: { evaluation: RuleEvaluation }) {
  return <div className="rule-evaluation" role="status">
    <p><span className={`status-chip ${evaluation.allowed ? 'reachable' : 'unavailable'}`}>{evaluation.allowed ? 'allowed' : 'refused'}</span>
      {!evaluation.analysed && ' No shell or path deny rules apply, so the command was not parsed.'}</p>
    {evaluation.denials.map((denial, index) => <div className="deny-rule" key={`denial-${index}`}>
      <p><strong>{denial.construct}</strong>: {denial.reason}</p>
      <p className="muted">{denial.suggestion}</p>
    </div>)}
    {evaluation.matches.length > 0 && <>
      <h4>Matching rules</h4>
      <ul className="deny-rule-list">{evaluation.matches.map((match, index) => <li key={`match-${index}`}>
        <span className={`status-chip ${match.rule.effect === 'deny' ? 'unavailable' : 'reachable'}`}>{match.rule.effect}</span>{' '}
        {match.scope} <code>{match.rule.pattern}</code> {match.match === 'possible' ? '(possible match)' : ''} — <code>{match.subject}</code>
      </li>)}</ul>
    </>}
    {evaluation.commands && <>
      <h4>Commands that would run</h4>
      <ol className="deny-rule-list">{evaluation.commands.map((command, index) => <li key={`command-${index}`}>
        <code>{command.argv.map((word, position) => command.dynamic[position] ? `⟨${word}⟩` : word).join(' ')}</code>
        {command.origin !== 'command' && <small> — {command.origin}</small>}
      </li>)}</ol>
    </>}
    {evaluation.paths && evaluation.paths.length > 0 && <>
      <h4>Paths</h4>
      <ul className="deny-rule-list">{evaluation.paths.map((path, index) => <li key={`path-${index}`}>
        <code>{path.path}</code> <small>{path.access.replace('_', ' & ')} · {path.construct}</small>
      </li>)}</ul>
    </>}
    {evaluation.opaque && evaluation.opaque.length > 0 && <>
      <h4>Cannot be checked</h4>
      <ul className="deny-rule-list">{evaluation.opaque.map((item, index) => <li key={`opaque-${index}`}>
        <strong>{item.construct}</strong> <code>{item.source}</code><br /><small>{item.suggestion}</small>
      </li>)}</ul>
    </>}
  </div>
}
