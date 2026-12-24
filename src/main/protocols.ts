import { app, net, protocol } from 'electron'
import { basename, extname, isAbsolute, join } from 'path'
import { pathToFileURL } from 'url'
import { existsSync } from 'fs'
import { readFile } from 'fs/promises'
import { findPathByThumbPath, hasPhotoPath } from './db'
import { generateThumb, getCachedThumbBuffer, getPreviewPath, putCachedThumbBuffer } from './thumbs'
import { IMAGE_EXTS } from './constants'

const THUMB_HEADERS = {
  'Content-Type': 'image/jpeg',
  // 缩略图 URL 携带文件 mtime 版本号，支持强缓存（切相册/回滚直接命中 Chromium 缓存，零磁盘 IO）
  'Cache-Control': 'public, max-age=31536000, immutable'
} as const

/** 必须在 app ready 之前调用 */
export function registerSchemes(): void {
  protocol.registerSchemesAsPrivileged([
    { scheme: 'thumbs', privileges: { stream: true, supportFetchAPI: true } },
    { scheme: 'photo', privileges: { stream: true, supportFetchAPI: true } }
  ])
}

/** app ready 之后调用 */
export function registerProtocols(): void {
  const thumbsDir = join(app.getPath('userData'), 'thumbs')

  // thumbs://thumb/<cacheFileName>?v=<mtime> —— 缩略图缓存文件
  // 命中时直接 readFile + 强缓存头返回；缺失时按视口优先（LIFO）按需重建，避免裂图
  protocol.handle('thumbs', async (req) => {
    const name = basename(new URL(req.url).pathname) // basename 消毒，防目录穿越
    if (!/^[0-9a-f]{40}\.jpg$/i.test(name)) {
      return new Response('Not found', { status: 404 })
    }
    const memHit = getCachedThumbBuffer(name)
    if (memHit) {
      return new Response(memHit, { status: 200, headers: THUMB_HEADERS })
    }
    const file = join(thumbsDir, name)
    try {
      const buf = new Uint8Array(await readFile(file))
      putCachedThumbBuffer(name, buf)
      return new Response(buf, { status: 200, headers: THUMB_HEADERS })
    } catch {
      // 缓存缺失：若请求在读取前已取消（快速滚动离屏）直接跳过
      if (req.signal?.aborted) {
        return new Response('Aborted', { status: 499 })
      }
    }

    const orig = findPathByThumbPath(name)
    if (orig) {
      const res = await generateThumb(orig, { priority: 'urgent', signal: req.signal })
      if (req.signal?.aborted) {
        return new Response('Aborted', { status: 499 })
      }
      if (res.thumbPath) {
        try {
          const buf = new Uint8Array(await readFile(file))
          putCachedThumbBuffer(name, buf)
          return new Response(buf, { status: 200, headers: THUMB_HEADERS })
        } catch {
          // 刚生成的文件读取失败，走下方回退
        }
      }
      // 缩略图生成失败时，若为浏览器可直接解码的原图格式则回退原图，尽量避免裂图
      const ext = extname(orig).toLowerCase()
      if (ext !== '.heic' && ext !== '.heif' && IMAGE_EXTS.has(ext) && existsSync(orig)) {
        return net.fetch(pathToFileURL(orig).toString())
      }
    }
    return new Response('Not found', { status: 404 })
  })

  // photo://local/?p=<encodeURIComponent(绝对路径)> —— 原图（含浏览器可解码的 HEIC）
  protocol.handle('photo', async (req) => {
    const p = new URL(req.url).searchParams.get('p') ?? ''
    if (!isAbsolute(p)) {
      return new Response('Not found', { status: 404 })
    }
    // Chromium 的 <img> 无法解码 HEIC/HEIF，先转成 JPEG 预览；其余格式直接加载原图
    const ext = extname(p).toLowerCase()
    // 安全：仅允许数据库已索引的受支持图像通过 photo:// 访问，防止读取任意本地文件
    if (!IMAGE_EXTS.has(ext) || !hasPhotoPath(p)) {
      return new Response('Forbidden', { status: 403 })
    }
    if (!existsSync(p)) {
      return new Response('Not found', { status: 404 })
    }
    if (ext === '.heic' || ext === '.heif') {
      const preview = await getPreviewPath(p)
      if (preview) return net.fetch(pathToFileURL(preview).toString())
      // 转码失败时回退原图（浏览器大概率无法解码，但避免直接 404）
    }
    return net.fetch(pathToFileURL(p).toString())
  })
}
