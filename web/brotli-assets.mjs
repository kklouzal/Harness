// Image build only (web/Dockerfile): a Brotli copy of each script and stylesheet in dist/assets under dist/brotli/assets,
// which deploy/nginx.conf gives to browsers that take Brotli.
import { mkdir, readdir, readFile, writeFile } from 'node:fs/promises'
import { promisify } from 'node:util'
import { brotliCompress, constants } from 'node:zlib'

const compress = promisify(brotliCompress)
await mkdir('dist/brotli/assets', { recursive: true })
await Promise.all((await readdir('dist/assets')).filter((name) => /\.(js|css)$/.test(name)).map(async (name) => {
  const content = await readFile(`dist/assets/${name}`)
  await writeFile(`dist/brotli/assets/${name}`, await compress(content, { params: {
    [constants.BROTLI_PARAM_MODE]: constants.BROTLI_MODE_TEXT, [constants.BROTLI_PARAM_SIZE_HINT]: content.length,
  } }))
}))
