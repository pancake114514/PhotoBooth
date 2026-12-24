import { createHash } from 'crypto'
import { cpus } from 'os'
import { extname, join } from 'path'
import { existsSync, mkdirSync } from 'fs'
import { readFile, readdir, rename, stat, unlink } from 'fs/promises'
import sharp from 'sharp'
import heicDecode from 'heic-decode'
import exifr from 'exifr'
import type { DiskIoMode, StorageStats } from '../shared/types'

// 单 sharp 实例限 1 线程，由外层按磁盘介质与 CPU 核数调度并发池，避免多线程争抢与机械硬盘磁头抖动
sharp.concurrency(1)

const SSD_MAX_CONCURRENCY = Math.max(4, Math.min(cpus().length, 8))
let maxThumbConcurrency = 4

export function getThumbConcurrency(): number {
  return maxThumbConcurrency
}

/** 按磁盘类型调整并发数：机械硬盘限 2 并发防磁头频繁寻道，标准 4，固态硬盘最高 8 */
export function setDiskIoMode(mode: DiskIoMode): void {
  const next = mode === 'hdd' ? 2 : mode === 'ssd' ? SSD_MAX_CONCURRENCY : 4
  maxThumbConcurrency = next
  // 调高并发上限时立即唤醒队列中等待的任务
  while (activeThumbWorkers < maxThumbConcurrency) {
    const entry = urgentWaitQueue.pop() ?? bgWaitQueue.shift()
    if (!entry) break
    entry.grant()
  }
}

// ---------- 主进程缩略图内存 LRU 缓存（32MB） ----------
// 避免频繁滚动/回滚时反复对上万个小文件做 NTFS open/readFile（同时减少杀软实时扫描开销）
const THUMB_MEM_CACHE_LIMIT = 32 * 1024 * 1024
const thumbMemCache = new Map<string, Uint8Array<ArrayBuffer>>()
let thumbMemCacheBytes = 0

export function getCachedThumbBuffer(name: string): Uint8Array<ArrayBuffer> | null {
  const hit = thumbMemCache.get(name)
  if (!hit) return null
  // 刷新 LRU 顺序（移到尾部）
  thumbMemCache.delete(name)
  thumbMemCache.set(name, hit)
  return hit
}

export function putCachedThumbBuffer(name: string, buf: Uint8Array<ArrayBuffer>): void {
  if (buf.byteLength === 0 || buf.byteLength > 2 * 1024 * 1024) return
  const prev = thumbMemCache.get(name)
  if (prev) {
    thumbMemCacheBytes -= prev.byteLength
    thumbMemCache.delete(name)
  }
  thumbMemCache.set(name, buf)
  thumbMemCacheBytes += buf.byteLength
  while (thumbMemCacheBytes > THUMB_MEM_CACHE_LIMIT && thumbMemCache.size > 0) {
    const oldestKey = thumbMemCache.keys().next().value
    if (oldestKey === undefined) break
    const oldest = thumbMemCache.get(oldestKey)
    thumbMemCache.delete(oldestKey)
    if (oldest) thumbMemCacheBytes -= oldest.byteLength
  }
}

export function clearThumbMemoryCache(): void {
  thumbMemCache.clear()
  thumbMemCacheBytes = 0
}

let thumbsDir = ''
let previewsDir = ''

/** 在应用数据目录下创建缩略图 / 大图预览缓存目录 */
export function initThumbs(baseDir: string): void {
  thumbsDir = join(baseDir, 'thumbs')
  previewsDir = join(baseDir, 'previews')
  mkdirSync(thumbsDir, { recursive: true })
  mkdirSync(previewsDir, { recursive: true })
  clearThumbMemoryCache()
}

export function getThumbsDir(): string {
  return thumbsDir
}

// ---------- 缓存清理与统计 ----------

/** 大图预览缓存容量上限（字节，可通过设置动态调整；缩略图不做容量自动清理） */
let cacheLimitBytes = 200 * 1024 * 1024
/** 两次清理检查的最小间隔：避免每次生成缓存都全目录扫描 */
const CLEAN_INTERVAL = 30_000
let lastCleanAt = 0
let cleaning: Promise<void> | null = null

/** 设置大图预览缓存上限（MB）并立即检查清理 */
export function setPreviewCacheLimitMb(mb: number): void {
  if (!Number.isFinite(mb) || mb <= 0) return
  cacheLimitBytes = Math.round(mb * 1024 * 1024)
  maybeCleanCache(true)
}

/**
 * 检查大图预览缓存总大小，超过上限时按 mtime 从旧到新删除文件，直到低于 90% 低水位。
 * 节流 + 单飞：默认最多 30s 检查一次，force=true 时立即触发（如用户调低上限）。
 */
function maybeCleanCache(force = false): void {
  if (!previewsDir) return
  const now = Date.now()
  if (!force && now - lastCleanAt < CLEAN_INTERVAL) return
  lastCleanAt = now
  if (cleaning) return
  const limit = cacheLimitBytes
  const lowWater = Math.round(limit * 0.9)
  cleaning = (async () => {
    try {
      const files: Array<{ path: string; size: number; mtime: number }> = []
      let total = 0
      let names: string[]
      try {
        names = await readdir(previewsDir)
      } catch {
        return // 目录不存在（尚未初始化）时跳过
      }
      for (const name of names) {
        if (name.endsWith('.tmp')) continue
        const full = join(previewsDir, name)
        try {
          const st = await stat(full)
          if (!st.isFile()) continue
          files.push({ path: full, size: st.size, mtime: st.mtimeMs })
          total += st.size
        } catch {
          // 文件已被删除/占用：忽略
        }
      }
      if (total <= limit) return
      // LRU：按 mtime 升序（最旧的先删）
      files.sort((a, b) => a.mtime - b.mtime)
      let removed = 0
      for (const f of files) {
        if (total - removed <= lowWater) break
        try {
          await unlink(f.path)
          removed += f.size
        } catch {
          // 文件占用等删除失败：跳过继续
        }
      }
      if (removed > 0) {
        console.log(
          `[cache] 预览缓存超出 ${Math.round(limit / 1024 / 1024)}MB 上限，清理 ${Math.round(removed / 1024)}KB 最旧缓存`
        )
      }
    } finally {
      cleaning = null
    }
  })()
}

async function measureDir(dir: string): Promise<{ bytes: number; count: number }> {
  if (!dir) return { bytes: 0, count: 0 }
  let names: string[]
  try {
    names = await readdir(dir)
  } catch {
    return { bytes: 0, count: 0 }
  }
  let bytes = 0
  let count = 0
  for (const name of names) {
    if (name.endsWith('.tmp')) continue
    try {
      const st = await stat(join(dir, name))
      if (st.isFile()) {
        bytes += st.size
        count++
      }
    } catch {
      // 忽略并发删除
    }
  }
  return { bytes, count }
}

/** 统计缩略图缓存、预览缓存与索引数据库的磁盘占用 */
export async function getStorageStats(dbPath: string): Promise<StorageStats> {
  const [thumbs, previews] = await Promise.all([measureDir(thumbsDir), measureDir(previewsDir)])
  let dbBytes = 0
  for (const p of [dbPath, `${dbPath}-wal`, `${dbPath}-shm`]) {
    try {
      const st = await stat(p)
      if (st.isFile()) dbBytes += st.size
    } catch {
      // WAL/SHM 文件可能不存在
    }
  }
  return {
    thumbsBytes: thumbs.bytes,
    thumbsCount: thumbs.count,
    previewsBytes: previews.bytes,
    previewsCount: previews.count,
    dbBytes
  }
}

async function clearDirSafe(dir: string, activeKeys: ReadonlySet<string>): Promise<void> {
  if (!dir) return
  let names: string[]
  try {
    names = await readdir(dir)
  } catch {
    return
  }
  for (const name of names) {
    if (name.endsWith('.tmp') || activeKeys.has(name)) continue
    await unlink(join(dir, name)).catch(() => {
      // 文件占用或已删除：忽略
    })
  }
}

/** 清空大图预览缓存（避开正在生成的临时/活跃文件） */
export async function clearPreviewsCache(): Promise<void> {
  await clearDirSafe(previewsDir, new Set(previewTasks.keys()))
}

/** 清空缩略图缓存（不影响数据库评分收藏，前端访问时按需自动重建） */
export async function clearThumbsCache(): Promise<void> {
  clearThumbMemoryCache()
  await clearDirSafe(thumbsDir, new Set(thumbTasks.keys()))
}

/**
 * 异步删除原文件对应的缓存（缩略图 + 大图预览），避免循环内同步 existsSync 阻塞主进程。
 * 用于照片被删除/移除文件夹后的孤儿清理：缩略图仅在原文件消失时清除。
 */
export function removeCacheFiles(filePaths: string[]): void {
  for (const p of filePaths) {
    const key = thumbFileName(p)
    const mem = thumbMemCache.get(key)
    if (mem) {
      thumbMemCacheBytes -= mem.byteLength
      thumbMemCache.delete(key)
    }
    // 缩略图缓存：sha1.jpg
    void unlink(join(thumbsDir, key)).catch(() => {
      // 文件不存在或被占用：忽略
    })
    // 预览缓存：旧版 sha1.jpg 与新版 sha1-pv.jpg 都清理
    for (const name of [key, previewFileName(p)]) {
      void unlink(join(previewsDir, name)).catch(() => {
        // 文件不存在或被占用：忽略
      })
    }
  }
}

export function thumbFileName(filePath: string): string {
  return createHash('sha1').update(filePath).digest('hex') + '.jpg'
}

export interface ThumbResult {
  /** 缓存文件名（相对缓存目录）；null 表示生成失败（如 HEIC 无 libheif 支持） */
  thumbPath: string | null
  width: number | null
  height: number | null
}

// 网格卡片最大边长 320px，384px 兼顾高分屏清晰度与体积/解码速度（较 512px 像素量减少 ~44%）
const THUMB_SIZE = 384
/** 单张缩略图生成超时毫秒数：sharp 对损坏/极大文件可能挂起，超时后返回 null */
const THUMB_TIMEOUT = 30_000

/** 带超时的 Promise 包装（超时定时器在 resolve/reject 后自动清除，避免泄漏） */
function withTimeout<T>(promise: Promise<T>, ms: number): Promise<T> {
  let timer: ReturnType<typeof setTimeout>
  const timeout = new Promise<T>((_, reject) => {
    timer = setTimeout(() => reject(new Error('Timeout')), ms)
  })
  return Promise.race([promise, timeout]).finally(() => clearTimeout(timer!))
}

/** 进行中的缩略图生成任务（防止同一文件并发重复生成，如多个 <img> 同时请求缺失缓存） */
const thumbTasks = new Map<string, Promise<ThumbResult>>()

export interface GenerateThumbOptions {
  /** urgent: 前台视口按需加载（LIFO 优先插队）；background: 后台扫描（FIFO，让路前台） */
  priority?: 'urgent' | 'background'
  /** 请求取消信号（如图片滚出视口被取消）：排队中立即移出队列，不再消耗 CPU */
  signal?: AbortSignal
}

interface QueueEntry {
  grant: () => void
  cancel: () => void
}

let activeThumbWorkers = 0
const urgentWaitQueue: QueueEntry[] = []
const bgWaitQueue: QueueEntry[] = []

function acquireThumbSlot(
  priority: 'urgent' | 'background',
  signal?: AbortSignal
): Promise<boolean> {
  if (signal?.aborted) return Promise.resolve(false)
  if (activeThumbWorkers < maxThumbConcurrency) {
    activeThumbWorkers++
    return Promise.resolve(true)
  }
  const queue = priority === 'urgent' ? urgentWaitQueue : bgWaitQueue
  return new Promise<boolean>((resolve) => {
    const onAbort = (): void => {
      const idx = queue.indexOf(entry)
      if (idx >= 0) queue.splice(idx, 1)
      resolve(false)
    }
    const entry: QueueEntry = {
      grant: () => {
        signal?.removeEventListener('abort', onAbort)
        activeThumbWorkers++
        resolve(true)
      },
      cancel: () => {
        signal?.removeEventListener('abort', onAbort)
        resolve(false)
      }
    }
    signal?.addEventListener('abort', onAbort, { once: true })
    queue.push(entry)
  })
}

function releaseThumbSlot(): void {
  activeThumbWorkers--
  if (activeThumbWorkers >= maxThumbConcurrency) return
  // 优先响应最新进入视口的前台请求（LIFO），前台空闲时再推进后台扫描（FIFO）
  const next = urgentWaitQueue.pop() ?? bgWaitQueue.shift()
  if (next) next.grant()
}

/** 生成 JPEG 缩略图；失败（格式不支持、超时、排队时取消等）返回 thumbPath=null */
export function generateThumb(
  filePath: string,
  opts: GenerateThumbOptions = {}
): Promise<ThumbResult> {
  const thumbPath = thumbFileName(filePath)
  const running = thumbTasks.get(thumbPath)
  if (running) return running

  const priority = opts.priority ?? 'background'
  const task = (async (): Promise<ThumbResult> => {
    const acquired = await acquireThumbSlot(priority, opts.signal)
    if (!acquired) {
      return { thumbPath: null, width: null, height: null }
    }
    try {
      // 超时仅在真正拿到执行槽位后开始计时，避免排队等待时间被误算为单图解码超时
      const ext = extname(filePath).toLowerCase()
      // HEIC/HEIF：优先尝试清晰内嵌缩略图，未命中则用 libheif wasm 解码后交给 sharp 压缩
      if (ext === '.heic' || ext === '.heif') {
        return await withTimeout(generateThumbHeic(filePath, thumbPath), THUMB_TIMEOUT)
      }
      return await withTimeout(generateThumbStandard(filePath, thumbPath), THUMB_TIMEOUT)
    } catch {
      return { thumbPath: null, width: null, height: null }
    } finally {
      releaseThumbSlot()
      thumbTasks.delete(thumbPath)
    }
  })()
  thumbTasks.set(thumbPath, task)
  return task
}

/** 原子写入图片文件：先写入临时文件再 rename，避免异常中断残留半截损坏缓存 */
async function atomicToFile(pipeline: ReturnType<typeof sharp>, dest: string): Promise<void> {
  const tmp = `${dest}.${process.pid}.${Math.random().toString(36).slice(2, 8)}.tmp`
  try {
    await pipeline.toFile(tmp)
    await rename(tmp, dest)
  } catch (err) {
    await unlink(tmp).catch(() => {
      // 清理临时文件失败时忽略
    })
    throw err
  }
}

/** 生成缩略图 sharp 通用配置（利用 libjpeg fastShrinkOnLoad 降采样解码） */
function resizeThumb(img: ReturnType<typeof sharp>, thumbPath: string): Promise<void> {
  const pipeline = img
    .resize({
      width: THUMB_SIZE,
      height: THUMB_SIZE,
      fit: 'inside',
      withoutEnlargement: true,
      fastShrinkOnLoad: true
    })
    .jpeg({ quality: 80 })
  return atomicToFile(pipeline, join(thumbsDir, thumbPath))
}

/** 常规格式缩略图生成（sharp 直接处理，autoOrient 保留 JPEG shrink-on-load 加速） */
async function generateThumbStandard(filePath: string, thumbPath: string): Promise<ThumbResult> {
  const img = sharp(filePath, { failOn: 'none', limitInputPixels: 268_435_456 })
  const meta = await img.metadata()
  await resizeThumb(img.autoOrient(), thumbPath)
  // sharp.metadata() 返回旋转前原始尺寸；EXIF Orientation 5–8 旋转 90°/270°，需交换宽高
  const rotated90 = meta.orientation != null && meta.orientation >= 5 && meta.orientation <= 8
  const width = (rotated90 ? meta.height : meta.width) ?? null
  const height = (rotated90 ? meta.width : meta.height) ?? null
  return { thumbPath, width, height }
}

/** 尝试从 HEIC 文件头提取足够清晰（长边 >= 320px）的 EXIF 内嵌缩略图以跳过慢速 WASM 解码 */
async function tryEmbeddedHeicThumb(filePath: string, thumbPath: string): Promise<boolean> {
  try {
    const embedded = await exifr.thumbnail(filePath)
    if (!embedded || embedded.byteLength === 0) return false
    const buf = Buffer.from(embedded.buffer, embedded.byteOffset, embedded.byteLength)
    const img = sharp(buf, { failOn: 'none' })
    const meta = await img.metadata()
    if (Math.max(meta.width ?? 0, meta.height ?? 0) < 320) return false
    await resizeThumb(img.autoOrient(), thumbPath)
    return true
  } catch {
    return false
  }
}

async function generateThumbHeic(filePath: string, thumbPath: string): Promise<ThumbResult> {
  try {
    const usedEmbedded = await tryEmbeddedHeicThumb(filePath, thumbPath)
    if (usedEmbedded) {
      const dims = await exifr
        .parse(filePath, {
          pick: ['ExifImageWidth', 'ExifImageHeight', 'ImageWidth', 'ImageHeight', 'Orientation']
        })
        .catch(() => null)
      const rawW =
        typeof dims?.ExifImageWidth === 'number'
          ? dims.ExifImageWidth
          : typeof dims?.ImageWidth === 'number'
            ? dims.ImageWidth
            : null
      const rawH =
        typeof dims?.ExifImageHeight === 'number'
          ? dims.ExifImageHeight
          : typeof dims?.ImageHeight === 'number'
            ? dims.ImageHeight
            : null
      const orient = typeof dims?.Orientation === 'number' ? dims.Orientation : null
      const rotated90 = orient != null && orient >= 5 && orient <= 8
      return {
        thumbPath,
        width: rotated90 ? rawH : rawW,
        height: rotated90 ? rawW : rawH
      }
    }

    const buffer = await readFile(filePath)
    const decoded = await heicDecode({ buffer })
    await resizeThumb(
      sharp(decoded.data, {
        raw: { width: decoded.width, height: decoded.height, channels: 4 }
      }),
      thumbPath
    )
    return { thumbPath, width: decoded.width, height: decoded.height }
  } catch (e) {
    console.error('[thumbs:heic]', filePath, e)
    return { thumbPath: null, width: null, height: null }
  }
}

/** 进行中的预览图生成任务（防止同一文件并发重复转码） */
const previewTasks = new Map<string, Promise<string | null>>()

/** 预览缓存文件名（带版本后缀，避免旧版降采样缓存被误用） */
function previewFileName(filePath: string): string {
  return thumbFileName(filePath).replace(/\.jpg$/, '-pv.jpg')
}

/**
 * 为 HEIC/HEIF 原图生成全分辨率 JPEG 预览，供大图预览使用。
 * Chromium 的 <img> 无法解码 HEIC，必须先转码；其余格式由 photo:// 直接加载原图。
 * 结果缓存到应用数据目录 previews/，返回缓存文件绝对路径；失败返回 null。
 */
export function getPreviewPath(filePath: string): Promise<string | null> {
  const key = previewFileName(filePath)
  const cached = join(previewsDir, key)
  if (existsSync(cached)) return Promise.resolve(cached)
  const running = previewTasks.get(key)
  if (running) return running

  const task = (async (): Promise<string | null> => {
    try {
      await withTimeout(
        (async () => {
          const buffer = await readFile(filePath)
          const decoded = await heicDecode({ buffer })
          // 全分辨率输出（不降采样），与 JPG 原图浏览一致；原子写入防半截缓存
          const pipeline = sharp(decoded.data, {
            raw: { width: decoded.width, height: decoded.height, channels: 4 }
          }).jpeg({ quality: 85 })
          await atomicToFile(pipeline, cached)
        })(),
        THUMB_TIMEOUT
      )
      maybeCleanCache()
      return cached
    } catch (e) {
      console.error('[preview:heic]', filePath, e)
      return null
    } finally {
      previewTasks.delete(key)
    }
  })()
  previewTasks.set(key, task)
  return task
}
