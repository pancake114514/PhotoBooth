import { join } from 'path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import {
  addFolder,
  closeDb,
  countPhotos,
  findNestedFolderConflict,
  flushScanBatch,
  hasFolderPath,
  hasPhotoPath,
  initDb,
  listGpsPhotos,
  listPhotos,
  removeFolder,
  scanAbort,
  scanBegin,
  scanEnd,
  updateFavorite,
  updateRating,
  type PhotoRecord
} from '../src/main/db'

function makePhoto(
  folderId: number,
  path: string,
  overrides: Partial<PhotoRecord> = {}
): PhotoRecord {
  const filename = path.split(/[\\/]/).pop() ?? 'img.jpg'
  return {
    folderId,
    path,
    filename,
    size: 1024,
    mtime: 1700000000000,
    width: 1200,
    height: 1600,
    format: 'jpg',
    thumbPath: 'a'.repeat(40) + '.jpg',
    takenAt: 1700000000000,
    make: 'Apple',
    model: 'iPhone',
    lens: null,
    fnumber: 1.8,
    iso: 100,
    exposure: '1/120s',
    focalLength: 4.25,
    gpsLat: null,
    gpsLng: null,
    gpsAlt: null,
    ...overrides
  }
}

describe('db module', () => {
  beforeEach(() => {
    initDb(':memory:')
  })

  afterEach(() => {
    closeDb()
  })

  it('支持路径归属校验与外键级联删除', () => {
    const dir = join('/photos', 'trip')
    const folder = addFolder(dir, 'trip')
    const p1 = join(dir, 'a.jpg')
    scanBegin(folder.id)
    flushScanBatch(folder.id, [makePhoto(folder.id, p1)], [p1])
    scanEnd(folder.id)

    expect(hasFolderPath(dir)).toBe(true)
    expect(hasFolderPath('/photos/other')).toBe(false)
    expect(hasPhotoPath(p1)).toBe(true)
    expect(countPhotos(folder.id)).toBe(1)

    const removed = removeFolder(folder.id)
    expect(removed).toEqual([p1])
    expect(hasFolderPath(dir)).toBe(false)
    expect(hasPhotoPath(p1)).toBe(false)
    expect(countPhotos(folder.id)).toBe(0)
  })

  it('检测父子嵌套相册冲突，同时允许完全相同路径与兄弟目录', () => {
    const parent = join('/photos', '2026')
    const child = join(parent, 'summer')
    const sibling = join('/photos', '2026-backup')
    addFolder(parent, '2026')

    expect(findNestedFolderConflict(parent)).toBeNull()
    expect(findNestedFolderConflict(sibling)).toBeNull()
    expect(findNestedFolderConflict(child)?.kind).toBe('ancestor')

    const nestedRoot = join('/photos')
    expect(findNestedFolderConflict(nestedRoot)?.kind).toBe('descendant')
  })

  it('listPhotos 拒绝非法 sortBy、仅按文件名搜索并保留小数焦距', () => {
    const dir = join('/Users/alice/Pictures', 'album')
    const folder = addFolder(dir, 'album')
    const p1 = join(dir, 'sunset.jpg')
    const p2 = join(dir, 'mountain.jpg')
    scanBegin(folder.id)
    flushScanBatch(
      folder.id,
      [
        makePhoto(folder.id, p1, { takenAt: 2000, focalLength: 4.25, gpsLat: 39.9, gpsLng: 116.4 }),
        makePhoto(folder.id, p2, { takenAt: 1000, focalLength: 26.5 })
      ],
      [p1, p2]
    )
    scanEnd(folder.id)

    // 非法 sortBy 回退默认排序而不抛 SQL 错误
    const safePage = listPhotos(folder.id, -10, 50, {
      sortBy: 'toString' as unknown as 'taken_desc'
    })
    expect(safePage.total).toBe(2)
    expect(safePage.photos[0].filename).toBe('sunset.jpg')
    expect(safePage.photos[0].focalLength).toBe(4.25)

    // 搜索父目录名 "Pictures" 不应误匹配文件
    expect(listPhotos(folder.id, 0, 50, { search: 'Pictures' }).total).toBe(0)
    expect(listPhotos(folder.id, 0, 50, { search: 'sun' }).total).toBe(1)

    // 收藏 + 星级筛选叠加与 GPS 列表
    const sunsetId = safePage.photos[0].id
    updateFavorite(sunsetId, true)
    updateRating(sunsetId, 5)
    expect(listPhotos(folder.id, 0, 50, { favoriteOnly: true, exactRating: 5 }).total).toBe(1)
    const gps = listGpsPhotos(folder.id)
    expect(gps.total).toBe(2)
    expect(gps.photos).toHaveLength(1)
  })

  it('scanEnd 清理消失照片，scanAbort 不误删现有记录', () => {
    const dir = join('/photos', 'album')
    const folder = addFolder(dir, 'album')
    const p1 = join(dir, '1.jpg')
    const p2 = join(dir, '2.jpg')

    scanBegin(folder.id)
    flushScanBatch(folder.id, [makePhoto(folder.id, p1), makePhoto(folder.id, p2)], [p1, p2])
    expect(scanEnd(folder.id)).toEqual([])
    expect(countPhotos(folder.id)).toBe(2)

    // 中途取消扫描不应删除未扫描到的 p2
    scanBegin(folder.id)
    flushScanBatch(folder.id, [], [p1])
    scanAbort(folder.id)
    expect(countPhotos(folder.id)).toBe(2)

    // 完整扫描仅保留 p1，清理消失的 p2
    scanBegin(folder.id)
    flushScanBatch(folder.id, [], [p1])
    expect(scanEnd(folder.id)).toEqual([p2])
    expect(countPhotos(folder.id)).toBe(1)
  })
})
