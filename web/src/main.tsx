import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '@fontsource-variable/inter'
import '@fontsource-variable/jetbrains-mono'
import { AccountSessionBoundary } from './AccountSessionBoundary'
import { createBrowserSessionController, retireLegacyBrowserState } from './accountSessionBrowser.ts'
import { captureCapabilityFragment } from './capabilityFragment.ts'
import { retireWithClearSiteData, takeUpgradeReloadFlag, upgradeReloadAddress } from './clientUpgrade.ts'
import { ThemeContext, ThemeController } from './theme.ts'
import { installViewportFit } from './viewportFit.ts'
import './styles.css'

// public/theme-boot.js put the stored theme on the page before its first paint; from here the controller owns it.
const theme = new ThemeController(window)
// Before anything else can observe the address or storage.
const arrivedHash = window.location.hash
const upgradeReloaded = takeUpgradeReloadFlag(window)
const capability = captureCapabilityFragment(window)
retireLegacyBrowserState()
// Before the first paint, so a short window starts in the compact layout; for the page's lifetime.
installViewportFit(window)

// No account is admitted until the upgrade entry has run; a replaced document never starts one at all.
void retireWithClearSiteData({
  storage: () => window.localStorage,
  fetch: (path, init) => window.fetch(path, init),
  reloaded: upgradeReloaded,
  // A capability link read before this goes back in the address for that one reload, or a person's first link in this
  // browser would land on the sign-in page with nothing said.
  reload: () => window.location.replace(upgradeReloadAddress(window.location, capability ? arrivedHash : window.location.hash)),
}).then((replaced) => {
  if (replaced) return
  const controller = createBrowserSessionController(capability)
  void controller.start()

  createRoot(document.getElementById('root')!).render(
    <StrictMode>
      <ThemeContext value={theme}>
        <AccountSessionBoundary controller={controller} />
      </ThemeContext>
    </StrictMode>,
  )
})
