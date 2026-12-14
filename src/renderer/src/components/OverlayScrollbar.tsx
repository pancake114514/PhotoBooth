import { useCallback, useEffect, useRef, useState } from 'react'

/** 滚动或移出后多久自动淡出（ms） */
const HIDE_DELAY = 1000
/** 滑块最小高度（px），防止照片极多时滑块过短难以抓取 */
const MIN_THUMB = 32

interface Props {
  /** 被监听的可滚动容器；未挂载时传 null */
  target: HTMLElement | null
}

/**
 * 悬浮半透明滚动条：叠在容器最右侧上方，不占用布局宽度，避免内容区右侧出现空隙或跳变。
 * 滚动或鼠标靠近右缘时浮现，静止后自动淡出；支持拖拽滑块和点击轨道跳转。
 */
function OverlayScrollbar({ target }: Props): React.JSX.Element | null {
  const [scrollable, setScrollable] = useState(false)
  const [visible, setVisible] = useState(false)
  const [dragging, setDragging] = useState(false)

  const trackRef = useRef<HTMLDivElement>(null)
  const thumbRef = useRef<HTMLDivElement>(null)
  const hideTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null)
  const hoveringRef = useRef(false)
  const draggingRef = useRef(false)
  const dragStartRef = useRef<{ y: number; scrollTop: number } | null>(null)
  const thumbHRef = useRef(MIN_THUMB)

  const clearHideTimer = useCallback((): void => {
    if (hideTimerRef.current != null) {
      clearTimeout(hideTimerRef.current)
      hideTimerRef.current = null
    }
  }, [])

  const scheduleHide = useCallback((): void => {
    clearHideTimer()
    hideTimerRef.current = setTimeout(() => {
      if (!hoveringRef.current && !draggingRef.current) {
        setVisible(false)
      }
    }, HIDE_DELAY)
  }, [clearHideTimer])

  const reveal = useCallback((): void => {
    setVisible(true)
    if (!hoveringRef.current && !draggingRef.current) {
      scheduleHide()
    } else {
      clearHideTimer()
    }
  }, [clearHideTimer, scheduleHide])

  /** 同步滑块高度与位置（直接更新 DOM 样式，避免滚动时逐帧触发 React 重渲染） */
  const syncThumb = useCallback((el: HTMLElement): boolean => {
    const { scrollTop, scrollHeight, clientHeight } = el
    const maxScroll = scrollHeight - clientHeight
    const canScroll = maxScroll > 1
    if (!canScroll) return false

    const track = trackRef.current
    const thumb = thumbRef.current
    if (!track || !thumb) return true

    const trackH = track.clientHeight
    if (trackH <= 0) return true

    const thumbH = Math.max(
      MIN_THUMB,
      Math.min(trackH, Math.round((clientHeight / scrollHeight) * trackH))
    )
    thumbHRef.current = thumbH
    const maxThumbTop = Math.max(0, trackH - thumbH)
    const thumbTop = maxScroll > 0 ? (scrollTop / maxScroll) * maxThumbTop : 0
    thumb.style.height = `${thumbH}px`
    thumb.style.transform = `translateY(${thumbTop}px)`
    return true
  }, [])

  // 监听目标容器滚动、尺寸与内容变化
  useEffect(() => {
    if (!target) return
    let rafId = 0

    const update = (): void => {
      const canScroll = syncThumb(target)
      setScrollable(canScroll)
      if (!canScroll) {
        clearHideTimer()
        setVisible(false)
      }
    }

    const scheduleUpdate = (): void => {
      if (rafId) cancelAnimationFrame(rafId)
      rafId = requestAnimationFrame(() => {
        rafId = 0
        update()
      })
    }

    const onScroll = (): void => {
      const canScroll = syncThumb(target)
      setScrollable(canScroll)
      if (canScroll) reveal()
    }

    target.addEventListener('scroll', onScroll, { passive: true })
    const ro = new ResizeObserver(scheduleUpdate)
    ro.observe(target)
    const mo = new MutationObserver(scheduleUpdate)
    mo.observe(target, { childList: true, attributes: true, attributeFilter: ['style'] })
    scheduleUpdate()

    return () => {
      if (rafId) cancelAnimationFrame(rafId)
      target.removeEventListener('scroll', onScroll)
      ro.disconnect()
      mo.disconnect()
      clearHideTimer()
      hoveringRef.current = false
      draggingRef.current = false
      dragStartRef.current = null
    }
  }, [target, syncThumb, reveal, clearHideTimer])

  // scrollable 从 false 切回 true、DOM 刚挂载出 track/thumb 后补同步一次位置
  useEffect(() => {
    if (!scrollable || !target) return
    const raf = requestAnimationFrame(() => {
      syncThumb(target)
    })
    return () => cancelAnimationFrame(raf)
  }, [scrollable, target, syncThumb])

  if (!target || !scrollable) return null

  const onTrackPointerDown = (e: React.PointerEvent<HTMLDivElement>): void => {
    if (e.button !== 0 || e.target !== trackRef.current) return
    const track = trackRef.current
    if (!track) return
    e.preventDefault()
    const rect = track.getBoundingClientRect()
    const clickY = e.clientY - rect.top
    const maxThumbTop = Math.max(1, track.clientHeight - thumbHRef.current)
    const ratio = Math.max(0, Math.min(1, (clickY - thumbHRef.current / 2) / maxThumbTop))
    const maxScroll = Math.max(0, target.scrollHeight - target.clientHeight)
    target.scrollTo({ top: ratio * maxScroll })
    reveal()
  }

  const onThumbPointerDown = (e: React.PointerEvent<HTMLDivElement>): void => {
    if (e.button !== 0) return
    e.preventDefault()
    e.stopPropagation()
    e.currentTarget.setPointerCapture(e.pointerId)
    draggingRef.current = true
    setDragging(true)
    setVisible(true)
    clearHideTimer()
    dragStartRef.current = { y: e.clientY, scrollTop: target.scrollTop }
  }

  const onThumbPointerMove = (e: React.PointerEvent<HTMLDivElement>): void => {
    const start = dragStartRef.current
    const track = trackRef.current
    if (!start || !track) return
    e.preventDefault()
    const maxScroll = target.scrollHeight - target.clientHeight
    const maxThumbTop = track.clientHeight - thumbHRef.current
    if (maxScroll <= 0 || maxThumbTop <= 0) return
    const deltaY = e.clientY - start.y
    target.scrollTo({ top: start.scrollTop + (deltaY / maxThumbTop) * maxScroll })
  }

  const onThumbPointerEnd = (e: React.PointerEvent<HTMLDivElement>): void => {
    if (!draggingRef.current) return
    if (e.currentTarget.hasPointerCapture(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId)
    }
    draggingRef.current = false
    dragStartRef.current = null
    setDragging(false)
    if (!hoveringRef.current) scheduleHide()
  }

  return (
    <div
      ref={trackRef}
      className={`overlay-scrollbar${visible ? ' visible' : ''}${dragging ? ' dragging' : ''}`}
      aria-hidden="true"
      onPointerEnter={() => {
        hoveringRef.current = true
        clearHideTimer()
        setVisible(true)
      }}
      onPointerLeave={() => {
        hoveringRef.current = false
        if (!draggingRef.current) scheduleHide()
      }}
      onPointerDown={onTrackPointerDown}
    >
      <div
        ref={thumbRef}
        className="overlay-scrollbar-thumb"
        onPointerDown={onThumbPointerDown}
        onPointerMove={onThumbPointerMove}
        onPointerUp={onThumbPointerEnd}
        onPointerCancel={onThumbPointerEnd}
      />
    </div>
  )
}

export default OverlayScrollbar
