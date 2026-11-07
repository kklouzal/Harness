import type { ReactNode } from 'react'
import { MAX_CREDENTIAL_HEADER_NAME, MAX_CREDENTIAL_HEADER_VALUE, type CredentialAction, type CredentialHeaderDraft } from './httpCredential.ts'

// Write-only credential controls shared by the MCP server form and the HTTP provider form.

const actionLabels: Record<CredentialAction, string> = { keep: 'Keep it', replace: 'Replace it', remove: 'Remove it' }
const allActions: readonly CredentialAction[] = ['keep', 'replace', 'remove']

/** A stored credential: what is stored (never its values) and the keep / replace / remove choice. */
export function StoredCredentialActions({ id, summary, value, onChange, choices = allActions, children }: {
  id: string
  summary: ReactNode
  value: CredentialAction
  onChange: (value: CredentialAction) => void
  choices?: readonly CredentialAction[] | undefined
  children?: ReactNode
}) {
  return <div className="mcp-credential-actions" role="radiogroup" aria-labelledby={`${id}-stored`}>
    <p className="muted" id={`${id}-stored`}>{summary}</p>
    {choices.map(choice => <label className="checkbox-label" key={choice}>
      <input checked={value === choice} name={`${id}-credential`} type="radio" onChange={() => onChange(choice)} />
      <span>{actionLabels[choice]}</span></label>)}
    {children}
  </div>
}

/** Static header name/value rows (values are password fields) and "Add header"; the first name field gets `firstNameId`. */
export function CredentialHeaderRows({ id, firstNameId, headers, invalid, onChange }: {
  id: string
  firstNameId: string
  headers: readonly CredentialHeaderDraft[]
  invalid: boolean
  onChange: (headers: CredentialHeaderDraft[]) => void
}) {
  return <>
    {headers.map((header, index) => <div className="mcp-header-row" key={index}>
      <div className="mcp-field"><label htmlFor={index === 0 ? firstNameId : `${id}-header-${index}-name`}>Name</label>
        <input aria-invalid={invalid || undefined} autoCapitalize="none" autoComplete="off" id={index === 0 ? firstNameId : `${id}-header-${index}-name`}
          maxLength={MAX_CREDENTIAL_HEADER_NAME} placeholder="X-Api-Key" spellCheck={false} value={header.name}
          onChange={event => onChange(headers.map((item, position) => position === index ? { ...item, name: event.target.value } : item))} /></div>
      <div className="mcp-field"><label htmlFor={`${id}-header-${index}-value`}>Value</label>
        <input aria-invalid={invalid || undefined} autoCapitalize="none" autoComplete="new-password" id={`${id}-header-${index}-value`}
          maxLength={MAX_CREDENTIAL_HEADER_VALUE} spellCheck={false} type="password" value={header.value}
          onChange={event => onChange(headers.map((item, position) => position === index ? { ...item, value: event.target.value } : item))} /></div>
      <button aria-label={`Remove header ${index + 1}`} className="secondary-button" disabled={headers.length === 1} type="button"
        onClick={() => onChange(headers.filter((_, position) => position !== index))}>Remove</button>
    </div>)}
    <button className="secondary-button" type="button" onClick={() => onChange([...headers, { name: '', value: '' }])}>Add header</button>
  </>
}
