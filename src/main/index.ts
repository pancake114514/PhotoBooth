import { app, shell, BrowserWindow, Menu, dialog, nativeTheme, screen } from 'electron'
import { join } from 'path'
import { readFileSync, writeFileSync } from 'fs'
import { electronApp, optimizer, is } from '@electron-toolkit/utils'
import icon from '../../resources/icon.png?asset'
import { registerSchemes, registerProtocols } from './protocols'
import { closeDb, initDb } from './db'
import { initThumbsWithFallback, setDiskIoMode, setPreviewCacheLimitMb } from './thumbs'
import { registerIpc } from './ipc'
import { getSettings, initSettings } from './settings'
import { LAYOUT } from '../shared/types'

// 窗口最小尺寸：侧边栏拉到最宽时，主区仍能完整放下工具栏控件行（不压缩、不裁切）。
// 渲染进程启动后会按实际侧边栏宽度调用 window:setMinWidth 收紧
const MIN_WIDTH = LAYOUT.sidebarMax + LAYOUT.separator + LAYOUT.mainMin + LAYOUT.frame

// 高德/卫星瓦片服务器对 TLS 1.3 握手存在兼容性问题（ERR_CONNECTION_CLOSED），
// 强制使用 TLS 1.2 以绕过握手失败。
// 注意：此开关全局生效，但本应用唯一的 HTTPS 连接仅有地图瓦片（通过 <img> 加载），
// 不影响其他功能。待高德修复 TLS 1.3 兼容后应移除此开关。
app.commandLine.appendSwitch('ssl-version-max', 'tls1.2')

// 窗口状态持久化：保存/恢复窗口尺寸和位置
const windowStateFile = join(app.getPath('userData'), 'window-state.json')

interface WindowState {
  width: number
  height: number
  x?: number
  y?: number
  isMaximized?: boolean
}

/** 判断保存的窗口位置是否至少有足够区域落在当前任一可见显示器内 */
function isVisibleOnAnyDisplay(x: number, y: number, width: number, height: number): boolean {
  const minVisibleW = Math.min(120, width)
  const minVisibleH = Math.min(80, height)
  return screen.getAllDisplays().some(({ workArea }) => {
    const overlapW = Math.min(x + width, workArea.x + workArea.width) - Math.max(x, workArea.x)
    const overlapH = Math.min(y + height, workArea.y + workArea.height) - Math.max(y, workArea.y)
    return overlapW >= minVisibleW && overlapH >= minVisibleH
  })
}

function loadWindowState(): WindowState | null {
  try {
    const data = JSON.parse(readFileSync(windowStateFile, 'utf-8')) as WindowState
    if (
      typeof data.width === 'number' &&
      Number.isFinite(data.width) &&
      typeof data.height === 'number' &&
      Number.isFinite(data.height)
    ) {
      const width = Math.max(Math.round(data.width), MIN_WIDTH)
      const height = Math.max(Math.round(data.height), LAYOUT.minHeight)
      const hasPos =
        typeof data.x === 'number' &&
        Number.isFinite(data.x) &&
        typeof data.y === 'number' &&
        Number.isFinite(data.y)
      if (hasPos && isVisibleOnAnyDisplay(data.x!, data.y!, width, height)) {
        return { width, height, x: data.x, y: data.y, isMaximized: Boolean(data.isMaximized) }
      }
      // 外接显示器断开等导致坐标落出屏幕：仅恢复尺寸与最大化状态，由系统居中定位
      return { width, height, isMaximized: Boolean(data.isMaximized) }
    }
  } catch {
    // 文件不存在或解析失败：使用默认值
  }
  return null
}

function saveWindowState(win: BrowserWindow): void {
  if (win.isDestroyed() || win.isFullScreen()) return
  const isMaximized = win.isMaximized()
  const bounds = isMaximized ? win.getNormalBounds() : win.getBounds()
  const state: WindowState = { ...bounds, isMaximized }
  try {
    writeFileSync(windowStateFile, JSON.stringify(state))
  } catch {
    // 写入失败：忽略，不影响正常使用
  }
}

function currentWindowBg(): string {
  return nativeTheme.shouldUseDarkColors ? '#0c0c0d' : '#f5f5f7'
}

function createWindow(): void {
  const saved = loadWindowState()
  const mainWindow = new BrowserWindow({
    width: Math.max(saved?.width ?? 1280, MIN_WIDTH),
    height: Math.max(saved?.height ?? 800, LAYOUT.minHeight),
    x: saved?.x,
    y: saved?.y,
    minWidth: MIN_WIDTH,
    minHeight: LAYOUT.minHeight,
    backgroundColor: currentWindowBg(),
    show: false,
    autoHideMenuBar: true,
    ...(process.platform === 'linux' ? { icon } : {}),
    webPreferences: {
      preload: join(__dirname, '../preload/index.js'),
      sandbox: true
    }
  })

  // 恢复最大化状态
  if (saved?.isMaximized) {
    mainWindow.maximize()
  }

  // 拦截刷新快捷键（所有模式）：Electron 应用内刷新页面无意义，
  // 还会丢失界面状态（缩放/翻页位置），开发模式误触 Ctrl+R 也会导致界面闪烁
  mainWindow.webContents.on('before-input-event', (event, input) => {
    if (input.type !== 'keyDown') return
    const key = input.key.toLowerCase()
    if (key === 'f5' || (input.control && key === 'r')) {
      event.preventDefault()
      return
    }
    // 生产模式：额外拦截 DevTools 快捷键（开发模式保留，便于调试）
    if (!is.dev) {
      const isDevTools =
        key === 'f12' ||
        ((input.control || input.alt) && input.shift && key === 'i') ||
        (input.control && input.shift && (key === 'j' || key === 'c'))
      if (isDevTools) {
        event.preventDefault()
      }
    }
  })

  // 生产模式：移除默认菜单（含 DevTools 入口）
  if (!is.dev) {
    Menu.setApplicationMenu(null)
  }

  mainWindow.on('ready-to-show', () => {
    mainWindow.show()
  })

  // 窗口移动/调整大小时延迟保存状态
  let saveTimer: ReturnType<typeof setTimeout> | null = null
  const scheduleSave = (): void => {
    if (saveTimer) clearTimeout(saveTimer)
    saveTimer = setTimeout(() => saveWindowState(mainWindow), 500)
  }
  mainWindow.on('resize', scheduleSave)
  mainWindow.on('move', scheduleSave)
  mainWindow.on('maximize', scheduleSave)
  mainWindow.on('unmaximize', scheduleSave)
  mainWindow.on('enter-full-screen', () => {
    if (!mainWindow.isDestroyed()) {
      mainWindow.webContents.send('window:fullscreen-change', true)
    }
  })
  mainWindow.on('leave-full-screen', () => {
    if (!mainWindow.isDestroyed()) {
      mainWindow.webContents.send('window:fullscreen-change', false)
    }
  })
  mainWindow.on('close', () => {
    if (saveTimer) clearTimeout(saveTimer)
    saveWindowState(mainWindow)
  })

  // 阻止拖入本地文件或意外链接导航离开应用页面
  mainWindow.webContents.on('will-navigate', (event, url) => {
    if (is.dev && process.env['ELECTRON_RENDERER_URL']) {
      try {
        if (new URL(url).origin === new URL(process.env['ELECTRON_RENDERER_URL']).origin) return
      } catch {
        // 非法 URL：阻止
      }
    }
    event.preventDefault()
  })

  mainWindow.webContents.setWindowOpenHandler((details) => {
    try {
      const u = new URL(details.url)
      if (u.protocol === 'http:' || u.protocol === 'https:') {
        void shell.openExternal(details.url)
      }
    } catch {
      // 非法 URL：忽略，不打开
    }
    return { action: 'deny' }
  })

  // HMR for renderer base on electron-vite cli.
  if (is.dev && process.env['ELECTRON_RENDERER_URL']) {
    mainWindow.loadURL(process.env['ELECTRON_RENDERER_URL'])
  } else {
    mainWindow.loadFile(join(__dirname, '../renderer/index.html'))
  }
}

// 单实例锁：第二实例退出，不执行后续数据库与窗口初始化
const gotLock = app.requestSingleInstanceLock()
if (!gotLock) {
  app.quit()
} else {
  registerSchemes()

  // 在 whenReady 前注册 second-instance，避免启动期间漏接第二实例激活事件
  app.on('second-instance', () => {
    const windows = BrowserWindow.getAllWindows()
    if (windows.length > 0) {
      const win = windows[0]
      if (win.isMinimized()) win.restore()
      win.show()
      win.focus()
    }
  })

  app
    .whenReady()
    .then(async () => {
      electronApp.setAppUserModelId('com.photobooth.app')

      app.on('browser-window-created', (_, window) => {
        optimizer.watchWindowShortcuts(window)
      })

      const userDataDir = app.getPath('userData')
      initDb(join(userDataDir, 'photobooth.db'))
      await initSettings(userDataDir)
      initThumbsWithFallback(getSettings().cacheDir, userDataDir)
      // 同步 Electron 原生主题（标题栏、系统菜单与 prefers-color-scheme）
      nativeTheme.themeSource = getSettings().theme
      nativeTheme.on('updated', () => {
        const bg = currentWindowBg()
        for (const win of BrowserWindow.getAllWindows()) {
          if (!win.isDestroyed()) win.setBackgroundColor(bg)
        }
      })
      // 按已保存的预览缓存上限与磁盘读写模式初始化并执行一次启动期缓存容量检查
      setDiskIoMode(getSettings().diskIoMode)
      setPreviewCacheLimitMb(getSettings().previewCacheLimitMb)
      registerProtocols()
      registerIpc()

      createWindow()

      app.on('activate', function () {
        if (BrowserWindow.getAllWindows().length === 0) createWindow()
      })
    })
    .catch((err) => {
      console.error('[startup] 应用初始化失败:', err)
      dialog.showErrorBox('PhotoBooth 启动失败', err instanceof Error ? err.message : String(err))
      app.quit()
    })

  app.on('window-all-closed', () => {
    if (process.platform !== 'darwin') {
      app.quit()
    }
  })

  app.on('will-quit', () => {
    closeDb()
  })
}
