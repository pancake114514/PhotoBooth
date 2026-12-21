import { join } from 'path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import {
  addFolder,
  closeDb,
  countPhotos,
  exportUserMeta,
  findNestedFolderConflict,
  flushScanBatch,
  hasFolderPath,
  hasPhotoPath,
  importUserMeta,
  initDb,
  listGpsPhotos,
  listPhotos,
  parseBackupPayload,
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

  it('支持评分与收藏的导出、备份校验与批量恢复', () => {
    const dir = join('/photos', 'backup-test')
    const folder = addFolder(dir, 'backup-test')
    const p1 = join(dir, 'a.jpg')
    const p2 = join(dir, 'b.jpg')
    const missing = join(dir, 'not-indexed.jpg')

    scanBegin(folder.id)
    flushScanBatch(folder.id, [makePhoto(folder.id, p1), makePhoto(folder.id, p2)], [p1, p2])
    scanEnd(folder.id)

    const { photos } = listPhotos(folder.id, 0, 10, { sortBy: 'filename' })
    updateRating(photos[0].id, 4)
    updateFavorite(photos[0].id, true)

    const exported = exportUserMeta()
    expect(exported).toEqual([{ path: p1, filename: 'a.jpg', rating: 4, favorite: true }])

    // 校验非法备份结构
    expect('error' in parseBackupPayload(null)).toBe(true)
    expect('error' in parseBackupPayload({ version: 2, items: [] })).toBe(true)

    // 校验并导入备份（含未索引路径与越界评分）
    const parsed = parseBackupPayload({
      version: 1,
      items: [
        { path: p2, rating: 9, favorite: 1 },
        { path: missing, rating: 3, favorite: false },
        { path: '', rating: 2, favorite: true }
      ]
    })
    expect('error' in parsed).toBe(false)
    if (!('error' in parsed)) {
      const res = importUserMeta(parsed.items)
      expect(res).toEqual({ matched: 1, total: 2 })
      const updated = listPhotos(folder.id, 0, 10, { sortBy: 'filename' }).photos[1]
      expect(updated.rating).toBe(5)
      expect(updated.favorite).toBe(1)
    }
  })

  it('总览模式（folderId=null）跨相册按 COALESCE(taken_at, mtime) 混排并支持地图聚合与筛选', () => {
    const dirA = join('/photos', 'albumA')
    const dirB = join('/photos', 'albumB')
    const fA = addFolder(dirA, 'albumA')
    const fB = addFolder(dirB, 'albumB')

    const a1 = join(dirA, 'a-new.jpg')
    const a2 = join(dirA, 'a-old.jpg')
    const b1 = join(dirB, 'b-no-exif.jpg')
    const b2 = join(dirB, 'b-mid.jpg')

    scanBegin(fA.id)
    flushScanBatch(
      fA.id,
      [
        makePhoto(fA.id, a1, { takenAt: 3000, mtime: 100, gpsLat: 39.9, gpsLng: 116.4 }),
        makePhoto(fA.id, a2, { takenAt: 1000, mtime: 9000 })
      ],
      [a1, a2]
    )
    scanEnd(fA.id)

    scanBegin(fB.id)
    flushScanBatch(
      fB.id,
      [
        // 无 EXIF 拍摄时间，应按 mtime=2500 排在 3000 与 2000 之间
        makePhoto(fB.id, b1, { takenAt: null, mtime: 2500 }),
        makePhoto(fB.id, b2, { takenAt: 2000, mtime: 500, gpsLat: 31.2, gpsLng: 121.4 })
      ],
      [b1, b2]
    )
    scanEnd(fB.id)

    const desc = listPhotos(null, 0, 10, { sortBy: 'taken_desc' })
    expect(desc.total).toBe(4)
    expect(desc.photos.map((p) => p.filename)).toEqual([
      'a-new.jpg',
      'b-no-exif.jpg',
      'b-mid.jpg',
      'a-old.jpg'
    ])

    const asc = listPhotos(null, 0, 10, { sortBy: 'taken_asc' })
    expect(asc.photos.map((p) => p.filename)).toEqual([
      'a-old.jpg',
      'b-mid.jpg',
      'b-no-exif.jpg',
      'a-new.jpg'
    ])

    // 跨相册筛选（收藏 + 星级）
    updateFavorite(desc.photos[0].id, true)
    updateRating(desc.photos[0].id, 5)
    updateFavorite(desc.photos[2].id, true)
    updateRating(desc.photos[2].id, 3)
    const favHigh = listPhotos(null, 0, 10, { favoriteOnly: true, minRating: 4 })
    expect(favHigh.total).toBe(1)
    expect(favHigh.photos[0].filename).toBe('a-new.jpg')

    // 跨相册地图 GPS 聚合
    const gpsAll = listGpsPhotos(null)
    expect(gpsAll.total).toBe(4)
    expect(gpsAll.photos.map((p) => p.filename).sort()).toEqual(['a-new.jpg', 'b-mid.jpg'])

    // 增量扫描仅回填历史缺失 EXIF/GPS，保留原缩略图与用户评分收藏
    scanBegin(fB.id)
    flushScanBatch(
      fB.id,
      [],
      [b1, b2],
      [
        {
          path: b1,
          takenAt: 2600,
          make: 'Apple',
          model: 'iPhone Air',
          lens: 'iPhone Air back camera',
          fnumber: 1.6,
          iso: 50,
          exposure: '1/1000s',
          focalLength: 5.96,
          gpsLat: 30.644,
          gpsLng: 114.188,
          gpsAlt: 10
        }
      ]
    )
    scanEnd(fB.id)
    const gpsAfter = listGpsPhotos(null)
    expect(gpsAfter.photos.map((p) => p.filename).sort()).toEqual([
      'a-new.jpg',
      'b-mid.jpg',
      'b-no-exif.jpg'
    ])
  })
})
