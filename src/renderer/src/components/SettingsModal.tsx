import { useCallback, useEffect, useRef, useState } from 'react'
import type {
  AppSettings,
  AutoScanMode,
  CacheDirChangeResult,
  CacheMigrationProgress,
  DefaultBasemapMode,
  DiskIoMode,
  LightboxDoubleClickMode,
  LightboxSidePanelMode,
  LightboxWheelMode,
  OsmProxyMode,
  PreviewCacheLimitMb,
  SettingsUpdateResult,
  SlideshowInterval,
  StorageStats,
  ThemeMode
} from '../../../shared/types'
import { formatBytes } from '../utils/format'
import Icon from './Icons'

interface Props {
  settings: AppSettings
  onUpdate: (patch: Partial<AppSettings>) => Promise<SettingsUpdateResult>
  /** 主进程直接更新配置（如缓存目录迁移完成）后同步前端状态 */
  onSettingsSync: (next: AppSettings) => void
  /** 导入备份后刷新当前相册视图 */
  onDataImported: () => void
  onClose: () => void
}

const THEME_OPTIONS: Array<{ value: ThemeMode; label: string }> = [
  { value: 'system', label: '跟随系统' },
  { value: 'light', label: '明亮' },
  { value: 'dark', label: '暗黑' }
]

const WHEEL_OPTIONS: Array<{ value: LightboxWheelMode; label: string }> = [
  { value: 'zoom', label: '缩放' },
  { value: 'navigate', label: '翻页' }
]

const DOUBLE_CLICK_OPTIONS: Array<{ value: LightboxDoubleClickMode; label: string }> = [
  { value: 'fullscreen', label: '切换全屏' },
  { value: 'actual', label: '切换 1:1' }
]

const INTERVAL_OPTIONS: Array<{ value: SlideshowInterval; label: string }> = [
  { value: 2000, label: '2 秒' },
  { value: 3000, label: '3 秒' },
  { value: 5000, label: '5 秒' },
  { value: 8000, label: '8 秒' }
]

const SIDE_PANEL_OPTIONS: Array<{ value: LightboxSidePanelMode; label: string }> = [
  { value: 'open', label: '默认展开' },
  { value: 'closed', label: '默认收起' },
  { value: 'remember', label: '记住上次' }
]

const AUTO_SCAN_OPTIONS: Array<{ value: AutoScanMode; label: string }> = [
  { value: 'off', label: '关闭' },
  { value: 'active', label: '当前相册' },
  { value: 'all', label: '全部相册' }
]

const DISK_IO_OPTIONS: Array<{ value: DiskIoMode; label: string }> = [
  { value: 'hdd', label: '机械硬盘' },
  { value: 'balanced', label: '标准' },
  { value: 'ssd', label: '固态硬盘' }
]

const BASEMAP_OPTIONS: Array<{ value: DefaultBasemapMode; label: string }> = [
  { value: 'amap', label: '高德' },
  { value: 'amap-sat', label: '卫星' },
  { value: 'osm', label: 'OSM' },
  { value: 'arcgis', label: 'ArcGIS' },
  { value: 'remember', label: '记住上次' }
]

const PROXY_MODE_OPTIONS: Array<{ value: OsmProxyMode; label: string }> = [
  { value: 'system', label: '跟随系统' },
  { value: 'custom', label: '自定义代理' }
]

const CACHE_LIMIT_OPTIONS: Array<{ value: PreviewCacheLimitMb; label: string }> = [
  { value: 200, label: '200 MB' },
  { value: 500, label: '500 MB' },
  { value: 1024, label: '1 GB' }
]

/** 设置弹窗：浏览与看图偏好、启动自动扫描、地图默认底图/OSM 代理、存储缓存与备份 */
function SettingsModal({
  settings,
  onUpdate,
  onSettingsSync,
  onDataImported,
  onClose
}: Props): React.JSX.Element {
  // draftProxy 为 null 时跟随外部 settings.osmProxyUrl，避免启动异步加载设置后输入框滞后
  const [draftProxy, setDraftProxy] = useState<string | null>(null)
  const proxyInput = draftProxy ?? settings.osmProxyUrl
  const [proxyError, setProxyError] = useState<string | null>(null)
  const [proxySaved, setProxySaved] = useState(false)
  const [savingProxy, setSavingProxy] = useState(false)
  const [storageStats, setStorageStats] = useState<StorageStats | null>(null)
  const [storageBusy, setStorageBusy] = useState<
    null | 'previews' | 'thumbs' | 'export' | 'import' | 'migrate'
  >(null)
  const [migrationProgress, setMigrationProgress] = useState<CacheMigrationProgress | null>(null)
  const [storageMsg, setStorageMsg] = useState<{ kind: 'ok' | 'error'; text: string } | null>(null)
  const modalRef = useRef<HTMLDivElement>(null)
  const migrating = storageBusy === 'migrate'

  const refreshStats = useCallback(async (): Promise<void> => {
    try {
      const stats = await window.api.storage.stats()
      setStorageStats(stats)
    } catch {
      // 忽略统计失败
    }
  }, [])

  // 打开弹窗时异步拉取缓存与数据库体积统计
  useEffect(() => {
    const id = setTimeout(() => {
      void refreshStats()
    }, 0)
    return () => clearTimeout(id)
  }, [refreshStats])

  // 订阅缓存迁移实时进度
  useEffect(() => {
    return window.api.storage.onCacheMigrationProgress((p) => {
      setMigrationProgress(p)
    })
  }, [])

  // 打开时聚焦弹窗、支持 Esc 关闭与 Tab 焦点陷阱，关闭后归还焦点
  useEffect(() => {
    const prevFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    modalRef.current?.focus()

    const onKeyDown = (e: KeyboardEvent): void => {
      if (e.key === 'Escape') {
        e.preventDefault()
        if (!migrating) onClose()
        return
      }
      if (e.key === 'Tab' && modalRef.current) {
        const focusables = Array.from(
          modalRef.current.querySelectorAll<HTMLElement>(
            'button:not(:disabled), input:not(:disabled), [tabindex]:not([tabindex="-1"])'
          )
        )
        if (focusables.length === 0) return
        const first = focusables[0]
        const last = focusables[focusables.length - 1]
        if (e.shiftKey) {
          if (document.activeElement === first || document.activeElement === modalRef.current) {
            e.preventDefault()
            last.focus()
          }
        } else if (document.activeElement === last) {
          e.preventDefault()
          first.focus()
        }
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('keydown', onKeyDown)
      prevFocus?.focus()
    }
  }, [onClose, migrating])

  const handleProxyMode = async (mode: OsmProxyMode): Promise<void> => {
    setProxyError(null)
    setProxySaved(false)
    if (mode === 'system') {
      try {
        await onUpdate({ osmProxyMode: 'system' })
      } catch {
        setProxyError('切换代理模式失败，请稍后重试')
      }
      return
    }
    // 切到自定义代理：若已有地址则直接校验并应用，否则仅切换模式等待输入
    const trimmed = proxyInput.trim()
    if (!trimmed) {
      try {
        await onUpdate({ osmProxyMode: 'custom', osmProxyUrl: '' })
      } catch {
        setProxyError('切换代理模式失败，请稍后重试')
      }
      return
    }
    setSavingProxy(true)
    try {
      const res = await onUpdate({ osmProxyMode: 'custom', osmProxyUrl: trimmed })
      if (res.error) {
        setProxyError(res.error)
      } else {
        setDraftProxy(null)
        setProxySaved(true)
      }
    } catch {
      setProxyError('应用代理失败，请稍后重试')
    } finally {
      setSavingProxy(false)
    }
  }

  const handleApplyProxy = async (): Promise<void> => {
    setProxyError(null)
    setProxySaved(false)
    const trimmed = proxyInput.trim()
    if (!trimmed) {
      setProxyError('请输入代理地址，例如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080')
      return
    }
    setSavingProxy(true)
    try {
      const res = await onUpdate({ osmProxyMode: 'custom', osmProxyUrl: trimmed })
      if (res.error) {
        setProxyError(res.error)
      } else {
        setDraftProxy(null)
        setProxySaved(true)
      }
    } catch {
      setProxyError('应用代理失败，请稍后重试')
    } finally {
      setSavingProxy(false)
    }
  }

  const handleClearPreviews = async (): Promise<void> => {
    setStorageBusy('previews')
    setStorageMsg(null)
    try {
      const next = await window.api.storage.clearPreviews()
      setStorageStats(next)
      setStorageMsg({ kind: 'ok', text: '已清空 HEIC 大图预览缓存' })
    } catch {
      setStorageMsg({ kind: 'error', text: '清空预览缓存失败' })
    } finally {
      setStorageBusy(null)
    }
  }

  const handleClearThumbs = async (): Promise<void> => {
    setStorageBusy('thumbs')
    setStorageMsg(null)
    try {
      const next = await window.api.storage.clearThumbs()
      setStorageStats(next)
      setStorageMsg({ kind: 'ok', text: '已清空缩略图缓存，浏览照片时将按需自动重建' })
    } catch {
      setStorageMsg({ kind: 'error', text: '清空缩略图缓存失败' })
    } finally {
      setStorageBusy(null)
    }
  }

  const handleExportUserData = async (): Promise<void> => {
    setStorageBusy('export')
    setStorageMsg(null)
    try {
      const res = await window.api.storage.exportUserData()
      if (res.canceled) return
      if (res.error) {
        setStorageMsg({ kind: 'error', text: res.error })
      } else {
        setStorageMsg({ kind: 'ok', text: `已导出 ${res.count ?? 0} 条评分/收藏记录` })
      }
    } catch {
      setStorageMsg({ kind: 'error', text: '导出备份失败' })
    } finally {
      setStorageBusy(null)
    }
  }

  const handleImportUserData = async (): Promise<void> => {
    setStorageBusy('import')
    setStorageMsg(null)
    try {
      const res = await window.api.storage.importUserData()
      if (res.canceled) return
      if (res.error) {
        setStorageMsg({ kind: 'error', text: res.error })
      } else {
        const matched = res.matched ?? 0
        const total = res.total ?? 0
        setStorageMsg({
          kind: 'ok',
          text:
            matched < total
              ? `已恢复 ${matched} / ${total} 条记录（其余路径尚未在当前相册索引中）`
              : `已恢复全部 ${matched} 条评分/收藏记录`
        })
        if (matched > 0) onDataImported()
        void refreshStats()
      }
    } catch {
      setStorageMsg({ kind: 'error', text: '导入备份失败' })
    } finally {
      setStorageBusy(null)
    }
  }

  const runCacheDirChange = async (
    action: () => Promise<CacheDirChangeResult>,
    isReset: boolean
  ): Promise<void> => {
    setStorageBusy('migrate')
    setMigrationProgress(null)
    setStorageMsg(null)
    let sawProgress = false
    const off = window.api.storage.onCacheMigrationProgress(() => {
      sawProgress = true
    })
    try {
      const res = await action()
      if (res.canceled) {
        if (sawProgress) {
          setStorageMsg({ kind: 'ok', text: '已取消迁移，原缓存目录保持不变' })
        }
        return
      }
      if (res.error) {
        setStorageMsg({ kind: 'error', text: res.error })
        return
      }
      if (res.settings) onSettingsSync(res.settings)
      if (res.stats) setStorageStats(res.stats)
      if (res.migrated) {
        const files = res.movedFiles ?? 0
        const bytes = formatBytes(res.movedBytes ?? 0)
        const skipText =
          res.skippedCleanup && res.skippedCleanup > 0
            ? `（${res.skippedCleanup} 个旧文件正被占用已跳过清理）`
            : ''
        setStorageMsg({
          kind: 'ok',
          text: isReset
            ? `已恢复默认缓存路径并迁移 ${files} 个文件（${bytes}）${skipText}`
            : `已迁移 ${files} 个缓存文件（${bytes}）到新目录${skipText}`
        })
      } else {
        setStorageMsg({
          kind: 'ok',
          text: isReset
            ? '已恢复默认缓存路径，浏览照片时将按需重建缓存'
            : '已切换缓存路径，浏览照片时将在新目录按需生成缓存'
        })
      }
    } catch {
      setStorageMsg({ kind: 'error', text: '更改缓存路径失败，请稍后重试' })
    } finally {
      off()
      setStorageBusy(null)
      setMigrationProgress(null)
    }
  }

  const handleChooseCacheDir = (): void => {
    void runCacheDirChange(() => window.api.storage.chooseCacheDir(), false)
  }

  const handleResetCacheDir = (): void => {
    void runCacheDirChange(() => window.api.storage.resetCacheDir(), true)
  }

  const isCustomCache =
    settings.cacheDir !== '' ||
    (storageStats != null && storageStats.cacheDir !== storageStats.defaultCacheDir)
  const cacheFellBack =
    settings.cacheDir !== '' &&
    storageStats != null &&
    storageStats.cacheDir === storageStats.defaultCacheDir

  return (
    <div className="modal-backdrop" onClick={() => !migrating && onClose()}>
      <div
        ref={modalRef}
        tabIndex={-1}
        className="settings-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="settings-title"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="settings-header">
          <h2 id="settings-title">设置</h2>
          <button
            type="button"
            className="btn-icon"
            title={migrating ? '正在迁移缓存…' : '关闭 (Esc)'}
            aria-label="关闭设置"
            disabled={migrating}
            onClick={onClose}
          >
            <Icon name="x" size={16} />
          </button>
        </div>

        <div className="settings-body">
          <section className="settings-section">
            <h3 className="settings-section-title">外观</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>界面主题</span>
                <span className="settings-desc">
                  同步切换窗口、界面与地图底图样式（卫星图保持原色）
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="界面主题">
                {THEME_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.theme === o.value}
                    className={settings.theme === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ theme: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>
          </section>

          <section className="settings-section">
            <h3 className="settings-section-title">浏览与看图</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>大图滚轮行为</span>
                <span className="settings-desc">
                  {settings.lightboxWheelMode === 'navigate'
                    ? '普通滚轮翻页，按住 Ctrl + 滚轮缩放'
                    : '普通滚轮直接缩放，使用左右方向键或按钮翻页'}
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="大图滚轮行为">
                {WHEEL_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.lightboxWheelMode === o.value}
                    className={settings.lightboxWheelMode === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ lightboxWheelMode: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>大图双击行为</span>
                <span className="settings-desc">
                  {settings.lightboxDoubleClick === 'fullscreen'
                    ? '双击图片切换窗口全屏'
                    : '双击图片在适应窗口与 1:1 原始尺寸之间切换'}
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="大图双击行为">
                {DOUBLE_CLICK_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.lightboxDoubleClick === o.value}
                    className={settings.lightboxDoubleClick === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ lightboxDoubleClick: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>幻灯片播放间隔</span>
                <span className="settings-desc">每张照片的自动停留时长</span>
              </div>
              <div className="seg" role="radiogroup" aria-label="幻灯片播放间隔">
                {INTERVAL_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.slideshowInterval === o.value}
                    className={settings.slideshowInterval === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ slideshowInterval: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>幻灯片循环播放</span>
                <span className="settings-desc">播到最后一张后回到第一张继续播放</span>
              </div>
              <button
                type="button"
                role="switch"
                aria-checked={settings.slideshowLoop}
                aria-label="幻灯片循环播放"
                className={`switch${settings.slideshowLoop ? ' on' : ''}`}
                onClick={() => void onUpdate({ slideshowLoop: !settings.slideshowLoop })}
              >
                <span className="switch-knob" />
              </button>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>大图信息栏默认状态</span>
                <span className="settings-desc">打开大图预览时右侧 EXIF 信息面板的显示方式</span>
              </div>
              <div className="seg" role="radiogroup" aria-label="大图信息栏默认状态">
                {SIDE_PANEL_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.lightboxSidePanelMode === o.value}
                    className={settings.lightboxSidePanelMode === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ lightboxSidePanelMode: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>
          </section>

          <section className="settings-section">
            <h3 className="settings-section-title">相册与扫描</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>启动时自动增量扫描</span>
                <span className="settings-desc">仅处理新增或变动的文件，未变化照片自动跳过</span>
              </div>
              <div className="seg" role="radiogroup" aria-label="启动时自动增量扫描">
                {AUTO_SCAN_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.autoScanOnStartup === o.value}
                    className={settings.autoScanOnStartup === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ autoScanOnStartup: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>照片存储介质</span>
                <span className="settings-desc">
                  {settings.diskIoMode === 'hdd'
                    ? '机械硬盘模式：限制为 2 并发顺序读取，避免磁头频繁寻道抖动'
                    : settings.diskIoMode === 'ssd'
                      ? '固态硬盘模式：最高 8 并发加速扫描与缩略图重建'
                      : '标准模式：4 并发均衡调度'}
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="照片存储介质">
                {DISK_IO_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.diskIoMode === o.value}
                    className={settings.diskIoMode === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ diskIoMode: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>
          </section>

          <section className="settings-section">
            <h3 className="settings-section-title">地图</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>默认底图</span>
                <span className="settings-desc">打开地图视图时优先使用的瓦片源</span>
              </div>
              <div className="seg" role="radiogroup" aria-label="默认底图">
                {BASEMAP_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.defaultBasemap === o.value}
                    className={settings.defaultBasemap === o.value ? 'on' : ''}
                    onClick={() => void onUpdate({ defaultBasemap: o.value })}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-row">
              <div className="settings-label">
                <span>OSM 代理</span>
                <span className="settings-desc">
                  仅对 OpenStreetMap 瓦片生效，高德 / ArcGIS 不受影响
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="OSM 代理">
                {PROXY_MODE_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.osmProxyMode === o.value}
                    className={settings.osmProxyMode === o.value ? 'on' : ''}
                    onClick={() => void handleProxyMode(o.value)}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            {settings.osmProxyMode === 'custom' && (
              <div className="settings-proxy-box">
                <div className="settings-proxy-input-row">
                  <input
                    className={`settings-input${proxyError ? ' error' : ''}`}
                    type="text"
                    placeholder="http://127.0.0.1:7890 或 socks5://127.0.0.1:1080"
                    value={proxyInput}
                    onChange={(e) => {
                      setDraftProxy(e.target.value)
                      setProxyError(null)
                      setProxySaved(false)
                    }}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter') {
                        e.preventDefault()
                        void handleApplyProxy()
                      }
                    }}
                  />
                  <button
                    type="button"
                    className="btn"
                    disabled={savingProxy}
                    onClick={() => void handleApplyProxy()}
                  >
                    {savingProxy ? '应用中…' : '应用'}
                  </button>
                </div>
                {proxyError ? (
                  <p className="settings-hint settings-hint-error">{proxyError}</p>
                ) : proxySaved ? (
                  <p className="settings-hint settings-hint-ok">
                    已保存并应用（当前代理：{settings.osmProxyUrl}）
                  </p>
                ) : (
                  <p className="settings-hint">
                    支持 http / https / socks5 / socks4；填写主机与端口后点击「应用」立即生效
                  </p>
                )}
              </div>
            )}
          </section>

          <section className="settings-section">
            <h3 className="settings-section-title">存储与数据</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>预览缓存上限</span>
                <span className="settings-desc">
                  HEIC 全分辨率解码缓存容量上限，超限时自动按最旧清理
                </span>
              </div>
              <div className="seg" role="radiogroup" aria-label="预览缓存上限">
                {CACHE_LIMIT_OPTIONS.map((o) => (
                  <button
                    key={o.value}
                    type="button"
                    role="radio"
                    aria-checked={settings.previewCacheLimitMb === o.value}
                    className={settings.previewCacheLimitMb === o.value ? 'on' : ''}
                    onClick={() => {
                      void onUpdate({ previewCacheLimitMb: o.value }).then(() => {
                        setTimeout(() => void refreshStats(), 300)
                      })
                    }}
                  >
                    {o.label}
                  </button>
                ))}
              </div>
            </div>

            <div className="settings-storage-box">
              <div className="settings-cache-dir">
                <div className="settings-cache-dir-head">
                  <div className="settings-label">
                    <span className="settings-cache-dir-title">
                      缓存路径
                      <span className="settings-tag">{isCustomCache ? '自定义' : '默认'}</span>
                    </span>
                    <span
                      className="settings-desc settings-path-text"
                      title={storageStats?.cacheDir ?? ''}
                    >
                      {storageStats ? storageStats.cacheDir : '读取中…'}
                    </span>
                  </div>
                  <div className="settings-cache-dir-btns">
                    <button
                      type="button"
                      className="btn settings-btn-sm"
                      disabled={storageBusy !== null}
                      onClick={handleChooseCacheDir}
                    >
                      更改路径
                    </button>
                    {isCustomCache && (
                      <button
                        type="button"
                        className="btn settings-btn-sm"
                        disabled={storageBusy !== null}
                        onClick={handleResetCacheDir}
                      >
                        恢复默认
                      </button>
                    )}
                    <button
                      type="button"
                      className="btn settings-btn-sm"
                      disabled={storageBusy !== null}
                      onClick={() => void window.api.storage.openCacheDir()}
                    >
                      打开目录
                    </button>
                  </div>
                </div>
                {cacheFellBack && (
                  <p className="settings-hint settings-hint-error">
                    自定义缓存目录当前不可用（{settings.cacheDir}），已临时回退到默认目录
                  </p>
                )}
                {migrating && migrationProgress && (
                  <div className="settings-migration-box">
                    <div className="settings-migration-row">
                      <span className="settings-hint">
                        {migrationProgress.phase === 'preparing'
                          ? '正在准备迁移并等待当前任务结束…'
                          : migrationProgress.phase === 'cleaning'
                            ? '正在清理旧目录缓存…'
                            : `正在迁移缓存 ${migrationProgress.done} / ${migrationProgress.total}（${formatBytes(migrationProgress.copiedBytes)} / ${formatBytes(migrationProgress.totalBytes)}）`}
                      </span>
                      {migrationProgress.phase !== 'cleaning' && (
                        <button
                          type="button"
                          className="btn settings-btn-sm"
                          onClick={() => void window.api.storage.cancelCacheMigration()}
                        >
                          取消迁移
                        </button>
                      )}
                    </div>
                    <div className="settings-migration-bar" aria-hidden="true">
                      <span
                        style={{
                          width: `${
                            migrationProgress.total > 0
                              ? Math.min(
                                  100,
                                  Math.round(
                                    (migrationProgress.done / migrationProgress.total) * 100
                                  )
                                )
                              : migrationProgress.phase === 'cleaning'
                                ? 100
                                : 15
                          }%`
                        }}
                      />
                    </div>
                  </div>
                )}
              </div>

              <div className="settings-storage-item">
                <div className="settings-label">
                  <span>缩略图缓存</span>
                  <span className="settings-desc">
                    {storageStats
                      ? `${storageStats.thumbsCount} 张 · ${formatBytes(storageStats.thumbsBytes)}`
                      : '统计中…'}
                  </span>
                </div>
                <button
                  type="button"
                  className="btn settings-btn-sm"
                  disabled={storageBusy !== null || !storageStats || storageStats.thumbsCount === 0}
                  onClick={() => void handleClearThumbs()}
                >
                  {storageBusy === 'thumbs' ? '清理中…' : '清空'}
                </button>
              </div>

              <div className="settings-storage-item">
                <div className="settings-label">
                  <span>HEIC 预览缓存</span>
                  <span className="settings-desc">
                    {storageStats
                      ? `${storageStats.previewsCount} 张 · ${formatBytes(storageStats.previewsBytes)}`
                      : '统计中…'}
                  </span>
                </div>
                <button
                  type="button"
                  className="btn settings-btn-sm"
                  disabled={
                    storageBusy !== null || !storageStats || storageStats.previewsCount === 0
                  }
                  onClick={() => void handleClearPreviews()}
                >
                  {storageBusy === 'previews' ? '清理中…' : '清空'}
                </button>
              </div>

              <div className="settings-storage-item">
                <div className="settings-label">
                  <span>索引数据库</span>
                  <span className="settings-desc">
                    {storageStats
                      ? `${formatBytes(storageStats.dbBytes)}（含评分、收藏与 EXIF 索引）`
                      : '统计中…'}
                  </span>
                </div>
                <button
                  type="button"
                  className="btn settings-btn-sm"
                  disabled={storageBusy !== null}
                  onClick={() => void window.api.storage.openDataDir()}
                >
                  打开目录
                </button>
              </div>

              <div className="settings-storage-actions">
                <button
                  type="button"
                  className="btn settings-btn-sm"
                  disabled={storageBusy !== null}
                  onClick={() => void handleExportUserData()}
                >
                  {storageBusy === 'export' ? '导出中…' : '导出评分与收藏'}
                </button>
                <button
                  type="button"
                  className="btn settings-btn-sm"
                  disabled={storageBusy !== null}
                  onClick={() => void handleImportUserData()}
                >
                  {storageBusy === 'import' ? '导入中…' : '导入备份'}
                </button>
              </div>

              {storageMsg && (
                <p
                  className={`settings-hint ${
                    storageMsg.kind === 'error' ? 'settings-hint-error' : 'settings-hint-ok'
                  }`}
                >
                  {storageMsg.text}
                </p>
              )}
            </div>
          </section>
        </div>
      </div>
    </div>
  )
}

export default SettingsModal
