import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type {
  BasemapId,
  LightboxDoubleClickMode,
  LightboxWheelMode,
  Photo,
  SlideshowInterval
} from '../../../shared/types'
import LightboxSidePanel from './LightboxSidePanel'
import Icon from './Icons'

interface Props {
  /** 按全局索引读取照片（支持稀疏随机页与密集地图列表） */
  getPhoto: (index: number) => Photo | undefined
  index: number
  /** 当前数据源的照片总数 */
  total: number
  /** 确保指定索引及其相邻页已加载（稀疏分页场景传入，地图全量场景不传） */
  onEnsureIndex?: (index: number) => void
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
  /** 右侧迷你地图使用的底图 */
  basemapId: BasemapId
  /** OSM 代理变更计数 */
  osmProxyVersion: number
  /** 当前生效的界面主题 */
  theme: 'light' | 'dark'
  onSideOpenChange: (open: boolean) => void
  onClose: () => void
  onNavigate: (index: number) => void
  onSetRating: (photo: Photo, rating: number) => void
  onSetFavorite: (photo: Photo, favorite: boolean) => void
}

/** 缩放模式 */
type FitMode = 'fit' | 'actual'

interface StageMetrics {
  sw: number
  sh: number
  padL: number
  padR: number
  padT: number
  padB: number
}

function readStageMetrics(stage: HTMLElement): StageMetrics {
  const rect = stage.getBoundingClientRect()
  const cs = getComputedStyle(stage)
  return {
    sw: rect.width,
    sh: rect.height,
    padL: parseFloat(cs.paddingLeft) || 0,
    padR: parseFloat(cs.paddingRight) || 0,
    padT: parseFloat(cs.paddingTop) || 0,
    padB: parseFloat(cs.paddingBottom) || 0
  }
}

/** 按舞台可用区域与图片自然像素尺寸计算 1x 基准显示尺寸 */
function computeBaseDisplaySize(
  stage: StageMetrics,
  natW: number,
  natH: number,
  fitMode: FitMode
): { baseW: number; baseH: number } {
  if (fitMode === 'actual') {
    return { baseW: natW, baseH: natH }
  }
  const availW = Math.max(0, stage.sw - stage.padL - stage.padR)
  const availH = Math.max(0, stage.sh - stage.padT - stage.padB)
  if (availW <= 0 || availH <= 0) return { baseW: natW, baseH: natH }
  const fitScale = Math.min(1, availW / natW, availH / natH)
  return { baseW: natW * fitScale, baseH: natH * fitScale }
}

function Lightbox({
  getPhoto,
  index,
  total,
  onEnsureIndex,
  wheelMode,
  doubleClickMode,
  slideshowInterval,
  slideshowLoop,
  initialSideOpen,
  basemapId,
  osmProxyVersion,
  theme,
  onSideOpenChange,
  onClose,
  onNavigate,
  onSetRating,
  onSetFavorite
}: Props): React.JSX.Element {
  const photo = getPhoto(index)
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
  // 浮动液态玻璃控件显隐：初始隐藏，仅在鼠标移动时显现，静止后自动淡出
  const [controlsVisible, setControlsVisible] = useState(false)
  const controlsTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const hoveringControlRef = useRef(false)
  const lastPointerRef = useRef<{ x: number; y: number } | null>(null)
  // 空白背景单击关闭延迟器：用于区分单击关闭与双击全屏/1:1，避免第一下就关闭并点穿到下方网格
  const backdropClickTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  // 适应模式：fit = 适应窗口，actual = 原始尺寸（1:1 像素）
  const [fitMode, setFitMode] = useState<FitMode>('fit')
  // 幻灯片播放
  const [slideshow, setSlideshow] = useState(false)
  const slideshowTimerRef = useRef<ReturnType<typeof setInterval> | null>(null)
  // 全屏状态（与主进程原生全屏状态双向同步，支持 F11 / 系统全屏按钮）
  const [isFullscreen, setIsFullscreen] = useState(false)
  // Toast 提示
  const [toast, setToast] = useState<string | null>(null)
  const toastTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // 滚轮翻页节流（防止滚轮事件过密）
  const wheelLockRef = useRef(false)
  const wheelTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  // 图片元素引用与已加载自然尺寸（按路径标记，切换照片后自动失效）
  const imgRef = useRef<HTMLImageElement>(null)
  const [loadedImg, setLoadedImg] = useState<{ path: string; w: number; h: number } | null>(null)
  const [stageMetrics, setStageMetrics] = useState<StageMetrics | null>(null)

  // 监听舞台尺寸变化（窗口缩放、全屏切换、右侧信息栏展开/收起）
  useLayoutEffect(() => {
    const stage = stageRef.current
    if (!stage) return
    const sync = (): void => {
      const next = readStageMetrics(stage)
      setStageMetrics((cur) =>
        cur &&
        Math.abs(cur.sw - next.sw) < 0.5 &&
        Math.abs(cur.sh - next.sh) < 0.5 &&
        cur.padL === next.padL &&
        cur.padR === next.padR &&
        cur.padT === next.padT &&
        cur.padB === next.padB
          ? cur
          : next
      )
    }
    const raf = requestAnimationFrame(sync)
    const ro = new ResizeObserver(sync)
    ro.observe(stage)
    return () => {
      cancelAnimationFrame(raf)
      ro.disconnect()
    }
  }, [photo?.id, sideOpen, isFullscreen])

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

  const clearControlsTimer = useCallback((): void => {
    if (controlsTimerRef.current) {
      clearTimeout(controlsTimerRef.current)
      controlsTimerRef.current = null
    }
  }, [])

  const scheduleHideControls = useCallback(
    (delay = 1600): void => {
      clearControlsTimer()
      if (hoveringControlRef.current) return
      controlsTimerRef.current = setTimeout(() => {
        controlsTimerRef.current = null
        setControlsVisible(false)
      }, delay)
    },
    [clearControlsTimer]
  )

  const revealControls = useCallback((): void => {
    setControlsVisible(true)
    scheduleHideControls(1600)
  }, [scheduleHideControls])

  const onControlPointerEnter = useCallback((): void => {
    hoveringControlRef.current = true
    clearControlsTimer()
    setControlsVisible(true)
  }, [clearControlsTimer])

  const onControlPointerLeave = useCallback((): void => {
    hoveringControlRef.current = false
    scheduleHideControls(1000)
  }, [scheduleHideControls])

  // 卸载时清理挂起的定时器
  useEffect(() => {
    return () => {
      if (toastTimerRef.current) clearTimeout(toastTimerRef.current)
      if (wheelTimerRef.current) clearTimeout(wheelTimerRef.current)
      if (backdropClickTimerRef.current) clearTimeout(backdropClickTimerRef.current)
      if (controlsTimerRef.current) clearTimeout(controlsTimerRef.current)
    }
  }, [])

  /** 显示 Toast 提示（2 秒后自动消失） */
  const showToast = useCallback((msg: string): void => {
    setToast(msg)
    if (toastTimerRef.current) clearTimeout(toastTimerRef.current)
    toastTimerRef.current = setTimeout(() => setToast(null), 2000)
  }, [])

  // 图片加载完成后记录自然像素尺寸（现代 Chromium 已自动应用 EXIF 旋转方向）
  const onImgLoad = useCallback(
    (e: React.SyntheticEvent<HTMLImageElement>): void => {
      const el = e.currentTarget
      if (photo && el.naturalWidth > 0 && el.naturalHeight > 0) {
        setLoadedImg({ path: photo.path, w: el.naturalWidth, h: el.naturalHeight })
      }
    },
    [photo]
  )

  // 切图重置缩放与平移
  const resetView = useCallback(() => {
    zoomRef.current = 1
    offsetRef.current = { x: 0, y: 0 }
    setZoom(1)
    setOffset({ x: 0, y: 0 })
    setDragging(false)
  }, [])

  // 预取当前照片及相邻页，保证跨页 ←/→/Home/End 瞬切
  useEffect(() => {
    onEnsureIndex?.(index)
  }, [index, onEnsureIndex])

  const prev = useCallback(() => {
    if (index > 0) {
      resetView()
      onNavigate(index - 1)
    }
  }, [index, onNavigate, resetView])

  const next = useCallback(() => {
    if (index < total - 1) {
      resetView()
      onNavigate(index + 1)
    }
  }, [index, total, onNavigate, resetView])

  // 跳转到第一张 / 最后一张
  const goFirst = useCallback(() => {
    if (index > 0) {
      resetView()
      onNavigate(0)
    }
  }, [index, onNavigate, resetView])

  const goLast = useCallback(() => {
    const last = total - 1
    if (index < last) {
      resetView()
      onNavigate(last)
    }
  }, [index, total, onNavigate, resetView])

  // 已到最后一张 → 禁用下一张
  const noMoreNext = index >= total - 1

  // 切换右侧 EXIF 信息栏并通知外层持久化
  const toggleSide = useCallback((): void => {
    const nextOpen = !sideOpen
    setSideOpen(nextOpen)
    onSideOpenChange(nextOpen)
    // 展开信息栏会卸载 .side-toggle，主动复位悬停态避免浮动按钮常驻
    hoveringControlRef.current = false
    scheduleHideControls(1200)
  }, [sideOpen, onSideOpenChange, scheduleHideControls])

  // ===== 幻灯片播放 =====
  const stopSlideshow = useCallback(() => {
    setSlideshow(false)
  }, [])

  // 启动/停止幻灯片定时器
  useEffect(() => {
    if (slideshow) {
      slideshowTimerRef.current = setInterval(() => {
        // 到最后一张时：开启循环则回到第一张，否则停止播放
        if (index >= total - 1) {
          if (slideshowLoop && total > 1) {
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
  }, [slideshow, slideshowInterval, slideshowLoop, index, total, next, goFirst, stopSlideshow])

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
  /** 统一计算平移约束（基于自然尺寸与布局宽高，不依赖 CSS transform，避免 GPU 分块合成黑线） */
  const clampOffset = useCallback(
    (tx: number, ty: number, targetZoom: number = zoom): { x: number; y: number } => {
      const stage = stageRef.current
      const img = imgRef.current
      if (!stage || !img) return { x: tx, y: ty }
      const m = readStageMetrics(stage)
      if (m.sw === 0 || m.sh === 0) return { x: 0, y: 0 }
      const natW = img.naturalWidth
      const natH = img.naturalHeight
      if (natW <= 0 || natH <= 0) return { x: 0, y: 0 }

      const { baseW, baseH } = computeBaseDisplaySize(m, natW, natH, fitMode)
      const iw = baseW * targetZoom
      const ih = baseH * targetZoom
      const leftSpace = m.padL + (m.sw - m.padL - m.padR) / 2
      const rightSpace = m.sw - leftSpace
      const topSpace = m.padT + (m.sh - m.padT - m.padB) / 2
      const bottomSpace = m.sh - topSpace

      const clampedX =
        iw <= m.sw ? 0 : Math.max(rightSpace - iw / 2, Math.min(iw / 2 - leftSpace, tx))
      const clampedY =
        ih <= m.sh ? 0 : Math.max(bottomSpace - ih / 2, Math.min(ih / 2 - topSpace, ty))
      return { x: clampedX, y: clampedY }
    },
    [zoom, fitMode]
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

  // 适应模式/舞台尺寸/图片就绪变化时把当前平移约束回合法范围（退到 1 倍自动归零）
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
  }, [zoom, fitMode, loadedImg, stageMetrics, clampOffset])

  if (!photo) {
    return (
      <div className={`lightbox${isFullscreen ? ' fullscreen' : ''}`} onClick={handleClose}>
        <div className="lightbox-main">
          <div className="lightbox-stage">
            <div className="loading">加载中…</div>
          </div>
        </div>
      </div>
    )
  }

  const activeNatural = loadedImg && loadedImg.path === photo.path ? loadedImg : null
  const sizedLayout =
    (zoom > 1 || fitMode === 'actual') && activeNatural && stageMetrics
      ? (() => {
          const { baseW, baseH } = computeBaseDisplaySize(
            stageMetrics,
            activeNatural.w,
            activeNatural.h,
            fitMode
          )
          const dispW = Math.max(1, Math.round(baseW * zoom))
          const dispH = Math.max(1, Math.round(baseH * zoom))
          const centerX =
            stageMetrics.padL + (stageMetrics.sw - stageMetrics.padL - stageMetrics.padR) / 2
          const centerY =
            stageMetrics.padT + (stageMetrics.sh - stageMetrics.padT - stageMetrics.padB) / 2
          return {
            dispW,
            dispH,
            left: Math.round(centerX + offset.x - dispW / 2),
            top: Math.round(centerY + offset.y - dispH / 2)
          }
        })()
      : null

  const overflow =
    sizedLayout != null &&
    stageMetrics != null &&
    (sizedLayout.dispW > stageMetrics.sw || sizedLayout.dispH > stageMetrics.sh)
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
    if (d) {
      const dx = e.clientX - d.px
      const dy = e.clientY - d.py
      if (Math.abs(dx) > 3 || Math.abs(dy) > 3) {
        didDragRef.current = true
        // 拖拽平移大图时主动收起浮动按钮，避免遮挡画面
        if (controlsVisible) {
          clearControlsTimer()
          setControlsVisible(false)
        }
      }
      const v = clampOffset(d.ox + dx, d.oy + dy)
      offsetRef.current = v
      setOffset(v)
      return
    }
    if (!(e.target as HTMLElement).closest('.lb-round')) {
      hoveringControlRef.current = false
    }
    const last = lastPointerRef.current
    if (!last || Math.hypot(e.clientX - last.x, e.clientY - last.y) >= 2) {
      lastPointerRef.current = { x: e.clientX, y: e.clientY }
      revealControls()
    }
  }
  const onStagePointerLeave = (): void => {
    lastPointerRef.current = null
    scheduleHideControls(260)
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

  // 双击行为：尊重设置（切换全屏 / 切换 1:1 原始尺寸）；忽略翻页/关闭按钮上的连点冒泡
  const onDoubleClick = (e: React.MouseEvent): void => {
    if ((e.target as HTMLElement).closest('button')) return
    cancelBackdropClick()
    e.stopPropagation()
    if (doubleClickMode === 'actual') {
      cycleFitMode()
    } else {
      void toggleFullscreen()
    }
  }

  // 缩放或 1:1 模式采用真实布局宽高 + 整数坐标定位（无 CSS transform: scale），
  // 彻底避免 Chromium GPU 合成层对非整数 scale 分块绘制时产生水平/垂直黑线缝隙，同时保持高清锐度
  const imgStyle: React.CSSProperties | undefined = sizedLayout
    ? {
        position: 'absolute',
        left: `${sizedLayout.left}px`,
        top: `${sizedLayout.top}px`,
        width: `${sizedLayout.dispW}px`,
        height: `${sizedLayout.dispH}px`,
        maxWidth: 'none',
        maxHeight: 'none',
        borderRadius: 0
      }
    : fitMode === 'actual'
      ? {
          maxWidth: 'none',
          maxHeight: 'none',
          width: 'auto',
          height: 'auto',
          borderRadius: 0
        }
      : undefined

  return (
    <div
      className={`lightbox${isFullscreen ? ' fullscreen' : ''}${controlsVisible ? ' controls-visible' : ''}`}
      onClick={onBackdropClick}
    >
      <div className="lightbox-main">
        <div
          className={`lightbox-stage${isPanning ? ' pannable' : ''}${dragging ? ' dragging' : ''}`}
          ref={stageRef}
          onPointerDown={onPointerDown}
          onPointerMove={onPointerMove}
          onPointerLeave={onStagePointerLeave}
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
            onPointerEnter={onControlPointerEnter}
            onPointerLeave={onControlPointerLeave}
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
            onPointerEnter={onControlPointerEnter}
            onPointerLeave={onControlPointerLeave}
            onClick={(e) => {
              e.stopPropagation()
              if (index <= 1) {
                hoveringControlRef.current = false
                scheduleHideControls(1400)
              }
              prev()
            }}
          >
            <Icon name="chevronLeft" size={20} />
          </button>
          <button
            className="lb-round lb-nav lb-next"
            title={noMoreNext ? '已是最后一张' : '下一张 (→)'}
            disabled={noMoreNext}
            onPointerEnter={onControlPointerEnter}
            onPointerLeave={onControlPointerLeave}
            onClick={(e) => {
              e.stopPropagation()
              if (index >= total - 2) {
                hoveringControlRef.current = false
                scheduleHideControls(1400)
              }
              next()
            }}
          >
            <Icon name="chevronRight" size={20} />
          </button>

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

        {/* 底部薄工具栏：幻灯片、适应窗口、1:1 原始尺寸、全屏 */}
        <div
          className="lb-bottom-bar"
          onClick={(e) => e.stopPropagation()}
          onDoubleClick={(e) => e.stopPropagation()}
        >
          <button
            className={`lb-tool-btn${slideshow ? ' on' : ''}`}
            title={slideshow ? '停止幻灯片' : '开始幻灯片播放'}
            onClick={() => setSlideshow((s) => !s)}
          >
            <Icon name={slideshow ? 'pause' : 'play'} size={14} filled />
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
            <Icon name="fit" size={14} />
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
            className={`lb-tool-btn${isFullscreen ? ' on' : ''}`}
            title={
              isFullscreen ? '退出全屏' : doubleClickMode === 'fullscreen' ? '全屏 (双击)' : '全屏'
            }
            onClick={() => void toggleFullscreen()}
          >
            <Icon name={isFullscreen ? 'fullscreenExit' : 'fullscreen'} size={14} />
          </button>
        </div>
      </div>

      <LightboxSidePanel
        photo={photo}
        index={index}
        total={total}
        zoom={zoom}
        fitMode={fitMode}
        sideOpen={sideOpen}
        basemapId={basemapId}
        osmProxyVersion={osmProxyVersion}
        theme={theme}
        onToggleSide={toggleSide}
        onControlPointerEnter={onControlPointerEnter}
        onControlPointerLeave={onControlPointerLeave}
        onSetRating={onSetRating}
        onSetFavorite={onSetFavorite}
      />
    </div>
  )
}

export default Lightbox
