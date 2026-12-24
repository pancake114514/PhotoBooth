import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'

/** 卡片最小边长范围与默认值（px） */
export const CELL_MIN = 96
export const CELL_MAX = 320
export const CELL_DEFAULT = 132

/** 卡片间距与左右外缝（px），与 main.css --grid-gap 保持一致 */
export const GRID_GAP = 2
/** 视口上下额外预渲染行数，保证快速滚动无白块且提前触发缩略图加载 */
export const OVERSCAN_ROWS = 5

/** 宽度停止变化多久后解锁布局（ms）。系统不给渲染进程"拖动结束"事件，用防抖近似 */
const SETTLE_MS = 200
/** 重排动画时长（ms）与缓动 */
const FLIP_MS = 280
const FLIP_EASING = 'cubic-bezier(0.2, 0.8, 0.2, 1)'
/** 滚轮每 1px 滚动量对应的对数缩放量：鼠标滚轮一格（100）≈ ×1.15 */
const ZOOM_RATE = 0.0014

export interface GridMetrics {
  cols: number
  tileSize: number
  stride: number
}

export interface VirtualRange {
  startRow: number
  endRow: number
  startIndex: number
  endIndex: number
  totalRows: number
  contentHeight: number
}

interface Rect {
  l: number
  t: number
  w: number
  h: number
}

/** 重排后要保持视口位置不变的锚点：卡片全局索引、锚点在卡片高度上的比例、锚点应落在视口的 y */
interface Anchor {
  index: number
  frac: number
  viewY: number
}

interface PendingFlip {
  el: HTMLElement
  from: string
  prev: Animation | undefined
}

/** 把卡片边长限制在范围内并取整 */
export function clampCell(v: number): number {
  return Math.min(CELL_MAX, Math.max(CELL_MIN, Math.round(v)))
}

/** 根据容器宽度与目标最小边长计算列数、精确正方形边长与行步长（与 CSS auto-fill minmax 等价） */
export function computeGridMetrics(
  containerWidth: number,
  cell: number,
  gap: number = GRID_GAP
): GridMetrics {
  const innerW = Math.max(0, containerWidth - gap * 2)
  if (innerW <= 0) return { cols: 1, tileSize: cell, stride: cell + gap }
  const cols = Math.max(1, Math.floor((innerW + gap) / (cell + gap)))
  const tileSize = (innerW - (cols - 1) * gap) / cols
  return { cols, tileSize, stride: tileSize + gap }
}

/** 计算虚拟化渲染窗口（起止行、起止索引与总内容高度） */
export function computeVirtualRange(
  itemCount: number,
  metrics: GridMetrics,
  scrollTop: number,
  viewportHeight: number,
  overscanRows: number = OVERSCAN_ROWS
): VirtualRange {
  const { cols, stride } = metrics
  const totalRows = Math.ceil(itemCount / cols)
  const contentHeight = totalRows > 0 ? totalRows * stride - GRID_GAP : 0
  if (totalRows === 0 || stride <= 0) {
    return { startRow: 0, endRow: -1, startIndex: 0, endIndex: 0, totalRows: 0, contentHeight: 0 }
  }
  const safeViewH = Math.max(viewportHeight, stride * 4)
  // 当切换筛选或相册导致总高度骤减时夹紧滚动偏移，避免出现空渲染窗口
  const maxScroll = Math.max(0, contentHeight - safeViewH)
  const clampedScroll = Math.min(Math.max(0, scrollTop), maxScroll)
  const startRow = Math.max(0, Math.floor(clampedScroll / stride) - overscanRows)
  const endRow = Math.min(
    totalRows - 1,
    Math.ceil((clampedScroll + safeViewH) / stride) + overscanRows
  )
  const startIndex = startRow * cols
  const endIndex = Math.min(itemCount, (endRow + 1) * cols)
  return { startRow, endRow, startIndex, endIndex, totalRows, contentHeight }
}

/** 每个卡片正在播放的重排动画：新一轮重排到来时先取消旧的 */
const running = new WeakMap<HTMLElement, Animation>()

/** 批量启动重排动画：先统一读当前视觉矩阵再统一取消并启动新动画，避免读写交错引起布局抖动 */
function playBatch(items: PendingFlip[]): void {
  for (const item of items) {
    if (item.prev) item.prev.cancel()
    running.set(
      item.el,
      item.el.animate(
        [
          { transformOrigin: '0 0', transform: item.from },
          { transformOrigin: '0 0', transform: 'translate(0px, 0px) scale(1, 1)' }
        ],
        { duration: FLIP_MS, easing: FLIP_EASING }
      )
    )
  }
}

export interface VirtualGridItem {
  id: number
}

export interface VirtualGridResult {
  metrics: GridMetrics
  range: VirtualRange
}

/**
 * 虚拟化照片网格布局与动效（支持万张级相册恒定 DOM 节点）：
 * 1. 按视口可见行 + 上下缓冲行切片渲染，DOM 节点恒定在 ~80–150 个；
 * 2. 拖动窗口 / 侧边栏期间冻结 layoutWidth，卡片尺寸不变，停手 SETTLE_MS 后一次性重排；
 * 3. Ctrl + 滚轮缩放卡片边长，指针下的照片位置锚定不变；
 * 4. 重排/缩放时基于纯数学坐标对可见卡片执行 FLIP 动画，零全量 DOM 几何读取。
 */
export function useVirtualGrid(
  grid: HTMLElement | null,
  totalCount: number,
  getItem: (index: number) => VirtualGridItem | undefined,
  cell: number,
  onCellChange: (cell: number) => void
): VirtualGridResult {
  const [layoutWidth, setLayoutWidth] = useState<number>(() =>
    typeof window !== 'undefined' ? Math.max(400, window.innerWidth - 220) : 960
  )
  const [viewportHeight, setViewportHeight] = useState<number>(() =>
    typeof window !== 'undefined' ? Math.max(400, window.innerHeight - 120) : 700
  )
  // 用行号而非像素作为滚动状态：每滚过一整行才触发一次轻量切片更新，行内滚动 0 重渲染
  const [scrollRow, setScrollRow] = useState(0)

  const layoutWidthRef = useRef(layoutWidth)
  const latestWidthRef = useRef(layoutWidth)
  const initializedWidthRef = useRef(false)
  const timerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const totalCountRef = useRef(totalCount)
  const getItemRef = useRef(getItem)
  const cellRef = useRef(cell)
  const zoomRef = useRef(cell)
  const scrollTopRef = useRef(0)

  /** 重排前快照（id → 旧坐标）与旧 scrollTop，用于执行 O(visible) FLIP 动画 */
  const prevPosRef = useRef<Map<number, Rect>>(new Map())
  const prevScrollRef = useRef(0)
  /** 下一次提交后需要同步应用的滚动目标与 FLIP 开关 */
  const pendingScrollRef = useRef<number | null>(null)
  const pendingFlipRef = useRef(false)

  const metrics = useMemo(() => computeGridMetrics(layoutWidth, cell), [layoutWidth, cell])
  const metricsRef = useRef(metrics)
  const range = useMemo(
    () => computeVirtualRange(totalCount, metrics, scrollRow * metrics.stride, viewportHeight),
    [totalCount, metrics, scrollRow, viewportHeight]
  )
  const rangeRef = useRef(range)

  useEffect(() => {
    totalCountRef.current = totalCount
  }, [totalCount])
  useEffect(() => {
    getItemRef.current = getItem
  }, [getItem])
  useEffect(() => {
    layoutWidthRef.current = layoutWidth
  }, [layoutWidth])
  useEffect(() => {
    cellRef.current = cell
    zoomRef.current = cell
  }, [cell])
  useEffect(() => {
    metricsRef.current = metrics
    rangeRef.current = range
  }, [metrics, range])

  /** 用纯数学快照当前可见区间内已加载卡片的坐标（零 DOM 读取） */
  const snapshotVisible = useCallback((el: HTMLElement): void => {
    const count = totalCountRef.current
    const lookup = getItemRef.current
    const curMetrics = metricsRef.current
    const curScroll = el.scrollTop
    const curRange = computeVirtualRange(
      count,
      curMetrics,
      curScroll,
      el.clientHeight,
      OVERSCAN_ROWS + 2
    )
    const map = new Map<number, Rect>()
    const { cols, tileSize, stride } = curMetrics
    for (let i = curRange.startIndex; i < curRange.endIndex; i++) {
      const item = lookup(i)
      if (!item) continue
      const row = Math.floor(i / cols)
      const col = i % cols
      map.set(item.id, {
        l: GRID_GAP + col * stride,
        t: row * stride,
        w: tileSize,
        h: tileSize
      })
    }
    prevPosRef.current = map
    prevScrollRef.current = curScroll
  }, [])

  /** 按锚点与新布局参数 O(1) 预先计算目标 scrollTop，避免缩放/重排出现单帧白块 */
  const computeAnchoredScroll = useCallback(
    (anchor: Anchor | null, nextWidth: number, nextCell: number): number | null => {
      if (!anchor || anchor.index < 0 || anchor.index >= totalCountRef.current) return null
      const nextM = computeGridMetrics(nextWidth, nextCell)
      const row = Math.floor(anchor.index / nextM.cols)
      const nextY = row * nextM.stride
      return Math.max(0, nextY + anchor.frac * nextM.tileSize - anchor.viewY)
    },
    []
  )

  /** 结束宽度拖动冻结：按顶部可见卡片锚定并一次性重排 */
  const settle = useCallback(
    (el: HTMLElement): void => {
      if (timerRef.current != null) {
        clearTimeout(timerRef.current)
        timerRef.current = null
      }
      const nextWidth = latestWidthRef.current
      if (Math.abs(nextWidth - layoutWidthRef.current) < 0.5) return

      const count = totalCountRef.current
      const curM = metricsRef.current
      const curScroll = el.scrollTop
      const topRow = Math.max(0, Math.floor(curScroll / curM.stride))
      const topIdx = Math.min(count - 1, topRow * curM.cols)
      const anchor: Anchor | null =
        topIdx >= 0 ? { index: topIdx, frac: 0, viewY: topRow * curM.stride - curScroll } : null

      snapshotVisible(el)
      const nextScroll = computeAnchoredScroll(anchor, nextWidth, cellRef.current)
      const nextM = computeGridMetrics(nextWidth, cellRef.current)
      if (nextScroll != null) {
        pendingScrollRef.current = nextScroll
        scrollTopRef.current = nextScroll
        setScrollRow(Math.floor(nextScroll / nextM.stride))
      }
      pendingFlipRef.current = true
      layoutWidthRef.current = nextWidth
      setLayoutWidth(nextWidth)
    },
    [snapshotVisible, computeAnchoredScroll]
  )

  // 网格容器更换（首次挂载、从空态或地图切回）时重置快照状态
  useLayoutEffect(() => {
    prevPosRef.current = new Map()
    prevScrollRef.current = 0
    pendingScrollRef.current = null
    pendingFlipRef.current = false
    initializedWidthRef.current = false
    scrollTopRef.current = 0
  }, [grid])

  // 布局提交后：应用锚定 scrollTop 并对可见 DOM 卡片执行 FLIP 动画
  useLayoutEffect(() => {
    if (!grid) return
    if (pendingScrollRef.current != null) {
      grid.scrollTo({ top: pendingScrollRef.current })
      scrollTopRef.current = grid.scrollTop
      pendingScrollRef.current = null
    }
    if (!pendingFlipRef.current) return
    pendingFlipRef.current = false

    const prev = prevPosRef.current
    if (prev.size === 0 || window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      return
    }
    const prevScroll = prevScrollRef.current
    const scroll = grid.scrollTop
    const { cols, tileSize, stride } = metrics
    const count = totalCountRef.current
    const pending: PendingFlip[] = []

    const canvas = grid.firstElementChild
    if (!canvas) return
    for (const node of canvas.children) {
      if (!(node instanceof HTMLElement)) continue
      const id = Number(node.dataset.id)
      const idx = Number(node.dataset.index)
      const o = prev.get(id)
      if (!o || !Number.isInteger(idx) || idx < 0 || idx >= count) continue
      const row = Math.floor(idx / cols)
      const col = idx % cols
      const nl = GRID_GAP + col * stride
      const nt = row * stride
      if (tileSize <= 0) continue

      const dx = o.l - nl
      const dy = o.t - prevScroll - (nt - scroll)
      const sx = o.w / tileSize
      const sy = o.h / tileSize
      if (
        Math.abs(dx) < 0.5 &&
        Math.abs(dy) < 0.5 &&
        Math.abs(sx - 1) < 0.004 &&
        Math.abs(sy - 1) < 0.004
      ) {
        continue
      }
      let from = `translate(${dx}px, ${dy}px) scale(${sx}, ${sy})`
      const prevAnim = running.get(node)
      const activePrev = prevAnim && prevAnim.playState === 'running' ? prevAnim : undefined
      if (activePrev) {
        const t = getComputedStyle(node).transform
        if (t && t !== 'none') {
          const m = new DOMMatrixReadOnly(t)
          from = `matrix(${m.a}, ${m.b}, ${m.c}, ${m.d}, ${m.e}, ${m.f})`
        }
      }
      pending.push({ el: node, from, prev: activePrev })
    }
    if (pending.length > 0) playBatch(pending)
  }, [grid, layoutWidth, cell, metrics])

  // 监听容器宽高：高度变化即时更新视口；宽度变化拖动期冻结，停手 SETTLE_MS 后重排
  useEffect(() => {
    if (!grid) return
    const observer = new ResizeObserver(() => {
      const width = grid.clientWidth
      const height = grid.clientHeight
      if (height > 0) setViewportHeight(height)
      if (width <= 0) return

      if (!initializedWidthRef.current) {
        initializedWidthRef.current = true
        latestWidthRef.current = width
        layoutWidthRef.current = width
        setLayoutWidth(width)
        return
      }

      if (Math.abs(width - latestWidthRef.current) < 0.5) return
      latestWidthRef.current = width
      if (timerRef.current != null) clearTimeout(timerRef.current)
      timerRef.current = setTimeout(() => settle(grid), SETTLE_MS)
    })
    observer.observe(grid)
    return () => {
      observer.disconnect()
      if (timerRef.current != null) {
        clearTimeout(timerRef.current)
        timerRef.current = null
      }
    }
  }, [grid, settle])

  // 滚动监听：仅在跨行时更新 scrollRow，行内滚动零 React 重渲染
  useEffect(() => {
    if (!grid) return
    const onScroll = (): void => {
      const top = grid.scrollTop
      scrollTopRef.current = top
      const stride = metricsRef.current.stride
      if (stride <= 0) return
      const nextRow = Math.max(0, Math.floor(top / stride))
      setScrollRow((cur) => (cur === nextRow ? cur : nextRow))
    }
    grid.addEventListener('scroll', onScroll, { passive: true })
    return () => grid.removeEventListener('scroll', onScroll)
  }, [grid])

  // Ctrl + 滚轮缩放（触控板双指捏合同样表现为 Ctrl + 滚轮），指针下卡片保持位置不变
  useEffect(() => {
    if (!grid) return
    const onWheel = (e: WheelEvent): void => {
      if (!e.ctrlKey) return
      e.preventDefault() // 阻止整个界面缩放
      const unit = e.deltaMode === 1 ? 33 : e.deltaMode === 2 ? 400 : 1
      const delta = e.deltaY * unit
      if (delta === 0) return
      const zoom = Math.min(
        CELL_MAX,
        Math.max(CELL_MIN, zoomRef.current * Math.exp(-delta * ZOOM_RATE))
      )
      const nextCell = clampCell(zoom)
      zoomRef.current = zoom

      // 若正在水平拖动冻结中，先立即解冻同步宽度
      if (timerRef.current != null) {
        clearTimeout(timerRef.current)
        timerRef.current = null
      }
      const targetWidth = latestWidthRef.current
      const widthChanged = Math.abs(targetWidth - layoutWidthRef.current) >= 0.5
      if (nextCell === cellRef.current && !widthChanged) return

      const count = totalCountRef.current
      const curM = metricsRef.current
      const box = grid.getBoundingClientRect()
      const relX = e.clientX - box.left - GRID_GAP
      const relY = e.clientY - box.top + grid.scrollTop
      const col = Math.min(curM.cols - 1, Math.max(0, Math.floor(relX / curM.stride)))
      const row = Math.max(0, Math.floor(relY / curM.stride))
      const idx = row * curM.cols + col
      const anchor: Anchor | null =
        idx >= 0 && idx < count
          ? {
              index: idx,
              frac: Math.min(1, Math.max(0, (relY - row * curM.stride) / curM.tileSize)),
              viewY: e.clientY - box.top
            }
          : null

      snapshotVisible(grid)
      const nextScroll = computeAnchoredScroll(anchor, targetWidth, nextCell)
      const nextM = computeGridMetrics(targetWidth, nextCell)
      if (nextScroll != null) {
        pendingScrollRef.current = nextScroll
        scrollTopRef.current = nextScroll
        setScrollRow(Math.floor(nextScroll / nextM.stride))
      }
      pendingFlipRef.current = true

      if (widthChanged) {
        layoutWidthRef.current = targetWidth
        setLayoutWidth(targetWidth)
      }
      if (nextCell !== cellRef.current) {
        cellRef.current = nextCell
        onCellChange(nextCell)
      }
    }
    grid.addEventListener('wheel', onWheel, { passive: false })
    return () => grid.removeEventListener('wheel', onWheel)
  }, [grid, onCellChange, snapshotVisible, computeAnchoredScroll])

  return { metrics, range }
}
