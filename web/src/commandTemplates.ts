import { ApiError, failureText } from './appApi.ts'
import { hasServerText, isRecord } from './jsonValues.ts'
import { COMMAND_NAME_PATTERN } from './slashCommands.ts'

// Instance-wide (shared) command templates (`/api/command-templates`): markdown with optional
// frontmatter, edited in Settings and listed as `global` slash commands.

export type CommandTemplate = {
  id: string
  name: string
  content: string
  revision: number
  description: string | null
  argumentHint: string | null
  agent: string | null
  model: string | null
  subagent: boolean
  createdAt: string
  updatedAt: string
}

export const COMMAND_TEMPLATES_PATH = '/api/command-templates'
/** Server bound on a template's whole content, in UTF-8 bytes. */
export const MAX_COMMAND_TEMPLATE_BYTES = 32_768

export const commandTemplatePath = (id: string) => `${COMMAND_TEMPLATES_PATH}/${encodeURIComponent(id)}`
export const commandTemplateDeletePath = (template: Pick<CommandTemplate, 'id' | 'revision'>) =>
  `${commandTemplatePath(template.id)}?expectedRevision=${template.revision}`

/** Frontmatter values (CommandTemplates.Bounded): 1+ characters as written; a quoted value may be only spaces. */
const nullableText = (value: unknown): value is string | null => value === null || typeof value === 'string' && value.length > 0
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))

export function decodeCommandTemplate(value: unknown): CommandTemplate {
  if (!isRecord(value) || typeof value.id !== 'string' || value.id.length === 0
      || typeof value.name !== 'string' || !COMMAND_NAME_PATTERN.test(value.name)
      || typeof value.content !== 'string' || !hasServerText(value.content)
      || !Number.isSafeInteger(value.revision) || (value.revision as number) < 1
      || !nullableText(value.description) || !nullableText(value.argumentHint) || !nullableText(value.agent)
      || !nullableText(value.model) || typeof value.subagent !== 'boolean'
      || !timestamp(value.createdAt) || !timestamp(value.updatedAt))
    throw new Error('Command templates returned invalid data.')
  return {
    id: value.id, name: value.name, content: value.content, revision: value.revision as number,
    description: value.description, argumentHint: value.argumentHint, agent: value.agent, model: value.model,
    subagent: value.subagent, createdAt: value.createdAt, updatedAt: value.updatedAt,
  }
}

export function decodeCommandTemplates(value: unknown): CommandTemplate[] {
  if (!Array.isArray(value)) throw new Error('Command templates returned invalid data.')
  const templates = value.map(decodeCommandTemplate)
  if (new Set(templates.map((template) => template.id)).size !== templates.length
      || new Set(templates.map((template) => template.name)).size !== templates.length)
    throw new Error('Command templates returned duplicate entries.')
  return templates
}

/** Replaces or inserts a saved template, keeping the listing's name order. */
export function upsertCommandTemplate(templates: readonly CommandTemplate[], saved: CommandTemplate): CommandTemplate[] {
  return [...templates.filter((template) => template.id !== saved.id), saved]
    .sort((left, right) => left.name < right.name ? -1 : left.name > right.name ? 1 : 0)
}

/** A create (no revision) or revision-guarded update body; throws an actionable error for invalid drafts. */
export function commandTemplateSaveBody(draft: { name: string; content: string }, expectedRevision: number | null) {
  if (!COMMAND_NAME_PATTERN.test(draft.name))
    throw new Error('Command names are 1 to 32 lowercase letters, digits, hyphens or underscores, starting with a letter or digit.')
  if (!hasServerText(draft.content)) throw new Error('Enter the template content.')
  if (new TextEncoder().encode(draft.content).length > MAX_COMMAND_TEMPLATE_BYTES)
    throw new Error(`Template content is limited to ${MAX_COMMAND_TEMPLATE_BYTES.toLocaleString()} bytes.`)
  return expectedRevision === null
    ? { name: draft.name, content: draft.content }
    : { name: draft.name, content: draft.content, expectedRevision }
}

/** The server's sentence (parse diagnostics, reserved or conflicting names), with recovery for a stale revision. */
export function commandTemplateFailure(reason: unknown, fallback: string): string {
  if (reason instanceof ApiError && reason.code === 'stale_revision')
    return 'This template was changed or deleted since it was loaded. Reload the templates and try again on the current version; copy any unsaved edits first.'
  return failureText(reason, fallback)
}

/** The template's agent, model and subagent frontmatter, for its listing row. */
export function commandTemplateTarget(template: Pick<CommandTemplate, 'agent' | 'model' | 'subagent'>): string {
  return [
    `Agent: ${template.agent ?? 'the conversation’s'}`,
    `Model: ${template.model ?? 'the conversation’s'}`,
    template.subagent ? 'Runs as a subagent in a new conversation' : null,
  ].filter((part) => part !== null).join(' · ')
}
