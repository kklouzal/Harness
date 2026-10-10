import { useState, type ReactNode } from 'react'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { wikiTopics, type WikiTopic } from './wikiNavigation.ts'

function pageLabel(page: MemoryWikiPageSummary): string {
  return page.path.slice(page.path.lastIndexOf('/') + 1)
}

function topicPageCount(topic: WikiTopic): number {
  return topic.pages.length + topic.children.reduce((count, child) => count + topicPageCount(child), 0)
}

// Folder paths are the page path's proper prefixes (see wikiTopics).
function withAncestors(expanded: ReadonlySet<string>, path: string | null): ReadonlySet<string> {
  if (path === null) return expanded
  const segments = path.split('/').slice(0, -1)
  const ancestors = segments.map((_, index) => segments.slice(0, index + 1).join('/'))
  if (ancestors.every((ancestor) => expanded.has(ancestor))) return expanded
  return new Set([...expanded, ...ancestors])
}

/**
 * Folder disclosure state is owned here and mirrors the DOM `open` state: the
 * user may collapse any folder, and a change of the selected page reveals its
 * ancestors once (including selections made outside this tree).
 */
export function WikiTopicTree({ pages, selected, select }: {
  pages: readonly MemoryWikiPageSummary[]; selected: string | null; select: (id: string) => void
}) {
  const selectedPath = selected === null ? null : pages.find((page) => page.id === selected)?.path ?? null
  const [revealedPath, setRevealedPath] = useState(selectedPath)
  const [expandedTopics, setExpandedTopics] = useState<ReadonlySet<string>>(() => withAncestors(new Set(), selectedPath))
  if (revealedPath !== selectedPath) {
    setRevealedPath(selectedPath)
    setExpandedTopics((current) => withAncestors(current, selectedPath))
  }

  function setTopicOpen(path: string, open: boolean) {
    setExpandedTopics((current) => {
      if (current.has(path) === open) return current
      const next = new Set(current)
      if (open) next.add(path)
      else next.delete(path)
      return next
    })
  }

  function group(topic: WikiTopic): ReactNode {
    return <ul className="wiki-topics">
      {topic.pages.map(page => <li className="wiki-topic-page" key={page.id}><button aria-current={selected === page.id ? 'page' : undefined}
        className={selected === page.id ? 'selected' : undefined} onClick={() => select(page.id)} title={page.path} type="button">
        <strong>{page.title}</strong>{page.title === pageLabel(page) ? null : <small>{pageLabel(page)}</small>}
      </button></li>)}
      {/* React clears event.currentTarget after dispatch, so read it before a deferred updater runs. */}
      {topic.children.map(child => <li className="wiki-topic-folder" key={child.path}><details
        onToggle={(event) => setTopicOpen(child.path, event.currentTarget.open)} open={expandedTopics.has(child.path)}>
        <summary><span>{child.name}</span><small>{topicPageCount(child)}</small></summary>{group(child)}
      </details></li>)}
    </ul>
  }
  return group(wikiTopics(pages))
}
