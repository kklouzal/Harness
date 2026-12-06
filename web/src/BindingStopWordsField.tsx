// The voice binding editor's stop words (docs/channels.md#voice-stop-word): the words or short phrases that, said with the
// agent's name, stop everything the bot plays. Entries are validated when the binding is saved (normalizeVoiceStopPhrases).
import { useId } from 'react'
import { DEFAULT_VOICE_STOP_PHRASES, MAX_VOICE_STOP_PHRASE_WORDS, MAX_VOICE_STOP_PHRASES } from './channelManagement.ts'

export function BindingStopWordsField({ phrases, agentName, onChange, help, disabled = false }: {
  phrases: readonly string[]
  agentName: string
  onChange: (phrases: string[]) => void
  help?: string
  disabled?: boolean
}) {
  const id = useId()
  const set = (index: number, value: string) => onChange(phrases.map((phrase, at) => at === index ? value : phrase))
  return <fieldset aria-describedby={`${id}-help`} className="channel-binding-stop-words" disabled={disabled}>
    <legend>Stop words</legend>
    <small id={`${id}-help`}>{help ?? <>Saying {agentName ? `“${agentName}”` : 'the agent’s name'} with one of these stops everything the bot is playing in this channel; it is not sent to the agent. The default is “{DEFAULT_VOICE_STOP_PHRASES.join('”, “')}”. Each entry is a word or a phrase of up to {MAX_VOICE_STOP_PHRASE_WORDS} words; a phrase must be said exactly. A single word may be repeated or followed by one of “it”, “that”, “now”, “please”, “talking” or “playing”, so “keep” would also stop on “keep playing”.</>}</small>
    {phrases.map((phrase, index) => <div className="channel-binding-stop-word" key={index}>
      <input aria-label={`Stop word ${index + 1}`} maxLength={160} value={phrase} onChange={(event) => set(index, event.target.value)} />
      <button aria-label={`Remove stop word ${index + 1}`} disabled={phrases.length === 1} onClick={() => onChange(phrases.filter((_, at) => at !== index))} type="button">Remove</button>
    </div>)}
    <div><button disabled={phrases.length >= MAX_VOICE_STOP_PHRASES} onClick={() => onChange([...phrases, ''])} type="button">Add stop word</button></div>
  </fieldset>
}
