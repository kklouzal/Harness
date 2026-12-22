// Production CSS and document shell in isolated Chromium; no API, model, SDK room, or remote URL.
// Run: npm --prefix web run test:styles. Exit status is nonzero on any failed check.
// `node scripts/test-styles.mjs --write-icons` regenerates the PNG app icons from web/public/favicon.svg
// (the single icon source) with the pinned browser runtime; the default run verifies they still match it.
import assert from 'node:assert/strict'
import { readFile, writeFile, access } from 'node:fs/promises'
import { createHash } from 'node:crypto'
const root = new URL('../', import.meta.url)
const { chromium } = await import(new URL('src/Harness.BrowserRuntime/node_modules/playwright/index.mjs', root))
const styles = await readFile(new URL('web/src/styles.css', root), 'utf8')
const indexHtml = await readFile(new URL('web/index.html', root), 'utf8')
const publicUrl = name => new URL(`web/public/${name.replace(/^\//, '')}`, root)
const faviconSvg = await readFile(publicUrl('favicon.svg'), 'utf8')
const manifest = JSON.parse(await readFile(publicUrl('manifest.json'), 'utf8'))
// Full-bleed icons are drawn on the manifest background colour, which is also the favicon tile colour, so
// platforms that mask or round icons themselves never show a transparent corner.
const iconTargets = [
  { file: 'apple-touch-icon.png', size: 180, fullBleed: true },
  { file: 'icon-192.png', size: 192, fullBleed: false },
  { file: 'icon-512.png', size: 512, fullBleed: false },
  { file: 'icon-maskable-512.png', size: 512, fullBleed: true },
]
const browser = await chromium.launch({ headless: true,
  executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
const checks = [], failures = []
async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: error.message }) }
}
const frame = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
const settle = page => page.evaluate(frame)

async function renderIcon(page, { size, fullBleed }) {
  await page.setViewportSize({ width: size, height: size })
  await page.setContent(`<style>html, body { margin: 0; background: ${fullBleed ? manifest.background_color : 'transparent'}; }
    img { display: block; }</style><img alt="" width="${size}" height="${size}"
    src="data:image/svg+xml;base64,${Buffer.from(faviconSvg).toString('base64')}">`)
  await page.locator('img').evaluate(image => image.decode())
  return page.screenshot({ clip: { x: 0, y: 0, width: size, height: size }, omitBackground: !fullBleed })
}

try {
  if (process.argv.includes('--write-icons')) {
    const page = await browser.newPage()
    for (const target of iconTargets) await writeFile(publicUrl(target.file), await renderIcon(page, target))
    await page.close()
  }

  // Original shell fixture: status dropdown, reduced motion, settings selection, hidden content, narrow navigation.
  const page = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  await page.route('**/*', route => route.abort())
  await page.setContent(`<style>${styles}</style><div class="app-shell">
    <header class="topbar"><div class="brand"><h1>Harness</h1><span>Workspace</span></div>
      <button class="nav-menu-toggle" aria-expanded="false">Navigation: Chat</button>
      <nav class="primary-navigation">${Array.from({ length: 10 }, (_, i) => `<button>Navigation ${i}</button>`).join('')}</nav>
      <details class="system-status" open><summary><span class="health-dot ready"></span><strong>System ready</strong></summary>
        <dl class="status-list"><div><dt>Server</dt><dd>Ready</dd></div><div><dt>Database</dt><dd>Ready</dd></div></dl></details>
    </header><main><div class="workspace-frame" data-view="chat"><aside class="workspace-pane workspace-rail"></aside>
      <section class="workspace-pane workspace-content"><div class="help-content">Help</div>
        <label class="ask-user-choice"><input type="radio">Choice</label>
        <nav class="settings-navigation"><button aria-current="true">Selected</button></nav>
        <form class="rail-form" hidden>Must stay hidden</form><div class="channel-account-bindings" hidden>Hidden bindings</div>
      </section></div></main></div>`)
  await check('desktop status dropdown is not clipped by topbar scrolling', async () => {
    assert.equal(await page.evaluate(() => {
      const card = document.querySelector('.status-list > div')
      const bounds = card.getBoundingClientRect()
      return card.contains(document.elementFromPoint(bounds.x + bounds.width / 2, bounds.y + bounds.height / 2))
    }), true)
  })
  await page.emulateMedia({ reducedMotion: 'reduce' })
  await check('reduced motion wins cascade for choices and help scroll', async () => {
    const values = await page.evaluate(() => [getComputedStyle(document.querySelector('.ask-user-choice')).transitionDuration,
      getComputedStyle(document.querySelector('.help-content')).scrollBehavior])
    assert.deepEqual(values, ['0s', 'auto'])
  })
  await check('selected settings have a defined background and hidden content stays absent', async () => {
    const values = await page.evaluate(() => ({
      background: getComputedStyle(document.querySelector('.settings-navigation button')).backgroundColor,
      hidden: [...document.querySelectorAll('[hidden]')].map(element => getComputedStyle(element).display),
    }))
    assert.notEqual(values.background, 'rgba(0, 0, 0, 0)')
    assert.deepEqual(values.hidden, ['none', 'none'])
  })
  for (const width of [320, 560, 760, 900, 1300]) {
    await page.setViewportSize({ width, height: 900 })
    // Phones (<= 720px) collapse the navigation behind its menu button; wider layouts show it inline.
    const phone = width <= 720
    await check(`navigation is ${phone ? 'behind the menu button' : 'inline'} at ${width}px`, async () => {
      const shown = await page.evaluate(() => [document.querySelector('.nav-menu-toggle'), document.querySelector('.primary-navigation')]
        .map(element => getComputedStyle(element).display !== 'none'))
      assert.deepEqual(shown, phone ? [true, false] : [false, true])
    })
    await page.evaluate(open => document.querySelector('.primary-navigation').classList.toggle('open', open), phone)
    // A resize can retain an already-focused element without a new focus scroll.
    // Exercise an actual fresh focus transition, as keyboard navigation does.
    await page.locator('.primary-navigation button').first().focus()
    await page.locator('.primary-navigation button').last().focus()
    await settle(page)
    await check(`keyboard navigation remains reachable at ${width}px`, async () => {
      const values = await page.evaluate(() => {
        const nav = document.querySelector('.primary-navigation').getBoundingClientRect()
        const button = document.activeElement.getBoundingClientRect()
        return { left: button.left >= nav.left - 1, right: button.right <= nav.right + 1,
          summary: document.querySelector('.system-status summary').getBoundingClientRect().right <= innerWidth }
      })
      assert.deepEqual(values, { left: true, right: true, summary: true })
    })
    await page.evaluate(() => document.querySelector('.primary-navigation').classList.remove('open'))
  }
  await page.close()

  await check('document shell describes the workspace and links existing icons and manifest', async () => {
    const meta = name => indexHtml.match(new RegExp(`<meta name="${name}" content="([^"]*)"`))?.[1]
    assert.match(indexHtml, /<html lang="en">/)
    assert.ok(meta('description') && !/service status/i.test(meta('description')), 'meta description is stale or missing')
    assert.equal(meta('color-scheme'), 'dark')
    assert.equal(meta('theme-color'), manifest.theme_color)
    const links = Object.fromEntries([...indexHtml.matchAll(/<link rel="([^"]+)" href="([^"]+)"/g)].map(m => [m[1], m[2]]))
    assert.deepEqual(Object.keys(links).sort(), ['apple-touch-icon', 'icon', 'manifest'])
    for (const href of Object.values(links)) await access(publicUrl(href))
    assert.equal(manifest.start_url, '/')
    assert.equal(manifest.display, 'standalone')
    const declared = manifest.icons.map(icon => `${icon.src} ${icon.sizes} ${icon.purpose}`)
    for (const required of ['/icon-192.png 192x192 any', '/icon-512.png 512x512 any', '/icon-maskable-512.png 512x512 maskable'])
      assert.ok(declared.includes(required), `manifest lacks ${required}`)
    for (const target of iconTargets) {
      const png = await readFile(publicUrl(target.file))
      assert.equal(png.toString('latin1', 1, 4), 'PNG', `${target.file} is not a PNG`)
      assert.deepEqual([png.readUInt32BE(16), png.readUInt32BE(20)], [target.size, target.size], `${target.file} size`)
      const entry = manifest.icons.find(icon => icon.src === `/${target.file}`)
      if (entry) assert.equal(entry.sizes, `${target.size}x${target.size}`)
    }
  })

  await check('PNG app icons are current renders of favicon.svg', async () => {
    const iconPage = await browser.newPage()
    for (const target of iconTargets) {
      const fresh = (await renderIcon(iconPage, target)).toString('base64')
      const committed = (await readFile(publicUrl(target.file))).toString('base64')
      // Compare decoded pixels with a small tolerance so an equivalent re-encode or antialiasing drift passes,
      // while an icon left over from a changed source fails.
      const mismatch = await iconPage.evaluate(async ([a, b, size]) => {
        const pixels = async source => {
          const image = new Image(); image.src = `data:image/png;base64,${source}`; await image.decode()
          const canvas = new OffscreenCanvas(size, size), context = canvas.getContext('2d')
          context.drawImage(image, 0, 0); return context.getImageData(0, 0, size, size).data
        }
        const [left, right] = [await pixels(a), await pixels(b)]
        let bad = 0
        for (let i = 0; i < left.length; i += 4)
          if (Math.max(...[0, 1, 2, 3].map(c => Math.abs(left[i + c] - right[i + c]))) > 24) bad++
        return bad / (size * size)
      }, [fresh, committed, target.size])
      assert.ok(mismatch < 0.002, `${target.file} differs from favicon.svg in ${(mismatch * 100).toFixed(2)}% of pixels; rerun with --write-icons`)
    }
    await iconPage.close()
  })

  // Token contrast: every text token on every surface token, field boundaries, placeholder and on-accent text.
  const tokenPage = await browser.newPage()
  await tokenPage.route('**/*', route => route.abort())
  await tokenPage.setContent(`<style>${styles}</style><input placeholder="Search">`)
  const contrastReport = () => tokenPage.evaluate(() => {
    const resolve = (property, value) => { const probe = document.createElement('i'); probe.style[property] = value
      document.body.append(probe); const color = getComputedStyle(probe)[property]; probe.remove(); return color }
    const rgb = color => color.match(/[\d.]+/g).slice(0, 3).map(Number)
    const luminance = color => { const [r, g, b] = rgb(color).map(v => { v /= 255; return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4 })
      return 0.2126 * r + 0.7152 * g + 0.0722 * b }
    const ratio = (a, b) => { const [x, y] = [luminance(a), luminance(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05) }
    const token = name => resolve('color', `var(--${name})`)
    const surfaces = ['color-inset', 'color-canvas', 'color-popover', 'color-surface', 'color-frame', 'color-surface-raised', 'color-surface-hover', 'color-surface-selected']
    const failures = []
    const need = (fg, bg, minimum, label) => { const value = ratio(fg, bg); if (value < minimum) failures.push(`${label} ${value.toFixed(2)} < ${minimum}`) }
    for (const text of ['color-text', 'color-text-item', 'color-heading', 'color-text-soft', 'color-label', 'color-muted-strong', 'color-muted'])
      for (const surface of surfaces) need(token(text), token(surface), 4.5, `${text} on ${surface}`)
    for (const surface of ['color-inset', 'color-surface', 'color-frame', 'color-surface-raised'])
      need(resolve('borderTopColor', 'var(--color-control-border)'), token(surface), 3, `control border on ${surface}`)
    need(getComputedStyle(document.querySelector('input'), '::placeholder').color, token('color-inset'), 4.5, 'placeholder on field')
    for (const fill of ['color-accent', 'color-accent-hover']) need(token('color-on-accent'), token(fill), 4.5, `on-accent on ${fill}`)
    for (const text of ['color-danger-zone-title', 'color-danger-zone-text']) need(token(text), token('color-error-surface'), 4.5, `${text} on color-error-surface`)
    // Channel chatter bubbles: their own text, the header, reply decision, and model details.
    for (const text of ['color-chatter-text', 'color-text-soft', 'color-muted', 'color-muted-strong'])
      need(token(text), token('color-chatter-bubble'), 4.5, `${text} on color-chatter-bubble`)
    // Accent text (links, eyebrows, role labels) on every surface; status text on its own background; the focus ring.
    for (const text of ['color-accent', 'color-accent-soft', 'color-role-label'])
      for (const surface of surfaces) need(token(text), token(surface), 4.5, `${text} on ${surface}`)
    for (const [text, background] of [['color-success', 'color-positive-bg'], ['color-positive-text', 'color-steer-bg'], ['color-warning', 'color-warning-bg'],
      ['color-attention', 'color-attention-bg'], ['color-danger', 'color-danger-bg'], ['color-error-text', 'color-job-failed-bg'], ['color-failure', 'color-failure-bg'],
      ['color-info', 'color-info-bg'], ['color-tool-text', 'color-tool-bg'], ['color-tool-output', 'color-tool-output-bg'], ['color-on-attention', 'color-attention']])
      need(token(text), token(background), 4.5, `${text} on ${background}`)
    for (const surface of surfaces) need(resolve('outlineColor', 'var(--color-accent-soft)'), token(surface), 3, `focus ring on ${surface}`)
    // Status, reasoning and usage text on any surface; tool-call and code text on their own backgrounds; the terminal.
    for (const text of ['color-success', 'color-ready', 'color-attention', 'color-failure', 'color-warning', 'color-info', 'color-danger', 'color-error-text',
      'color-reasoning', 'color-cache-text', 'color-goal-review', 'color-positive-text', 'color-job-terminated'])
      for (const surface of surfaces) need(token(text), token(surface), 4.5, `${text} on ${surface}`)
    for (const [text, background] of [['color-tool-heading', 'color-tool-bg'], ['color-tool-code', 'color-tool-bg'], ['color-tool-error-text', 'color-tool-bg'],
      ['color-code-help', 'color-inset'], ['color-code-inline', 'color-surface-raised'], ['color-job-terminated', 'color-job-terminated-bg'],
      ['color-terminal-text', 'color-terminal-bg'], ['color-muted', 'color-terminal-state-bg']])
      need(token(text), token(background), 4.5, `${text} on ${background}`)
    // Graphical objects (WCAG 1.4.11): diff bars, status dots and accent fills against the surfaces they sit on.
    for (const mark of ['color-diff-add', 'color-diff-remove', 'color-ready', 'color-attention', 'color-failure', 'color-accent'])
      for (const surface of ['color-frame', 'color-surface', 'color-surface-raised']) need(token(mark), token(surface), 3, `${mark} on ${surface}`)
    return failures
  })
  await check('text and field-boundary tokens meet WCAG AA on every surface', async () => assert.deepEqual(await contrastReport(), []))
  await tokenPage.emulateMedia({ contrast: 'more' })
  await check('increased-contrast preference keeps every token pair at AA or better', async () => assert.deepEqual(await contrastReport(), []))
  await check('native controls and scrollbars render in the dark scheme', async () => {
    assert.equal(await tokenPage.evaluate(() => getComputedStyle(document.documentElement).colorScheme), 'dark')
  })
  // The light theme (Account → Appearance) redefines the same tokens, so the same pairs hold there.
  await tokenPage.evaluate(() => { document.documentElement.dataset.theme = 'light' })
  await tokenPage.emulateMedia({ contrast: 'no-preference' })
  await check('light theme: text, accent, status, focus-ring and field-boundary tokens meet WCAG AA on every surface', async () =>
    assert.deepEqual(await contrastReport(), []))
  await tokenPage.emulateMedia({ contrast: 'more' })
  await check('light theme: increased-contrast preference keeps every token pair at AA or better', async () => assert.deepEqual(await contrastReport(), []))
  await check('light theme: the interactive terminal keeps the dark theme\'s colours (InteractiveTerminalPanel reads them once)', async () => {
    const terminal = () => tokenPage.evaluate(() => ['bg', 'text', 'cursor', 'selection'].map(name => getComputedStyle(document.documentElement).getPropertyValue(`--color-terminal-${name}`).trim()))
    const light = await terminal()
    await tokenPage.evaluate(() => { document.documentElement.dataset.theme = 'dark' })
    const dark = await terminal()
    await tokenPage.evaluate(() => { document.documentElement.dataset.theme = 'light' })
    assert.deepEqual(light, dark)
  })
  await check('light theme: native controls and scrollbars render in the light scheme, with lighter surfaces than text', async () => {
    const values = await tokenPage.evaluate(() => [getComputedStyle(document.documentElement).colorScheme, getComputedStyle(document.documentElement).backgroundColor])
    assert.deepEqual(values, ['light', 'rgb(233, 238, 237)'])
  })
  await tokenPage.close()

  // Keyboard focus across element kinds and clipping containers, then forced colors.
  const shell = `<style>${styles}</style><div class="app-shell"><a class="skip-link" href="#workspace">Skip to workspace</a>
    <header class="topbar"><div class="brand"><h1>Harness</h1><span>Local command center</span></div>
      <nav class="primary-navigation"><button aria-current="page">Chat</button><button>Cron</button><button>Agents</button><button>Help</button></nav>
      <details class="system-status"><summary><span class="health-dot ready" aria-hidden="true"></span><span>System ready</span>
        <span class="status-provider">provider</span><strong>model</strong></summary><dl class="status-list"><div><dt>API</dt><dd>ready</dd></div></dl></details>
    </header><main id="workspace" tabindex="-1"><div class="workspace-frame" data-view="help">
      <aside class="workspace-pane workspace-rail"><header class="workspace-header"><div class="workspace-heading-copy"><p class="eyebrow">Reference</p><h2>Help</h2></div></header>
        <nav class="workspace-list help-navigation"><a class="workspace-row" aria-current="true" href="#one"><span><strong>Provider setup</strong><small>Shared requirements</small></span></a>
          <a class="workspace-row" href="#two"><span><strong>vLLM</strong><small>Flags and feature gates</small></span></a></nav></aside>
      <section class="workspace-pane workspace-content"><header class="workspace-header"><div class="workspace-heading-copy"><p class="eyebrow">Provider compatibility</p>
        <h2>Run providers with full Harness support</h2></div><div class="workspace-toolbar">${['Provider', 'Model', 'Thinking'].map(label =>
          `<label class="conversation-selection-field"><span>${label}</span><select aria-label="${label}"><option>A long provider or model name</option></select></label>`).join('')}
          <button>Cancel run</button></div></header>
        <div class="workspace-body"><form class="workspace-surface https-settings"><div class="form-actions"><button type="submit">Update hostname</button>
          <button type="button">Refresh status</button><a class="button-link" href="#ca">Download Harness CA</a><button class="danger-button" type="button">Disable HTTPS</button></div></form>
          <nav class="wiki-breadcrumbs" aria-label="Wiki topic path"><button>systems</button><button>operations</button></nav></div>
        <div class="messages" tabindex="0" role="region" aria-label="Transcript"><article><div class="assistant-message-body">
          <pre tabindex="0" role="region" aria-label="Code block"><code>${'wide_code_line_'.repeat(40)}</code></pre></div></article></div>
      </section></div></main></div>`
  const focusPage = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  await focusPage.route('**/*', route => route.abort())
  await focusPage.setContent(shell)
  const focusSurvey = () => focusPage.evaluate(async () => {
    const results = []
    for (const element of document.querySelectorAll('a[href], button, summary, [tabindex="0"]')) {
      element.focus({ focusVisible: true })
      await new Promise(resolve => requestAnimationFrame(resolve))
      const style = getComputedStyle(element), rect = element.getBoundingClientRect()
      const reach = (parseFloat(style.outlineWidth) || 0) + (parseFloat(style.outlineOffset) || 0)
      const ring = { left: rect.left - reach, right: rect.right + reach, top: rect.top - reach, bottom: rect.bottom + reach }
      let clippedBy = null
      for (let ancestor = element.parentElement; ancestor; ancestor = ancestor.parentElement) {
        const clip = getComputedStyle(ancestor)
        if (clip.overflowX === 'visible' && clip.overflowY === 'visible') continue
        const box = ancestor.getBoundingClientRect()
        if (ring.left < box.left - 0.5 || ring.right > box.right + 0.5 || ring.top < box.top - 0.5 || ring.bottom > box.bottom + 0.5) {
          clippedBy = ancestor.className || ancestor.tagName; break
        }
      }
      results.push({ name: `${element.tagName.toLowerCase()} ${element.textContent.trim().slice(0, 24)}`,
        outline: `${style.outlineStyle} ${style.outlineWidth} ${style.outlineColor}`, clippedBy, focusVisible: element.matches(':focus-visible') })
    }
    return results
  })
  await focusPage.keyboard.press('Tab') // keyboard modality, so programmatic focus is :focus-visible as it is for real navigation
  await check('every focusable kind, scroll regions included, shows the same unclipped keyboard focus ring', async () => {
    const problems = (await focusSurvey()).filter(entry => !entry.focusVisible || entry.outline !== 'solid 2px rgb(131, 234, 214)' || entry.clippedBy)
    assert.deepEqual(problems, [])
  })
  await focusPage.emulateMedia({ forcedColors: 'active' })
  await check('keyboard focus ring survives forced-colors mode', async () => {
    const problems = (await focusSurvey()).filter(entry => !entry.outline.startsWith('solid 2px') || entry.clippedBy)
    assert.deepEqual(problems, [])
  })
  await check('forced colors keep the current navigation item and row distinguishable', async () => {
    const differences = await focusPage.evaluate(() => {
      document.activeElement?.blur()
      const paint = element => { const style = getComputedStyle(element); return [style.backgroundColor, style.color, style.borderTopColor].join(' ') }
      // Without forced-color-adjust: none the browser paints a Canvas backplate behind the text, which hides
      // HighlightText on a Highlight fill, so the selected item must opt out and set both colours itself.
      const legible = element => [element, ...element.querySelectorAll('*')].every(node => { const style = getComputedStyle(node)
        return style.forcedColorAdjust === 'none' && style.color !== getComputedStyle(element).backgroundColor })
      const pair = (current, other) => paint(document.querySelector(current)) !== paint(document.querySelector(other)) && legible(document.querySelector(current))
      return [pair('.primary-navigation [aria-current="page"]', '.primary-navigation button:not([aria-current])'),
        pair('.help-navigation [aria-current="true"]', '.help-navigation .workspace-row:not([aria-current])')]
    })
    assert.deepEqual(differences, [true, true])
  })
  await focusPage.emulateMedia({ forcedColors: 'none' })

  await focusPage.setViewportSize({ width: 768, height: 900 })
  await settle(focusPage)
  await check('workspace headers wrap their toolbar instead of overlapping the title', async () => {
    // A right-aligned toolbar that is too wide overflows leftwards, so compare its items, not its own box.
    const overlap = await focusPage.evaluate(() => [...document.querySelectorAll('.workspace-header')].map(header => {
      const title = header.querySelector('.workspace-heading-copy').getBoundingClientRect()
      return [...header.querySelectorAll('.workspace-toolbar > *')].some(item => { const box = item.getBoundingClientRect()
        return box.left < title.right - 0.5 && box.right > title.left + 0.5 && box.top < title.bottom - 0.5 && box.bottom > title.top + 0.5 })
    }))
    assert.deepEqual(overlap, [false, false])
  })
  await focusPage.setViewportSize({ width: 390, height: 780 })
  await settle(focusPage)
  await check('phone layout shows one pane at a time with a reachable rail list, wraps action rows and names the status summary', async () => {
    // WorkspaceFrame's data-pane and pane switch: the rail pane, which keeps the switch so the content stays
    // reachable from a rail with nothing to choose, then the content pane with the switch as its back control.
    const layout = await focusPage.evaluate(() => {
      const frame = document.querySelector('.workspace-frame'), form = document.querySelector('.https-settings')
      const list = document.querySelector('.help-navigation'), content = document.querySelector('.workspace-content')
      const paneSwitch = Object.assign(document.createElement('div'), { className: 'workspace-pane-switch', innerHTML: '<button type="button">Help topics</button>' })
      frame.querySelector('.workspace-rail').before(paneSwitch)
      const shown = element => getComputedStyle(element).display !== 'none' && element.getBoundingClientRect().height > 0
      frame.dataset.pane = 'rail'
      const listStyle = getComputedStyle(list), listBox = list.getBoundingClientRect()
      const rail = { list: listBox.height > 40 && (listBox.height >= list.scrollHeight - 1 || ['auto', 'scroll'].includes(listStyle.overflowY)),
        content: shown(content), back: shown(paneSwitch) }
      frame.dataset.pane = 'content'
      const detail = { rail: shown(frame.querySelector('.workspace-rail')), back: shown(paneSwitch), actionsFit: form.scrollWidth <= form.clientWidth + 1 }
      paneSwitch.remove(); delete frame.dataset.pane
      return { rail, detail }
    })
    assert.deepEqual(layout, { rail: { list: true, content: false, back: true }, detail: { rail: false, back: true, actionsFit: true } })
    assert.match(await focusPage.locator('.system-status > summary').ariaSnapshot(), /System ready/)
    assert.doesNotMatch(await focusPage.locator('.system-status > summary').ariaSnapshot(), /[▾▴]/)
    assert.doesNotMatch(await focusPage.locator('.wiki-breadcrumbs').ariaSnapshot(), /\//)
  })
  await focusPage.close()

  // Chat composer on a 320px phone: the status line must not collapse into a one-character column.
  const chatPage = await browser.newPage({ viewport: { width: 320, height: 720 } })
  await chatPage.route('**/*', route => route.abort())
  await chatPage.setContent(`<style>${styles}</style><div class="app-shell"><main><div class="workspace-frame" data-view="chat">
    <aside class="workspace-pane workspace-rail"><div class="workspace-list"><button class="workspace-row" aria-current="true"><strong>Conversation</strong></button></div></aside>
    <section class="workspace-pane workspace-content"><header class="workspace-header"><div class="workspace-heading-copy"><h2>Conversation</h2></div>
      <div class="workspace-toolbar">${['Provider', 'Model', 'Thinking'].map(label => `<label class="conversation-selection-field"><span>${label}</span><select aria-label="${label}"><option>A long provider or model name</option></select></label>`).join('')}</div></header>
      <div class="messages">${'<article><p class="plain-message-body">Transcript message</p></article>'.repeat(30)}</div>
      <form class="message-form"><label for="message">New user message</label><textarea id="message"></textarea>
        <div class="attachment-controls"><button type="button"><svg class="icon" aria-hidden="true" viewBox="0 0 24 24"></svg><span class="attach-label">Attach files</span></button><span>Up to 6 files, 25 MiB each, 150 MiB total.</span></div>
        <div class="queue-status"><div class="queue-status-text"><span class="composer-status-text">Ready · Context unavailable</span><span class="provider-metrics-status">TTFT 3.2 s</span></div><button class="usage-toggle" type="button" aria-expanded="true">Usage</button></div>
        <div class="composer-actions"><div class="composer-view-toggles"><label class="reasoning-expand-toggle"><input type="checkbox"> Expand Reasoning</label><label class="reasoning-expand-toggle"><input type="checkbox"> Show Injections</label></div>
          <button class="context-toggle" type="button">Context</button><div class="context-inline"><button class="manual-compaction" type="button">Clear context</button><button class="manual-compaction" type="button">Compact</button></div><button class="message-submit" type="submit">Send</button></div>
      </form></section></div></main></div>`)
  await check('phone chat keeps a usable transcript and a full-width composer status line', async () => {
    const layout = await chatPage.evaluate(() => {
      const form = document.querySelector('.message-form'), status = document.querySelector('.composer-status-text')
      return { context: form.querySelector('.context-toggle').offsetWidth > 0 && form.querySelector('.context-inline').offsetWidth === 0,
        formFits: form.scrollWidth <= form.clientWidth + 1, statusWide: status.getBoundingClientRect().width > 150,
        transcript: document.querySelector('.messages').getBoundingClientRect().height >= 150 }
    })
    assert.deepEqual(layout, { context: true, formFits: true, statusWide: true, transcript: true })
  })
  await check('typing focus stays inside the message field when forced colors remove the composer shadow', async () => {
    const field = chatPage.locator('#message')
    for (const forcedColors of ['none', 'active']) {
      await chatPage.emulateMedia({ forcedColors })
      await chatPage.locator('.attachment-controls button').focus()
      await chatPage.keyboard.press('Shift+Tab')
      const focus = await field.evaluate(element => {
        const style = getComputedStyle(element)
        return {
          focused: element.matches(':focus-visible'),
          ring: style.outlineStyle,
          width: style.outlineWidth,
          inside: parseFloat(style.outlineWidth) + parseFloat(style.outlineOffset) <= 0,
        }
      })
      assert.deepEqual(focus, { focused: true, ring: 'solid', width: '2px', inside: true })
    }
  })
  await chatPage.close()
} finally { await browser.close() }
console.log(JSON.stringify({ checks, failures, node: process.version, chromium: browser.version(),
  stylesSha256: createHash('sha256').update(styles).digest('hex'), scope: 'Controlled CSS/DOM fixture, not full App accessibility certification.' }, null, 2))
if (failures.length) process.exitCode = 1
