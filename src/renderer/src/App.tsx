import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Group, Panel, Separator, usePanelRef } from 'react-resizable-panels'
import {
  DEFAULT_SETTINGS,
  LAYOUT,
  type ActiveScope,
  type AppSettings,
  type BasemapId,
  type Folder,
  type Photo,
  type PhotoListOptions,
  type ScanProgress,
  type SettingsUpdateResult,
  type SortBy,
  type ThemeMode
} from '../../shared/types'
import Sidebar from './components/Sidebar'
import PhotoGrid from './components/PhotoGrid'
import MapView from './components/MapView'
import Lightbox from './components/Lightbox'
import SettingsModal from './components/SettingsModal'
import Icon from './components/Icons'
import RatingStars from './components/RatingStars'
import Dropdown, { type MenuOption } from './components/Dropdown'
import { CELL_DEFAULT, clampCell } from './hooks/useGridReflow'

const PAGE_SIZE = 120

/** 相册基础过滤：全部 / 仅收藏（收藏可与星级筛选叠加，点"全部"清空所有筛选） */
type BaseFilter = 'all' | 'favorite'

/** "大于 N 星"下拉选项；null 表示不限 */
const GT_OPTIONS: MenuOption<number | null>[] = [
  { value: null, label: '不限' },
  { value: 0, label: '大于 0 星' },
  { value: 1, label: '大于 1 星' },
  { value: 2, label: '大于 2 星' },
  { value: 3, label: '大于 3 星' },
  { value: 4, label: '大于 4 星' }
]

/** 排序下拉选项 */
const SORT_OPTIONS: MenuOption<SortBy>[] = [
  { value: 'taken_desc', label: '最新优先' },
  { value: 'taken_asc', label: '最旧优先' },
  { value: 'filename', label: '按文件名' }
]

type View = 'grid' | 'map'

// localStorage 持久化辅助
const LS_KEY = 'photobooth-ui-state'
interface UiState {
  view?: View
  filter?: BaseFilter
  /** 精确星级（0 = 未选） */
  exactRating?: number
  /** 大于 N 星（null = 未选） */
  gtRating?: number | null
  sortBy?: SortBy
  sidebarCollapsed?: boolean
  /** 缩略图卡片最小边长（px） */
  cell?: number
  /** 外观主题缓存（用于在 settings.json 异步返回前的首帧即刻生效，防止闪烁） */
  theme?: ThemeMode
}
function loadUiState(): UiState {
  try {
    return JSON.parse(localStorage.getItem(LS_KEY) ?? '{}') as UiState
  } catch {
    return {}
  }
}
function saveUiState(patch: UiState): void {
  try {
    const cur = loadUiState()
    localStorage.setItem(LS_KEY, JSON.stringify({ ...cur, ...patch }))
  } catch {
    // localStorage 不可用时忽略
  }
}

interface LightboxState {
  /** 大图的数据来源：网格已加载分页 / 地图全部 GPS 照片 */
  source: 'grid' | 'map'
  index: number
}

/** 校验持久化的视图模式 */
function clampView(v: unknown): View {
  return v === 'map' ? 'map' : 'grid'
}

/** 校验持久化的排序方式 */
function clampSortBy(v: unknown): SortBy {
  return v === 'taken_asc' || v === 'filename' ? v : 'taken_desc'
}

/** 校验持久化的主题模式 */
function clampTheme(v: unknown): ThemeMode {
  return v === 'system' || v === 'light' || v === 'dark' ? v : DEFAULT_SETTINGS.theme
}

/** 校验持久化的精确星级：0–5 的整数，非法值视为未选 */
function clampExactRating(v: unknown): number {
  return typeof v === 'number' && Number.isFinite(v) ? Math.min(5, Math.max(0, Math.round(v))) : 0
}

/** 校验持久化的"大于 N 星"：0–4 的整数，非法值视为未选 */
function clampGtRating(v: unknown): number | null {
  return typeof v === 'number' && Number.isFinite(v) && v >= 0 && v <= 4 ? Math.round(v) : null
}

function App(): React.JSX.Element {
  // 仅在首次挂载时同步读取并校验 localStorage，避免每次重渲染重复 JSON.parse
  const [initialUi] = useState(() => {
    const saved = loadUiState()
    return {
      view: clampView(saved.view),
      filter: (saved.filter === 'favorite' ? 'favorite' : 'all') as BaseFilter,
      exactRating: clampExactRating(saved.exactRating),
      gtRating: clampGtRating(saved.gtRating),
      sortBy: clampSortBy(saved.sortBy),
      sidebarCollapsed: saved.sidebarCollapsed === true,
      cell:
        typeof saved.cell === 'number' && Number.isFinite(saved.cell)
          ? clampCell(saved.cell)
          : CELL_DEFAULT,
      theme: clampTheme(saved.theme)
    }
  })
  const [systemDark, setSystemDark] = useState<boolean>(() =>
    typeof window !== 'undefined' && typeof window.matchMedia === 'function'
      ? window.matchMedia('(prefers-color-scheme: dark)').matches
      : true
  )
  const [folders, setFolders] = useState<Folder[]>([])
  const [activeScope, setActiveScope] = useState<ActiveScope>(null)
  const [view, setView] = useState<View>(initialUi.view)
  const [photos, setPhotos] = useState<Photo[]>([])
  const [total, setTotal] = useState(0)
  const [loading, setLoading] = useState(false)
  const [gpsPhotos, setGpsPhotos] = useState<Photo[]>([])
  const [gpsTotal, setGpsTotal] = useState(0)
  const [scanMap, setScanMap] = useState<Record<number, ScanProgress>>({})
  const [lightbox, setLightbox] = useState<LightboxState | null>(null)
  const [filter, setFilter] = useState<BaseFilter>(initialUi.filter)
  const [exactRating, setExactRating] = useState(initialUi.exactRating)
  const [gtRating, setGtRating] = useState<number | null>(initialUi.gtRating)
  const [sortBy, setSortBy] = useState<SortBy>(initialUi.sortBy)
  const [searchInput, setSearchInput] = useState('')
  const [search, setSearch] = useState('')
  const [sidebarCollapsed, setSidebarCollapsed] = useState(initialUi.sidebarCollapsed)
  const [cell, setCell] = useState(initialUi.cell)
  const [settings, setSettings] = useState<AppSettings>(() => ({
    ...DEFAULT_SETTINGS,
    theme: initialUi.theme
  }))
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [osmProxyVersion, setOsmProxyVersion] = useState(0)
  const sidebarPanelRef = usePanelRef()
  const [scanNotice, setScanNotice] = useState<{ id: number; text: string } | null>(null)

  // 通用临时通知（3 秒自动消失），复用 scanNotice 状态展示
  const noticeTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const showNotice = useCallback((text: string): void => {
    const id = Date.now()
    setScanNotice({ id, text })
    if (noticeTimerRef.current) clearTimeout(noticeTimerRef.current)
    noticeTimerRef.current = setTimeout(
      () => setScanNotice((cur) => (cur?.id === id ? null : cur)),
      3000
    )
  }, [])

  // 组件卸载时清理定时器
  useEffect(() => {
    return () => {
      if (noticeTimerRef.current) clearTimeout(noticeTimerRef.current)
    }
  }, [])

  // 恢复持久化的侧边栏折叠状态（避免 Panel 默认展开后把 collapsed 覆盖回 false）
  useEffect(() => {
    if (initialUi.sidebarCollapsed) {
      sidebarPanelRef.current?.collapse()
    }
  }, [initialUi.sidebarCollapsed, sidebarPanelRef])

  // 状态持久化：view / filterId / sortBy / sidebarCollapsed 变更时保存
  useEffect(() => {
    saveUiState({ view })
  }, [view])
  useEffect(() => {
    saveUiState({ filter })
  }, [filter])
  useEffect(() => {
    saveUiState({ exactRating })
  }, [exactRating])
  useEffect(() => {
    saveUiState({ gtRating })
  }, [gtRating])
  useEffect(() => {
    saveUiState({ sortBy })
  }, [sortBy])
  useEffect(() => {
    saveUiState({ sidebarCollapsed })
  }, [sidebarCollapsed])
  useEffect(() => {
    saveUiState({ cell })
  }, [cell])

  // 订阅系统深浅色变化（Electron nativeTheme.themeSource === 'system' 时实时联动）
  useEffect(() => {
    if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return
    const mq = window.matchMedia('(prefers-color-scheme: dark)')
    const onChange = (e: MediaQueryListEvent): void => setSystemDark(e.matches)
    mq.addEventListener('change', onChange)
    return () => mq.removeEventListener('change', onChange)
  }, [])

  const resolvedTheme: 'light' | 'dark' =
    settings.theme === 'system' ? (systemDark ? 'dark' : 'light') : settings.theme

  useLayoutEffect(() => {
    document.documentElement.dataset.theme = resolvedTheme
  }, [resolvedTheme])

  useEffect(() => {
    saveUiState({ theme: settings.theme })
  }, [settings.theme])

  // 搜索防抖：停止输入 300ms 后生效
  useEffect(() => {
    const t = setTimeout(() => setSearch(searchInput.trim()), 300)
    return () => clearTimeout(t)
  }, [searchInput])

  const loadSeq = useRef(0) // 列表请求序号，防止快速切换时的竞态
  const gpsSeq = useRef(0) // 地图 GPS 请求序号，防止快速切换时的竞态
  const autoScanRanRef = useRef(false) // 启动自动增量扫描每会话只触发一次
  const lastMinWidthRef = useRef<number | null>(null)
  const activeScopeRef = useRef<ActiveScope>(null)
  useEffect(() => {
    activeScopeRef.current = activeScope
  }, [activeScope])
  const viewRef = useRef<View>(view)
  useEffect(() => {
    viewRef.current = view
  }, [view])
  const photosRef = useRef<Photo[]>(photos)
  useEffect(() => {
    photosRef.current = photos
  }, [photos])
  const gpsPhotosRef = useRef<Photo[]>(gpsPhotos)
  useEffect(() => {
    gpsPhotosRef.current = gpsPhotos
  }, [gpsPhotos])

  const opts = useMemo<PhotoListOptions>(() => {
    const next: PhotoListOptions = { sortBy, search: search || undefined }
    // 收藏与星级筛选可叠加；精确星级与"大于 N 星"互斥
    if (filter === 'favorite') next.favoriteOnly = true
    if (exactRating > 0) {
      next.exactRating = exactRating
    } else if (gtRating != null) {
      next.minRating = gtRating + 1
    }
    return next
  }, [filter, exactRating, gtRating, sortBy, search])
  const optsRef = useRef(opts)
  useEffect(() => {
    optsRef.current = opts
  }, [opts])

  const refreshFolders = useCallback(async () => {
    const list = await window.api.folders.list()
    setFolders(list)
    setActiveScope((cur) => {
      if (list.length === 0) return null
      if (cur === 'all') return 'all'
      if (typeof cur === 'number' && list.some((f) => f.id === cur)) return cur
      return 'all'
    })
  }, [])

  // 初始加载：并发读取相册与设置；默认进入「全部照片」总览模式，并按配置触发启动期增量扫描
  useEffect(() => {
    let cancelled = false
    const id = setTimeout(() => {
      void Promise.all([window.api.folders.list(), window.api.settings.get()]).then(
        ([list, loadedSettings]) => {
          if (cancelled) return
          setFolders(list)
          setSettings(loadedSettings)
          const initialScope: ActiveScope = list.length > 0 ? 'all' : null
          setActiveScope((cur) => {
            if (list.length === 0) return null
            if (cur === 'all') return 'all'
            if (typeof cur === 'number' && list.some((f) => f.id === cur)) return cur
            return initialScope
          })
          if (!autoScanRanRef.current && list.length > 0) {
            autoScanRanRef.current = true
            if (
              loadedSettings.autoScanOnStartup === 'active' ||
              loadedSettings.autoScanOnStartup === 'all'
            ) {
              void window.api.folders.rescanAll()
            }
          }
        }
      )
    }, 0)
    return () => {
      cancelled = true
      clearTimeout(id)
    }
  }, [])

  const loadPage = useCallback(async (folderId: number | null, offset: number, append: boolean) => {
    const seq = ++loadSeq.current
    setLoading(true)
    try {
      const page = await window.api.photos.list(folderId, offset, PAGE_SIZE, optsRef.current)
      if (seq !== loadSeq.current) return // 已被更新的请求取代
      setTotal(page.total)
      setPhotos((prev) => (append ? [...prev, ...page.photos] : page.photos))
    } finally {
      if (seq === loadSeq.current) setLoading(false)
    }
  }, [])

  const loadGps = useCallback(async (folderId: number | null) => {
    const seq = ++gpsSeq.current
    const res = await window.api.photos.gpsList(folderId, optsRef.current)
    if (seq !== gpsSeq.current) return // 已被更新的请求取代
    setGpsPhotos(res.photos)
    setGpsTotal(res.total)
  }, [])

  // 切换总览 / 相册 / 过滤 / 排序 / 搜索 / 视图 → 重新加载；无相册时清空脏状态
  useEffect(() => {
    // setTimeout 排程：loadPage/loadGps 内部有同步 setState，
    // 直接调用会触发 react-hooks/set-state-in-effect 报错（与初始加载同款处理）
    const timer = setTimeout(() => {
      if (activeScope == null) {
        loadSeq.current++
        gpsSeq.current++
        setPhotos([])
        setTotal(0)
        setGpsPhotos([])
        setGpsTotal(0)
        setLoading(false)
        setLightbox(null)
        return
      }
      const targetId = activeScope === 'all' ? null : activeScope
      if (view === 'map') {
        void loadGps(targetId)
      } else {
        void loadPage(targetId, 0, false)
      }
    }, 0)
    return () => clearTimeout(timer)
  }, [activeScope, opts, view, loadPage, loadGps])

  // 订阅扫描进度
  useEffect(() => {
    const off = window.api.onScanProgress((p) => {
      setScanMap((m) => ({ ...m, [p.folderId]: p }))
      if (p.phase === 'done' || p.phase === 'error') {
        if (p.phase === 'error') {
          showNotice(p.message ? `扫描失败：${p.message}` : '扫描失败')
        } else if (p.message) {
          // 扫描完成提示（含增量跳过信息），3 秒后自动消失
          showNotice(p.message)
        }
        void refreshFolders() // 更新文件夹照片计数
        const scope = activeScopeRef.current
        if (scope === 'all' || p.folderId === scope) {
          const targetId = scope === 'all' ? null : p.folderId
          if (viewRef.current === 'map') {
            void loadGps(targetId)
          } else {
            // 直接覆盖加载，避免先清空列表导致网格白闪与滚动条跳动
            void loadPage(targetId, 0, false)
          }
        }
      }
    })
    return off
  }, [refreshFolders, loadPage, loadGps, showNotice])

  const loadMore = useCallback(() => {
    if (loading || activeScope == null) return
    if (photos.length >= total) return
    const targetId = activeScope === 'all' ? null : activeScope
    void loadPage(targetId, photos.length, true)
  }, [loading, activeScope, photos.length, total, loadPage])

  const reloadActive = useCallback(() => {
    const scope = activeScopeRef.current
    if (scope == null) return
    const targetId = scope === 'all' ? null : scope
    if (viewRef.current === 'map') {
      void loadGps(targetId)
    } else {
      setPhotos([])
      setTotal(0)
      void loadPage(targetId, 0, false)
    }
  }, [loadPage, loadGps])

  // 当前过滤条件下该照片是否仍可见
  const matchesFilter = useCallback((p: Photo): boolean => {
    const o = optsRef.current
    if (o.favoriteOnly && p.favorite !== 1) return false
    if (o.exactRating != null && p.rating !== o.exactRating) return false
    if (o.minRating != null && p.rating < o.minRating) return false
    return true
  }, [])

  /** 评分/收藏变更：同步更新网格、地图、Lightbox 三处数据；不再满足过滤时原位移除，避免 Lightbox 闪退重挂载 */
  const applyMeta = useCallback(
    (photo: Photo, patch: Partial<Photo>): boolean => {
      const updated = { ...photo, ...patch }
      if (matchesFilter(updated)) {
        setPhotos((prev) => prev.map((p) => (p.id === photo.id ? updated : p)))
        setGpsPhotos((prev) => prev.map((p) => (p.id === photo.id ? updated : p)))
        return true
      }

      const hadInGrid = photosRef.current.some((p) => p.id === photo.id)
      const hadInGps = gpsPhotosRef.current.some((p) => p.id === photo.id)
      const nextGridLen = hadInGrid ? photosRef.current.length - 1 : photosRef.current.length
      const nextGpsLen = hadInGps ? gpsPhotosRef.current.length - 1 : gpsPhotosRef.current.length

      if (hadInGrid) {
        setPhotos((prev) => prev.filter((p) => p.id !== photo.id))
        setTotal((t) => Math.max(0, t - 1))
      }
      if (hadInGps) {
        setGpsPhotos((prev) => prev.filter((p) => p.id !== photo.id))
      }
      if (hadInGrid || hadInGps) {
        setGpsTotal((t) => Math.max(0, t - 1))
      }
      setLightbox((cur) => {
        if (!cur) return null
        const len = cur.source === 'grid' ? nextGridLen : nextGpsLen
        if (len <= 0) return null
        return cur.index >= len ? { ...cur, index: len - 1 } : cur
      })
      return false
    },
    [matchesFilter]
  )

  const handleSetRating = (photo: Photo, rating: number): void => {
    const prevRating = photo.rating
    const kept = applyMeta(photo, { rating })
    window.api.photos.setRating(photo.id, rating).catch(() => {
      if (kept) {
        applyMeta(photo, { rating: prevRating })
      } else {
        reloadActive()
      }
      showNotice('评分保存失败，已回滚')
    })
  }

  const handleSetFavorite = (photo: Photo, favorite: boolean): void => {
    const prevFavorite = photo.favorite
    const kept = applyMeta(photo, { favorite: favorite ? 1 : 0 })
    window.api.photos.setFavorite(photo.id, favorite).catch(() => {
      if (kept) {
        applyMeta(photo, { favorite: prevFavorite })
      } else {
        reloadActive()
      }
      showNotice('收藏状态保存失败，已回滚')
    })
  }

  // ---------- 过滤：收藏与星级筛选可叠加；"全部"清空全部筛选；精确星级与"大于 N 星"互斥 ----------
  const clearFilters = (): void => {
    setLightbox(null)
    setFilter('all')
    setExactRating(0)
    setGtRating(null)
  }
  const toggleFavoriteFilter = (): void => {
    setLightbox(null)
    setFilter((f) => (f === 'favorite' ? 'all' : 'favorite'))
  }
  /** 点第 N 颗星只显示 N 星照片；再点一次（传入 0）取消 */
  const selectExact = (n: number): void => {
    setLightbox(null)
    setExactRating(n)
    setGtRating(null)
  }
  const selectGt = (n: number | null): void => {
    setLightbox(null)
    setGtRating(n)
    setExactRating(0)
  }

  const handleAdd = async (): Promise<void> => {
    const folder = await window.api.folders.add()
    if (folder) {
      await refreshFolders()
      setActiveScope(folder.id)
    }
  }

  const handleRemove = async (id: number): Promise<void> => {
    const removed = await window.api.folders.remove(id)
    if (removed) {
      await refreshFolders()
    }
  }

  const handleRescan = (id: number): void => {
    void window.api.folders.rescan(id)
  }

  const handleRescanAll = (): void => {
    void window.api.folders.rescanAll()
  }

  const handleCancelScan = (id: number): void => {
    void window.api.folders.cancelScan(id)
  }

  const handleCancelAllScans = (): void => {
    void window.api.folders.cancelAllScans()
  }

  const handleSidebarExpand = useCallback((): void => {
    sidebarPanelRef.current?.expand()
  }, [sidebarPanelRef])

  const handleUpdateSettings = useCallback(
    async (patch: Partial<AppSettings>): Promise<SettingsUpdateResult> => {
      const res = await window.api.settings.update(patch)
      setSettings(res.settings)
      if (!res.error && ('osmProxyMode' in patch || 'osmProxyUrl' in patch)) {
        setOsmProxyVersion((v) => v + 1)
      }
      return res
    },
    []
  )

  const handleLightboxSideOpenChange = useCallback((open: boolean): void => {
    setSettings((cur) => (cur.lightboxSideOpen === open ? cur : { ...cur, lightboxSideOpen: open }))
    void window.api.settings.update({ lightboxSideOpen: open })
  }, [])

  const handleBasemapChange = useCallback((id: BasemapId): void => {
    setSettings((cur) => (cur.lastBasemap === id ? cur : { ...cur, lastBasemap: id }))
    void window.api.settings.update({ lastBasemap: id })
  }, [])

  const effectiveBasemap: BasemapId =
    settings.defaultBasemap === 'remember' ? settings.lastBasemap : settings.defaultBasemap

  const isOverview = activeScope === 'all'
  const activeFolder =
    typeof activeScope === 'number' ? (folders.find((f) => f.id === activeScope) ?? null) : null
  const overviewScanningFolder = isOverview
    ? folders.find((f) => {
        const s = scanMap[f.id]
        return s != null && (s.phase === 'walking' || s.phase === 'processing')
      })
    : undefined
  const activeScan = isOverview
    ? overviewScanningFolder
      ? scanMap[overviewScanningFolder.id]
      : undefined
    : typeof activeScope === 'number'
      ? scanMap[activeScope]
      : undefined
  const isScanning =
    activeScan != null && (activeScan.phase === 'walking' || activeScan.phase === 'processing')
  const canRescan = (isOverview && folders.length > 0) || activeFolder != null
  const ratingActive = exactRating > 0 || gtRating != null

  return (
    <div className="app">
      <Group orientation="horizontal" className="app-group">
        <Panel
          id="sidebar"
          collapsible
          collapsedSize={LAYOUT.sidebarCollapsed}
          minSize={LAYOUT.sidebarMin}
          maxSize={LAYOUT.sidebarMax}
          defaultSize={initialUi.sidebarCollapsed ? LAYOUT.sidebarCollapsed : LAYOUT.sidebarDefault}
          // 窗口缩放时保持像素宽度不变，只有拖动分隔条才改变宽度
          groupResizeBehavior="preserve-pixel-size"
          panelRef={sidebarPanelRef}
          onResize={(size) => {
            setSidebarCollapsed(size.inPixels < 100)
            // 窗口最小宽度跟随侧边栏宽度（含折叠态）；去重避免拖拽时重复发 IPC
            const nextMin = Math.round(
              size.inPixels + LAYOUT.separator + LAYOUT.mainMin + LAYOUT.frame
            )
            if (lastMinWidthRef.current !== nextMin) {
              lastMinWidthRef.current = nextMin
              void window.api.setMinWidth(nextMin)
            }
          }}
        >
          <Sidebar
            folders={folders}
            activeScope={activeScope}
            scanMap={scanMap}
            collapsed={sidebarCollapsed}
            onSelect={setActiveScope}
            onAdd={handleAdd}
            onRemove={handleRemove}
            onExpand={handleSidebarExpand}
            onCancelScan={handleCancelScan}
            onOpenSettings={() => setSettingsOpen(true)}
          />
        </Panel>
        <Separator className="sidebar-separator" />
        <Panel id="main" minSize={LAYOUT.mainMin}>
          <main className="main">
            <header className="toolbar">
              <div className="title-block">
                <div className="title-row">
                  <h1>{isOverview ? '全部照片' : activeFolder ? activeFolder.name : '照片'}</h1>
                  {canRescan &&
                    (isScanning ? (
                      <button
                        className="btn btn-round"
                        title="取消扫描"
                        aria-label="取消扫描"
                        onClick={() =>
                          isOverview
                            ? handleCancelAllScans()
                            : activeFolder && handleCancelScan(activeFolder.id)
                        }
                      >
                        <Icon name="x" size={16} />
                      </button>
                    ) : (
                      <button
                        className="btn btn-round"
                        title={isOverview ? '重新扫描全部相册' : '重新扫描'}
                        aria-label={isOverview ? '重新扫描全部相册' : '重新扫描'}
                        onClick={() =>
                          isOverview
                            ? handleRescanAll()
                            : activeFolder && handleRescan(activeFolder.id)
                        }
                      >
                        <Icon name="refresh" size={16} />
                      </button>
                    ))}
                </div>
                <span className="title-sub">
                  {isScanning && activeScan
                    ? activeScan.phase === 'walking'
                      ? isOverview && overviewScanningFolder
                        ? `正在扫描「${overviewScanningFolder.name}」…`
                        : '正在扫描…'
                      : isOverview && overviewScanningFolder
                        ? `扫描「${overviewScanningFolder.name}」 ${activeScan.done} / ${activeScan.total}`
                        : `扫描中 ${activeScan.done} / ${activeScan.total}`
                    : `${view === 'map' ? gpsTotal : total} 张`}
                </span>
              </div>
              <div className="toolbar-controls">
                <div className="seg" role="tablist" aria-label="视图">
                  <button
                    type="button"
                    role="tab"
                    aria-selected={view === 'grid'}
                    className={view === 'grid' ? 'on' : ''}
                    onClick={() => setView('grid')}
                    title="照片网格"
                  >
                    <Icon name="grid" size={15} />
                    照片
                  </button>
                  <button
                    type="button"
                    role="tab"
                    aria-selected={view === 'map'}
                    className={view === 'map' ? 'on' : ''}
                    onClick={() => setView('map')}
                    title="地图视图"
                  >
                    <Icon name="map" size={15} />
                    地图
                  </button>
                </div>
                <label className="search">
                  <Icon name="search" size={15} />
                  <input
                    type="text"
                    placeholder="搜索文件名…"
                    value={searchInput}
                    onChange={(e) => setSearchInput(e.target.value)}
                  />
                </label>
                <div className="chips" role="group" aria-label="过滤">
                  <button
                    type="button"
                    aria-pressed={filter === 'all' && !ratingActive}
                    className={`chip${filter === 'all' && !ratingActive ? ' on' : ''}`}
                    onClick={clearFilters}
                  >
                    全部
                  </button>
                  <button
                    type="button"
                    aria-pressed={filter === 'favorite'}
                    className={`chip${filter === 'favorite' ? ' on' : ''}`}
                    onClick={toggleFavoriteFilter}
                  >
                    <Icon name="heart" size={12} filled className="ic-fav" />
                    收藏
                  </button>
                </div>
                <div
                  className={`star-filter${ratingActive ? ' on' : ''}`}
                  title="按星级筛选：点第 N 颗星只显示 N 星照片，再点一次取消"
                >
                  <RatingStars value={exactRating} onChange={selectExact} size={15} />
                  <span className="star-filter-sep" aria-hidden="true" />
                  <Dropdown
                    compact
                    className="menu-star"
                    label="筛选星数大于 N 星的照片"
                    options={GT_OPTIONS}
                    value={gtRating}
                    onChange={selectGt}
                    active={gtRating != null}
                    title={gtRating == null ? '筛选星数大于 N 星的照片' : `大于 ${gtRating} 星`}
                  />
                </div>
                <Dropdown
                  className="menu-sort"
                  label={SORT_OPTIONS.find((o) => o.value === sortBy)?.label ?? '最新优先'}
                  options={SORT_OPTIONS}
                  value={sortBy}
                  onChange={(v) => {
                    setLightbox(null)
                    setSortBy(v)
                  }}
                  disabled={view !== 'grid'}
                  title={view === 'grid' ? '排序' : '排序仅对照片网格生效'}
                />
              </div>
            </header>
            {scanNotice && (
              <div className="notice-toast" role="status">
                {scanNotice.text}
              </div>
            )}
            {view === 'grid' ? (
              <PhotoGrid
                scopeKey={activeScope}
                photos={photos}
                total={total}
                loading={loading}
                cell={cell}
                onCellChange={setCell}
                onLoadMore={loadMore}
                onOpen={(i) => setLightbox({ source: 'grid', index: i })}
              />
            ) : (
              <MapView
                photos={gpsPhotos}
                total={gpsTotal}
                isOverview={isOverview}
                defaultBasemap={effectiveBasemap}
                osmProxyVersion={osmProxyVersion}
                theme={resolvedTheme}
                onBasemapChange={handleBasemapChange}
                onOpenPhoto={(p) => {
                  // 用全部带 GPS 照片作为大图列表，保证左右切换可用
                  const i = gpsPhotos.findIndex((x) => x.id === p.id)
                  setLightbox({ source: 'map', index: i >= 0 ? i : 0 })
                }}
              />
            )}
          </main>
        </Panel>
      </Group>
      {(() => {
        if (lightbox == null) return null
        // 大图数据实时取自当前视图数据源：网格分页 / 地图全部 GPS 照片
        const lbPhotos = lightbox.source === 'grid' ? photos : gpsPhotos
        if (lbPhotos[lightbox.index] == null) return null
        const initialSideOpen =
          settings.lightboxSidePanelMode === 'open'
            ? true
            : settings.lightboxSidePanelMode === 'closed'
              ? false
              : settings.lightboxSideOpen
        return (
          <Lightbox
            photos={lbPhotos}
            index={lightbox.index}
            total={lightbox.source === 'grid' ? total : gpsPhotos.length}
            onLoadMore={lightbox.source === 'grid' ? loadMore : undefined}
            wheelMode={settings.lightboxWheelMode}
            doubleClickMode={settings.lightboxDoubleClick}
            slideshowInterval={settings.slideshowInterval}
            slideshowLoop={settings.slideshowLoop}
            initialSideOpen={initialSideOpen}
            onSideOpenChange={handleLightboxSideOpenChange}
            onClose={() => setLightbox(null)}
            onNavigate={(i) => setLightbox((s) => (s ? { ...s, index: i } : s))}
            onSetRating={handleSetRating}
            onSetFavorite={handleSetFavorite}
          />
        )
      })()}
      {settingsOpen && (
        <SettingsModal
          settings={settings}
          onUpdate={handleUpdateSettings}
          onDataImported={reloadActive}
          onClose={() => setSettingsOpen(false)}
        />
      )}
    </div>
  )
}

export default App
