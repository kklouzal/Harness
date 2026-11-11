import { createContext, useContext, useEffect } from 'react'

/**
 * How a form says it holds unsaved edits to the view that owns it. Settings asks before a section switch would unmount
 * a form that reported true, and registers one leave guard with the shell from the same reports, so leaving Settings
 * asks once too (DiscardChangesDialog.tsx); Account does the same for its panels, which include Rules and MCP servers.
 * A form reports false again when its draft equals what it loaded, and when it unmounts. A form rendered alone reports
 * to nobody.
 */
export const SettingsDirtyContext = createContext<(key: string, dirty: boolean) => void>(() => undefined)

/** Reports `dirty` under `key` while mounted. Compare against the loaded baseline: an untouched open editor is clean. */
export function useReportUnsavedChanges(key: string, dirty: boolean): void {
  const report = useContext(SettingsDirtyContext)
  useEffect(() => {
    report(key, dirty)
    return () => report(key, false)
  }, [report, key, dirty])
}
