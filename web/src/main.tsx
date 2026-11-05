import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '@fontsource-variable/inter'
import '@fontsource-variable/jetbrains-mono'
import { AccountSessionBoundary } from './AccountSessionBoundary'
import { createBrowserSessionController, retireLegacyBrowserState } from './accountSessionBrowser.ts'
import { captureCapabilityFragment, restoreCapabilityFragment } from './capabilityFragment.ts'
import { retireWithClearSiteData } from './clientUpgrade.ts'
import './styles.css'

// Before anything else can observe the address or storage.
const arrivedHash = window.location.hash
const capability = captureCapabilityFragment(window)
retireLegacyBrowserState()

// No account is admitted until the upgrade entry has run; a replaced document never starts one at all.
void retireWithClearSiteData({
  storage: () => window.localStorage,
  fetch: (path, init) => window.fetch(path, init),
  reload: () => {
    if (capability) restoreCapabilityFragment(window, arrivedHash)
    window.location.reload()
  },
}).then((replaced) => {
  if (replaced) return
  const controller = createBrowserSessionController(capability)
  void controller.start()

  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <AccountSessionBoundary controller={controller} />
    </StrictMode>,
  )
})
