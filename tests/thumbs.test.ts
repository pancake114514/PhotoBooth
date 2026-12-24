import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'fs'
import { tmpdir } from 'os'
import { join, resolve } from 'path'
import { afterEach, describe, expect, it } from 'vitest'
import {
  clearPreviewsCache,
  clearThumbsCache,
  generateThumb,
  getCacheBaseDir,
  getPreviewsDir,
  getStorageStats,
  getThumbsDir,
  initThumbs,
  initThumbsWithFallback,
  migrateCacheDirectory,
  validateCacheTargetDir
} from '../src/main/thumbs'

describe('thumbs storage stats & cache cleanup', () => {
  const tmpDirs: string[] = []
  const makeTmp = (prefix: string): string => {
    const dir = mkdtempSync(join(tmpdir(), prefix))
    tmpDirs.push(dir)
    return dir
  }

  afterEach(() => {
    while (tmpDirs.length > 0) {
      const dir = tmpDirs.pop()!
      rmSync(dir, { recursive: true, force: true })
    }
  })

  it('准确统计缓存与数据库体积，并安全跳过 .tmp 临时文件', async () => {
    const tmpDir = makeTmp('pb-thumbs-')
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

    const stats = await getStorageStats(dbFile, tmpDir)
    expect(stats).toEqual({
      thumbsBytes: 1200,
      thumbsCount: 1,
      previewsBytes: 4500,
      previewsCount: 1,
      dbBytes: 8192,
      cacheDir: resolve(tmpDir),
      defaultCacheDir: resolve(tmpDir)
    })

    await clearPreviewsCache()
    expect(existsSync(previewFile)).toBe(false)
    expect(existsSync(previewTmp)).toBe(true)
    expect(existsSync(thumbFile)).toBe(true)

    await clearThumbsCache()
    expect(existsSync(thumbFile)).toBe(false)
    expect(existsSync(thumbTmp)).toBe(true)

    const after = await getStorageStats(dbFile, tmpDir)
    expect(after.thumbsCount).toBe(0)
    expect(after.previewsCount).toBe(0)
    expect(after.dbBytes).toBe(8192)
  })

  it('请求已被取消（AbortSignal）时立即跳过缩略图生成', async () => {
    const tmpDir = makeTmp('pb-thumbs-abort-')
    initThumbs(tmpDir)
    const ac = new AbortController()
    ac.abort()
    const res = await generateThumb(join(tmpDir, 'nonexistent.jpg'), {
      priority: 'urgent',
      signal: ac.signal
    })
    expect(res).toEqual({ thumbPath: null, width: null, height: null })
  })

  it('validateCacheTargetDir 拒绝相同路径、子目录嵌套及相册目录内路径', async () => {
    const curDir = makeTmp('pb-cur-')
    const albumDir = makeTmp('pb-album-')
    const goodDir = makeTmp('pb-target-')
    initThumbs(curDir)

    const same = await validateCacheTargetDir(curDir, curDir, [albumDir])
    expect(same.ok).toBe(false)

    const nested = await validateCacheTargetDir(join(curDir, 'thumbs', 'sub'), curDir, [albumDir])
    expect(nested.ok).toBe(false)

    const inAlbum = await validateCacheTargetDir(join(albumDir, 'cache'), curDir, [albumDir])
    expect(inAlbum.ok).toBe(false)

    const relative = await validateCacheTargetDir('relative/cache', curDir, [albumDir])
    expect(relative.ok).toBe(false)

    const ok = await validateCacheTargetDir(goodDir, curDir, [albumDir])
    expect(ok).toEqual({ ok: true, resolved: resolve(goodDir) })
  })

  it('migrateCacheDirectory 完整迁移缩略图与预览缓存并清理旧文件，不影响用户其他文件', async () => {
    const oldDir = makeTmp('pb-old-')
    const newDir = makeTmp('pb-new-')
    initThumbs(oldDir)

    const tName = '1'.repeat(40) + '.jpg'
    const pName = '2'.repeat(40) + '-pv.jpg'
    const keepFile = join(oldDir, 'keep-me.txt')
    writeFileSync(join(oldDir, 'thumbs', tName), Buffer.from('thumb-data-123'))
    writeFileSync(join(oldDir, 'previews', pName), Buffer.from('preview-data-456789'))
    writeFileSync(keepFile, 'unrelated')

    const phases: string[] = []
    const res = await migrateCacheDirectory(newDir, {
      migrateFiles: true,
      defaultBaseDir: oldDir,
      onProgress: (p) => phases.push(p.phase)
    })

    expect(res.error).toBeUndefined()
    expect(res.canceled).toBeUndefined()
    expect(res.movedFiles).toBe(2)
    expect(res.skippedCleanup).toBe(0)
    expect(getCacheBaseDir()).toBe(resolve(newDir))
    expect(getThumbsDir()).toBe(join(resolve(newDir), 'thumbs'))
    expect(getPreviewsDir()).toBe(join(resolve(newDir), 'previews'))
    expect(readFileSync(join(newDir, 'thumbs', tName), 'utf-8')).toBe('thumb-data-123')
    expect(readFileSync(join(newDir, 'previews', pName), 'utf-8')).toBe('preview-data-456789')
    expect(existsSync(join(oldDir, 'thumbs', tName))).toBe(false)
    expect(existsSync(join(oldDir, 'previews', pName))).toBe(false)
    expect(existsSync(keepFile)).toBe(true)
    expect(phases).toContain('copying')
    expect(phases).toContain('cleaning')
    expect(phases).toContain('done')
  })

  it('migrateCacheDirectory 支持仅切换路径（不迁移）与自定义路径不可用回退', async () => {
    const oldDir = makeTmp('pb-switch-old-')
    const newDir = makeTmp('pb-switch-new-')
    initThumbs(oldDir)
    const tName = '3'.repeat(40) + '.jpg'
    writeFileSync(join(oldDir, 'thumbs', tName), Buffer.from('keep-in-old'))

    const res = await migrateCacheDirectory(newDir, {
      migrateFiles: false,
      defaultBaseDir: oldDir
    })
    expect(res.movedFiles).toBe(0)
    expect(getCacheBaseDir()).toBe(resolve(newDir))
    // 旧目录文件保持不动
    expect(existsSync(join(oldDir, 'thumbs', tName))).toBe(true)
    expect(existsSync(join(newDir, 'thumbs', tName))).toBe(false)

    // 传入被普通文件占用的非法路径时，initThumbsWithFallback 自动回退到默认目录
    const blocker = join(oldDir, 'not-a-dir')
    writeFileSync(blocker, 'file')
    const fb = initThumbsWithFallback(blocker, oldDir)
    expect(fb.fellBack).toBe(true)
    expect(fb.activeDir).toBe(resolve(oldDir))
  })
})
