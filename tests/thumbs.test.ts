import { existsSync, mkdtempSync, rmSync, writeFileSync } from 'fs'
import { tmpdir } from 'os'
import { join } from 'path'
import { afterEach, describe, expect, it } from 'vitest'
import {
  clearPreviewsCache,
  clearThumbsCache,
  generateThumb,
  getStorageStats,
  initThumbs
} from '../src/main/thumbs'

describe('thumbs storage stats & cache cleanup', () => {
  let tmpDir: string | null = null

  afterEach(() => {
    if (tmpDir) {
      rmSync(tmpDir, { recursive: true, force: true })
      tmpDir = null
    }
  })

  it('准确统计缓存与数据库体积，并安全跳过 .tmp 临时文件', async () => {
    tmpDir = mkdtempSync(join(tmpdir(), 'pb-thumbs-'))
    initThumbs(tmpDir)

    const thumbFile = join(tmpDir, 'thumbs', 'a'.repeat(40) + '.jpg')
    const thumbTmp = join(tmpDir, 'thumbs', 'writing.tmp')
    const previewFile = join(tmpDir, 'previews', 'b'.repeat(40) + '-pv.jpg')
    const previewTmp = join(tmpDir, 'previews', 'writing.tmp')
    const dbFile = join(tmpDir, 'photobooth.db')

    writeFileSync(thumbFile, Buffer.alloc(1200))
    writeFileSync(thumbTmp, Buffer.alloc(500))
    writeFileSync(previewFile, Buffer.alloc(4500))
    writeFileSync(previewTmp, Buffer.alloc(300))
    writeFileSync(dbFile, Buffer.alloc(8192))

    const stats = await getStorageStats(dbFile)
    expect(stats).toEqual({
      thumbsBytes: 1200,
      thumbsCount: 1,
      previewsBytes: 4500,
      previewsCount: 1,
      dbBytes: 8192
    })

    await clearPreviewsCache()
    expect(existsSync(previewFile)).toBe(false)
    expect(existsSync(previewTmp)).toBe(true)
    expect(existsSync(thumbFile)).toBe(true)

    await clearThumbsCache()
    expect(existsSync(thumbFile)).toBe(false)
    expect(existsSync(thumbTmp)).toBe(true)

    const after = await getStorageStats(dbFile)
    expect(after.thumbsCount).toBe(0)
    expect(after.previewsCount).toBe(0)
    expect(after.dbBytes).toBe(8192)
  })

  it('请求已被取消（AbortSignal）时立即跳过缩略图生成', async () => {
    tmpDir = mkdtempSync(join(tmpdir(), 'pb-thumbs-abort-'))
    initThumbs(tmpDir)
    const ac = new AbortController()
    ac.abort()
    const res = await generateThumb(join(tmpDir, 'nonexistent.jpg'), {
      priority: 'urgent',
      signal: ac.signal
    })
    expect(res).toEqual({ thumbPath: null, width: null, height: null })
  })
})
