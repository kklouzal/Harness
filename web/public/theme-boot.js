'use strict'
// Puts this browser's theme on the page before its first paint; web/src/theme.ts (ThemeController) owns it from then
// on. A classic script in <head>, after the color-scheme and theme-color metas and before the stylesheets, rather than
// inline: the CSP admits only same-origin script files. It must decide exactly as theme.ts's readThemeChoice and
// resolveTheme do, with themeChromeColour's light value (theme.test.ts checks both). Dark is the default, also when
// storage is blocked; only Light, or System on a device set to light, gives the light theme.
;(() => {
  let choice = null
  try { choice = window.localStorage.getItem('harness:theme') } catch { /* Blocked storage: Dark. */ }
  const light = choice === 'light' || (choice === 'system' && window.matchMedia('(prefers-color-scheme: light)').matches)
  document.documentElement.dataset.theme = light ? 'light' : 'dark'
  if (!light) return // index.html's metas already say dark.
  document.querySelector('meta[name="color-scheme"]')?.setAttribute('content', 'light')
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', '#e9eeed')
})()
