import { createContext, useContext, useEffect } from 'react'

/**
 * How a Settings form says it holds unsaved edits. The Settings owner asks before a section switch would unmount a
 * form that reported true; a form reports false again when its draft equals what it loaded, and when it unmounts.
 * Outside Settings (a form rendered alone) reporting does nothing.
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
