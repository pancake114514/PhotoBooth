import { useEffect, useRef, useState, type CSSProperties } from 'react'
import type { ActiveScope, Photo } from '../../../shared/types'
import { formatDate } from '../utils/format'
import { pauseThumbPreload, setThumbPreloadUrls } from '../utils/thumbPreloader'
import { GRID_GAP, useVirtualGrid } from '../hooks/useGridReflow'
import Icon from './Icons'
import OverlayScrollbar from './OverlayScrollbar'

/** 常规滚动时的方向前瞻预取张数（约一整页，消除跨页停顿） */
const LOOKAHEAD_ITEMS = 120
const LOOKBEHIND_ITEMS = 48
/** 猛拖滚动条时的节流间隔（ms）：既跳过中间几十页，又不会像纯防抖那样一直饿死 */
const SCRUB_THROTTLE_MS = 90
const SCRUB_SETTLE_MS = 45

interface Props {
  scopeKey: ActiveScope
  total: number
  loading: boolean
  /** 卡片最小边长（px）：Ctrl + 滚轮缩放 */
  cell: number
  /** 按全局索引 O(1) 读取稀疏页缓存中的照片；尚未加载返回 undefined */
  getPhoto: (index: number) => Photo | undefined
  /** 通知外层按需拉取 [startIndex, endIndex) 区间内尚未缓存的页 */
  onEnsureRange: (startIndex: number, endIndex: number) => void
  onCellChange: (cell: number) => void
  onOpen: (index: number) => void
}

function PhotoGrid({
  scopeKey,
  total,
  loading,
  cell,
  getPhoto,
  onEnsureRange,
  onCellChange,
  onOpen
}: Props): React.JSX.Element {
  // 网格容器用 state 持有：它挂载 / 卸载时都要重新挂上监听
  const [grid, setGrid] = useState<HTMLDivElement | null>(null)
  const { metrics, range } = useVirtualGrid(grid, total, getPhoto, cell, onCellChange)
  const prevStartRef = useRef(0)
  const dirRef = useRef<1 | -1>(1)
  const lastEnsureAtRef = useRef(0)
  const ensureTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const scrubbingRef = useRef(false)
  const scrubEndTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  // 切换总览或相册时滚动回顶部并重置滚动追踪
  useEffect(() => {
    prevStartRef.current = 0
    dirRef.current = 1
    scrubbingRef.current = false
    pauseThumbPreload()
    grid?.scrollTo({ top: 0 })
  }, [scopeKey, grid])

  // 卸载时清理定时器并暂停离屏预解码
  useEffect(() => {
    return () => {
      if (ensureTimerRef.current) clearTimeout(ensureTimerRef.current)
      if (scrubEndTimerRef.current) clearTimeout(scrubEndTimerRef.current)
      pauseThumbPreload()
    }
  }, [])

  // 速度感知的分页拉取：
  // - 常规滚轮滚动：0ms 立即拉取 + 按滚动方向提前预取一整页，彻底消除跨页灰块与防抖饿死；
  // - 猛拖滚动条大跨度跳转：按节流周期刷新（不饿死）+ 停手 45ms 立即补齐落点页。
  useEffect(() => {
    if (total <= 0 || range.endIndex <= range.startIndex) return
    const prevStart = prevStartRef.current
    const delta = range.startIndex - prevStart
    prevStartRef.current = range.startIndex
    if (delta !== 0) {
      dirRef.current = delta > 0 ? 1 : -1
    }

    const visibleSpan = Math.max(40, range.endIndex - range.startIndex)
    const isBigJump = Math.abs(delta) > visibleSpan * 1.5
    const dir = dirRef.current

    const requestWithLookahead = (withLookahead: boolean): void => {
      lastEnsureAtRef.current = performance.now()
      const ahead = withLookahead ? LOOKAHEAD_ITEMS : 0
      const behind = withLookahead ? LOOKBEHIND_ITEMS : 0
      const s = Math.max(0, range.startIndex - (dir < 0 ? ahead : behind))
      const e = Math.min(total, range.endIndex + (dir > 0 ? ahead : behind))
      onEnsureRange(s, e)
    }

    if (ensureTimerRef.current) {
      clearTimeout(ensureTimerRef.current)
      ensureTimerRef.current = null
    }

    if (!isBigJump) {
      scrubbingRef.current = false
      requestWithLookahead(true)
      return
    }

    // 猛拖滚动条：暂停离屏预解码，优先保障落点视口
    scrubbingRef.current = true
    pauseThumbPreload()
    if (scrubEndTimerRef.current) clearTimeout(scrubEndTimerRef.current)
    scrubEndTimerRef.current = setTimeout(() => {
      scrubbingRef.current = false
    }, SCRUB_SETTLE_MS + 40)

    const elapsed = performance.now() - lastEnsureAtRef.current
    if (elapsed >= SCRUB_THROTTLE_MS) {
      requestWithLookahead(false)
    }
    ensureTimerRef.current = setTimeout(() => {
      ensureTimerRef.current = null
      scrubbingRef.current = false
      requestWithLookahead(true)
    }, SCRUB_SETTLE_MS)
  }, [total, range.startIndex, range.endIndex, onEnsureRange])

  // 常规滚动时顺着方向提前预解码接下来的缩略图（仅预热已有 thumbPath 的项，绝不触发机械硬盘原图读取）
  useEffect(() => {
    if (total <= 0 || scrubbingRef.current) return
    const dir = dirRef.current
    const urls: string[] = []
    const pushIfThumb = (idx: number): void => {
      const p = getPhoto(idx)
      if (p?.thumbPath) {
        urls.push(window.api.thumbUrl(p.thumbPath, p.mtime))
      }
    }
    // 1. 先刷新当前渲染窗口的 LRU 热度
    for (let i = range.startIndex; i < range.endIndex; i++) {
      pushIfThumb(i)
    }
    // 2. 再顺着滚动方向预解码接下来约 2 屏（~80 张）
    const preloadCount = Math.min(96, Math.max(48, (range.endIndex - range.startIndex) * 2))
    if (dir > 0) {
      const end = Math.min(total, range.endIndex + preloadCount)
      for (let i = range.endIndex; i < end; i++) pushIfThumb(i)
    } else {
      const start = Math.max(0, range.startIndex - preloadCount)
      for (let i = range.startIndex - 1; i >= start; i--) pushIfThumb(i)
    }
    if (urls.length > 0) {
      setThumbPreloadUrls(urls)
    }
  }, [total, range.startIndex, range.endIndex, getPhoto])

  if (total === 0 && !loading) {
    return (
      <div className="empty">
        <p>暂无照片</p>
        <p className="empty-hint">点击相册名右侧的刷新按钮重新扫描，或先添加包含照片的文件夹</p>
      </div>
    )
  }

  const { cols, tileSize, stride } = metrics
  const indices: number[] = []
  for (let i = range.startIndex; i < range.endIndex; i++) indices.push(i)

  return (
    <div className="grid-wrap">
      <div
        className="grid"
        ref={setGrid}
        style={
          {
            '--cell': `${cell}px`,
            '--content-h': `${range.contentHeight}px`
          } as CSSProperties
        }
      >
        <div className="grid-canvas" style={{ height: `${range.contentHeight}px` }}>
          {indices.map((i) => {
            const row = Math.floor(i / cols)
            const col = i % cols
            const left = GRID_GAP + col * stride
            const top = row * stride
            const p = getPhoto(i)
            if (!p) {
              return (
                <div
                  key={`ph-${i}`}
                  className="cell cell-placeholder"
                  style={{
                    left: `${left}px`,
                    top: `${top}px`,
                    width: `${tileSize}px`,
                    height: `${tileSize}px`
                  }}
                  aria-hidden="true"
                />
              )
            }
            return (
              <figure
                key={p.id}
                className="cell"
                data-id={p.id}
                data-index={i}
                style={{
                  left: `${left}px`,
                  top: `${top}px`,
                  width: `${tileSize}px`,
                  height: `${tileSize}px`
                }}
                tabIndex={0}
                role="button"
                aria-label={p.filename}
                onClick={() => onOpen(i)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault()
                    onOpen(i)
                  }
                }}
                onContextMenu={(e) => {
                  e.preventDefault()
                  void window.api.photos.showContextMenu(p.path, e.clientX, e.clientY)
                }}
              >
                <img
                  className="cell-img"
                  src={
                    p.thumbPath
                      ? window.api.thumbUrl(p.thumbPath, p.mtime)
                      : window.api.photoUrl(p.path)
                  }
                  alt={p.filename}
                  decoding="async"
                  onError={(e) => {
                    // 缩略图加载失败时单次回退至原图协议，避免永久裂图
                    if (p.thumbPath && !e.currentTarget.dataset.fallback) {
                      e.currentTarget.dataset.fallback = '1'
                      e.currentTarget.src = window.api.photoUrl(p.path)
                    }
                  }}
                />
                {(p.favorite === 1 || p.rating > 0) && (
                  <div className="cell-badges">
                    {p.favorite === 1 && (
                      <span className="badge badge-fav" title="已收藏">
                        <Icon name="heart" size={12} filled />
                      </span>
                    )}
                    {p.rating > 0 && (
                      <span className="badge badge-rating" title={`${p.rating} 星`}>
                        <Icon name="star" size={12} filled />
                        {p.rating}
                      </span>
                    )}
                  </div>
                )}
                <figcaption className="cell-caption">
                  <span className="cell-name">{p.filename}</span>
                  {p.takenAt != null && <span className="cell-date">{formatDate(p.takenAt)}</span>}
                </figcaption>
              </figure>
            )
          })}
        </div>
        {loading && <div className="loading">加载中…</div>}
        {!loading && total > 0 && <div className="end-hint">共 {total} 张</div>}
      </div>
      <OverlayScrollbar target={grid} />
    </div>
  )
}

export default PhotoGrid
