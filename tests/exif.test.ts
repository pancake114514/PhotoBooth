import { describe, expect, it } from 'vitest'
import {
  dmsToDecimal,
  findExifTiffOffsets,
  formatExposure,
  toDate,
  toFocalLength
} from '../src/main/exif'

describe('exif helpers', () => {
  it('formatExposure 正确处理常规快门与 0/负数边界', () => {
    expect(formatExposure(1 / 125)).toBe('1/125s')
    expect(formatExposure([1, 250])).toBe('1/250s')
    expect(formatExposure(2)).toBe('2s')
    expect(formatExposure(0)).toBeNull()
    expect(formatExposure(-0.5)).toBeNull()
    expect(formatExposure(null)).toBeNull()
  })

  it('toDate 正确处理有效/无效 Date 与 EXIF 字符串', () => {
    const valid = new Date('2026-05-01T12:00:00Z')
    expect(toDate(valid)).toBe(valid.getTime())
    expect(toDate(new Date(NaN))).toBeNull()
    expect(toDate('2024:01:02 10:20:30')).toBe(Date.parse('2024/01/02 10:20:30'))
    expect(toDate('not-a-date')).toBeNull()
    expect(toDate({ toDate: () => valid })).toBe(valid.getTime())
    expect(toDate({ toDate: () => new Date(NaN) })).toBeNull()
  })

  it('dmsToDecimal 正确转换南北纬与东西经（兼容大小写与空字符）', () => {
    expect(dmsToDecimal([39, 54, 15], 'N')).toBeCloseTo(39.9041667, 5)
    expect(dmsToDecimal([33, 52, 7], 'S')).toBeCloseTo(-33.8686111, 5)
    expect(dmsToDecimal([122, 25, 9], 'w\0')).toBeCloseTo(-122.4191667, 5)
    expect(dmsToDecimal([1, 2], 'N')).toBeNull()
    expect(dmsToDecimal(['bad', 0, 0], 'N')).toBeNull()
  })

  it('findExifTiffOffsets 可从含 ftypheix 等自定义容器头中定位多个内嵌 TIFF EXIF 块', () => {
    const fakeHeix = Buffer.concat([
      Buffer.from('000000206674797068656978', 'hex'), // ftypheix header
      Buffer.from('Exif\0\0'), // 元数据表里的假字符串（后无 MM/II）
      Buffer.alloc(32),
      Buffer.from([0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x4d, 0x4d, 0x00, 0x2a]), // MM*
      Buffer.alloc(16),
      Buffer.from([0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x49, 0x49, 0x2a, 0x00]) // II*
    ])
    const offsets = findExifTiffOffsets(fakeHeix)
    expect(offsets).toHaveLength(2)
    expect(fakeHeix.subarray(offsets[0], offsets[0] + 4)).toEqual(
      Buffer.from([0x4d, 0x4d, 0x00, 0x2a])
    )
    expect(fakeHeix.subarray(offsets[1], offsets[1] + 4)).toEqual(
      Buffer.from([0x49, 0x49, 0x2a, 0x00])
    )
  })

  it('toFocalLength 保留小数焦距并拒绝非正值', () => {
    expect(toFocalLength(4.25)).toBe(4.25)
    expect(toFocalLength([53, 2])).toBe(26.5)
    expect(toFocalLength(50)).toBe(50)
    expect(toFocalLength(0)).toBeNull()
    expect(toFocalLength(-10)).toBeNull()
  })
})
