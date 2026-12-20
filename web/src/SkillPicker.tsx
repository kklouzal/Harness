import { useEffect, useId, useRef, useState, type KeyboardEvent, type RefObject } from 'react'
import { api } from './appApi.ts'
import type { SkillChip } from './appTypes.ts'
import { decodeSkillPage, type SkillSummary } from './skillLibrary.ts'
import {
  heldBackWarning, MAX_ATTACHED_SKILLS, movePickerIndex, skillOriginLabel, skillPickerPath, skillPickerUnavailable, type SkillPickerOrigin,
} from './skillChips.ts'

const SEARCH_DELAY_MS = 200
const origins: readonly { value: SkillPickerOrigin; label: string }[] = [
  { value: 'all', label: 'All' }, { value: 'user', label: 'Mine' }, { value: 'learned', label: 'Learned' },
]

type Listing = { state: 'loading' } | { state: 'failed'; error: string } | { state: 'ready'; skills: SkillSummary[]; next: string | null }

/**
 * The chat box's skill picker: an anchored popover (a sheet on a phone) that lists the skills a message can carry,
 * searched by title and summary. Arrow keys move through the list from the search box, Enter attaches, Escape closes
 * and gives the focus back to the message box. At the limit the remaining skills are listed but disabled, with why.
 */
export function SkillPicker({ staged, onChoose, onClose, returnFocus }: {
  staged: readonly SkillChip[]
  onChoose: (skill: SkillChip) => void
  onClose: () => void
  returnFocus: RefObject<HTMLElement | null>
}) {
  const [query, setQuery] = useState('')
  const [origin, setOrigin] = useState<SkillPickerOrigin>('all')
  const [listing, setListing] = useState<Listing>({ state: 'loading' })
  // Each page is fetched independently. Keep the cursor trail, never the previous results.
  const [trail, setTrail] = useState<string[]>([])
  const after = trail.at(-1) ?? null
  const [active, setActive] = useState(-1)
  const [attempt, setAttempt] = useState(0)
  const search = useRef<HTMLInputElement>(null)
  const panel = useRef<HTMLDivElement>(null)
  const listId = useId()
  const optionId = (index: number) => `${listId}-${index}`

  useEffect(() => { search.current?.focus() }, [])

  useEffect(() => {
    const controller = new AbortController()
    // Never attach a result from the previous filter while the new lookup is pending.
    setListing({ state: 'loading' })
    const timer = window.setTimeout(() => {
      api<unknown>(skillPickerPath(query, origin, after), { signal: controller.signal }).then(value => {
        const page = decodeSkillPage(value, after)
        if (controller.signal.aborted) return
        setListing({ state: 'ready', skills: page.skills, next: page.nextCursor })
        setActive(page.skills.length > 0 ? 0 : -1)
      }).catch((failure: unknown) => {
        if (!controller.signal.aborted)
          setListing({ state: 'failed', error: failure instanceof Error ? failure.message : 'The skills could not be loaded.' })
      })
    }, query && !after ? SEARCH_DELAY_MS : 0)
    return () => { controller.abort(); window.clearTimeout(timer) }
  }, [query, origin, attempt, after])

  // A press outside the picker closes it, as Escape does, without taking the focus from where it went.
  useEffect(() => {
    const outside = (event: PointerEvent) => {
      // The toggle button closes it by itself.
      const target = event.target
      if (target instanceof Node && !panel.current?.contains(target)
        && !(target instanceof Element && target.closest('[data-skill-picker-toggle]'))) onClose()
    }
    document.addEventListener('pointerdown', outside)
    return () => document.removeEventListener('pointerdown', outside)
  }, [onClose])

  const skills = listing.state === 'ready' ? listing.skills : []
  const next = listing.state === 'ready' ? listing.next : null
  function changePage(nextTrail: string[]) {
    setTrail(nextTrail)
    search.current?.focus()
  }
  const close = () => { onClose(); window.setTimeout(() => returnFocus.current?.focus()) }
  const choose = (skill: SkillSummary) => {
    if (skillPickerUnavailable(staged, skill.id) !== null) return
    onChoose({ id: skill.id, title: skill.title, origin: skill.origin ?? 'learned',
      ...(skill.deliveredBytes !== undefined ? { bytes: skill.deliveredBytes } : {}) })
    // The third skill fills the message: the picker has nothing more to offer.
    if (staged.length + 1 >= MAX_ATTACHED_SKILLS) close()
  }
  useEffect(() => {
    if (active >= 0) document.getElementById(optionId(active))?.scrollIntoView({ block: 'nearest' })
  }, [active, listing])

  const onKeyDown = (event: KeyboardEvent) => {
    if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close(); return }
    if (event.target !== search.current) return
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault()
      setActive(index => movePickerIndex(index, event.key === 'ArrowDown' ? 1 : -1, skills.length))
    } else if (event.key === 'Home' && skills.length > 0 && event.ctrlKey) { event.preventDefault(); setActive(0) }
    else if (event.key === 'End' && skills.length > 0 && event.ctrlKey) { event.preventDefault(); setActive(skills.length - 1) }
    else if (event.key === 'Enter') {
      event.preventDefault()
      const skill = skills[active]
      if (skill) choose(skill)
    }
  }

  const full = staged.length >= MAX_ATTACHED_SKILLS
  const tooLarge = heldBackWarning(staged)
  return <div aria-label="Attach a skill" aria-modal="false" className="skill-picker" onKeyDown={onKeyDown} ref={panel} role="dialog">
    <div className="composer-popover-heading">
      <strong role="status">Skills · {staged.length} of {MAX_ATTACHED_SKILLS} attached</strong>
      <button className="link-button" type="button" onClick={close}>Done</button>
    </div>
    <div className="skill-picker-head">
      <label className="visually-hidden" htmlFor={`${listId}-search`}>Search skills to attach</label>
      <input aria-activedescendant={active >= 0 && skills[active] ? optionId(active) : undefined} aria-autocomplete="list"
        aria-controls={listId} aria-expanded="true" autoComplete="off" id={`${listId}-search`} maxLength={160}
        onChange={event => { setQuery(event.target.value); setTrail([]) }} placeholder="Search skills" ref={search} role="combobox" type="search" value={query} />
      <div aria-label="Show" className="skill-picker-origins" role="group">
        {origins.map(item => <button aria-pressed={origin === item.value} key={item.value} onClick={() => { setOrigin(item.value); changePage([]) }}
          type="button">{item.label}</button>)}
      </div>
    </div>
    {tooLarge && <p className="skill-picker-note skill-size-warning" role="status">{tooLarge}</p>}
    {full && <p className="skill-picker-note" role="status">A message can carry at most {MAX_ATTACHED_SKILLS} skills. Remove one above the message box to attach another.</p>}
    <ul aria-label="Skills" className="skill-picker-list" id={listId} role="listbox">
      {skills.map((skill, index) => {
        const unavailable = skillPickerUnavailable(staged, skill.id)
        return <li aria-disabled={unavailable !== null || undefined} aria-selected={index === active} className="skill-picker-option"
          id={optionId(index)} key={skill.id} onClick={() => choose(skill)} onMouseDown={event => event.preventDefault()}
          onMouseMove={() => { if (active !== index) setActive(index) }} role="option">
          <span className="skill-picker-title">
            <strong>{skill.title}</strong>
            <span className="skill-picker-tags">
              {skill.status === 'shadow' && <span className="tone-badge tone-info" title="A learned skill not yet activated: attaching it still delivers it with the message.">Learning</span>}
              <span className={`tone-badge${skill.origin === 'user' ? ' tone-positive' : ''}`}>{skillOriginLabel({ origin: skill.origin ?? 'learned' })}</span>
            </span>
          </span>
          {skill.summary && <span className="skill-picker-summary">{skill.summary}</span>}
          {unavailable && <span className="skill-picker-unavailable">{unavailable}</span>}
        </li>
      })}
    </ul>
    {listing.state === 'loading' && <p className="skill-picker-note" role="status">Loading skills…</p>}
    {listing.state === 'failed' && <p className="skill-picker-note error" role="alert">{listing.error}{' '}
      <button onClick={() => { setAttempt(value => value + 1); search.current?.focus() }} type="button">Try again</button></p>}
    {listing.state === 'ready' && skills.length === 0 && <p className="skill-picker-note" role="status">{after
      ? 'No more skills.' : query.trim() || origin !== 'all'
        ? <>No skills match. <button type="button" className="link-button" onClick={() => {
          setQuery(''); setOrigin('all'); changePage([])
        }}>Show all skills</button></> : 'No skills to attach yet. Write one in the Skill Library (Mine), or let your agents learn some.'}</p>}
    {(after || next) && <div className="skill-picker-pages" role="group" aria-label="Skill pages">
      <span role="status">Page {trail.length + 1}</span>
      {trail.length > 1 && <button type="button" onClick={() => changePage([])}>First page</button>}
      {after && <button type="button" onClick={() => changePage(trail.slice(0, -1))}>Previous page</button>}
      {next && <button type="button" onClick={() => changePage([...trail, next])}>Next page</button>}
    </div>}
  </div>
}
