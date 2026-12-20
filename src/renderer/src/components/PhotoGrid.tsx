import { useEffect, useState, type CSSProperties } from 'react'
import type { ActiveScope, Photo } from '../../../shared/types'
import { formatDate } from '../utils/format'
import { GRID_GAP, useVirtualGrid } from '../hooks/useGridReflow'
import Icon from './Icons'
import OverlayScrollbar from './OverlayScrollbar'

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

  // 切换总览或相册时滚动回顶部
  useEffect(() => {
    grid?.scrollTo({ top: 0 })
  }, [scopeKey, grid])

  // 虚拟窗口进入任意未加载区间时按需拉页（30ms 轻防抖：快拖滚动条跳过沿途几十页，停手瞬间出图）
  useEffect(() => {
    if (total <= 0 || range.endIndex <= range.startIndex) return
    const timer = setTimeout(() => {
      onEnsureRange(range.startIndex, range.endIndex)
    }, 30)
    return () => clearTimeout(timer)
  }, [total, range.startIndex, range.endIndex, onEnsureRange])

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
                  loading="lazy"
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
