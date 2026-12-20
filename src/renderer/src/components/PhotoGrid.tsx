import { useEffect, useMemo, useRef, useState, type CSSProperties } from 'react'
import type { ActiveScope, Photo } from '../../../shared/types'
import { formatDate } from '../utils/format'
import { useGridReflow } from '../hooks/useGridReflow'
import Icon from './Icons'
import OverlayScrollbar from './OverlayScrollbar'

interface Props {
  scopeKey: ActiveScope
  photos: Photo[]
  total: number
  loading: boolean
  /** 卡片最小边长（px）：Ctrl + 滚轮缩放 */
  cell: number
  onCellChange: (cell: number) => void
  onLoadMore: () => void
  onOpen: (index: number) => void
}

function PhotoGrid({
  scopeKey,
  photos,
  total,
  loading,
  cell,
  onCellChange,
  onLoadMore,
  onOpen
}: Props): React.JSX.Element {
  const sentinelRef = useRef<HTMLDivElement>(null)
  // 网格容器用 state 持有：它挂载 / 卸载时都要重新挂上监听
  const [grid, setGrid] = useState<HTMLDivElement | null>(null)
  // 仅当卡片 ID 序列变化时才触发重排测量，避免仅改星级/收藏引起全量 DOM 重排计算
  const layoutKey = useMemo(() => photos.map((p) => p.id).join(','), [photos])
  useGridReflow(grid, layoutKey, cell, onCellChange)

  // 切换总览或相册时滚动回顶部
  useEffect(() => {
    grid?.scrollTo({ top: 0 })
  }, [scopeKey, grid])

  useEffect(() => {
    const el = sentinelRef.current
    if (!el || !grid) return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries[0].isIntersecting) onLoadMore()
      },
      { root: grid, rootMargin: '400px' }
    )
    observer.observe(el)
    return () => observer.disconnect()
  }, [grid, onLoadMore])

  if (photos.length === 0 && !loading) {
    return (
      <div className="empty">
        <p>{total === 0 ? '暂无照片' : '已全部加载'}</p>
        {total === 0 && (
          <p className="empty-hint">点击相册名右侧的刷新按钮重新扫描，或先添加包含照片的文件夹</p>
        )}
      </div>
    )
  }

  return (
    <div className="grid-wrap">
      <div className="grid" ref={setGrid} style={{ '--cell': `${cell}px` } as CSSProperties}>
        {photos.map((p, i) => (
          <figure
            key={p.id}
            className="cell"
            data-id={p.id}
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
              src={p.thumbPath ? window.api.thumbUrl(p.thumbPath) : window.api.photoUrl(p.path)}
              alt={p.filename}
              loading="lazy"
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
        ))}
        <div ref={sentinelRef} className="sentinel" />
        {loading && <div className="loading">加载中…</div>}
        {!loading && photos.length >= total && total > 0 && (
          <div className="end-hint">已显示全部 {total} 张</div>
        )}
      </div>
      <OverlayScrollbar target={grid} />
    </div>
  )
}

export default PhotoGrid
