import { useRef, useState } from 'react'

/** Keep the original tool objects. Filtering the list never changes selections or approval targets. */
export function useMcpToolFilter<T extends { name: string; title: string | null }>(server: string, tools: readonly T[]) {
  const [query, setQuery] = useState('')
  const input = useRef<HTMLInputElement>(null)
  const term = query.trim().toLowerCase()
  const filtered = term ? tools.filter(tool => tool.name.toLowerCase().includes(term) || tool.title?.toLowerCase().includes(term)) : tools
  const filter = (tools.length > 1 || query !== '') && <div className="mcp-tool-filter">
    <input aria-label={`Filter ${server} tools`} autoComplete="off" placeholder="Filter by tool name" ref={input} spellCheck={false}
      type="search" value={query} onChange={event => setQuery(event.target.value)} />
    {query !== '' && <button className="link-button" onClick={() => { setQuery(''); input.current?.focus() }} type="button">Clear filter</button>}
    {term && <span className="muted" role="status">{filtered.length ? `Showing ${filtered.length} of ${tools.length}` : 'No matching tools.'}</span>}
  </div>
  return { filter, filtered, filtering: term !== '' }
}
