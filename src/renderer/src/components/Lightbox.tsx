import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { LightboxWheelMode, Photo, SlideshowInterval } from '../../../shared/types'
import LightboxSidePanel from './LightboxSidePanel'
import Icon from './Icons'

interface Props {
  photos: Photo[]
  index: number
  /** 当前数据源的照片总数（网格分页场景下大于已加载 photos.length 时仍可继续加载） */
  total: number
  /** 翻到已加载末尾时触发加载更多（地图等全量数据场景不传） */
  onLoadMore?: () => void
  /** 滚轮行为：翻页（Ctrl+滚轮缩放）/ 直接缩放 */
  wheelMode: LightboxWheelMode
  /** 幻灯片每张停留时长（ms） */
  slideshowInterval: SlideshowInterval
  /** 幻灯片播到最后一张是否循环 */
  slideshowLoop: boolean
  /** 初始右侧信息栏是否展开 */
  initialSideOpen: boolean
  onSideOpenChange: (open: boolean) => void
  onClose: () => void
  onNavigate: (index: number) => void
  onSetRating: (photo: Photo, rating: number) => void
  onSetFavorite: (photo: Photo, favorite: boolean) => void
}

/** 缩放模式 */
type FitMode = 'fit' | 'actual'

function Lightbox({
  photos,
  index,
  total,
  onLoadMore,
  wheelMode,
  slideshowInterval,
  slideshowLoop,
  initialSideOpen,
  onSideOpenChange,
  onClose,
  onNavigate,
  onSetRating,
  onSetFavorite
}: Props): React.JSX.Element {
  const photo = photos[index]
  const [sideOpen, setSideOpen] = useState(initialSideOpen)
  // 大图缩放：1 = 默认浏览比例（最小值），Ctrl+滚轮 上=放大 / 下=缩小
  const [zoom, setZoom] = useState(1)
  // 缩放中心（以鼠标指针为基准），用百分比表示在舞台内的位置
  const [zoomOrigin, setZoomOrigin] = useState<{ x: number; y: number }>({ x: 50, y: 50 })
  const stageRef = useRef<HTMLDivElement>(null)
  const MIN_ZOOM = 1
  const MAX_ZOOM = 8
  const ZOOM_STEP = 1.1
  // 拖动平移偏移量（相对默认位置，像素）
  const [offset, setOffset] = useState({ x: 0, y: 0 })
  const [dragging, setDragging] = useState(false)
  const dragStartRef = useRef<{ px: number; py: number; ox: number; oy: number } | null>(null)

  // 适应模式：fit = 适应窗口，actual = 原始尺寸（1:1 像素）
  const [fitMode, setFitMode] = useState<FitMode>('fit')
  // 幻灯片播放
  const [slideshow, setSlideshow] = useState(false)
  const slideshowTimerRef = useRef<ReturnType<typeof setInterval> | null>(null)
  // 全屏状态
  const [isFullscreen, setIsFullscreen] = useState(false)
  // Toast 提示
  const [toast, setToast] = useState<string | null>(null)
  const toastTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // 滚轮翻页节流（防止滚轮事件过密）
  const wheelLockRef = useRef(false)
  // 图片元素引用（用于计算 1:1 模式下图片是否溢出舞台）
  const imgRef = useRef<HTMLImageElement>(null)
  // 图片加载完成标记（触发重新计算溢出状态）
  const [imgReady, setImgReady] = useState(0)
  // 1:1 模式下图片是否溢出舞台（溢出时可拖动平移）
  const [overflow, setOverflow] = useState(false)

  /** 显示 Toast 提示（2 秒后自动消失） */
  const showToast = useCallback((msg: string): void => {
    setToast(msg)
    if (toastTimerRef.current) clearTimeout(toastTimerRef.current)
    toastTimerRef.current = setTimeout(() => setToast(null), 2000)
  }, [])

  // 图片加载完成后触发重新计算溢出
  const onImgLoad = useCallback((): void => {
    setImgReady((n) => n + 1)
  }, [])

  // 切图重置缩放与平移
  const resetView = useCallback(() => {
    setZoom(1)
    setZoomOrigin({ x: 50, y: 50 })
    setOffset({ x: 0, y: 0 })
    setDragging(false)
  }, [])

  const prev = useCallback(() => {
    if (index > 0) {
      resetView()
      onNavigate(index - 1)
    }
  }, [index, onNavigate, resetView])

  const next = useCallback(() => {
    if (index < photos.length - 1) {
      resetView()
      onNavigate(index + 1)
    } else if (onLoadMore) {
      onLoadMore() // 已到已加载末尾：请求下一页，加载后继续可翻
    }
  }, [index, photos.length, onNavigate, onLoadMore, resetView])

  // 跳转到第一张 / 最后一张
  const goFirst = useCallback(() => {
    if (index > 0) {
      resetView()
      onNavigate(0)
    }
  }, [index, onNavigate, resetView])

  const goLast = useCallback(() => {
    const last = photos.length - 1
    if (index < last) {
      resetView()
      onNavigate(last)
    }
  }, [index, photos.length, onNavigate, resetView])

  // 末尾且没有更多可加载 → 禁用下一张
  const noMoreNext = index >= photos.length - 1 && (!onLoadMore || photos.length >= total)

  // 切换右侧 EXIF 信息栏并通知外层持久化
  const toggleSide = useCallback((): void => {
    const nextOpen = !sideOpen
    setSideOpen(nextOpen)
    onSideOpenChange(nextOpen)
  }, [sideOpen, onSideOpenChange])

  // ===== 幻灯片播放 =====
  const stopSlideshow = useCallback(() => {
    setSlideshow(false)
  }, [])

  // 启动/停止幻灯片定时器
  useEffect(() => {
    if (slideshow) {
      slideshowTimerRef.current = setInterval(() => {
        // 到最后一张时：开启循环则回到第一张，否则停止播放
        if (index >= photos.length - 1 && (!onLoadMore || photos.length >= total)) {
          if (slideshowLoop && photos.length > 1) {
            goFirst()
          } else {
            stopSlideshow()
          }
        } else {
          next()
        }
      }, slideshowInterval)
      return () => {
        if (slideshowTimerRef.current) clearInterval(slideshowTimerRef.current)
      }
    }
    return undefined
  }, [
    slideshow,
    slideshowInterval,
    slideshowLoop,
    index,
    photos.length,
    total,
    onLoadMore,
    next,
    goFirst,
    stopSlideshow
  ])

  // ===== 切换全屏 =====
  const toggleFullscreen = useCallback(async (): Promise<void> => {
    const newState = await window.api.toggleFullscreen()
    setIsFullscreen(newState)
  }, [])

  // ===== 切换适应模式 =====
  const cycleFitMode = useCallback((): void => {
    setFitMode((cur) => {
      const nextMode: FitMode = cur === 'fit' ? 'actual' : 'fit'
      showToast(nextMode === 'fit' ? '适应窗口' : '原始尺寸 100%')
      if (nextMode === 'fit') {
        resetView()
      }
      return nextMode
    })
  }, [resetView, showToast])

  // ===== 复制图片到剪贴板 =====
  const copyImage = useCallback(async (): Promise<void> => {
    if (!photo) return
    try {
      const res = await window.api.copyImage(photo.path)
      showToast(res.ok ? '已复制图片到剪贴板' : '复制图片失败')
    } catch {
      showToast('复制图片失败')
    }
  }, [photo, showToast])

  // ===== 关闭/退出全屏 =====
  // 全屏模式下：先退出全屏，回到大图预览界面（不关闭）
  // 非全屏模式：直接关闭大图预览
  const handleClose = useCallback(async (): Promise<void> => {
    if (isFullscreen) {
      try {
        const newState = await window.api.toggleFullscreen()
        setIsFullscreen(newState)
      } catch {
        // 全屏退出失败：仍关闭大图预览
        onClose()
      }
      return // 退出全屏但不关闭大图
    }
    onClose()
  }, [isFullscreen, onClose])

  // ===== 键盘事件 =====
  useEffect(() => {
    const onKey = (e: KeyboardEvent): void => {
      // 幻灯片播放中：任意键停止
      if (slideshow) {
        stopSlideshow()
        return
      }

      switch (e.key) {
        case 'Escape':
          void handleClose()
          break
        case 'ArrowLeft':
          prev()
          break
        case 'ArrowRight':
        case ' ':
        case 'PageDown':
          e.preventDefault()
          next()
          break
        case 'PageUp':
          e.preventDefault()
          prev()
          break
        case 'Home':
          goFirst()
          break
        case 'End':
          goLast()
          break
        case '1':
          // 适应窗口
          if (fitMode !== 'fit') {
            setFitMode('fit')
            resetView()
            showToast('适应窗口')
          }
          break
        case '2':
          // 原始尺寸
          if (fitMode !== 'actual') {
            setFitMode('actual')
            showToast('原始尺寸 100%')
          }
          break
        case '0':
          // 切换适应/原始
          cycleFitMode()
          break
        case 'Tab':
          // 切换 EXIF 信息面板
          e.preventDefault()
          toggleSide()
          break
        default:
          // Ctrl+C 复制图片
          if ((e.ctrlKey || e.metaKey) && e.key === 'c' && !window.getSelection()?.toString()) {
            // 只在没有选中文本时复制图片
            e.preventDefault()
            void copyImage()
          }
          break
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [
    handleClose,
    prev,
    next,
    goFirst,
    goLast,
    slideshow,
    stopSlideshow,
    fitMode,
    resetView,
    showToast,
    cycleFitMode,
    copyImage,
    toggleSide
  ])

  // ===== 滚轮缩放 / 翻页（尊重设置中的 wheelMode） =====
  useEffect(() => {
    const onWheel = (e: WheelEvent): void => {
      // 滚轮缩放模式，或翻页模式下按住 Ctrl：以鼠标为中心缩放
      if (wheelMode === 'zoom' || e.ctrlKey) {
        e.preventDefault()
        const stage = stageRef.current
        if (stage) {
          const rect = stage.getBoundingClientRect()
          const x = rect.width ? ((e.clientX - rect.left) / rect.width) * 100 : 50
          const y = rect.height ? ((e.clientY - rect.top) / rect.height) * 100 : 50
          setZoomOrigin({ x, y })
        }
        setZoom((z) => {
          const nz = e.deltaY < 0 ? z * ZOOM_STEP : z / ZOOM_STEP
          return Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, nz))
        })
        return
      }

      // 翻页模式下普通滚轮：翻页（带节流，避免滚轮事件过密）
      if (wheelLockRef.current) return
      e.preventDefault()
      wheelLockRef.current = true
      setTimeout(() => {
        wheelLockRef.current = false
      }, 350)
      if (e.deltaY > 0) {
        next()
      } else {
        prev()
      }
    }
    window.addEventListener('wheel', onWheel, { passive: false })
    return () => window.removeEventListener('wheel', onWheel)
  }, [next, prev, wheelMode])

  // 1:1 模式下检测图片是否溢出舞台（溢出时可拖动平移）
  useLayoutEffect(() => {
    const check = (): void => {
      if (fitMode !== 'actual') {
        setOverflow(false)
        return
      }
      const stage = stageRef.current
      const img = imgRef.current
      if (!stage || !img) {
        setOverflow(false)
        return
      }
      setOverflow(img.offsetWidth > stage.clientWidth || img.offsetHeight > stage.clientHeight)
    }
    const raf = requestAnimationFrame(check)
    return () => cancelAnimationFrame(raf)
  }, [fitMode, index, imgReady])

  // 拖拽平移：zoom>1 或 1:1 模式下图片溢出舞台时启用
  /** 约束平移量，使图片边缘不越过舞台/右栏边界（内侧） */
  const clampOffset = useCallback(
    (tx: number, ty: number): { x: number; y: number } => {
      const stage = stageRef.current
      if (!stage) return { x: tx, y: ty }
      const { width: sw, height: sh } = stage.getBoundingClientRect()

      if (fitMode === 'actual') {
        // 1:1 模式：图片按原始像素渲染，溢出部分可拖动
        const img = imgRef.current
        const iw = (img?.offsetWidth ?? 0) * zoom
        const ih = (img?.offsetHeight ?? 0) * zoom
        const overflowX = Math.max(0, (iw - sw) / 2)
        const overflowY = Math.max(0, (ih - sh) / 2)
        if (overflowX === 0 && overflowY === 0) return { x: 0, y: 0 }
        return {
          x: Math.max(-overflowX, Math.min(overflowX, tx)),
          y: Math.max(-overflowY, Math.min(overflowY, ty))
        }
      }

      // 适应窗口模式：仅在 zoom>1 时允许平移
      if (zoom <= 1 || sw === 0 || sh === 0) return { x: 0, y: 0 }
      const originX = zoomOrigin.x / 100
      const originY = zoomOrigin.y / 100
      const left = (zoom - 1) * originX * sw
      const right = (zoom - 1) * (1 - originX) * sw
      const top = (zoom - 1) * originY * sh
      const bottom = (zoom - 1) * (1 - originY) * sh
      return {
        x: Math.max(-left, Math.min(right, tx)),
        y: Math.max(-top, Math.min(bottom, ty))
      }
    },
    [zoom, zoomOrigin, fitMode]
  )

  // 缩放或缩放中心变化时，把当前平移约束回合法范围（放大保持、退到1倍归零）
  // 用 rAF 延迟 setState，避免在 effect 中同步调用引起级联渲染
  useEffect(() => {
    const raf = requestAnimationFrame(() => {
      setOffset((cur) => clampOffset(cur.x, cur.y))
    })
    return () => cancelAnimationFrame(raf)
  }, [zoom, zoomOrigin, clampOffset])

  if (!photo) return <></>

  const isPanning = zoom > 1 || overflow
  const onMouseDown = (e: React.MouseEvent): void => {
    if (!isPanning || e.button !== 0) return
    e.preventDefault()
    dragStartRef.current = { px: e.clientX, py: e.clientY, ox: offset.x, oy: offset.y }
    setDragging(true)
  }
  const onMouseMove = (e: React.MouseEvent): void => {
    const d = dragStartRef.current
    if (!d) return
    const v = clampOffset(d.ox + (e.clientX - d.px), d.oy + (e.clientY - d.py))
    setOffset(v)
  }
  const onMouseUp = (): void => {
    dragStartRef.current = null
    setDragging(false)
  }

  // 双击全屏切换
  const onDoubleClick = (e: React.MouseEvent): void => {
    e.stopPropagation()
    void toggleFullscreen()
  }

  // 适应模式下的图片样式
  const imgStyle: React.CSSProperties =
    fitMode === 'actual'
      ? {
          maxWidth: 'none',
          maxHeight: 'none',
          width: photo.width != null ? `${photo.width}px` : 'auto',
          height: photo.height != null ? `${photo.height}px` : 'auto',
          transform: `translate(${offset.x}px, ${offset.y}px) scale(${zoom})`,
          transformOrigin: `${zoomOrigin.x}% ${zoomOrigin.y}%`
        }
      : {
          transform: `translate(${offset.x}px, ${offset.y}px) scale(${zoom})`,
          transformOrigin: `${zoomOrigin.x}% ${zoomOrigin.y}%`
        }

  return (
    <div className={`lightbox${isFullscreen ? ' fullscreen' : ''}`} onClick={handleClose}>
      <div
        className={`lightbox-stage${isPanning ? ' pannable' : ''}${dragging ? ' dragging' : ''}`}
        ref={stageRef}
        onMouseDown={onMouseDown}
        onMouseMove={onMouseMove}
        onMouseUp={onMouseUp}
        onMouseLeave={onMouseUp}
        onDoubleClick={onDoubleClick}
      >
        <img
          ref={imgRef}
          className={`lightbox-img${fitMode === 'actual' ? ' actual-size' : ''}`}
          src={window.api.photoUrl(photo.path)}
          alt={photo.filename}
          style={imgStyle}
          onClick={(e) => e.stopPropagation()}
          onLoad={onImgLoad}
          draggable={false}
          onContextMenu={(e) => {
            e.preventDefault()
            e.stopPropagation()
            void window.api.photos.showContextMenu(photo.path, e.clientX, e.clientY)
          }}
        />
        <button
          className="lb-round lb-close"
          title="关闭预览 (Esc)"
          onClick={(e) => {
            e.stopPropagation()
            handleClose()
          }}
        >
          <Icon name="x" size={18} />
        </button>
        <button
          className="lb-round lb-nav lb-prev"
          title="上一张 (←)"
          disabled={index <= 0}
          onClick={(e) => {
            e.stopPropagation()
            prev()
          }}
        >
          <Icon name="chevronLeft" size={20} />
        </button>
        <button
          className="lb-round lb-nav lb-next"
          title={noMoreNext ? '已是最后一张' : '下一张 (→)'}
          disabled={noMoreNext}
          onClick={(e) => {
            e.stopPropagation()
            next()
          }}
        >
          <Icon name="chevronRight" size={20} />
        </button>

        {/* 底部工具栏 */}
        <div className="lb-toolbar" onClick={(e) => e.stopPropagation()}>
          <button
            className="lb-tool-btn"
            title="上一张 (←)"
            disabled={index <= 0}
            onClick={() => prev()}
          >
            <Icon name="chevronLeft" size={17} />
          </button>
          <button
            className="lb-tool-btn"
            title={noMoreNext ? '已是最后一张' : '下一张 (→)'}
            disabled={noMoreNext}
            onClick={() => next()}
          >
            <Icon name="chevronRight" size={17} />
          </button>
          <span className="lb-tool-sep" />
          <button
            className="lb-tool-btn"
            title={slideshow ? '停止幻灯片' : '开始幻灯片播放'}
            onClick={() => setSlideshow((s) => !s)}
          >
            <Icon name={slideshow ? 'pause' : 'play'} size={16} filled />
          </button>
          <span className="lb-tool-sep" />
          <button
            className={`lb-tool-btn${fitMode === 'fit' ? ' on' : ''}`}
            title="适应窗口 (1)"
            onClick={() => {
              if (fitMode !== 'fit') {
                setFitMode('fit')
                resetView()
                showToast('适应窗口')
              }
            }}
          >
            <Icon name="fit" size={16} />
          </button>
          <button
            className={`lb-tool-btn${fitMode === 'actual' ? ' on' : ''}`}
            title="原始尺寸 (2)"
            onClick={() => {
              if (fitMode !== 'actual') {
                setFitMode('actual')
                showToast('原始尺寸 100%')
              }
            }}
          >
            1:1
          </button>
          <span className="lb-tool-sep" />
          <button
            className="lb-tool-btn"
            title={isFullscreen ? '退出全屏' : '全屏 (双击)'}
            onClick={() => void toggleFullscreen()}
          >
            <Icon name={isFullscreen ? 'fullscreenExit' : 'fullscreen'} size={16} />
          </button>
        </div>

        {/* 幻灯片进度条 */}
        {slideshow && (
          <div className="slideshow-progress">
            <div
              key={`${photo.id}-${slideshowInterval}`}
              className="slideshow-progress-bar"
              style={{ animationDuration: `${slideshowInterval}ms` }}
            />
          </div>
        )}

        {/* Toast 提示 */}
        {toast && <div className="lb-toast">{toast}</div>}
      </div>

      <LightboxSidePanel
        photo={photo}
        index={index}
        total={photos.length}
        zoom={zoom}
        fitMode={fitMode}
        sideOpen={sideOpen}
        onToggleSide={toggleSide}
        onSetRating={onSetRating}
        onSetFavorite={onSetFavorite}
      />
    </div>
  )
}

export default Lightbox
