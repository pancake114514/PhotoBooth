import { basename, extname, join, resolve } from 'path'
import { readFile, stat, writeFile } from 'fs/promises'
import { fileURLToPath } from 'url'
import {
  app,
  BrowserWindow,
  clipboard,
  dialog,
  ipcMain,
  Menu,
  nativeImage,
  nativeTheme,
  shell
} from 'electron'
import type { NativeImage } from 'electron'
import { is } from '@electron-toolkit/utils'
import * as db from './db'
import { IMAGE_EXTS } from './constants'
import {
  scanFolder,
  scanFoldersSequential,
  cancelScan,
  cancelAllScans,
  cancelAllScansAndWait,
  cancelScanAndWait
} from './scanner'
import {
  cancelCacheMigration,
  clearPreviewsCache,
  clearThumbsCache,
  getCacheBaseDir,
  getStorageStats,
  isCacheMigrating,
  migrateCacheDirectory,
  removeCacheFiles,
  setDiskIoMode,
  setPreviewCacheLimitMb,
  validateCacheTargetDir
} from './thumbs'
import { getSettings, updateSettings } from './settings'
import {
  LAYOUT,
  type AppSettings,
  type BackupExportResult,
  type BackupImportResult,
  type CacheDirChangeResult,
  type CacheMigrationProgress,
  type PhotoListOptions,
  type SortBy
} from '../shared/types'

const RENDERER_INDEX_PATH = resolve(__dirname, '../renderer/index.html')
const VALID_SORT_BY = new Set<SortBy>(['taken_desc', 'taken_asc', 'filename'])

function normalizeFsPath(p: string): string {
  const abs = resolve(p)
  return process.platform === 'win32' ? abs.toLowerCase() : abs
}

/** 校验 IPC 发送方来源，防止非应用页面或空 frame 的调用 */
function assertSender(e: Electron.IpcMainInvokeEvent): void {
  const url = e.senderFrame?.url
  if (!url) {
    throw new Error('Unauthorized IPC sender')
  }
  try {
    const u = new URL(url)
    if (is.dev) {
      const devUrl = process.env['ELECTRON_RENDERER_URL']
      if (devUrl && u.origin === new URL(devUrl).origin) return
    }
    if (u.protocol === 'file:') {
      const filePath = normalizeFsPath(fileURLToPath(u))
      if (filePath === normalizeFsPath(RENDERER_INDEX_PATH)) return
    }
  } catch {
    // 非法 URL：阻止
  }
  throw new Error('Unauthorized IPC sender')
}

function isPositiveInt(v: unknown): v is number {
  return typeof v === 'number' && Number.isInteger(v) && v > 0
}

function sanitizePhotoListOptions(raw: unknown): PhotoListOptions {
  if (!raw || typeof raw !== 'object') return {}
  const r = raw as Record<string, unknown>
  const out: PhotoListOptions = {}
  if (r.favoriteOnly === true) out.favoriteOnly = true
  if (typeof r.exactRating === 'number' && Number.isInteger(r.exactRating)) {
    const v = Math.min(5, Math.max(0, r.exactRating))
    if (v > 0) out.exactRating = v
  } else if (typeof r.minRating === 'number' && Number.isInteger(r.minRating)) {
    out.minRating = Math.min(5, Math.max(1, r.minRating))
  }
  if (typeof r.sortBy === 'string' && VALID_SORT_BY.has(r.sortBy as SortBy)) {
    out.sortBy = r.sortBy as SortBy
  }
  if (typeof r.search === 'string' && r.search.trim()) {
    out.search = r.search.slice(0, 200)
  }
  if (r.skipCount === true) {
    out.skipCount = true
  }
  return out
}

function isAllowedPhotoPath(path: unknown): path is string {
  if (typeof path !== 'string' || !path) return false
  const ext = extname(path).toLowerCase()
  return IMAGE_EXTS.has(ext) && db.hasPhotoPath(path)
}

/** 安全包装：校验发送方后执行 handler */
function safeHandle(
  channel: string,
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  handler: (e: Electron.IpcMainInvokeEvent, ...args: any[]) => unknown
): void {
  ipcMain.handle(channel, async (e, ...args) => {
    assertSender(e)
    return handler(e, ...args)
  })
}

/**
 * 读取图片并应用 EXIF 方向，产出可写入剪贴板的 nativeImage。
 * 用 sharp .rotate() 自动应用 Orientation 标签（否则手机竖拍图方向错误），
 * 转 PNG 后给 nativeImage；sharp 无法解码的格式（如 HEIC）回退到原生读取。
 */
async function createOrientedImage(path: string): Promise<NativeImage | null> {
  const ext = extname(path).toLowerCase()
  const isSharpFormat = IMAGE_EXTS.has(ext) && ext !== '.heic' && ext !== '.heif'
  try {
    if (isSharpFormat) {
      const sharp = (await import('sharp')).default
      const png = await sharp(path, { failOn: 'none' }).rotate().png().toBuffer()
      const img = nativeImage.createFromBuffer(png)
      if (!img.isEmpty()) return img
    }
    // 回退：sharp 不支持的格式（HEIC 等）或转码失败，直接用原生读取（方向可能未应用）
    const img = nativeImage.createFromPath(path)
    return img.isEmpty() ? null : img
  } catch {
    return null
  }
}

export function registerIpc(): void {
  safeHandle('folders:list', () => db.listFolders())

  safeHandle('folders:add', async () => {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const res = await dialog.showOpenDialog(win, {
      title: '选择照片文件夹',
      properties: ['openDirectory']
    })
    if (res.canceled || res.filePaths.length === 0) return null
    const dir = res.filePaths[0]
    const conflict = db.findNestedFolderConflict(dir)
    if (conflict) {
      const detail =
        conflict.kind === 'ancestor'
          ? `所选文件夹已被已添加的相册「${conflict.folder.name}」包含，为避免重复索引与移除冲突，请直接使用上级相册。`
          : `所选文件夹包含已添加的子相册「${conflict.folder.name}」，请先移除子相册后再添加上级目录。`
      await dialog.showMessageBox(win, {
        type: 'info',
        title: '无法添加嵌套文件夹',
        message: '该文件夹与已有相册存在嵌套关系',
        detail,
        buttons: ['知道了']
      })
      return null
    }
    const folder = db.addFolder(dir, basename(dir))
    void scanFolder(folder.id, folder.path) // 添加后自动开始扫描
    return folder
  })

  safeHandle('folders:remove', async (_e, id: number): Promise<boolean> => {
    if (!isPositiveInt(id)) return false
    const folder = db.getFolder(id)
    if (!folder) return false
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const res = await dialog.showMessageBox(win, {
      type: 'warning',
      title: '移除相册',
      message: `确定要移除「${folder.name}」吗？`,
      detail: `将从应用中删除 ${folder.photoCount} 张照片的索引（含评分和收藏数据），但不会删除磁盘上的照片文件。\n\n误移除后重新添加同一文件夹即可恢复照片，但评分和收藏数据无法找回。`,
      buttons: ['移除', '取消'],
      defaultId: 1,
      cancelId: 1
    })
    if (res.response !== 0) return false
    // 先终止并等待正在进行的扫描退出，避免删除后后台扫描继续写入触发外键约束错误
    await cancelScanAndWait(id)
    const removed = db.removeFolder(id)
    if (removed.length > 0) removeCacheFiles(removed)
    return true
  })

  safeHandle('folders:rescan', (_e, id: number) => {
    if (!isPositiveInt(id)) return
    const folder = db.getFolder(id)
    if (folder) void scanFolder(folder.id, folder.path)
  })

  safeHandle('folders:rescanAll', () => {
    const ids = db.listFolders().map((f) => f.id)
    if (ids.length > 0) void scanFoldersSequential(ids)
  })

  safeHandle('folders:cancelScan', (_e, id: number) => {
    if (!isPositiveInt(id)) return
    cancelScan(id)
  })

  safeHandle('folders:cancelAllScans', () => {
    cancelAllScans()
  })

  safeHandle('folders:context-menu', (e, path: string, x: number, y: number) => {
    if (typeof path !== 'string' || !db.hasFolderPath(path)) return
    if (!Number.isFinite(x) || !Number.isFinite(y)) return
    const menu = Menu.buildFromTemplate([
      {
        label: '在资源管理器中打开',
        click: () => {
          void shell.openPath(path).then((err) => {
            if (err) console.error('[open-folder]', path, err)
          })
        }
      }
    ])
    menu.popup({
      window: BrowserWindow.fromWebContents(e.sender) ?? undefined,
      x: Math.round(x),
      y: Math.round(y)
    })
  })

  safeHandle(
    'photos:list',
    (_e, folderId: number | null, offset: number, limit: number, opts: PhotoListOptions = {}) => {
      if (folderId !== null && !isPositiveInt(folderId)) return { photos: [], total: 0 }
      return db.listPhotos(folderId, offset, limit, sanitizePhotoListOptions(opts))
    }
  )

  safeHandle('photos:gpsList', (_e, folderId: number | null, opts: PhotoListOptions = {}) => {
    if (folderId !== null && !isPositiveInt(folderId)) return { photos: [], total: 0 }
    return db.listGpsPhotos(folderId, sanitizePhotoListOptions(opts))
  })

  safeHandle('photos:setRating', (_e, id: number, rating: number) => {
    if (!isPositiveInt(id) || typeof rating !== 'number' || !Number.isFinite(rating)) return
    db.updateRating(id, rating)
  })

  safeHandle('photos:setFavorite', (_e, id: number, favorite: boolean) => {
    if (!isPositiveInt(id) || typeof favorite !== 'boolean') return
    db.updateFavorite(id, favorite)
  })

  safeHandle('photos:context-menu', (e, path: string, x: number, y: number) => {
    if (!isAllowedPhotoPath(path)) return
    if (!Number.isFinite(x) || !Number.isFinite(y)) return
    const menu = Menu.buildFromTemplate([
      {
        label: '在资源管理器中打开',
        click: () => {
          shell.showItemInFolder(path)
        }
      },
      {
        label: '用系统图片浏览器打开',
        click: () => {
          void shell.openPath(path).then((err) => {
            if (err) console.error('[open-photo]', path, err)
          })
        }
      },
      {
        type: 'separator'
      },
      {
        label: '复制图片',
        click: () => {
          void createOrientedImage(path).then((img) => {
            if (img) {
              clipboard.writeImage(img)
            } else {
              dialog.showErrorBox('复制图片失败', '无法读取图片文件：\n' + path)
            }
          })
        }
      },
      {
        label: '复制文件路径',
        click: () => {
          clipboard.writeText(path)
        }
      }
    ])
    menu.popup({
      window: BrowserWindow.fromWebContents(e.sender) ?? undefined,
      x: Math.round(x),
      y: Math.round(y)
    })
  })

  // 复制图片到系统剪贴板（应用 EXIF 方向）；失败不抛错，返回 ok=false 由渲染层提示
  safeHandle('clipboard:copyImage', async (_e, path: string) => {
    if (!isAllowedPhotoPath(path)) return { ok: false }
    try {
      const img = await createOrientedImage(path)
      if (!img) {
        throw new Error('无法读取图片文件')
      }
      clipboard.writeImage(img)
      return { ok: true }
    } catch (err) {
      console.error('[copyImage]', path, err)
      return { ok: false }
    }
  })

  // 查询窗口当前是否全屏
  safeHandle('window:getFullscreen', (e) => {
    const win = BrowserWindow.fromWebContents(e.sender)
    return win ? win.isFullScreen() : false
  })

  // 切换窗口全屏
  safeHandle('window:toggleFullscreen', async (e) => {
    const win = BrowserWindow.fromWebContents(e.sender)
    if (!win) return false
    const newState = !win.isFullScreen()
    win.setFullScreen(newState)
    return newState
  })

  // 按当前侧边栏宽度调整窗口最小宽度：支持侧边栏折叠到 40px 时释放窗口最小宽度
  safeHandle('window:setMinWidth', (e, width: number) => {
    const win = BrowserWindow.fromWebContents(e.sender)
    if (!win || !Number.isFinite(width)) return
    const rest = LAYOUT.separator + LAYOUT.mainMin + LAYOUT.frame
    const clamped = Math.min(
      LAYOUT.sidebarMax + rest,
      Math.max(LAYOUT.sidebarCollapsed + rest, Math.round(width))
    )
    win.setMinimumSize(clamped, LAYOUT.minHeight)
  })

  safeHandle('settings:get', () => getSettings())

  safeHandle('settings:update', async (_e, patch: Partial<AppSettings>) => {
    const res = await updateSettings(patch)
    if (!res.error && patch && typeof patch === 'object') {
      if ('previewCacheLimitMb' in patch) {
        setPreviewCacheLimitMb(res.settings.previewCacheLimitMb)
      }
      if ('diskIoMode' in patch) {
        setDiskIoMode(res.settings.diskIoMode)
      }
      if ('theme' in patch) {
        nativeTheme.themeSource = res.settings.theme
        const bg = nativeTheme.shouldUseDarkColors ? '#0c0c0d' : '#f5f5f7'
        for (const win of BrowserWindow.getAllWindows()) {
          if (!win.isDestroyed()) win.setBackgroundColor(bg)
        }
      }
    }
    return res
  })

  const getDefaultCacheDir = (): string => app.getPath('userData')
  const getDbPath = (): string => join(getDefaultCacheDir(), 'photobooth.db')

  const formatBytesSimple = (bytes: number): string => {
    if (bytes < 1024) return `${bytes} B`
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
    if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
    return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`
  }

  const sendMigrationProgress = (p: CacheMigrationProgress): void => {
    for (const win of BrowserWindow.getAllWindows()) {
      if (!win.isDestroyed()) {
        win.webContents.send('storage:migration-progress', p)
      }
    }
  }

  const executeCacheDirChange = async (
    targetDir: string,
    persistValue: string,
    win: BrowserWindow | undefined
  ): Promise<CacheDirChangeResult> => {
    if (isCacheMigrating()) {
      return { error: '已有缓存迁移任务正在进行中' }
    }
    const defaultDir = getDefaultCacheDir()
    const folderPaths = db.listFolders().map((f) => f.path)
    const validated = await validateCacheTargetDir(targetDir, getCacheBaseDir(), folderPaths)
    if (!validated.ok) {
      return { error: validated.error }
    }

    const curStats = await getStorageStats(getDbPath(), defaultDir)
    const totalFiles = curStats.thumbsCount + curStats.previewsCount
    const totalBytes = curStats.thumbsBytes + curStats.previewsBytes
    let migrateFiles = false

    if (totalFiles > 0) {
      const dialogOpts: Electron.MessageBoxOptions = {
        type: 'question',
        title: persistValue ? '更改缓存路径' : '恢复默认缓存路径',
        message: '是否将现有缓存迁移到新目录？',
        detail:
          `目标目录：${validated.resolved}\n` +
          `当前缓存：${totalFiles} 个文件（${formatBytesSimple(totalBytes)}）\n\n` +
          '• 迁移并切换（推荐）：完整复制到新目录并清理旧缓存，无需重新生成。\n' +
          '• 仅切换路径：不移动旧文件，浏览照片时在新目录按需重建缓存。',
        buttons: ['迁移并切换', '仅切换路径', '取消'],
        defaultId: 0,
        cancelId: 2
      }
      const choice = win
        ? await dialog.showMessageBox(win, dialogOpts)
        : await dialog.showMessageBox(dialogOpts)
      if (choice.response === 2) return { canceled: true }
      migrateFiles = choice.response === 0
    }

    // 切换或迁移前先安全中止进行中的相册扫描，避免并发写入旧目录
    await cancelAllScansAndWait()

    const res = await migrateCacheDirectory(validated.resolved, {
      migrateFiles,
      defaultBaseDir: defaultDir,
      onProgress: sendMigrationProgress
    })
    if (res.canceled) return { canceled: true }
    if (res.error) return { error: res.error }

    const updated = await updateSettings({ cacheDir: persistValue })
    const nextStats = await getStorageStats(getDbPath(), defaultDir)
    return {
      migrated: migrateFiles,
      movedFiles: res.movedFiles,
      movedBytes: res.movedBytes,
      skippedCleanup: res.skippedCleanup,
      settings: updated.settings,
      stats: nextStats
    }
  }

  safeHandle('storage:stats', () => getStorageStats(getDbPath(), getDefaultCacheDir()))

  safeHandle('storage:clearPreviews', async () => {
    await clearPreviewsCache()
    return getStorageStats(getDbPath(), getDefaultCacheDir())
  })

  safeHandle('storage:clearThumbs', async () => {
    await clearThumbsCache()
    return getStorageStats(getDbPath(), getDefaultCacheDir())
  })

  safeHandle('storage:openDataDir', async () => {
    const err = await shell.openPath(getDefaultCacheDir())
    if (err) console.error('[open-data-dir]', err)
  })

  safeHandle('storage:openCacheDir', async () => {
    const err = await shell.openPath(getCacheBaseDir() || getDefaultCacheDir())
    if (err) console.error('[open-cache-dir]', err)
  })

  safeHandle('storage:chooseCacheDir', async (): Promise<CacheDirChangeResult> => {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const defaultDir = getDefaultCacheDir()
    const res = await dialog.showOpenDialog(win, {
      title: '选择缓存目录',
      defaultPath: getCacheBaseDir() || defaultDir,
      properties: ['openDirectory', 'createDirectory']
    })
    if (res.canceled || res.filePaths.length === 0) return { canceled: true }
    const chosen = res.filePaths[0]
    const isDefault = normalizeFsPath(chosen) === normalizeFsPath(defaultDir)
    return executeCacheDirChange(chosen, isDefault ? '' : resolve(chosen), win)
  })

  safeHandle('storage:resetCacheDir', async (): Promise<CacheDirChangeResult> => {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const defaultDir = getDefaultCacheDir()
    return executeCacheDirChange(defaultDir, '', win)
  })

  safeHandle('storage:cancelCacheMigration', () => {
    cancelCacheMigration()
  })

  safeHandle('storage:exportUserData', async (): Promise<BackupExportResult> => {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const today = new Date().toISOString().slice(0, 10)
    const res = await dialog.showSaveDialog(win, {
      title: '导出评分与收藏备份',
      defaultPath: `photobooth-backup-${today}.json`,
      filters: [{ name: 'JSON 备份文件', extensions: ['json'] }]
    })
    if (res.canceled || !res.filePath) return { canceled: true }
    try {
      const items = db.exportUserMeta()
      const payload = {
        version: 1,
        exportedAt: new Date().toISOString(),
        items
      }
      await writeFile(res.filePath, JSON.stringify(payload, null, 2), 'utf-8')
      return { count: items.length, filePath: res.filePath }
    } catch (err) {
      console.error('[export-user-data]', err)
      return { error: err instanceof Error ? err.message : '导出备份失败' }
    }
  })

  safeHandle('storage:importUserData', async (): Promise<BackupImportResult> => {
    const win = BrowserWindow.getFocusedWindow() ?? BrowserWindow.getAllWindows()[0]
    const res = await dialog.showOpenDialog(win, {
      title: '导入评分与收藏备份',
      properties: ['openFile'],
      filters: [{ name: 'JSON 备份文件', extensions: ['json'] }]
    })
    if (res.canceled || res.filePaths.length === 0) return { canceled: true }
    const filePath = res.filePaths[0]
    try {
      const st = await stat(filePath)
      if (st.size > 50 * 1024 * 1024) {
        return { error: '备份文件过大（超过 50MB），已取消导入' }
      }
      const text = await readFile(filePath, 'utf-8')
      const raw: unknown = JSON.parse(text)
      const parsed = db.parseBackupPayload(raw)
      if ('error' in parsed) return { error: parsed.error }
      const { matched, total } = db.importUserMeta(parsed.items)
      return { matched, total }
    } catch (err) {
      console.error('[import-user-data]', err)
      return { error: '读取或解析备份文件失败，请确认文件为有效的 JSON 格式' }
    }
  })
}
