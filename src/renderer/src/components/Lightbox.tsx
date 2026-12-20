import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type {
  LightboxDoubleClickMode,
  LightboxWheelMode,
  Photo,
  SlideshowInterval
} from '../../../shared/types'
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
  /** 双击行为：切换全屏 / 切换 1:1 原始尺寸 */
  doubleClickMode: LightboxDoubleClickMode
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
  doubleClickMode,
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
  // 大图缩放：1 = 默认浏览比例（最小值），以图片中心为原点并通过 offset 补偿鼠标缩放点，避免跳动
  const [zoom, setZoom] = useState(1)
  const zoomRef = useRef(1)
  const stageRef = useRef<HTMLDivElement>(null)
  const MIN_ZOOM = 1
  const MAX_ZOOM = 8
  const ZOOM_STEP = 1.1
  // 拖动平移偏移量（相对默认位置，像素）
  const [offset, setOffset] = useState({ x: 0, y: 0 })
  const offsetRef = useRef({ x: 0, y: 0 })
  const [dragging, setDragging] = useState(false)
  const dragStartRef = useRef<{ px: number; py: number; ox: number; oy: number } | null>(null)
  const didDragRef = useRef(false)
  // 空白背景单击关闭延迟器：用于区分单击关闭与双击全屏/1:1，避免第一下就关闭并点穿到下方网格
  const backdropClickTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  // 适应模式：fit = 适应窗口，actual = 原始尺寸（1:1 像素）
  const [fitMode, setFitMode] = useState<FitMode>('fit')
  // 幻灯片播放
  const [slideshow, setSlideshow] = useState(false)
  const slideshowTimerRef = useRef<ReturnType<typeof setInterval> | null>(null)
  // 翻到已加载分页末尾并触发加载更多后，新页到达自动前进到下一张
  const pendingNextRef = useRef(false)
  // 全屏状态（与主进程原生全屏状态双向同步，支持 F11 / 系统全屏按钮）
  const [isFullscreen, setIsFullscreen] = useState(false)
  // Toast 提示
  const [toast, setToast] = useState<string | null>(null)
  const toastTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // 滚轮翻页节流（防止滚轮事件过密）
  const wheelLockRef = useRef(false)
  const wheelTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // 图片元素引用（用于计算图片缩放/1:1 模式下是否溢出舞台）
  const imgRef = useRef<HTMLImageElement>(null)
  // 图片加载完成标记（触发重新计算溢出状态）
  const [imgReady, setImgReady] = useState(0)
  // 1:1 模式下图片是否溢出舞台（溢出时可拖动平移）
  const [overflow, setOverflow] = useState(false)

  // 同步并订阅窗口原生全屏状态
  useEffect(() => {
    let mounted = true
    void window.api.getFullscreen().then((fs) => {
      if (mounted) setIsFullscreen(fs)
    })
    const off = window.api.onFullscreenChange((fs) => {
      setIsFullscreen(fs)
    })
    return () => {
      mounted = false
      off()
    }
  }, [])

  const cancelBackdropClick = useCallback((): void => {
    if (backdropClickTimerRef.current) {
      clearTimeout(backdropClickTimerRef.current)
      backdropClickTimerRef.current = null
    }
  }, [])

  // 卸载时清理挂起的定时器
  useEffect(() => {
    return () => {
      if (toastTimerRef.current) clearTimeout(toastTimerRef.current)
      if (wheelTimerRef.current) clearTimeout(wheelTimerRef.current)
      if (backdropClickTimerRef.current) clearTimeout(backdropClickTimerRef.current)
    }
  }, [])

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
    zoomRef.current = 1
    offsetRef.current = { x: 0, y: 0 }
    setZoom(1)
    setOffset({ x: 0, y: 0 })
    setDragging(false)
  }, [])

  const prev = useCallback(() => {
    pendingNextRef.current = false
    if (index > 0) {
      resetView()
      onNavigate(index - 1)
    }
  }, [index, onNavigate, resetView])

  const next = useCallback(() => {
    if (index < photos.length - 1) {
      pendingNextRef.current = false
      resetView()
      onNavigate(index + 1)
    } else if (onLoadMore && photos.length < total) {
      pendingNextRef.current = true
      onLoadMore() // 已到已加载末尾：请求下一页，新页返回后自动前进
    }
  }, [index, photos.length, total, onNavigate, onLoadMore, resetView])

  // 分页加载完成后自动前进到新页第一张
  useEffect(() => {
    if (!pendingNextRef.current || index >= photos.length - 1) return
    pendingNextRef.current = false
    const raf = requestAnimationFrame(() => {
      resetView()
      onNavigate(index + 1)
    })
    return () => cancelAnimationFrame(raf)
  }, [photos.length, index, onNavigate, resetView])

  // 跳转到第一张 / 最后一张
  const goFirst = useCallback(() => {
    pendingNextRef.current = false
    if (index > 0) {
      resetView()
      onNavigate(0)
    }
  }, [index, onNavigate, resetView])

  const goLast = useCallback(() => {
    pendingNextRef.current = false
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
    pendingNextRef.current = false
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
          // Ctrl+C 复制图片（不区分大小写，兼容大写锁定）
          if (
            (e.ctrlKey || e.metaKey) &&
            e.key.toLowerCase() === 'c' &&
            !window.getSelection()?.toString()
          ) {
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

  // 拖拽平移：zoom>1 或 1:1 模式下图片溢出舞台时启用
  /** 统一计算平移约束（基于固定中心原点 50% 50% 及舞台内边距），fit/1:1 模式一致且无跳变 */
  const clampOffset = useCallback(
    (tx: number, ty: number, targetZoom: number = zoom): { x: number; y: number } => {
      const stage = stageRef.current
      const img = imgRef.current
      if (!stage || !img) return { x: tx, y: ty }
      const rect = stage.getBoundingClientRect()
      const sw = rect.width
      const sh = rect.height
      if (sw === 0 || sh === 0) return { x: 0, y: 0 }

      const iw = img.offsetWidth * targetZoom
      const ih = img.offsetHeight * targetZoom
      const cs = getComputedStyle(stage)
      const padL = parseFloat(cs.paddingLeft) || 0
      const padR = parseFloat(cs.paddingRight) || 0
      const padT = parseFloat(cs.paddingTop) || 0
      const padB = parseFloat(cs.paddingBottom) || 0
      const leftSpace = padL + (sw - padL - padR) / 2
      const rightSpace = sw - leftSpace
      const topSpace = padT + (sh - padT - padB) / 2
      const bottomSpace = sh - topSpace

      const clampedX =
        iw <= sw ? 0 : Math.max(rightSpace - iw / 2, Math.min(iw / 2 - leftSpace, tx))
      const clampedY =
        ih <= sh ? 0 : Math.max(bottomSpace - ih / 2, Math.min(ih / 2 - topSpace, ty))
      return { x: clampedX, y: clampedY }
    },
    [zoom]
  )

  // ===== 滚轮缩放 / 翻页（仅绑定在舞台元素，避免拦截右侧 EXIF 信息栏滚动） =====
  useEffect(() => {
    const stage = stageRef.current
    if (!stage) return
    const onWheel = (e: WheelEvent): void => {
      if (e.deltaY === 0) return
      // 滚轮缩放模式，或翻页模式下按住 Ctrl：以鼠标指针为中心无跳变缩放
      if (wheelMode === 'zoom' || e.ctrlKey) {
        e.preventDefault()
        const prevZoom = zoomRef.current
        const nextZoom = Math.min(
          MAX_ZOOM,
          Math.max(MIN_ZOOM, e.deltaY < 0 ? prevZoom * ZOOM_STEP : prevZoom / ZOOM_STEP)
        )
        if (nextZoom === prevZoom) return

        const rect = stage.getBoundingClientRect()
        const cs = getComputedStyle(stage)
        const padL = parseFloat(cs.paddingLeft) || 0
        const padR = parseFloat(cs.paddingRight) || 0
        const padT = parseFloat(cs.paddingTop) || 0
        const padB = parseFloat(cs.paddingBottom) || 0
        const centerX = rect.left + padL + (rect.width - padL - padR) / 2
        const centerY = rect.top + padT + (rect.height - padT - padB) / 2
        const cx = e.clientX - centerX
        const cy = e.clientY - centerY

        const ratio = nextZoom / prevZoom
        const cur = offsetRef.current
        const nextOffset = clampOffset(
          cx - (cx - cur.x) * ratio,
          cy - (cy - cur.y) * ratio,
          nextZoom
        )
        zoomRef.current = nextZoom
        offsetRef.current = nextOffset
        setZoom(nextZoom)
        setOffset(nextOffset)
        return
      }

      // 翻页模式下普通滚轮：翻页（带节流，避免滚轮事件过密）
      if (wheelLockRef.current) return
      e.preventDefault()
      wheelLockRef.current = true
      if (wheelTimerRef.current) clearTimeout(wheelTimerRef.current)
      wheelTimerRef.current = setTimeout(() => {
        wheelLockRef.current = false
        wheelTimerRef.current = null
      }, 350)
      if (e.deltaY > 0) {
        next()
      } else {
        prev()
      }
    }
    stage.addEventListener('wheel', onWheel, { passive: false })
    return () => stage.removeEventListener('wheel', onWheel)
  }, [next, prev, wheelMode, clampOffset])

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

  // 适应模式/图片就绪变化时把当前平移约束回合法范围（退到 1 倍自动归零）
  // 用 rAF 延迟 setState，避免在 effect 中同步调用引起级联渲染
  useEffect(() => {
    const raf = requestAnimationFrame(() => {
      setOffset((cur) => {
        const nextOffset = clampOffset(cur.x, cur.y)
        offsetRef.current = nextOffset
        return nextOffset
      })
    })
    return () => cancelAnimationFrame(raf)
  }, [zoom, fitMode, imgReady, clampOffset])

  if (!photo) return <></>

  const isPanning = zoom > 1 || overflow
  const onPointerDown = (e: React.PointerEvent<HTMLDivElement>): void => {
    if (!isPanning || e.button !== 0) return
    if ((e.target as HTMLElement).closest('button')) return
    e.preventDefault()
    e.currentTarget.setPointerCapture(e.pointerId)
    didDragRef.current = false
    dragStartRef.current = {
      px: e.clientX,
      py: e.clientY,
      ox: offsetRef.current.x,
      oy: offsetRef.current.y
    }
    setDragging(true)
  }
  const onPointerMove = (e: React.PointerEvent<HTMLDivElement>): void => {
    const d = dragStartRef.current
    if (!d) return
    const dx = e.clientX - d.px
    const dy = e.clientY - d.py
    if (Math.abs(dx) > 3 || Math.abs(dy) > 3) didDragRef.current = true
    const v = clampOffset(d.ox + dx, d.oy + dy)
    offsetRef.current = v
    setOffset(v)
  }
  const onPointerEnd = (e: React.PointerEvent<HTMLDivElement>): void => {
    if (!dragStartRef.current) return
    if (e.currentTarget.hasPointerCapture(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId)
    }
    dragStartRef.current = null
    setDragging(false)
  }
  const onBackdropClick = (e: React.MouseEvent): void => {
    // 拖拽释放后的收尾 click 不关闭
    if (didDragRef.current) {
      didDragRef.current = false
      return
    }
    // 全屏模式下空白背景单击不触发关闭/退出，保证双击任意舞台区域都能稳定退回常规大图模式
    if (isFullscreen) {
      cancelBackdropClick()
      return
    }
    // 双击或连点时取消挂起的单击关闭，避免先关大图再点穿到下方的照片网格
    if (e.detail >= 2) {
      cancelBackdropClick()
      return
    }
    cancelBackdropClick()
    backdropClickTimerRef.current = setTimeout(() => {
      backdropClickTimerRef.current = null
      void handleClose()
    }, 260)
  }

  // 双击行为：尊重设置（切换全屏 / 切换 1:1 原始尺寸）；忽略翻页/工具栏按钮上的连点冒泡
  const onDoubleClick = (e: React.MouseEvent): void => {
    if ((e.target as HTMLElement).closest('button, .lb-toolbar')) return
    cancelBackdropClick()
    e.stopPropagation()
    if (doubleClickMode === 'actual') {
      cycleFitMode()
    } else {
      void toggleFullscreen()
    }
  }

  // 适应模式下的图片样式：1:1 模式使用自然像素尺寸（width/height: auto），避免 EXIF 竖拍图被数据库旧宽高拉扁
  const imgStyle: React.CSSProperties =
    fitMode === 'actual'
      ? {
          maxWidth: 'none',
          maxHeight: 'none',
          width: 'auto',
          height: 'auto',
          transform: `translate(${offset.x}px, ${offset.y}px) scale(${zoom})`,
          transformOrigin: '50% 50%'
        }
      : {
          transform: `translate(${offset.x}px, ${offset.y}px) scale(${zoom})`,
          transformOrigin: '50% 50%'
        }

  return (
    <div className={`lightbox${isFullscreen ? ' fullscreen' : ''}`} onClick={onBackdropClick}>
      <div
        className={`lightbox-stage${isPanning ? ' pannable' : ''}${dragging ? ' dragging' : ''}`}
        ref={stageRef}
        onPointerDown={onPointerDown}
        onPointerMove={onPointerMove}
        onPointerUp={onPointerEnd}
        onPointerCancel={onPointerEnd}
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
            title={doubleClickMode === 'actual' ? '原始尺寸 (2 / 双击)' : '原始尺寸 (2)'}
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
            title={
              isFullscreen ? '退出全屏' : doubleClickMode === 'fullscreen' ? '全屏 (双击)' : '全屏'
            }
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
        total={total}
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
