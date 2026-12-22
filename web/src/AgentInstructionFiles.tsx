// The agent editor's read-only "Instruction files" section: the workspace-root AGENTS.md (else CLAUDE.md) that Harness
// delivers to this agent's runs, and SUBAGENTS.md for its subagent members, as the server reads them now
// (docs/context.md "Project instructions"). Mount it with `key={agentId}`. It renders inside the agent form, so its
// buttons never submit, and file text is shown as plain text only.
import { useEffect, useId, useState } from 'react'
import { api, failureText } from './appApi.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { decodeInstructionFiles, instructionAudience, instructionFilesPath, instructionSizeText, type InstructionFilesView } from './agentInstructionFiles.ts'
import { formatDateTime } from './dateTime.ts'
import { useFocusAfter } from './focusRestore.ts'
import { workspaceClasses } from './viewArchitecture.ts'

export function AgentInstructionFiles({ agentId }: { agentId: string }) {
  const id = useId()
  const [view, setView] = useState<InstructionFilesView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(true)
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    api<unknown>(instructionFilesPath(agentId), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        setView(decodeInstructionFiles(value)); setError(null); setLoading(false)
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return
        setView(null); setError(failureText(reason, 'The instruction files could not be read.')); setLoading(false)
      })
    return () => controller.abort()
  }, [agentId, attempt])

  const focusAfterRead = useFocusAfter(loading)
  const readAgain = () => { focusAfterRead(); setAttempt((value) => value + 1) }
  const reload = <button disabled={loading} onClick={readAgain} type="button">{loading && view ? 'Reading…' : 'Refresh'}</button>
  return <section aria-labelledby={`${id}-title`} className={`${workspaceClasses.surface} agent-instruction-files`}>
    <WorkspaceSurfaceHeader
      actions={view ? reload : undefined}
      description="Read-only. Harness also gives every run the instruction file at the root of this agent’s workspace, as project instructions below the system prompt: AGENTS.md, or CLAUDE.md when there is no AGENTS.md. Subagent members get SUBAGENTS.md instead when it exists. The agent writes these files; /init in Chat asks it to."
      title="Instruction files"
      titleId={`${id}-title`}
    />
    {error && <div className="error" role="alert"><span>{error}</span><button disabled={loading} onClick={readAgain} type="button">Retry</button></div>}
    {!view && !error && <p className="muted" role="status">Reading instruction files…</p>}
    {view && !view.available && <p className="muted" role="status">The workspace cannot be read right now, so its instruction files are not shown. Runs read them for themselves; try Refresh later.</p>}
    {view?.available && view.files.length === 0 && <p className="muted">No instruction file at the workspace root (<code>{view.workspacePath}</code>), so runs get the system prompt only.</p>}
    {view?.available && view.files.length > 0 && <ul className="instruction-file-list">
      {view.files.map((file) => <li key={file.name}>
        <p className="instruction-file-head"><code>{file.name}</code><span>{instructionAudience(file)}</span></p>
        {file.problem !== null
          ? <p className="instruction-file-problem">Not delivered: {file.problem}. Runs are told so instead of receiving it.</p>
          : <>
            <small>{instructionSizeText(file)}{file.modifiedAt && <> · last changed <time dateTime={file.modifiedAt}>{formatDateTime(file.modifiedAt)}</time></>} · <code>{view.workspacePath}/{file.name}</code></small>
            {file.content !== null && file.content !== '' && <details>
              <summary>Show the delivered text of {file.name}</summary>
              <pre aria-label={`Delivered text of ${file.name}`} tabIndex={0}>{file.content}</pre>
            </details>}
          </>}
      </li>)}
    </ul>}
    <small className="instruction-file-note">{view && <>Up to {view.deliveryLimitBytes.toLocaleString('en-US')} bytes of a file are delivered. </>}Instruction files in subfolders are added when the agent works below them. Coding conversations run in their project’s worktree and get the project’s own instruction files, not these.</small>
  </section>
}
