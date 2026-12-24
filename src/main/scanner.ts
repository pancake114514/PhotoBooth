import { basename, extname, join, resolve } from 'path'
import { readdir, stat } from 'fs/promises'
import { BrowserWindow } from 'electron'
import { IMAGE_EXTS } from './constants'
import { parseExif } from './exif'
import {
  generateThumb,
  getPreviewsDir,
  getThumbConcurrency,
  getThumbsDir,
  removeCacheFiles
} from './thumbs'
import {
  flushScanBatch,
  getExistingRecords,
  getFolder,
  scanAbort,
  scanBegin,
  scanEnd,
  type ExifPatchRecord,
  type PhotoRecord
} from './db'
import type { ScanProgress } from '../shared/types'

const SKIP_DIRS = new Set(['node_modules', '.git', '$RECYCLE.BIN'])

function normalizeScanPath(p: string): string {
  const abs = resolve(p)
  return process.platform === 'win32' ? abs.toLowerCase() : abs
}

function isImage(file: string): boolean {
  return IMAGE_EXTS.has(extname(file).toLowerCase())
}

function sendProgress(p: ScanProgress): void {
  for (const win of BrowserWindow.getAllWindows()) {
    win.webContents.send('scan:progress', p)
  }
}

/** 递归遍历目录，收集所有图像文件路径。最大深度 30 防止极端嵌套。 */
const MAX_DEPTH = 30
async function walk(
  dir: string,
  out: string[],
  folderId: number,
  skipAbsDirs: ReadonlySet<string>,
  depth = 0
): Promise<void> {
  if (depth >= MAX_DEPTH || cancelFlags.get(folderId)) return
  let entries
  try {
    entries = await readdir(dir, { withFileTypes: true })
  } catch {
    return // 无权限等目录错误：跳过
  }
  for (const e of entries) {
    if (cancelFlags.get(folderId)) return
    const full = join(dir, e.name)
    if (e.isDirectory()) {
      if (e.name.startsWith('.') || SKIP_DIRS.has(e.name)) continue
      if (skipAbsDirs.has(normalizeScanPath(full))) continue
      await walk(full, out, folderId, skipAbsDirs, depth + 1)
    } else if (e.isFile() && isImage(e.name)) {
      out.push(full)
    }
  }
}

/** 并发池：最多 limit 个任务同时执行 */
async function mapLimit<T>(
  items: T[],
  limit: number,
  fn: (item: T) => Promise<void>
): Promise<void> {
  let index = 0
  const workers = Array.from({ length: Math.min(limit, items.length) }, async () => {
    while (index < items.length) {
      const i = index++
      await fn(items[i])
    }
  })
  await Promise.all(workers)
}

const scanningFolders = new Set<number>()
const scanPromises = new Map<number, Promise<void>>()
const cancelFlags = new Map<number, boolean>()
/** 批量串行扫描批次号：cancelAllScans 递增此号以中止排队中尚未开始的相册 */
let batchScanSeq = 0

/** 取消正在进行的扫描（安全：未在扫描则无效果） */
export function cancelScan(folderId: number): void {
  if (scanningFolders.has(folderId)) {
    cancelFlags.set(folderId, true)
  }
}

/** 取消所有进行中及排队中的相册扫描 */
export function cancelAllScans(): void {
  batchScanSeq++
  for (const id of scanningFolders) {
    cancelFlags.set(id, true)
  }
}

/** 取消所有进行中的扫描并等待安全退出（迁移缓存目录前调用，防止扫描并发读写旧缓存） */
export async function cancelAllScansAndWait(): Promise<void> {
  cancelAllScans()
  const running = Array.from(scanPromises.values())
  if (running.length > 0) {
    await Promise.allSettled(running)
  }
}

/** 取消正在进行的扫描并等待其安全退出（移除相册前调用，避免外键冲突） */
export async function cancelScanAndWait(folderId: number): Promise<void> {
  const running = scanPromises.get(folderId)
  if (!running) return
  cancelFlags.set(folderId, true)
  await running
}

export function scanFolder(folderId: number, dir: string): Promise<void> {
  const running = scanPromises.get(folderId)
  if (running) return running // 防止重复扫描同一文件夹
  scanningFolders.add(folderId)
  cancelFlags.delete(folderId)
  const task = runScan(folderId, dir).finally(() => {
    scanningFolders.delete(folderId)
    scanPromises.delete(folderId)
    cancelFlags.delete(folderId)
  })
  scanPromises.set(folderId, task)
  return task
}

/** 串行扫描多个相册（用于总览模式重扫与启动时自动增量扫描，避免并发打满磁盘与 CPU） */
export async function scanFoldersSequential(folderIds: number[]): Promise<void> {
  const mySeq = ++batchScanSeq
  for (const id of folderIds) {
    if (mySeq !== batchScanSeq) break // 已被 cancelAllScans 或新批次中止
    const folder = getFolder(id)
    if (!folder) continue // 排队期间可能已被移除
    await scanFolder(folder.id, folder.path)
  }
}

async function runScan(folderId: number, dir: string): Promise<void> {
  let done = 0
  try {
    sendProgress({ folderId, phase: 'walking', done: 0, total: 0 })
    const skipAbsDirs = new Set<string>()
    if (getThumbsDir()) skipAbsDirs.add(normalizeScanPath(getThumbsDir()))
    if (getPreviewsDir()) skipAbsDirs.add(normalizeScanPath(getPreviewsDir()))
    const files: string[] = []
    await walk(dir, files, folderId, skipAbsDirs)
    const total = files.length

    // 遍历阶段被取消
    if (cancelFlags.get(folderId)) {
      sendProgress({ folderId, phase: 'done', done: 0, total, message: '扫描已取消' })
      return
    }

    scanBegin(folderId)
    sendProgress({ folderId, phase: 'processing', done: 0, total })

    // 增量扫描：一次性快照缩略图目录文件名集合，避免对每张照片逐一 stat() 缩略图目录
    const existing = getExistingRecords(folderId)
    let existingThumbs: Set<string>
    try {
      existingThumbs = new Set(await readdir(getThumbsDir()))
    } catch {
      existingThumbs = new Set()
    }
    let skipped = 0
    const BATCH_SIZE = 50
    let pendingRecords: PhotoRecord[] = []
    let pendingExifPatches: ExifPatchRecord[] = []
    let pendingMarks: string[] = []
    const flushBatch = (): void => {
      if (
        pendingRecords.length === 0 &&
        pendingExifPatches.length === 0 &&
        pendingMarks.length === 0
      ) {
        return
      }
      const records = pendingRecords
      const patches = pendingExifPatches
      const marks = pendingMarks
      pendingRecords = []
      pendingExifPatches = []
      pendingMarks = []
      flushScanBatch(folderId, records, marks, patches)
    }

    await mapLimit(files, getThumbConcurrency(), async (filePath) => {
      if (cancelFlags.get(folderId)) return // 取消后快速跳过剩余文件
      try {
        const st = await stat(filePath)
        if (cancelFlags.get(folderId)) return
        const mtime = Math.floor(st.mtimeMs)
        const prev = existing.get(filePath)
        // 增量跳过：文件未变化 且 缩略图缓存仍存在（缓存被清理后重新生成）
        const thumbExists =
          prev != null && prev.thumbPath != null && existingThumbs.has(prev.thumbPath)
        if (prev && prev.mtime === mtime && prev.size === st.size && thumbExists) {
          // 历史 HEIC/HEIF 若此前因 ftypheix 未解析出 EXIF，仅补跑 EXIF 并回填，无需重新生成缩略图
          const ext = extname(filePath).toLowerCase()
          if (!prev.hasExif && (ext === '.heic' || ext === '.heif')) {
            const exif = await parseExif(filePath)
            if (cancelFlags.get(folderId)) return
            if (exif.gpsLat != null || exif.takenAt != null || exif.make != null) {
              pendingExifPatches.push({
                path: filePath,
                takenAt: exif.takenAt,
                make: exif.make,
                model: exif.model,
                lens: exif.lens,
                fnumber: exif.fnumber,
                iso: exif.iso,
                exposure: exif.exposure,
                focalLength: exif.focalLength,
                gpsLat: exif.gpsLat,
                gpsLng: exif.gpsLng,
                gpsAlt: exif.gpsAlt
              })
            } else {
              skipped++
            }
          } else {
            skipped++
          }
          pendingMarks.push(filePath) // 保持记录存在，不重新生成缩略图
        } else {
          const exif = await parseExif(filePath)
          if (cancelFlags.get(folderId)) return
          const { thumbPath, width, height } = await generateThumb(filePath, {
            priority: 'background'
          })
          if (cancelFlags.get(folderId)) return
          pendingRecords.push({
            folderId,
            path: filePath,
            filename: basename(filePath),
            size: st.size,
            mtime,
            width,
            height,
            format: extname(filePath).slice(1).toLowerCase(),
            thumbPath,
            takenAt: exif.takenAt,
            make: exif.make,
            model: exif.model,
            lens: exif.lens,
            fnumber: exif.fnumber,
            iso: exif.iso,
            exposure: exif.exposure,
            focalLength: exif.focalLength,
            gpsLat: exif.gpsLat,
            gpsLng: exif.gpsLng,
            gpsAlt: exif.gpsAlt
          })
          pendingMarks.push(filePath)
        }
        if (pendingMarks.length >= BATCH_SIZE) {
          flushBatch()
        }
      } catch (e) {
        // 单文件失败（扫描中被移动/删除等）：跳过，输出警告日志便于调试
        console.warn(`[scanner] 跳过文件 ${filePath}:`, e)
      }
      done++
      if (done % 5 === 0 || done === total) {
        sendProgress({ folderId, phase: 'processing', done, total })
      }
    })

    // 提交剩余未满批次的记录
    flushBatch()

    const cancelled = cancelFlags.get(folderId)

    if (cancelled) {
      // 取消时保留已扫描的文件，仅清理临时标记表，不删除未遍历到的旧记录
      scanAbort(folderId)
      sendProgress({ folderId, phase: 'done', done, total, message: '扫描已取消' })
    } else {
      const removed = scanEnd(folderId)
      // 扫描期间从磁盘消失的照片：同步清理其缩略图/预览缓存
      if (removed.length > 0) removeCacheFiles(removed)
      sendProgress({
        folderId,
        phase: 'done',
        done: total,
        total,
        message: skipped > 0 ? `跳过 ${skipped} 张未变化的照片` : undefined
      })
    }
  } catch (e) {
    scanAbort(folderId)
    sendProgress({ folderId, phase: 'error', done, total: done, message: String(e) })
  }
}
