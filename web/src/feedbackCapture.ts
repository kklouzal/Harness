// "Take screenshot" (docs/design/feedback.md section 3): the visible Harness viewport rendered in the page by
// html2canvas 1.4.1 (MIT, loaded on first use, so the main bundle does not carry it), never the screen itself, so there
// is no permission prompt. Under the deployment's CSP (img-src 'self'), html2canvas cannot load an inline SVG as an
// image, so icons are painted onto canvases in its clone first. The result is a PNG of at most 1 MB, downscaled until it fits.
import { MAX_SCREENSHOT_BYTES } from './feedback.ts'

const SVG_MARK = 'data-feedback-svg'
// html2canvas 1.4.1 can paint collapsed content, including field values, over the visible UI.
// Only the first direct summary of a closed disclosure is visible. Skip the other subtrees
// during cloning, even when the first summary itself is visually hidden.
const HIDDEN_SELECTOR = '.visually-hidden, .skip-link:not(:focus), details:not([open]) > :not(summary:first-of-type)'

export type CapturedScreenshot = { blob: Blob; width: number; height: number }

const toPng = (canvas: HTMLCanvasElement): Promise<Blob> => new Promise((resolve, reject) =>
  canvas.toBlob((blob) => blob ? resolve(blob) : reject(new Error('The browser could not encode the screenshot.')), 'image/png'))

/**
 * Encodes `canvas` as PNG, shrinking it until the PNG is at most `limit` bytes. Each step scales by the square root of
 * the size ratio (PNG size follows the pixel count), slightly further, so a few steps suffice; it gives up below 64 px.
 */
async function fitPng(canvas: HTMLCanvasElement, limit = MAX_SCREENSHOT_BYTES): Promise<CapturedScreenshot> {
  let current = canvas
  for (let attempt = 0; attempt < 8; attempt++) {
    const blob = await toPng(current)
    if (blob.size <= limit) return { blob, width: current.width, height: current.height }
    const factor = Math.min(0.9, Math.sqrt(limit / blob.size) * 0.95)
    const width = Math.floor(current.width * factor), height = Math.floor(current.height * factor)
    if (width < 64 || height < 64) break
    const smaller = document.createElement('canvas')
    smaller.width = width
    smaller.height = height
    const context = smaller.getContext('2d')
    if (!context) break
    context.imageSmoothingQuality = 'high'
    context.drawImage(current, 0, 0, width, height)
    current = smaller
  }
  throw new Error('The screenshot could not be made smaller than 1 MB.')
}

/** Paints the original SVG's shapes (paths and rectangles, as Harness icons use) onto a canvas of its rendered size. */
function paintSvg(original: SVGSVGElement, document: Document, scale: number): HTMLCanvasElement | null {
  const box = original.getBoundingClientRect()
  const viewBox = original.viewBox.baseVal
  if (box.width === 0 || box.height === 0 || !viewBox || viewBox.width === 0 || viewBox.height === 0) return null
  const canvas = document.createElement('canvas')
  canvas.width = Math.ceil(box.width * scale)
  canvas.height = Math.ceil(box.height * scale)
  const style = getComputedStyle(original)
  // Through the CSSOM, which the CSP's style-src allows; the box keeps the SVG's place in the layout.
  canvas.style.width = `${box.width}px`
  canvas.style.height = `${box.height}px`
  canvas.style.display = style.display === 'inline' ? 'inline-block' : style.display
  canvas.style.verticalAlign = style.verticalAlign
  canvas.style.flexShrink = '0'
  canvas.style.margin = style.margin
  canvas.className = original.getAttribute('class') ?? ''
  const context = canvas.getContext('2d')
  if (!context) return null
  context.scale(canvas.width / viewBox.width, canvas.height / viewBox.height)
  context.translate(-viewBox.x, -viewBox.y)
  for (const shape of original.querySelectorAll<SVGGeometryElement>('path, rect')) {
    const paint = getComputedStyle(shape)
    let path: Path2D
    if (shape instanceof SVGPathElement) path = new Path2D(shape.getAttribute('d') ?? '')
    else if (shape instanceof SVGRectElement) {
      path = new Path2D()
      const { x, y, width, height, rx } = { x: shape.x.baseVal.value, y: shape.y.baseVal.value, width: shape.width.baseVal.value,
        height: shape.height.baseVal.value, rx: shape.rx.baseVal.value }
      path.roundRect(x, y, width, height, rx)
    } else continue
    if (paint.fill && paint.fill !== 'none') { context.fillStyle = paint.fill; context.fill(path) }
    if (paint.stroke && paint.stroke !== 'none') {
      context.strokeStyle = paint.stroke
      context.lineWidth = Number.parseFloat(paint.strokeWidth) || 1
      context.lineCap = paint.strokeLinecap as CanvasLineCap
      context.lineJoin = paint.strokeLinejoin as CanvasLineJoin
      context.stroke(path)
    }
  }
  return canvas
}

/**
 * Renders what is visible of the page now, at the device's pixel ratio, leaving out `exclude` (the feedback dialog, which
 * the caller has also hidden) and screen-reader-only text, and returns a PNG of at most 1 MB.
 */
export async function captureViewport(exclude: Element): Promise<CapturedScreenshot> {
  const { default: html2canvas } = await import('html2canvas')
  const scale = window.devicePixelRatio || 1
  const originals = Array.from(document.body.querySelectorAll('svg'))
  originals.forEach((svg, index) => svg.setAttribute(SVG_MARK, String(index)))
  try {
    const canvas = await html2canvas(document.body, {
      x: window.scrollX, y: window.scrollY, width: window.innerWidth, height: window.innerHeight,
      windowWidth: window.innerWidth, windowHeight: window.innerHeight, scale, logging: false, useCORS: false,
      backgroundColor: getComputedStyle(document.body).backgroundColor,
      ignoreElements: (element) => element === exclude || element.matches(HIDDEN_SELECTOR),
      onclone: (clone) => {
        // ignoreElements does not visit bare text nodes. Remove those in the clone only.
        for (const disclosure of clone.querySelectorAll('details:not([open])')) {
          for (const node of Array.from(disclosure.childNodes)) {
            if (node.nodeType === Node.TEXT_NODE) node.remove()
          }
        }
        for (const copy of Array.from(clone.querySelectorAll(`svg[${SVG_MARK}]`))) {
          const original = originals[Number(copy.getAttribute(SVG_MARK))]
          const painted = original && paintSvg(original, clone, scale)
          if (painted) copy.replaceWith(painted)
          else copy.remove()
        }
      },
    })
    return await fitPng(canvas)
  } finally {
    originals.forEach((svg) => svg.removeAttribute(SVG_MARK))
  }
}
