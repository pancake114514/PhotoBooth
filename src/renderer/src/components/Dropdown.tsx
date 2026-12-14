import { useEffect, useRef, useState } from 'react'
import Icon from './Icons'

export interface MenuOption<T extends string | number | null = number | null> {
  value: T
  label: string
}

interface Props<T extends string | number | null> {
  /** 按钮上显示的文字 */
  label: string
  options: MenuOption<T>[]
  /** 当前选中项 */
  value: T
  onChange: (value: T) => void
  /** 按钮是否高亮（表示当前有筛选生效） */
  active?: boolean
  disabled?: boolean
  title?: string
  /** 根节点附加类名（用于控制宽度等） */
  className?: string
  /** 紧凑模式：按钮只显示小箭头，不显示文字（文字只在弹出列表里） */
  compact?: boolean
}

/** 点击弹出的下拉菜单：胶囊按钮 + 弹出列表（点外部 / Esc / 选中后关闭） */
function Dropdown<T extends string | number | null>({
  label,
  options,
  value,
  onChange,
  active = false,
  disabled = false,
  title,
  className,
  compact = false
}: Props<T>): React.JSX.Element {
  const [open, setOpen] = useState(false)
  // 禁用时不显示菜单（例如切到地图视图后排序不再可用）
  const isOpen = open && !disabled
  const rootRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const popupRef = useRef<HTMLUListElement>(null)

  // 打开时把焦点移到选中项（没有选中项则移到第一项），方便键盘操作
  useEffect(() => {
    if (!isOpen) return
    const popup = popupRef.current
    const target =
      popup?.querySelector<HTMLButtonElement>('.menu-item.on') ??
      popup?.querySelector<HTMLButtonElement>('.menu-item')
    target?.focus()
  }, [isOpen])

  // 点击外部或按 Esc 关闭
  useEffect(() => {
    if (!isOpen) return
    const onPointerDown = (e: MouseEvent): void => {
      if (!rootRef.current?.contains(e.target as Node)) setOpen(false)
    }
    const onKeyDown = (e: KeyboardEvent): void => {
      if (e.key === 'Escape') {
        setOpen(false)
        triggerRef.current?.focus()
      }
    }
    document.addEventListener('mousedown', onPointerDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onPointerDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [isOpen])

  const onPopupKeyDown = (e: React.KeyboardEvent<HTMLUListElement>): void => {
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return
    e.preventDefault()
    const items = Array.from(e.currentTarget.querySelectorAll<HTMLButtonElement>('.menu-item'))
    const cur = items.indexOf(document.activeElement as HTMLButtonElement)
    const next = e.key === 'ArrowDown' ? Math.min(items.length - 1, cur + 1) : Math.max(0, cur - 1)
    items[next]?.focus()
  }

  return (
    <div className={className ? `menu ${className}` : 'menu'} ref={rootRef}>
      {compact ? (
        <button
          ref={triggerRef}
          type="button"
          className={`menu-chevron${active ? ' on' : ''}`}
          aria-haspopup="listbox"
          aria-expanded={isOpen}
          aria-label={label}
          disabled={disabled}
          title={title}
          onClick={() => setOpen((o) => !o)}
        >
          <Icon name="chevronDown" size={13} />
        </button>
      ) : (
        <button
          ref={triggerRef}
          type="button"
          className={`menu-btn${active ? ' on' : ''}`}
          aria-haspopup="listbox"
          aria-expanded={isOpen}
          disabled={disabled}
          title={title}
          onClick={() => setOpen((o) => !o)}
        >
          {label}
          <Icon name="chevronDown" size={13} />
        </button>
      )}
      {isOpen && (
        <ul className="menu-popup" role="listbox" ref={popupRef} onKeyDown={onPopupKeyDown}>
          {options.map((o) => (
            <li key={String(o.value)} role="presentation">
              <button
                type="button"
                role="option"
                aria-selected={value === o.value}
                className={`menu-item${value === o.value ? ' on' : ''}`}
                onClick={() => {
                  onChange(o.value)
                  setOpen(false)
                  triggerRef.current?.focus()
                }}
              >
                {o.label}
                {value === o.value && <Icon name="check" size={14} />}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}

export default Dropdown
