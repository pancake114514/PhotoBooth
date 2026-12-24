import './global.d.ts'
import { contextBridge, ipcRenderer } from 'electron'
import type { Api } from '../shared/types'

const api: Api = {
  folders: {
    list: () => ipcRenderer.invoke('folders:list'),
    add: () => ipcRenderer.invoke('folders:add'),
    remove: (id: number) => ipcRenderer.invoke('folders:remove', id),
    rescan: (id: number) => ipcRenderer.invoke('folders:rescan', id),
    rescanAll: () => ipcRenderer.invoke('folders:rescanAll'),
    cancelScan: (id: number) => ipcRenderer.invoke('folders:cancelScan', id),
    cancelAllScans: () => ipcRenderer.invoke('folders:cancelAllScans'),
    showContextMenu: (path: string, x: number, y: number) =>
      ipcRenderer.invoke('folders:context-menu', path, x, y)
  },
  photos: {
    list: (folderId: number | null, offset: number, limit: number, opts?) =>
      ipcRenderer.invoke('photos:list', folderId, offset, limit, opts),
    gpsList: (folderId: number | null, opts?) =>
      ipcRenderer.invoke('photos:gpsList', folderId, opts),
    setRating: (id: number, rating: number) => ipcRenderer.invoke('photos:setRating', id, rating),
    setFavorite: (id: number, favorite: boolean) =>
      ipcRenderer.invoke('photos:setFavorite', id, favorite),
    showContextMenu: (path: string, x: number, y: number) =>
      ipcRenderer.invoke('photos:context-menu', path, x, y)
  },
  thumbUrl: (thumbPath: string, version?: number | null) =>
    version != null ? `thumbs://thumb/${thumbPath}?v=${version}` : `thumbs://thumb/${thumbPath}`,
  photoUrl: (path: string) => `photo://local/?p=${encodeURIComponent(path)}`,
  copyImage: (path: string) => ipcRenderer.invoke('clipboard:copyImage', path),
  getFullscreen: () => ipcRenderer.invoke('window:getFullscreen'),
  toggleFullscreen: () => ipcRenderer.invoke('window:toggleFullscreen'),
  onFullscreenChange: (cb) => {
    const listener = (_e: Electron.IpcRendererEvent, isFullscreen: boolean): void =>
      cb(isFullscreen)
    ipcRenderer.on('window:fullscreen-change', listener)
    return () => {
      ipcRenderer.removeListener('window:fullscreen-change', listener)
    }
  },
  setMinWidth: (width: number) => ipcRenderer.invoke('window:setMinWidth', width),
  settings: {
    get: () => ipcRenderer.invoke('settings:get'),
    update: (patch) => ipcRenderer.invoke('settings:update', patch)
  },
  storage: {
    stats: () => ipcRenderer.invoke('storage:stats'),
    clearPreviews: () => ipcRenderer.invoke('storage:clearPreviews'),
    clearThumbs: () => ipcRenderer.invoke('storage:clearThumbs'),
    openDataDir: () => ipcRenderer.invoke('storage:openDataDir'),
    openCacheDir: () => ipcRenderer.invoke('storage:openCacheDir'),
    chooseCacheDir: () => ipcRenderer.invoke('storage:chooseCacheDir'),
    resetCacheDir: () => ipcRenderer.invoke('storage:resetCacheDir'),
    cancelCacheMigration: () => ipcRenderer.invoke('storage:cancelCacheMigration'),
    onCacheMigrationProgress: (cb) => {
      const listener = (_e: Electron.IpcRendererEvent, p: Parameters<typeof cb>[0]): void => cb(p)
      ipcRenderer.on('storage:migration-progress', listener)
      return () => {
        ipcRenderer.removeListener('storage:migration-progress', listener)
      }
    },
    exportUserData: () => ipcRenderer.invoke('storage:exportUserData'),
    importUserData: () => ipcRenderer.invoke('storage:importUserData')
  },
  onScanProgress: (cb) => {
    const listener = (_e: Electron.IpcRendererEvent, p: Parameters<typeof cb>[0]): void => cb(p)
    ipcRenderer.on('scan:progress', listener)
    return () => {
      ipcRenderer.removeListener('scan:progress', listener)
    }
  }
}

// 通过 contextBridge 暴露 API（未开启上下文隔离时直接挂到 window）。
// 注意：渲染进程沙箱（sandbox: true）下的预加载脚本只能 require('electron')，
// 不能加载 node_modules 里的包，所以这里不引入 @electron-toolkit/preload。
if (process.contextIsolated) {
  try {
    contextBridge.exposeInMainWorld('api', api)
  } catch (error) {
    console.error(error)
  }
} else {
  window.api = api
}
