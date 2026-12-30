import type { SkillChip } from './appTypes.ts'

/** The skills a message carries to the agent. */
export function MessageSkills({ skills }: { skills: readonly SkillChip[] | undefined }) {
  if (!skills?.length) return null
  return (
    <ul className="message-skills" aria-label="Attached skills">
      {skills.map((skill) => skill.attachable === false
        ? <li className="message-skill-retired" key={skill.id} title="Retired in the Skill Library since it was attached; a later turn does not receive it">
          Skill: {skill.title} (retired)
        </li>
        : <li key={skill.id} title={skill.origin === 'user' ? 'Your skill, delivered with this message' : 'A learned skill, delivered with this message'}>
          Skill: {skill.title}
        </li>)}
    </ul>
  )
}
