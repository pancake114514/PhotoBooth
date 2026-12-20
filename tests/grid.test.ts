import { describe, expect, it } from 'vitest'
import {
  CELL_MAX,
  CELL_MIN,
  GRID_GAP,
  clampCell,
  computeGridMetrics,
  computeVirtualRange
} from '../src/renderer/src/hooks/useGridReflow'

describe('virtual grid geometry', () => {
  it('clampCell 将卡片边长限制在合法范围内并取整', () => {
    expect(clampCell(10)).toBe(CELL_MIN)
    expect(clampCell(999)).toBe(CELL_MAX)
    expect(clampCell(150.6)).toBe(151)
  })

  it('computeGridMetrics 精确匹配 2px 密铺左右对称边距', () => {
    const m = computeGridMetrics(1000, 132, GRID_GAP)
    expect(m.cols).toBe(7)
    // 最后一列右边缘 + 右侧 2px 细缝应严格等于容器宽度 1000
    const rightEdge = GRID_GAP + (m.cols - 1) * m.stride + m.tileSize + GRID_GAP
    expect(rightEdge).toBeCloseTo(1000, 5)
  })

  it('computeVirtualRange 在万张相册下只渲染视口及缓冲行，维持恒定 DOM 数量', () => {
    const m = computeGridMetrics(1200, 132, GRID_GAP)
    const range = computeVirtualRange(17062, m, 50000, 800, 4)
    expect(range.totalRows).toBe(Math.ceil(17062 / m.cols))
    expect(range.startIndex).toBeGreaterThan(0)
    expect(range.endIndex).toBeLessThan(17062)
    // 可见行数 + 上下各 4 行缓冲，总 DOM 节点应远小于 200
    expect(range.endIndex - range.startIndex).toBeLessThan(200)
  })

  it('列表骤减时自动夹紧 scrollTop，不会产生空窗口', () => {
    const m = computeGridMetrics(1000, 132, GRID_GAP)
    const range = computeVirtualRange(5, m, 99999, 800, 4)
    expect(range.startIndex).toBe(0)
    expect(range.endIndex).toBe(5)
    expect(range.totalRows).toBe(1)
  })
})
