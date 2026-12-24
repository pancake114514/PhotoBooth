import Database from 'better-sqlite3'
import { isAbsolute, relative, resolve } from 'path'
import type {
  Folder,
  GpsPhotoList,
  Photo,
  PhotoListOptions,
  PhotoPage,
  SortBy
} from '../shared/types'

let db: Database.Database

const SCHEMA = `
CREATE TABLE IF NOT EXISTS folders (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  path TEXT NOT NULL UNIQUE,
  name TEXT NOT NULL,
  added_at INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS photos (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  folder_id INTEGER NOT NULL REFERENCES folders(id) ON DELETE CASCADE,
  path TEXT NOT NULL UNIQUE,
  filename TEXT NOT NULL,
  size INTEGER,
  mtime INTEGER,
  width INTEGER,
  height INTEGER,
  format TEXT,
  thumb_path TEXT,
  taken_at INTEGER,
  make TEXT,
  model TEXT,
  lens TEXT,
  fnumber REAL,
  iso INTEGER,
  exposure TEXT,
  focal_length REAL,
  gps_lat REAL,
  gps_lng REAL,
  gps_alt REAL,
  rating INTEGER NOT NULL DEFAULT 0,
  favorite INTEGER NOT NULL DEFAULT 0,
  created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_photos_folder ON photos(folder_id);
CREATE INDEX IF NOT EXISTS idx_photos_taken ON photos(taken_at);
CREATE INDEX IF NOT EXISTS idx_photos_folder_taken ON photos(folder_id, taken_at DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_photos_effective_time ON photos(COALESCE(taken_at, mtime) DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_photos_folder_effective_time ON photos(folder_id, COALESCE(taken_at, mtime) DESC, id DESC);
CREATE INDEX IF NOT EXISTS idx_photos_folder_name ON photos(folder_id, filename COLLATE NOCASE, id);
CREATE INDEX IF NOT EXISTS idx_photos_thumb_path ON photos(thumb_path);
CREATE INDEX IF NOT EXISTS idx_photos_gps ON photos(gps_lat, gps_lng);
CREATE INDEX IF NOT EXISTS idx_photos_rating ON photos(rating, favorite);
`

const SCHEMA_VERSION = 3

export function initDb(dbPath: string): void {
  db = new Database(dbPath)
  db.pragma('journal_mode = WAL')
  db.pragma('foreign_keys = ON')
  db.pragma('temp_store = MEMORY')
  db.pragma('cache_size = -32000')
  db.pragma('mmap_size = 268435456')
  db.exec(SCHEMA)
  const currentVersion = db.pragma('user_version', { simple: true }) as number
  if (currentVersion < SCHEMA_VERSION) {
    db.pragma(`user_version = ${SCHEMA_VERSION}`)
  }
}

export function closeDb(): void {
  db?.close()
}

// ---------- folders ----------

const FOLDER_SQL = `SELECT f.id, f.path, f.name,
        (SELECT COUNT(*) FROM photos p WHERE p.folder_id = f.id) AS photoCount
 FROM folders f`

/** 运行时校验行是否为合法 Folder 对象 */
function asFolder(row: unknown): Folder | null {
  if (!row || typeof row !== 'object') return null
  const r = row as Record<string, unknown>
  if (typeof r.id !== 'number' || typeof r.path !== 'string' || typeof r.name !== 'string')
    return null
  return {
    id: r.id,
    path: r.path,
    name: r.name,
    photoCount: typeof r.photoCount === 'number' ? r.photoCount : 0
  }
}

export function listFolders(): Folder[] {
  return db
    .prepare(`${FOLDER_SQL} ORDER BY f.added_at`)
    .all()
    .map(asFolder)
    .filter((f): f is Folder => f !== null)
}

export function getFolder(id: number): Folder | null {
  return asFolder(db.prepare(`${FOLDER_SQL} WHERE f.id = ?`).get(id))
}

export function hasFolderPath(path: string): boolean {
  return db.prepare('SELECT 1 FROM folders WHERE path = ? LIMIT 1').get(path) != null
}

export function hasPhotoPath(path: string): boolean {
  return db.prepare('SELECT 1 FROM photos WHERE path = ? LIMIT 1').get(path) != null
}

function normForCompare(p: string): string {
  const abs = resolve(p)
  return process.platform === 'win32' ? abs.toLowerCase() : abs
}

/** 判断 child 是否严格位于 parent 目录之下 */
function isStrictSubPath(child: string, parent: string): boolean {
  const rel = relative(normForCompare(parent), normForCompare(child))
  return rel !== '' && !rel.startsWith('..') && !isAbsolute(rel)
}

/**
 * 检查待添加目录是否与已有相册存在父子嵌套冲突（避免 photos.path UNIQUE 互相抢占归属）。
 * 若路径与已有相册完全一致则不视为冲突（由 addFolder 复用原相册）。
 */
export function findNestedFolderConflict(
  dirPath: string
): { kind: 'ancestor' | 'descendant'; folder: Folder } | null {
  for (const folder of listFolders()) {
    if (isStrictSubPath(dirPath, folder.path)) {
      return { kind: 'ancestor', folder }
    }
    if (isStrictSubPath(folder.path, dirPath)) {
      return { kind: 'descendant', folder }
    }
  }
  return null
}

export function addFolder(path: string, name: string): Folder {
  db.prepare('INSERT OR IGNORE INTO folders (path, name, added_at) VALUES (?, ?, ?)').run(
    path,
    name,
    Date.now()
  )
  const row = db.prepare('SELECT id FROM folders WHERE path = ?').get(path) as { id: number }
  return getFolder(row.id)!
}

export function removeFolder(id: number): string[] {
  const tx = db.transaction((folderId: number): string[] => {
    // 先取出该文件夹全部照片路径（删除记录后用于清理对应缓存文件）
    const rows = db.prepare('SELECT path FROM photos WHERE folder_id = ?').all(folderId) as Array<{
      path: string
    }>
    db.prepare('DELETE FROM folders WHERE id = ?').run(folderId)
    return rows.map((r) => r.path)
  })
  return tx(id)
}

// ---------- photos ----------

const PHOTO_COLUMNS = `id, folder_id AS folderId, path, filename, size, mtime, width, height,
  format, thumb_path AS thumbPath, taken_at AS takenAt, make, model, lens, fnumber, iso,
  exposure, focal_length AS focalLength, gps_lat AS gpsLat, gps_lng AS gpsLng,
  gps_alt AS gpsAlt, rating, favorite`

/** LIKE 通配符转义 */
function escapeLike(s: string): string {
  return s.replace(/[\\%_]/g, (m) => '\\' + m)
}

/** 追加搜索条件（文件名模糊匹配，与 UI 搜索框提示一致） */
function pushSearchClause(where: string[], params: Array<string | number>, search?: string): void {
  if (!search || !search.trim()) return
  const like = `%${escapeLike(search.trim())}%`
  where.push(`filename LIKE ? ESCAPE '\\'`)
  params.push(like)
}

/** 构建过滤/搜索 WHERE 子句和参数（listPhotos 和 listGpsPhotos 共用；folderId 为 null 表示全部相册总览） */
function buildFilterWhere(
  folderId: number | null,
  opts: PhotoListOptions
): { whereSql: string; params: Array<string | number> } {
  const where: string[] = []
  const params: Array<string | number> = []
  if (folderId != null) {
    where.push('folder_id = ?')
    params.push(folderId)
  }
  if (opts.favoriteOnly) {
    where.push('favorite = 1')
  }
  if (opts.exactRating != null) {
    // 精确星级：只显示恰好该星数的照片
    where.push('rating = ?')
    params.push(opts.exactRating)
  } else if (opts.minRating != null) {
    where.push('rating >= ?')
    params.push(opts.minRating)
  }
  pushSearchClause(where, params, opts.search)
  return { whereSql: where.length > 0 ? where.join(' AND ') : '1 = 1', params }
}

/** 运行时校验行是否为合法 Photo 对象 */
function asPhoto(row: unknown): Photo | null {
  if (!row || typeof row !== 'object') return null
  const r = row as Record<string, unknown>
  if (typeof r.id !== 'number' || typeof r.path !== 'string') return null
  return row as Photo
}

function asPhotos(rows: unknown[]): Photo[] {
  return rows.map(asPhoto).filter((p): p is Photo => p !== null)
}

export function listPhotos(
  folderId: number | null,
  offset: number,
  limit: number,
  opts: PhotoListOptions = {}
): PhotoPage {
  const safeOffset = Number.isFinite(offset) ? Math.max(0, Math.floor(offset)) : 0
  const safeLimit = Number.isFinite(limit) ? Math.min(1000, Math.max(1, Math.floor(limit))) : 120
  const { whereSql, params } = buildFilterWhere(folderId, opts)
  const orderMap: Record<SortBy, string> = {
    taken_desc: 'COALESCE(taken_at, mtime) DESC, id DESC',
    taken_asc: 'COALESCE(taken_at, mtime) ASC, id ASC',
    filename: 'filename COLLATE NOCASE ASC, id ASC'
  }
  const sortKey =
    opts.sortBy && Object.prototype.hasOwnProperty.call(orderMap, opts.sortBy)
      ? opts.sortBy
      : 'taken_desc'
  const orderBy = orderMap[sortKey]
  const photos = asPhotos(
    db
      .prepare(
        `SELECT ${PHOTO_COLUMNS} FROM photos WHERE ${whereSql} ORDER BY ${orderBy} LIMIT ? OFFSET ?`
      )
      .all(...params, safeLimit, safeOffset)
  )
  if (opts.skipCount) {
    return { photos, total: -1 }
  }
  const { total } = db
    .prepare(`SELECT COUNT(*) AS total FROM photos WHERE ${whereSql}`)
    .get(...params) as { total: number }
  return { photos, total }
}

export function updateRating(id: number, rating: number): void {
  const v = Math.max(0, Math.min(5, Math.round(rating)))
  db.prepare('UPDATE photos SET rating = ? WHERE id = ?').run(v, id)
}

export function updateFavorite(id: number, favorite: boolean): void {
  db.prepare('UPDATE photos SET favorite = ? WHERE id = ?').run(favorite ? 1 : 0, id)
}

/** 地图视图：返回带 GPS 的照片（尊重过滤条件，folderId=null 表示总览）+ 满足过滤条件的照片总数 */
export function listGpsPhotos(folderId: number | null, opts: PhotoListOptions = {}): GpsPhotoList {
  const { whereSql, params } = buildFilterWhere(folderId, opts)

  // photos：在过滤条件基础上再要求 GPS 非空
  const photos = asPhotos(
    db
      .prepare(
        `SELECT ${PHOTO_COLUMNS} FROM photos WHERE ${whereSql} AND gps_lat IS NOT NULL AND gps_lng IS NOT NULL`
      )
      .all(...params)
  )

  // total：满足过滤条件的照片总数（不含 GPS 过滤），total - photos.length = 无 GPS 的照片数量
  const { total } = db
    .prepare(`SELECT COUNT(*) AS total FROM photos WHERE ${whereSql}`)
    .get(...params) as { total: number }
  return { photos, total }
}

export function countPhotos(folderId: number): number {
  const { total } = db
    .prepare('SELECT COUNT(*) AS total FROM photos WHERE folder_id = ?')
    .get(folderId) as { total: number }
  return total
}

/** 通过缩略图缓存文件名反查照片原路径（缓存文件缺失时用于按需重建） */
export function findPathByThumbPath(thumbPath: string): string | null {
  const row = db.prepare('SELECT path FROM photos WHERE thumb_path = ? LIMIT 1').get(thumbPath) as
    { path: string } | undefined
  return row?.path ?? null
}

// ---------- 扫描支持 ----------

export interface PhotoRecord {
  folderId: number
  path: string
  filename: string
  size: number | null
  mtime: number | null
  width: number | null
  height: number | null
  format: string | null
  thumbPath: string | null
  takenAt: number | null
  make: string | null
  model: string | null
  lens: string | null
  fnumber: number | null
  iso: number | null
  exposure: string | null
  focalLength: number | null
  gpsLat: number | null
  gpsLng: number | null
  gpsAlt: number | null
}

const UPSERT_PHOTO_SQL = `INSERT INTO photos (folder_id, path, filename, size, mtime, width, height, format,
       thumb_path, taken_at, make, model, lens, fnumber, iso, exposure, focal_length,
       gps_lat, gps_lng, gps_alt, created_at)
     VALUES (@folderId, @path, @filename, @size, @mtime, @width, @height, @format,
       @thumbPath, @takenAt, @make, @model, @lens, @fnumber, @iso, @exposure, @focalLength,
       @gpsLat, @gpsLng, @gpsAlt, @createdAt)
     ON CONFLICT(path) DO UPDATE SET
       folder_id = excluded.folder_id, filename = excluded.filename, size = excluded.size,
       mtime = excluded.mtime, width = excluded.width, height = excluded.height,
       format = excluded.format, thumb_path = excluded.thumb_path, taken_at = excluded.taken_at,
       make = excluded.make, model = excluded.model, lens = excluded.lens,
       fnumber = excluded.fnumber, iso = excluded.iso, exposure = excluded.exposure,
       focal_length = excluded.focal_length, gps_lat = excluded.gps_lat,
       gps_lng = excluded.gps_lng, gps_alt = excluded.gps_alt
     -- 注意：不更新 rating / favorite，保留用户数据`

export function upsertPhoto(p: PhotoRecord): void {
  db.prepare(UPSERT_PHOTO_SQL).run({ ...p, createdAt: Date.now() })
}

export interface ExifPatchRecord {
  path: string
  takenAt: number | null
  make: string | null
  model: string | null
  lens: string | null
  fnumber: number | null
  iso: number | null
  exposure: string | null
  focalLength: number | null
  gpsLat: number | null
  gpsLng: number | null
  gpsAlt: number | null
}

const UPDATE_EXIF_SQL = `UPDATE photos SET
       taken_at = @takenAt, make = @make, model = @model, lens = @lens,
       fnumber = @fnumber, iso = @iso, exposure = @exposure, focal_length = @focalLength,
       gps_lat = @gpsLat, gps_lng = @gpsLng, gps_alt = @gpsAlt
     WHERE path = @path`

/** 批量写入扫描结果（单事务提交，大幅减少大相册 WAL 写入开销；支持仅回填 EXIF 不重建缩略图） */
export function flushScanBatch(
  folderId: number,
  records: PhotoRecord[],
  markedPaths: string[],
  exifPatches: ExifPatchRecord[] = []
): void {
  if (records.length === 0 && markedPaths.length === 0 && exifPatches.length === 0) return
  const upsertStmt = db.prepare(UPSERT_PHOTO_SQL)
  const markStmt = db.prepare('INSERT INTO tmp_scan (folder_id, path) VALUES (?, ?)')
  const exifStmt = db.prepare(UPDATE_EXIF_SQL)
  const now = Date.now()
  const tx = db.transaction(() => {
    for (const p of records) {
      upsertStmt.run({ ...p, createdAt: now })
    }
    for (const patch of exifPatches) {
      exifStmt.run(patch)
    }
    for (const path of markedPaths) {
      markStmt.run(folderId, path)
    }
  })
  tx()
}

/** 开始一次扫描：登记本次将处理的文件集合，供扫描结束后清理已删除文件 */
export function scanBegin(folderId: number): void {
  db.exec('CREATE TEMP TABLE IF NOT EXISTS tmp_scan (folder_id INTEGER, path TEXT)')
  db.prepare('DELETE FROM tmp_scan WHERE folder_id = ?').run(folderId)
}

/** 获取该文件夹现有记录（path → mtime/size/thumbPath/hasExif），供增量扫描跳过未变化的文件并补齐历史缺失 EXIF */
export function getExistingRecords(
  folderId: number
): Map<string, { mtime: number; size: number; thumbPath: string | null; hasExif: boolean }> {
  const rows = db
    .prepare(
      'SELECT path, mtime, size, thumb_path, make, taken_at, gps_lat FROM photos WHERE folder_id = ?'
    )
    .all(folderId) as Array<{
    path: string
    mtime: number | null
    size: number | null
    thumb_path: string | null
    make: string | null
    taken_at: number | null
    gps_lat: number | null
  }>
  const map = new Map<
    string,
    { mtime: number; size: number; thumbPath: string | null; hasExif: boolean }
  >()
  for (const r of rows) {
    map.set(r.path, {
      mtime: r.mtime ?? 0,
      size: r.size ?? 0,
      thumbPath: r.thumb_path,
      hasExif: r.make != null || r.taken_at != null || r.gps_lat != null
    })
  }
  return map
}

export function scanMark(folderId: number, path: string): void {
  db.prepare('INSERT INTO tmp_scan (folder_id, path) VALUES (?, ?)').run(folderId, path)
}

/** 结束扫描：删除该文件夹下本次未出现的记录（文件已被删除/移动），返回被删除的照片路径 */
export function scanEnd(folderId: number): string[] {
  const tx = db.transaction((id: number): string[] => {
    const rows = db
      .prepare(
        `SELECT path FROM photos
         WHERE folder_id = ? AND path NOT IN (SELECT path FROM tmp_scan WHERE folder_id = ?)`
      )
      .all(id, id) as Array<{ path: string }>
    const removed = rows.map((r) => r.path)
    if (removed.length > 0) {
      db.prepare(
        `DELETE FROM photos
         WHERE folder_id = ? AND path NOT IN (SELECT path FROM tmp_scan WHERE folder_id = ?)`
      ).run(id, id)
    }
    db.prepare('DELETE FROM tmp_scan WHERE folder_id = ?').run(id)
    return removed
  })
  return tx(folderId)
}

/** 扫描取消或异常退出时清理临时表残留 */
export function scanAbort(folderId: number): void {
  try {
    db.prepare('DELETE FROM tmp_scan WHERE folder_id = ?').run(folderId)
  } catch {
    // tmp_scan 尚未创建时忽略
  }
}

// ---------- 用户数据备份（评分与收藏） ----------

export interface UserPhotoMeta {
  path: string
  filename: string
  rating: number
  favorite: boolean
}

export interface BackupImportItem {
  path: string
  rating: number
  favorite: boolean
}

/** 导出所有已评分或已收藏的照片元数据 */
export function exportUserMeta(): UserPhotoMeta[] {
  const rows = db
    .prepare(
      'SELECT path, filename, rating, favorite FROM photos WHERE rating > 0 OR favorite = 1 ORDER BY path'
    )
    .all() as Array<{ path: string; filename: string; rating: number; favorite: number }>
  return rows.map((r) => ({
    path: r.path,
    filename: r.filename,
    rating: Math.max(0, Math.min(5, Math.round(r.rating))),
    favorite: r.favorite === 1
  }))
}

/** 校验并解析备份 JSON 内容 */
export function parseBackupPayload(
  raw: unknown
): { items: BackupImportItem[] } | { error: string } {
  if (!raw || typeof raw !== 'object') {
    return { error: '备份文件格式无效：根节点必须是 JSON 对象' }
  }
  const obj = raw as Record<string, unknown>
  if (obj.version !== 1 || !Array.isArray(obj.items)) {
    return { error: '不支持的备份文件格式或版本（需 version: 1 且包含 items 数组）' }
  }
  const items: BackupImportItem[] = []
  for (const entry of obj.items) {
    if (!entry || typeof entry !== 'object') continue
    const e = entry as Record<string, unknown>
    if (typeof e.path !== 'string' || !e.path.trim()) continue
    const rawRating = typeof e.rating === 'number' && Number.isFinite(e.rating) ? e.rating : 0
    const rating = Math.max(0, Math.min(5, Math.round(rawRating)))
    const favorite = e.favorite === true || e.favorite === 1
    items.push({ path: e.path, rating, favorite })
  }
  return { items }
}

/** 按文件路径批量恢复评分与收藏（单事务提交） */
export function importUserMeta(items: BackupImportItem[]): { matched: number; total: number } {
  const stmt = db.prepare('UPDATE photos SET rating = ?, favorite = ? WHERE path = ?')
  const tx = db.transaction((list: BackupImportItem[]): number => {
    let matched = 0
    for (const item of list) {
      const rating = Math.max(0, Math.min(5, Math.round(item.rating)))
      const fav = item.favorite ? 1 : 0
      const info = stmt.run(rating, fav, item.path)
      if (info.changes > 0) matched++
    }
    return matched
  })
  const matched = tx(items)
  return { matched, total: items.length }
}
