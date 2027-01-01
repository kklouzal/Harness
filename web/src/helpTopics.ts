/** The topic rail, Go to results and allowed Help fragments share this directory. */
export const guideTopics = [
  { id: 'help-start', keywords: 'navigate search magnifier menu find dashboard setup', title: 'Getting around', summary: 'Views, search and status' },
  { id: 'help-chat', keywords: 'messages conversations files attachments upload paste queue queued answer edit resend clear compact skills gear reasoning injections tools task ledger goal requests rules', title: 'Chat', summary: 'Messages, files and context' },
  { id: 'help-commands', keywords: 'slash command templates autocomplete custom shortcuts', title: 'Slash commands', summary: 'Typed in the message box' },
  { id: 'help-coding', keywords: 'code git repository branch files terminal plan build rewind review pull request checkpoint task ledger parts', title: 'Coding', summary: 'Projects, changes and rewinds' },
  { id: 'help-teams', keywords: 'teammates tasks child messages delegation', title: 'Subagents', summary: 'Teams an agent starts' },
  { id: 'help-agents', keywords: 'system prompts heartbeat memory wiki dreaming active remember forget calibration restore', title: 'Agents and memory', summary: 'Prompts, memory and Wiki history' },
  { id: 'help-skills', keywords: 'skill library procedures write learn learned mine keep attach restore active shadow disable retire', title: 'Skill Library', summary: 'Write, attach and manage skills' },
  { id: 'help-cron', keywords: 'cron jobs daily interval schedule calendar time zone', title: 'Cron', summary: 'Scheduled prompts' },
  { id: 'help-devices', keywords: 'ssh companion install pairing register permissions folders satellite keys approvals', title: 'Devices and SSH', summary: 'Your computers and hosts' },
  { id: 'help-channels', keywords: 'cloak bindings channel bot accounts access users speech voice text replies forums join room membership group follow sidechat', title: 'Channels', summary: 'Cloak text and voice' },
  { id: 'help-usage', keywords: 'metrics spending pricing reports per model provider tokens', title: 'Usage', summary: 'Tokens, speed and cost' },
  { id: 'help-account', keywords: 'theme appearance dark light password reset recovery email sessions desktop notifications feedback screenshot sounds personal login codex claude mcp', title: 'Account', summary: 'Sign-in, providers, notifications' },
  { id: 'help-admin', keywords: 'admin feedback smtp mail invitations access rules guardrails settings providers api keys search ebay tool servers mcp languages', title: 'Administration', summary: 'Accounts, providers and limits' },
  { id: 'help-keyboard', keywords: 'enter tab escape shortcuts ctrl command hotkeys time zone', title: 'Keyboard and times', summary: 'Shortcuts and how times are shown' },
] as const

export const providerTopics = [
  { id: 'provider-setup', title: 'Provider setup', summary: 'Shared requirements' },
  { id: 'vllm-launch', title: 'vLLM', summary: 'Flags and feature gates' },
  { id: 'llama-launch', title: 'llama.cpp', summary: 'Flags, slots, and cache lanes' },
  { id: 'tensorfold-launch', title: 'TensorFold', summary: 'Setup, flags, and tokenizer requirements' },
  { id: 'reasoning-controls', title: 'Reasoning', summary: 'Effort and token budgets' },
  { id: 'telemetry', title: 'Telemetry', summary: 'Cache and provider metrics' },
  { id: 'maintenance-status', title: 'Maintenance', summary: 'Failures, recovery, and execution status' },
] as const

export const helpTopics = [...guideTopics, ...providerTopics]
export type HelpTopicId = typeof helpTopics[number]['id']
