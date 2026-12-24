// 渲染进程与主进程共享的类型定义

/** 布局尺寸（像素）。主进程用它计算窗口最小宽度，渲染进程用它约束面板 */
export const LAYOUT = {
  sidebarMin: 200,
  sidebarDefault: 200,
  sidebarMax: 400,
  sidebarCollapsed: 40,
  separator: 1,
  /** 主区最小宽度：工具栏控件按自然宽度排成一行的宽度（见 main.css 的 .toolbar-controls） */
  mainMin: 790,
  /** 窗口左右边框占用的宽度（Windows 约 16px），计算窗口最小宽度时要算进去 */
  frame: 16,
  /** 窗口最小高度 */
  minHeight: 480
} as const

/** 侧边栏当前浏览作用域：'all' = 全部照片总览，number = 指定相册 ID，null = 尚未添加相册 */
export type ActiveScope = 'all' | number | null

export interface Folder {
  id: number
  path: string
  name: string
  photoCount: number
}

export interface Photo {
  id: number
  folderId: number
  path: string
  filename: string
  size: number | null
  mtime: number | null
  width: number | null
  height: number | null
  format: string | null
  /** 缩略图缓存文件名（相对缓存目录）；null 表示生成失败（如 HEIC），前端回退到原图 */
  thumbPath: string | null
  takenAt: number | null
  make: string | null
  model: string | null
  lens: string | null
  fnumber: number | null
  iso: number | null
  exposure: string | null
  focalLength: number | null
  gpsLat: number | null
  gpsLng: number | null
  gpsAlt: number | null
  rating: number
  favorite: number
}

export type ScanPhase = 'walking' | 'processing' | 'done' | 'error'

export interface ScanProgress {
  folderId: number
  phase: ScanPhase
  done: number
  total: number
  message?: string
}

/** 界面外观主题：跟随系统 / 明亮 / 暗黑 */
export type ThemeMode = 'system' | 'light' | 'dark'

/** 大图滚轮行为：翻页（Ctrl+滚轮缩放） / 直接缩放（方向键翻页） */
export type LightboxWheelMode = 'navigate' | 'zoom'

/** 大图双击行为：切换全屏 / 切换 1:1 原始尺寸 */
export type LightboxDoubleClickMode = 'fullscreen' | 'actual'

/** 幻灯片播放间隔（ms） */
export type SlideshowInterval = 2000 | 3000 | 5000 | 8000

/** 打开大图时右侧信息栏的默认状态 */
export type LightboxSidePanelMode = 'open' | 'closed' | 'remember'

/** 地图底图标识 */
export type BasemapId = 'amap' | 'amap-sat' | 'osm' | 'arcgis'

/** 地图默认底图模式：固定某张底图，或记住上次在地图中选择的底图 */
export type DefaultBasemapMode = BasemapId | 'remember'

/** OSM 底图代理模式：跟随系统 / 独立自定义代理 */
export type OsmProxyMode = 'system' | 'custom'

/** 启动时自动增量扫描策略 */
export type AutoScanMode = 'off' | 'active' | 'all'

/** 大图预览缓存容量上限（MB） */
export type PreviewCacheLimitMb = 200 | 500 | 1024

/** 磁盘读写并发策略：机械硬盘低并发防磁头抖动 / 标准 / 固态硬盘高并发 */
export type DiskIoMode = 'hdd' | 'balanced' | 'ssd'

export interface AppSettings {
  theme: ThemeMode
  lightboxWheelMode: LightboxWheelMode
  lightboxDoubleClick: LightboxDoubleClickMode
  slideshowInterval: SlideshowInterval
  slideshowLoop: boolean
  lightboxSidePanelMode: LightboxSidePanelMode
  /** 记住的上次信息栏开关状态（lightboxSidePanelMode === 'remember' 时使用） */
  lightboxSideOpen: boolean
  defaultBasemap: DefaultBasemapMode
  /** 记住的上次地图底图（defaultBasemap === 'remember' 时使用） */
  lastBasemap: BasemapId
  osmProxyMode: OsmProxyMode
  /** OSM 自定义代理地址，如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080 */
  osmProxyUrl: string
  autoScanOnStartup: AutoScanMode
  previewCacheLimitMb: PreviewCacheLimitMb
  diskIoMode: DiskIoMode
  /** 自定义缓存根目录（存放 thumbs/ 与 previews/）；空字符串表示使用默认应用数据目录 */
  cacheDir: string
}

export const DEFAULT_SETTINGS: AppSettings = {
  theme: 'dark',
  lightboxWheelMode: 'navigate',
  lightboxDoubleClick: 'fullscreen',
  slideshowInterval: 3000,
  slideshowLoop: false,
  lightboxSidePanelMode: 'open',
  lightboxSideOpen: true,
  defaultBasemap: 'amap',
  lastBasemap: 'amap',
  osmProxyMode: 'system',
  osmProxyUrl: '',
  autoScanOnStartup: 'off',
  previewCacheLimitMb: 200,
  diskIoMode: 'balanced',
  cacheDir: ''
}

export interface SettingsUpdateResult {
  settings: AppSettings
  error?: string
}

export interface StorageStats {
  thumbsBytes: number
  thumbsCount: number
  previewsBytes: number
  previewsCount: number
  dbBytes: number
  /** 当前实际生效的缓存根目录 */
  cacheDir: string
  /** 系统默认缓存根目录（userData） */
  defaultCacheDir: string
}

export type CacheMigrationPhase = 'preparing' | 'copying' | 'cleaning' | 'done' | 'error'

export interface CacheMigrationProgress {
  phase: CacheMigrationPhase
  done: number
  total: number
  copiedBytes: number
  totalBytes: number
  message?: string
}

export interface CacheDirChangeResult {
  canceled?: boolean
  migrated?: boolean
  movedFiles?: number
  movedBytes?: number
  skippedCleanup?: number
  settings?: AppSettings
  stats?: StorageStats
  error?: string
}

export interface BackupExportResult {
  canceled?: boolean
  count?: number
  filePath?: string
  error?: string
}

export interface BackupImportResult {
  canceled?: boolean
  matched?: number
  total?: number
  error?: string
}

/** 列表排序 */
export type SortBy = 'taken_desc' | 'taken_asc' | 'filename'

export interface PhotoListOptions {
  /** 仅显示已收藏的照片（可与星级筛选叠加） */
  favoriteOnly?: boolean
  /** 只显示恰好该星数的照片（与 minRating 互斥，优先） */
  exactRating?: number
  /** 显示不少于该星数的照片 */
  minRating?: number
  sortBy?: SortBy
  /** 文件名关键字搜索 */
  search?: string
  /** 已知总数时跳过重复的 SELECT COUNT(*) 统计（此时返回 total = -1） */
  skipCount?: boolean
}

export interface PhotoPage {
  photos: Photo[]
  total: number
}

/** 地图视图数据：带 GPS 的照片列表 + 文件夹照片总数 */
export interface GpsPhotoList {
  photos: Photo[]
  total: number
}

/** preload 暴露给渲染进程的 API 形状 */
export interface Api {
  folders: {
    list: () => Promise<Folder[]>
    add: () => Promise<Folder | null>
    remove: (id: number) => Promise<boolean>
    rescan: (id: number) => Promise<void>
    /** 串行增量扫描全部已添加相册 */
    rescanAll: () => Promise<void>
    cancelScan: (id: number) => Promise<void>
    /** 取消所有进行中及排队中的相册扫描 */
    cancelAllScans: () => Promise<void>
    /** 右键相册：弹出系统上下文菜单（在资源管理器中打开） */
    showContextMenu: (path: string, x: number, y: number) => Promise<void>
  }
  photos: {
    /** folderId 传 null 表示跨全部相册总览查询 */
    list: (
      folderId: number | null,
      offset: number,
      limit: number,
      opts?: PhotoListOptions
    ) => Promise<PhotoPage>
    /** folderId 传 null 表示查询全部相册中带 GPS 的照片 */
    gpsList: (folderId: number | null, opts?: PhotoListOptions) => Promise<GpsPhotoList>
    setRating: (id: number, rating: number) => Promise<void>
    setFavorite: (id: number, favorite: boolean) => Promise<void>
    /** 右键照片：弹出系统上下文菜单（在资源管理器中显示 / 用系统图片浏览器打开） */
    showContextMenu: (path: string, x: number, y: number) => Promise<void>
  }
  /** 缩略图缓存文件名 → 协议 URL（可选附带文件 mtime 版本号，配合强缓存避免原图修改后读旧图） */
  thumbUrl: (thumbPath: string, version?: number | null) => string
  /** 照片绝对路径 → 协议 URL */
  photoUrl: (path: string) => string
  /** 复制图片到系统剪贴板；ok=false 表示读取/复制失败 */
  copyImage: (path: string) => Promise<{ ok: boolean }>
  /** 查询窗口当前是否全屏 */
  getFullscreen: () => Promise<boolean>
  /** 切换窗口全屏模式 */
  toggleFullscreen: () => Promise<boolean>
  /** 订阅窗口全屏状态变化（含 F11 / 系统按钮触发） */
  onFullscreenChange: (cb: (isFullscreen: boolean) => void) => () => void
  /** 按当前侧边栏宽度调整窗口最小宽度（窗口可以缩到刚好放下工具栏控件行） */
  setMinWidth: (width: number) => Promise<void>
  settings: {
    get: () => Promise<AppSettings>
    update: (patch: Partial<AppSettings>) => Promise<SettingsUpdateResult>
  }
  storage: {
    stats: () => Promise<StorageStats>
    clearPreviews: () => Promise<StorageStats>
    clearThumbs: () => Promise<StorageStats>
    openDataDir: () => Promise<void>
    openCacheDir: () => Promise<void>
    chooseCacheDir: () => Promise<CacheDirChangeResult>
    resetCacheDir: () => Promise<CacheDirChangeResult>
    cancelCacheMigration: () => Promise<void>
    onCacheMigrationProgress: (cb: (p: CacheMigrationProgress) => void) => () => void
    exportUserData: () => Promise<BackupExportResult>
    importUserData: () => Promise<BackupImportResult>
  }
  onScanProgress: (cb: (p: ScanProgress) => void) => () => void
}
