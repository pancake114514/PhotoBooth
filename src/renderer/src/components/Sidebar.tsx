import type { ActiveScope, Folder, ScanProgress } from '../../../shared/types'
import Icon from './Icons'

interface Props {
  folders: Folder[]
  activeScope: ActiveScope
  scanMap: Record<number, ScanProgress>
  collapsed: boolean
  onSelect: (scope: 'all' | number) => void
  onAdd: () => void
  onRemove: (id: number) => void
  onExpand: () => void
  onCancelScan: (id: number) => void
  onOpenSettings: () => void
}

function Sidebar({
  folders,
  activeScope,
  scanMap,
  collapsed,
  onSelect,
  onAdd,
  onRemove,
  onExpand,
  onCancelScan,
  onOpenSettings
}: Props): React.JSX.Element {
  if (collapsed) {
    return (
      <aside className="sidebar sidebar-collapsed" title="展开相册" onClick={onExpand}>
        <span className="sidebar-collapsed-expand">
          <Icon name="chevronRight" size={18} />
        </span>
        <button
          type="button"
          className="btn-icon sidebar-collapsed-settings"
          title="设置"
          aria-label="设置"
          onClick={(e) => {
            e.stopPropagation()
            onOpenSettings()
          }}
        >
          <Icon name="settings" size={16} />
        </button>
      </aside>
    )
  }

  const totalPhotos = folders.reduce((sum, f) => sum + f.photoCount, 0)

  return (
    <aside className="sidebar">
      <div className="sidebar-header">
        <span className="sidebar-title">相册</span>
        <button className="btn-icon" title="添加文件夹" onClick={onAdd}>
          <Icon name="plus" size={17} />
        </button>
      </div>
      <ul className="folder-list">
        {folders.length === 0 && (
          <li className="folder-empty">
            <p>还没有照片文件夹</p>
            <button className="btn" onClick={onAdd}>
              <Icon name="plus" size={15} />
              添加第一个文件夹
            </button>
          </li>
        )}
        {folders.length > 0 && (
          <>
            <li
              className={`folder-item folder-overview${activeScope === 'all' ? ' active' : ''}`}
              onClick={() => onSelect('all')}
            >
              <span className="folder-ic">
                <Icon name="grid" size={16} />
              </span>
              <span className="folder-text">
                <span className="folder-name">全部照片</span>
              </span>
              <span className="folder-meta">
                <span className="folder-count-static">{totalPhotos} 张</span>
              </span>
            </li>
            <li className="folder-divider" aria-hidden="true" />
          </>
        )}
        {folders.map((f) => {
          const scan = scanMap[f.id]
          const scanning = scan != null && (scan.phase === 'walking' || scan.phase === 'processing')
          // 扫描中（含 walking 阶段）隐藏移除按钮并显示取消按钮，避免并发删相册冲突
          const percent =
            scanning && scan.total > 0 ? Math.round((scan.done / scan.total) * 100) : null
          return (
            <li
              key={f.id}
              className={`folder-item${f.id === activeScope ? ' active' : ''}`}
              onClick={() => onSelect(f.id)}
              onContextMenu={(e) => {
                e.preventDefault()
                void window.api.folders.showContextMenu(f.path, e.clientX, e.clientY)
              }}
            >
              <span className="folder-ic">
                <Icon name="folder" size={17} />
              </span>
              <span className="folder-text">
                <span className="folder-name">{f.name}</span>
                {percent != null && (
                  <span className="folder-progress">
                    <span style={{ width: `${percent}%` }} />
                  </span>
                )}
              </span>
              <span className="folder-meta">
                {scanning ? (
                  <>
                    {percent != null ? `${percent}%` : '扫描中'}
                    <button
                      className="btn-icon folder-cancel"
                      title="取消扫描"
                      onClick={(e) => {
                        e.stopPropagation()
                        onCancelScan(f.id)
                      }}
                    >
                      <Icon name="x" size={12} />
                    </button>
                  </>
                ) : (
                  <span className="folder-count">{f.photoCount} 张</span>
                )}
              </span>
              {!scanning && (
                <button
                  className="btn-icon folder-remove"
                  title="移除文件夹"
                  onClick={(e) => {
                    e.stopPropagation()
                    onRemove(f.id)
                  }}
                >
                  <Icon name="x" size={14} />
                </button>
              )}
            </li>
          )
        })}
      </ul>
      <div className="sidebar-footer">
        <button type="button" className="sidebar-footer-btn" onClick={onOpenSettings}>
          <Icon name="settings" size={16} />
          <span>设置</span>
        </button>
      </div>
    </aside>
  )
}

export default Sidebar
