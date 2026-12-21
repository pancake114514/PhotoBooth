import { open } from 'fs/promises'
import exifr from 'exifr'

export interface ParsedExif {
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

const EMPTY: ParsedExif = {
  takenAt: null,
  make: null,
  model: null,
  lens: null,
  fnumber: null,
  iso: null,
  exposure: null,
  focalLength: null,
  gpsLat: null,
  gpsLng: null,
  gpsAlt: null
}

/** 将 [deg, min, sec]（+Ref）转为十进制经纬度 */
export function dmsToDecimal(dms: unknown, ref: unknown): number | null {
  if (!Array.isArray(dms) || dms.length < 3) return null
  const [d, m, s] = dms.map((v) => Number(v))
  if ([d, m, s].some((v) => Number.isNaN(v))) return null
  let dec = d + m / 60 + s / 3600
  if (typeof ref === 'string') {
    const normRef = ref.replace(/\0/g, '').trim().toUpperCase()
    if (normRef === 'S' || normRef === 'W') dec = -dec
  }
  return dec
}

/** exifr 输出可能为 number 或 [num, den] rational */
function toNumber(v: unknown): number | null {
  if (typeof v === 'number' && Number.isFinite(v)) return v
  if (Array.isArray(v) && v.length === 2) {
    const [a, b] = v
    return typeof a === 'number' && typeof b === 'number' && b !== 0 ? a / b : null
  }
  return null
}

export function toFocalLength(v: unknown): number | null {
  const n = toNumber(v)
  if (n == null || n <= 0) return null
  return Math.round(n * 100) / 100
}

function toInt(v: unknown): number | null {
  const n = toNumber(v)
  return n == null ? null : Math.round(n)
}

/** 秒 → "1/125s" / "2s" */
export function formatExposure(v: unknown): string | null {
  const n = toNumber(v)
  if (n == null || n <= 0) return null
  if (n < 1) return `1/${Math.round(1 / n)}s`
  return `${n}s`
}

export function toDate(v: unknown): number | null {
  if (v == null) return null
  if (v instanceof Date) return Number.isNaN(v.getTime()) ? null : v.getTime()
  // exifr 的 ExifDateTime
  if (typeof v === 'object' && typeof (v as { toDate?: unknown }).toDate === 'function') {
    const d = (v as { toDate: () => Date }).toDate()
    return Number.isNaN(d.getTime()) ? null : d.getTime()
  }
  if (typeof v === 'string') {
    // "2024:01:01 10:00:00" → "2024/01/01 10:00:00"（整段日期一并处理）
    const t = Date.parse(v.replace(/(\d{4}):(\d{2}):(\d{2}) /, '$1/$2/$3 '))
    return Number.isNaN(t) ? null : t
  }
  return null
}

/** 超时毫秒数：exifr 对损坏文件可能挂起，超时后返回空 EXIF 并跳过 */
const EXIF_TIMEOUT = 15_000

export async function parseExif(filePath: string): Promise<ParsedExif> {
  let timer: ReturnType<typeof setTimeout>
  try {
    const result = await Promise.race([
      parseExifInternal(filePath),
      new Promise<ParsedExif>((_, reject) => {
        timer = setTimeout(() => reject(new Error('EXIF parse timeout')), EXIF_TIMEOUT)
      })
    ])
    return result
  } catch {
    return { ...EMPTY }
  } finally {
    clearTimeout(timer!)
  }
}

const EXIF_PICK = [
  'Make',
  'Model',
  'LensModel',
  'FNumber',
  'ISO',
  'ExposureTime',
  'FocalLength',
  'DateTimeOriginal',
  'GPSLatitude',
  'GPSLongitude',
  'GPSAltitude',
  'GPSLatitudeRef',
  'GPSLongitudeRef',
  'GPSAltitudeRef'
]

/** 标准 EXIF TIFF 签名：Exif\0\0 + MM\0*（大端）或 II*\0（小端） */
const EXIF_TIFF_MM = Buffer.from([0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x4d, 0x4d, 0x00, 0x2a])
const EXIF_TIFF_II = Buffer.from([0x45, 0x78, 0x69, 0x66, 0x00, 0x00, 0x49, 0x49, 0x2a, 0x00])
const PROBE_CHUNK_BYTES = 256 * 1024
const MAX_TIFF_SLICE_BYTES = 128 * 1024
const MAX_FULL_SCAN_BYTES = 16 * 1024 * 1024

/** 在字节缓冲区中查找所有内嵌 EXIF TIFF 头（MM\0* / II*\0）的起始偏移量 */
export function findExifTiffOffsets(buf: Buffer): number[] {
  const offsets: number[] = []
  let pos = 0
  while (pos < buf.length) {
    const i1 = buf.indexOf(EXIF_TIFF_MM, pos)
    const i2 = buf.indexOf(EXIF_TIFF_II, pos)
    const idx = i1 >= 0 && i2 >= 0 ? Math.min(i1, i2) : Math.max(i1, i2)
    if (idx < 0) break
    offsets.push(idx + 6) // 跳过 "Exif\0\0"，指向 TIFF 头起点
    pos = idx + 10
  }
  return offsets
}

function mapRawExif(out: Record<string, unknown>): ParsedExif {
  const rawLat =
    dmsToDecimal(out.GPSLatitude, out.GPSLatitudeRef) ??
    (typeof out.latitude === 'number' && Number.isFinite(out.latitude) ? out.latitude : null)
  const rawLng =
    dmsToDecimal(out.GPSLongitude, out.GPSLongitudeRef) ??
    (typeof out.longitude === 'number' && Number.isFinite(out.longitude) ? out.longitude : null)
  const validGps =
    rawLat !== null && rawLng !== null && Math.abs(rawLat) <= 90 && Math.abs(rawLng) <= 180
  const alt = toNumber(out.GPSAltitude)
  const belowSeaLevel =
    out.GPSAltitudeRef === 1 ||
    out.GPSAltitudeRef === '1' ||
    (out.GPSAltitudeRef instanceof Uint8Array && out.GPSAltitudeRef[0] === 1)
  return {
    takenAt: toDate(out.DateTimeOriginal),
    make: typeof out.Make === 'string' ? out.Make : null,
    model: typeof out.Model === 'string' ? out.Model : null,
    lens: typeof out.LensModel === 'string' ? out.LensModel : null,
    fnumber: toNumber(out.FNumber),
    iso: toInt(out.ISO),
    exposure: formatExposure(out.ExposureTime),
    focalLength: toFocalLength(out.FocalLength),
    gpsLat: validGps ? rawLat : null,
    gpsLng: validGps ? rawLng : null,
    gpsAlt: alt === null ? null : belowSeaLevel ? -alt : alt
  }
}

function hasUsefulExif(p: ParsedExif): boolean {
  return p.gpsLat != null || p.takenAt != null || p.make != null || p.model != null
}

async function parseTiffBlocksFromBuffer(buf: Buffer): Promise<ParsedExif | null> {
  const offsets = findExifTiffOffsets(buf)
  let best: ParsedExif | null = null
  for (const off of offsets) {
    const slice = buf.subarray(off, Math.min(buf.length, off + MAX_TIFF_SLICE_BYTES))
    try {
      const out = (await exifr.parse(slice, { pick: EXIF_PICK })) as Record<string, unknown> | null
      if (!out) continue
      const parsed = mapRawExif(out)
      if (parsed.gpsLat != null) return parsed
      if (!best && hasUsefulExif(parsed)) best = parsed
    } catch {
      // 跳过无效或辅助图像中的 EXIF 块，继续尝试下一个
    }
  }
  return best
}

/**
 * 兜底读取内嵌 EXIF TIFF 块：
 * 解决 exifr@7 不识别苹果 10-bit HDR HEIC（ftypheix）或部分 ISO BMFF 盒结构导致整份 EXIF/GPS 丢失的问题。
 * 优先只读文件头 256KB 与文件尾 256KB，避免整文件读入内存。
 */
async function parseEmbeddedTiffExif(filePath: string): Promise<ParsedExif | null> {
  const fh = await open(filePath, 'r')
  try {
    const st = await fh.stat()
    const size = st.size
    if (size <= 0) return null

    // 1. 先探测文件头 256KB（绝大多数 HEIC/HEIX 的 EXIF 位于前 100KB 内）
    const headLen = Math.min(size, PROBE_CHUNK_BYTES)
    const headBuf = Buffer.allocUnsafe(headLen)
    const { bytesRead: headRead } = await fh.read(headBuf, 0, headLen, 0)
    const fromHead = await parseTiffBlocksFromBuffer(headBuf.subarray(0, headRead))
    if (fromHead && (fromHead.gpsLat != null || size <= PROBE_CHUNK_BYTES)) return fromHead

    // 2. 再探测文件尾 256KB（部分 ISO BMFF 将 meta 放在 mdat 之后）
    if (size > PROBE_CHUNK_BYTES) {
      const tailLen = Math.min(size - headLen, PROBE_CHUNK_BYTES)
      const tailBuf = Buffer.allocUnsafe(tailLen)
      const { bytesRead: tailRead } = await fh.read(tailBuf, 0, tailLen, size - tailLen)
      const fromTail = await parseTiffBlocksFromBuffer(tailBuf.subarray(0, tailRead))
      if (fromTail && fromTail.gpsLat != null) return fromTail
      if (!fromHead && fromTail) return fromTail
    }

    // 3. 头尾都未找到 GPS 且文件不大（<=16MB）时兜底扫全文件
    if (!fromHead && size > PROBE_CHUNK_BYTES * 2 && size <= MAX_FULL_SCAN_BYTES) {
      const fullBuf = Buffer.allocUnsafe(size)
      const { bytesRead } = await fh.read(fullBuf, 0, size, 0)
      return await parseTiffBlocksFromBuffer(fullBuf.subarray(0, bytesRead))
    }

    return fromHead
  } catch {
    return null
  } finally {
    await fh.close()
  }
}

async function parseExifInternal(filePath: string): Promise<ParsedExif> {
  let direct: ParsedExif | null = null
  try {
    const out = (await exifr.parse(filePath, { pick: EXIF_PICK })) as Record<string, unknown> | null
    if (out) {
      direct = mapRawExif(out)
      if (hasUsefulExif(direct)) return direct
    }
  } catch {
    // exifr 遇到 ftypheix 等未知品牌时会抛 Unknown file format，走下方内嵌 TIFF 块兜底
  }

  const fallback = await parseEmbeddedTiffExif(filePath)
  if (fallback) return fallback
  return direct ?? { ...EMPTY }
}
