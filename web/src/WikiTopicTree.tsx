import { useState, type ReactNode } from 'react'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { wikiTopics, type WikiTopic } from './wikiNavigation.ts'

function selectedBelow(topic: WikiTopic, selected: string | null): boolean {
  return Boolean(selected && topic.pages.some((page) => page.id === selected)) ||
    topic.children.some((child) => selectedBelow(child, selected))
}

function pageLabel(page: MemoryWikiPageSummary): string {
  return page.path.slice(page.path.lastIndexOf('/') + 1)
}

function topicPageCount(topic: WikiTopic): number {
  return topic.pages.length + topic.children.reduce((count, child) => count + topicPageCount(child), 0)
}

export function WikiTopicTree({ pages, selected, select }: {
  pages: readonly MemoryWikiPageSummary[]; selected: string | null; select: (id: string) => void
}) {
  const [expandedTopics, setExpandedTopics] = useState<ReadonlySet<string>>(() => new Set())

  function group(topic: WikiTopic): ReactNode {
    return <ul className="wiki-topics">
      {topic.pages.map(page => <li className="wiki-topic-page" key={page.id}><button aria-current={selected === page.id ? 'page' : undefined}
        className={selected === page.id ? 'selected' : undefined} onClick={() => select(page.id)} title={page.path} type="button">
        <strong>{page.title}</strong>{page.title === pageLabel(page) ? null : <small>{pageLabel(page)}</small>}
      </button></li>)}
      {topic.children.map(child => <li className="wiki-topic-folder" key={child.path}><details onToggle={(event) => setExpandedTopics((current) => {
        const next = new Set(current)
        if (event.currentTarget.open) next.add(child.path)
        else next.delete(child.path)
        return next
      })} open={selectedBelow(child, selected) || expandedTopics.has(child.path)}>
        <summary><span>{child.name}</span><small>{topicPageCount(child)}</small></summary>{group(child)}
      </details></li>)}
    </ul>
  }
  return group(wikiTopics(pages))
}
