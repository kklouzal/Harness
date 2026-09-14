import type { ReactNode } from 'react'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { wikiTopics, type WikiTopic } from './wikiNavigation.ts'

export function WikiTopicTree({ pages, selected, select }: {
  pages: readonly MemoryWikiPageSummary[]; selected: string | null; select: (id: string) => void
}) {
  function group(topic: WikiTopic): ReactNode {
    return <ul className="wiki-topics">
      {topic.pages.map(page => <li key={page.id}><button type="button" className={selected === page.id ? 'selected' : undefined}
        onClick={() => select(page.id)} title={page.path}><strong>{page.title}</strong><small>{page.path}</small></button></li>)}
      {topic.children.map(child => <li key={child.path}><details open><summary>{child.name}</summary>{group(child)}</details></li>)}
    </ul>
  }
  return group(wikiTopics(pages))
}
