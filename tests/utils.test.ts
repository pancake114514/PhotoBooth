import { describe, expect, it } from 'vitest'
import { wgs84ToGcj02 } from '../src/renderer/src/utils/coord'
import { formatBytes, formatDate, formatDateTime } from '../src/renderer/src/utils/format'

describe('coord & format utils', () => {
  it('wgs84ToGcj02 对境内坐标纠偏、对境外坐标原样返回', () => {
    const [bjLng, bjLat] = wgs84ToGcj02(116.3912757, 39.906217)
    expect(bjLng).not.toBe(116.3912757)
    expect(bjLat).not.toBe(39.906217)
    expect(Math.abs(bjLng - 116.3912757)).toBeLessThan(0.01)
    expect(Math.abs(bjLat - 39.906217)).toBeLessThan(0.01)

    // 伦敦（境外）保持不变
    expect(wgs84ToGcj02(-0.1276, 51.5072)).toEqual([-0.1276, 51.5072])
  })

  it('formatDate / formatDateTime / formatBytes 输出预期格式', () => {
    const ts = new Date(2026, 4, 9, 8, 5, 3).getTime()
    expect(formatDate(ts)).toBe('2026-05-09')
    expect(formatDateTime(ts)).toBe('2026-05-09 08:05:03')
    expect(formatBytes(null)).toBe('—')
    expect(formatBytes(512)).toBe('512 B')
    expect(formatBytes(2048)).toBe('2.0 KB')
    expect(formatBytes(3 * 1024 * 1024)).toBe('3.0 MB')
    expect(formatBytes(2 * 1024 * 1024 * 1024)).toBe('2.00 GB')
  })
})
