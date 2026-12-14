import { useCallback, useEffect, useLayoutEffect, useRef } from 'react'

/** 卡片最小边长范围与默认值（px） */
export const CELL_MIN = 96
export const CELL_MAX = 320
export const CELL_DEFAULT = 132

/** 宽度停止变化多久后解锁布局（ms）。系统不给渲染进程"拖动结束"事件，用防抖近似 */
const SETTLE_MS = 200
/** 重排动画时长（ms）与缓动 */
const FLIP_MS = 280
const FLIP_EASING = 'cubic-bezier(0.2, 0.8, 0.2, 1)'
/** 滚轮每 1px 滚动量对应的对数缩放量：鼠标滚轮一格（100）≈ ×1.15 */
const ZOOM_RATE = 0.0014

interface Rect {
  l: number
  t: number
  w: number
  h: number
}

interface Cell {
  el: HTMLElement
  rect: Rect
}

interface Tracks {
  cols: number
  width: number
}

/** 重排后要保持视口位置不变的锚点：卡片 id、锚点在卡片高度上的比例、锚点应落在视口的 y */
interface Anchor {
  id: number
  frac: number
  viewY: number
}

/** 把卡片边长限制在范围内并取整 */
export function clampCell(v: number): number {
  return Math.min(CELL_MAX, Math.max(CELL_MIN, Math.round(v)))
}

/** 每张卡片的位置与尺寸（相对网格内容区，不随滚动变化） */
function readCells(grid: HTMLElement): Map<number, Cell> {
  const out = new Map<number, Cell>()
  for (const el of grid.children) {
    if (!(el instanceof HTMLElement) || !el.classList.contains('cell')) continue
    out.set(Number(el.dataset.id), {
      el,
      rect: { l: el.offsetLeft, t: el.offsetTop, w: el.offsetWidth, h: el.offsetHeight }
    })
  }
  return out
}

/** 当前生效的列数与列宽（浏览器算好的轨道尺寸，如 "147.66px 147.66px ..."） */
function readTracks(grid: HTMLElement): Tracks | null {
  const widths = getComputedStyle(grid).gridTemplateColumns.split(' ').map(Number.parseFloat)
  if (widths.length === 0 || widths.some((w) => !Number.isFinite(w))) return null
  return { cols: widths.length, width: widths[0] }
}

/** 指针下的卡片作为锚点：缩放后它相对视口的位置不变 */
function capturePointerAnchor(grid: HTMLElement, clientX: number, clientY: number): Anchor | null {
  const box = grid.getBoundingClientRect()
  const x = clientX - box.left + grid.scrollLeft
  const y = clientY - box.top + grid.scrollTop
  for (const { el, rect } of readCells(grid).values()) {
    if (x >= rect.l && x < rect.l + rect.w && y >= rect.t && y < rect.t + rect.h) {
      return { id: Number(el.dataset.id), frac: (y - rect.t) / rect.h, viewY: clientY - box.top }
    }
  }
  return null
}

/** 视口里最靠上的那张卡片作为锚点：重排后它仍停在原来的视口位置 */
function captureTopAnchor(grid: HTMLElement): Anchor | null {
  const top = grid.scrollTop
  for (const { el, rect } of readCells(grid).values()) {
    if (rect.t + rect.h > top) {
      return { id: Number(el.dataset.id), frac: 0, viewY: rect.t - top }
    }
  }
  return null
}

function applyAnchor(grid: HTMLElement, anchor: Anchor | null): void {
  if (!anchor) return
  const cell = readCells(grid).get(anchor.id)
  if (cell) grid.scrollTop = cell.rect.t + anchor.frac * cell.rect.h - anchor.viewY
}

/** 每个卡片正在播放的重排动画：新一轮重排到来时先取消旧的 */
const running = new WeakMap<HTMLElement, Animation>()

interface PendingFlip {
  el: HTMLElement
  from: string
  prev: Animation | undefined
}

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

/**
 * 照片网格的动态布局：
 * 1. 拖动窗口 / 侧边栏期间冻结列模板，卡片尺寸不变；宽度停止变化后一次性重排；
 * 2. Ctrl + 滚轮缩放卡片边长；
 * 3. 每次重排后，位置或尺寸变了的卡片从原位置平滑过渡到新位置。
 *
 * @param grid       网格容器（.grid）；未渲染时传 null
 * @param layoutKey  照片排列签名（如 ID 序列）：变化时触发重排计算，忽略仅改星级/收藏的引用更新
 * @param cell       卡片最小边长（px）
 * @param onCellChange  缩放后的新边长
 */
export function useGridReflow(
  grid: HTMLElement | null,
  layoutKey: string,
  cell: number,
  onCellChange: (cell: number) => void
): void {
  /** 上一次提交时各卡片的位置（网格内容区坐标） */
  const posRef = useRef(new Map<number, Cell>())
  /** 上一次提交 / 最近一次滚动时的 scrollTop：换算旧位置的视口坐标用 */
  const scrollRef = useRef(0)
  /** 最近一次稳定布局的列数与列宽：冻结时照它锁住列模板 */
  const tracksRef = useRef<Tracks | null>(null)
  const frozenRef = useRef(false)
  const timerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  /** 下一次提交时要应用的锚点 */
  const anchorRef = useRef<Anchor | null>(null)
  const cellRef = useRef(cell)
  /** 未取整的缩放值：触控板的小步滚动先累计，到 1px 才更新 */
  const zoomRef = useRef(cell)

  /** 布局已变（重排、缩放、解冻）：记录新布局，并让移动过的卡片滑到新位置 */
  const commit = useCallback((el: HTMLElement): void => {
    const prev = posRef.current
    const prevScroll = scrollRef.current
    applyAnchor(el, anchorRef.current)
    anchorRef.current = null
    const next = readCells(el)
    const scroll = el.scrollTop
    const viewH = el.clientHeight

    if (prev.size > 0 && !window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
      const margin = viewH * 0.5
      const near = (r: Rect, s: number): boolean =>
        r.t + r.h > s - margin && r.t < s + viewH + margin
      const pending: PendingFlip[] = []
      for (const [id, { el: node, rect: n }] of next) {
        const o = prev.get(id)?.rect
        if (!o || n.w <= 0 || n.h <= 0) continue // 新出现的卡片或折叠零尺寸不做动画
        const dx = o.l - n.l
        const dy = o.t - prevScroll - (n.t - scroll)
        const sx = o.w / n.w
        const sy = o.h / n.h
        if (
          Math.abs(dx) < 0.5 &&
          Math.abs(dy) < 0.5 &&
          Math.abs(sx - 1) < 0.004 &&
          Math.abs(sy - 1) < 0.004
        ) {
          continue
        }
        // 只动视口附近的卡片，屏幕外的重排不可见，省掉开销
        if (!near(o, prevScroll) && !near(n, scroll)) continue
        let from = `translate(${dx}px, ${dy}px) scale(${sx}, ${sy})`
        const prevAnim = running.get(node)
        const activePrev = prevAnim && prevAnim.playState === 'running' ? prevAnim : undefined
        if (activePrev) {
          // 上一轮动画还没播完：批量读阶段先取当前视觉矩阵，避免读写交错
          const t = getComputedStyle(node).transform
          if (t && t !== 'none') {
            const m = new DOMMatrixReadOnly(t)
            from = `matrix(${m.a}, ${m.b}, ${m.c}, ${m.d}, ${m.e}, ${m.f})`
          }
        }
        pending.push({ el: node, from, prev: activePrev })
      }
      if (pending.length > 0) playBatch(pending)
    }

    posRef.current = next
    scrollRef.current = scroll
    tracksRef.current = readTracks(el)
  }, [])

  /** 结束冻结：恢复自适应列模板并重排 */
  const settle = useCallback(
    (el: HTMLElement): void => {
      if (timerRef.current != null) {
        clearTimeout(timerRef.current)
        timerRef.current = null
      }
      if (!frozenRef.current) return
      scrollRef.current = el.scrollTop
      anchorRef.current = captureTopAnchor(el)
      el.style.gridTemplateColumns = ''
      frozenRef.current = false
      commit(el)
    },
    [commit]
  )

  // 网格元素更换（首次挂载、从空状态或地图切回）时清空记录，不拿旧布局做动画
  useLayoutEffect(() => {
    posRef.current = new Map()
    scrollRef.current = 0
    tracksRef.current = null
    anchorRef.current = null
    frozenRef.current = false
  }, [grid])

  // 列表排列或卡片边长变化：React 已把新布局写进 DOM，这里补上动画
  useLayoutEffect(() => {
    if (grid) commit(grid)
  }, [grid, layoutKey, cell, commit])

  useEffect(() => {
    cellRef.current = cell
    zoomRef.current = cell
  }, [cell])

  // 宽度变化：锁住上一次的列模板，停止变化 SETTLE_MS 后解锁。
  // ResizeObserver 在浏览器绘制之前回调，所以冻结的那一帧不会画出新尺寸。
  useEffect(() => {
    if (!grid) return
    let lastWidth = grid.getBoundingClientRect().width
    const observer = new ResizeObserver((entries) => {
      const box = entries[entries.length - 1].borderBoxSize
      const width = box && box.length > 0 ? box[0].inlineSize : grid.getBoundingClientRect().width
      if (Math.abs(width - lastWidth) < 0.5) return
      lastWidth = width
      if (!frozenRef.current) {
        const tracks = tracksRef.current
        if (!tracks) return
        grid.style.gridTemplateColumns = `repeat(${tracks.cols}, ${tracks.width}px)`
        frozenRef.current = true
      }
      if (timerRef.current != null) clearTimeout(timerRef.current)
      timerRef.current = setTimeout(() => settle(grid), SETTLE_MS)
    })
    observer.observe(grid, { box: 'border-box' })
    return () => {
      observer.disconnect()
      if (timerRef.current != null) {
        clearTimeout(timerRef.current)
        timerRef.current = null
      }
      grid.style.gridTemplateColumns = ''
      frozenRef.current = false
    }
  }, [grid, settle])

  // 滚动不算重排，但要记下 scrollTop，否则之后算出的"旧位置"会差出一段滚动距离
  useEffect(() => {
    if (!grid) return
    const onScroll = (): void => {
      scrollRef.current = grid.scrollTop
    }
    grid.addEventListener('scroll', onScroll, { passive: true })
    return () => grid.removeEventListener('scroll', onScroll)
  }, [grid])

  // Ctrl + 滚轮缩放（触控板双指捏合同样表现为 Ctrl + 滚轮）
  useEffect(() => {
    if (!grid) return
    const onWheel = (e: WheelEvent): void => {
      if (!e.ctrlKey) return
      e.preventDefault() // 否则会触发整个界面的缩放
      const unit = e.deltaMode === 1 ? 33 : e.deltaMode === 2 ? 400 : 1
      const delta = e.deltaY * unit
      if (delta === 0) return
      const zoom = Math.min(
        CELL_MAX,
        Math.max(CELL_MIN, zoomRef.current * Math.exp(-delta * ZOOM_RATE))
      )
      const next = clampCell(zoom)
      zoomRef.current = zoom
      // 缩放是明确的操作：正在冻结就立即解锁并重排
      if (frozenRef.current) settle(grid)
      if (next === cellRef.current) return
      cellRef.current = next
      anchorRef.current = capturePointerAnchor(grid, e.clientX, e.clientY)
      onCellChange(next)
    }
    grid.addEventListener('wheel', onWheel, { passive: false })
    return () => grid.removeEventListener('wheel', onWheel)
  }, [grid, onCellChange, settle])
}
