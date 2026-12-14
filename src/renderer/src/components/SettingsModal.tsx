import { useEffect, useRef, useState } from 'react'
import type {
  AppSettings,
  BasemapId,
  LightboxSidePanelMode,
  LightboxWheelMode,
  OsmProxyMode,
  SettingsUpdateResult,
  SlideshowInterval
} from '../../../shared/types'
import Icon from './Icons'

interface Props {
  settings: AppSettings
  onUpdate: (patch: Partial<AppSettings>) => Promise<SettingsUpdateResult>
  onClose: () => void
}

const WHEEL_OPTIONS: Array<{ value: LightboxWheelMode; label: string }> = [
  { value: 'navigate', label: '翻页' },
  { value: 'zoom', label: '缩放' }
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

const BASEMAP_OPTIONS: Array<{ value: BasemapId; label: string }> = [
  { value: 'amap', label: '高德' },
  { value: 'amap-sat', label: '卫星' },
  { value: 'osm', label: 'OSM' },
  { value: 'arcgis', label: 'ArcGIS' }
]

const PROXY_MODE_OPTIONS: Array<{ value: OsmProxyMode; label: string }> = [
  { value: 'system', label: '跟随系统' },
  { value: 'custom', label: '自定义代理' }
]

/** 设置弹窗：浏览与看图偏好、地图默认底图与 OSM 独立代理 */
function SettingsModal({ settings, onUpdate, onClose }: Props): React.JSX.Element {
  // draftProxy 为 null 时跟随外部 settings.osmProxyUrl，避免启动异步加载设置后输入框滞后
  const [draftProxy, setDraftProxy] = useState<string | null>(null)
  const proxyInput = draftProxy ?? settings.osmProxyUrl
  const [proxyError, setProxyError] = useState<string | null>(null)
  const [proxySaved, setProxySaved] = useState(false)
  const [savingProxy, setSavingProxy] = useState(false)
  const modalRef = useRef<HTMLDivElement>(null)

  // 打开时聚焦弹窗、支持 Esc 关闭与 Tab 焦点陷阱，关闭后归还焦点
  useEffect(() => {
    const prevFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    modalRef.current?.focus()

    const onKeyDown = (e: KeyboardEvent): void => {
      if (e.key === 'Escape') {
        e.preventDefault()
        onClose()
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
  }, [onClose])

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

  return (
    <div className="modal-backdrop" onClick={onClose}>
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
            title="关闭 (Esc)"
            aria-label="关闭设置"
            onClick={onClose}
          >
            <Icon name="x" size={16} />
          </button>
        </div>

        <div className="settings-body">
          <section className="settings-section">
            <h3 className="settings-section-title">浏览与看图</h3>

            <div className="settings-row">
              <div className="settings-label">
                <span>大图滚轮行为</span>
                <span className="settings-desc">
                  {settings.lightboxWheelMode === 'navigate'
                    ? '普通滚轮翻页，按住 Ctrl + 滚轮缩放'
                    : '普通滚轮直接缩放，使用方向键或按钮翻页'}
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
        </div>
      </div>
    </div>
  )
}

export default SettingsModal
