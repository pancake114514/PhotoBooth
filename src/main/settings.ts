import { session } from 'electron'
import { readFileSync, writeFileSync } from 'fs'
import { isAbsolute, join, resolve } from 'path'
import {
  DEFAULT_SETTINGS,
  type AppSettings,
  type AutoScanMode,
  type BasemapId,
  type DefaultBasemapMode,
  type DiskIoMode,
  type LightboxDoubleClickMode,
  type LightboxSidePanelMode,
  type LightboxWheelMode,
  type OsmProxyMode,
  type PreviewCacheLimitMb,
  type SettingsUpdateResult,
  type SlideshowInterval,
  type ThemeMode
} from '../shared/types'

let settingsFile = ''
let currentSettings: AppSettings = { ...DEFAULT_SETTINGS }

const THEME_MODES = new Set<ThemeMode>(['system', 'light', 'dark'])
const WHEEL_MODES = new Set<LightboxWheelMode>(['navigate', 'zoom'])
const DOUBLE_CLICK_MODES = new Set<LightboxDoubleClickMode>(['fullscreen', 'actual'])
const SLIDESHOW_INTERVALS = new Set<SlideshowInterval>([2000, 3000, 5000, 8000])
const SIDE_PANEL_MODES = new Set<LightboxSidePanelMode>(['open', 'closed', 'remember'])
const BASEMAP_IDS = new Set<BasemapId>(['amap', 'amap-sat', 'osm', 'arcgis'])
const DEFAULT_BASEMAP_MODES = new Set<DefaultBasemapMode>([
  'amap',
  'amap-sat',
  'osm',
  'arcgis',
  'remember'
])
const PROXY_MODES = new Set<OsmProxyMode>(['system', 'custom'])
const AUTO_SCAN_MODES = new Set<AutoScanMode>(['off', 'active', 'all'])
const PREVIEW_CACHE_LIMITS = new Set<PreviewCacheLimitMb>([200, 500, 1024])
const DISK_IO_MODES = new Set<DiskIoMode>(['hdd', 'balanced', 'ssd'])

const PROXY_SCHEMES: Record<string, string> = {
  'http:': 'PROXY',
  'https:': 'HTTPS',
  'socks5:': 'SOCKS5',
  'socks5h:': 'SOCKS5',
  'socks4:': 'SOCKS'
}

/** 校验并规范化代理地址，转换为 PAC FindProxyForURL 指令 */
export function parseProxyForPac(
  raw: string
): { directive: string; normalized: string } | { error: string } {
  const trimmed = raw.trim()
  if (!trimmed) {
    return { error: '请输入代理地址，例如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080' }
  }
  const withScheme = trimmed.includes('://') ? trimmed : `http://${trimmed}`
  let u: URL
  try {
    u = new URL(withScheme)
  } catch {
    return { error: '代理地址格式无效，示例：http://127.0.0.1:7890 或 socks5://127.0.0.1:1080' }
  }
  const pacType = PROXY_SCHEMES[u.protocol]
  if (!pacType) {
    return { error: '仅支持 http / https / socks5 / socks4 协议' }
  }
  if (u.username || u.password) {
    return { error: '暂不支持带用户名或密码认证的代理地址' }
  }
  const host = u.hostname
  // 严格校验主机名，防止非法字符注入 PAC 脚本
  if (!host || !/^[a-zA-Z0-9._:[\]-]+$/.test(host)) {
    return { error: '代理主机名格式无效' }
  }
  // WHATWG URL 会将 http:80 / https:443 默认端口规范化为空串，需从原始 authority 补回
  let portStr = u.port
  if (!portStr) {
    const authority = withScheme.slice(u.protocol.length + 2).split(/[/?#]/)[0]
    if (u.protocol === 'http:' && /:80$/.test(authority)) {
      portStr = '80'
    } else if (u.protocol === 'https:' && /:443$/.test(authority)) {
      portStr = '443'
    }
  }
  const port = Number(portStr)
  if (!portStr || !Number.isInteger(port) || port < 1 || port > 65535) {
    return { error: '请填写有效端口（1–65535），例如 :7890' }
  }
  return {
    directive: `${pacType} ${host}:${port}`,
    normalized: `${u.protocol}//${host}:${port}`
  }
}

/** 生成仅针对 OSM 瓦片域名生效的 PAC 脚本（其余域名直连，不影响高德 / ArcGIS / 本地服务） */
export function buildOsmPacDataUrl(directive: string): string {
  const pac = [
    'function FindProxyForURL(url, host) {',
    "  if (host === 'tile.openstreetmap.org' || shExpMatch(host, '*.tile.openstreetmap.org')) {",
    `    return '${directive}';`,
    '  }',
    "  return 'DIRECT';",
    '}'
  ].join('\n')
  return `data:application/x-ns-proxy-autoconfig;base64,${Buffer.from(pac, 'utf-8').toString('base64')}`
}

/** 校验并合并设置字段 */
export function sanitizeSettings(raw: unknown, base: AppSettings = DEFAULT_SETTINGS): AppSettings {
  if (!raw || typeof raw !== 'object') return { ...base }
  const r = raw as Record<string, unknown>
  return {
    theme: THEME_MODES.has(r.theme as ThemeMode) ? (r.theme as ThemeMode) : base.theme,
    lightboxWheelMode: WHEEL_MODES.has(r.lightboxWheelMode as LightboxWheelMode)
      ? (r.lightboxWheelMode as LightboxWheelMode)
      : base.lightboxWheelMode,
    lightboxDoubleClick: DOUBLE_CLICK_MODES.has(r.lightboxDoubleClick as LightboxDoubleClickMode)
      ? (r.lightboxDoubleClick as LightboxDoubleClickMode)
      : base.lightboxDoubleClick,
    slideshowInterval: SLIDESHOW_INTERVALS.has(r.slideshowInterval as SlideshowInterval)
      ? (r.slideshowInterval as SlideshowInterval)
      : base.slideshowInterval,
    slideshowLoop: typeof r.slideshowLoop === 'boolean' ? r.slideshowLoop : base.slideshowLoop,
    lightboxSidePanelMode: SIDE_PANEL_MODES.has(r.lightboxSidePanelMode as LightboxSidePanelMode)
      ? (r.lightboxSidePanelMode as LightboxSidePanelMode)
      : base.lightboxSidePanelMode,
    lightboxSideOpen:
      typeof r.lightboxSideOpen === 'boolean' ? r.lightboxSideOpen : base.lightboxSideOpen,
    defaultBasemap: DEFAULT_BASEMAP_MODES.has(r.defaultBasemap as DefaultBasemapMode)
      ? (r.defaultBasemap as DefaultBasemapMode)
      : base.defaultBasemap,
    lastBasemap: BASEMAP_IDS.has(r.lastBasemap as BasemapId)
      ? (r.lastBasemap as BasemapId)
      : base.lastBasemap,
    osmProxyMode: PROXY_MODES.has(r.osmProxyMode as OsmProxyMode)
      ? (r.osmProxyMode as OsmProxyMode)
      : base.osmProxyMode,
    osmProxyUrl: typeof r.osmProxyUrl === 'string' ? r.osmProxyUrl.trim() : base.osmProxyUrl,
    autoScanOnStartup: AUTO_SCAN_MODES.has(r.autoScanOnStartup as AutoScanMode)
      ? (r.autoScanOnStartup as AutoScanMode)
      : base.autoScanOnStartup,
    previewCacheLimitMb: PREVIEW_CACHE_LIMITS.has(r.previewCacheLimitMb as PreviewCacheLimitMb)
      ? (r.previewCacheLimitMb as PreviewCacheLimitMb)
      : base.previewCacheLimitMb,
    diskIoMode: DISK_IO_MODES.has(r.diskIoMode as DiskIoMode)
      ? (r.diskIoMode as DiskIoMode)
      : base.diskIoMode,
    cacheDir:
      typeof r.cacheDir === 'string'
        ? r.cacheDir.trim() && isAbsolute(r.cacheDir.trim())
          ? resolve(r.cacheDir.trim())
          : r.cacheDir.trim() === ''
            ? ''
            : base.cacheDir
        : base.cacheDir
  }
}

function saveSettingsFile(s: AppSettings): void {
  if (!settingsFile) return
  try {
    writeFileSync(settingsFile, JSON.stringify(s, null, 2), 'utf-8')
  } catch (err) {
    console.error('[settings] 保存失败:', err)
  }
}

/** 应用 OSM 代理设置到默认会话 */
async function applyOsmProxy(s: AppSettings): Promise<string | undefined> {
  try {
    if (s.osmProxyMode === 'custom') {
      if (!s.osmProxyUrl) {
        // 刚切到自定义模式但尚未填写地址时回退系统代理，不报错
        await session.defaultSession.setProxy({ mode: 'system' })
        await session.defaultSession.closeAllConnections()
        return undefined
      }
      const parsed = parseProxyForPac(s.osmProxyUrl)
      if ('error' in parsed) return parsed.error
      const pacScript = buildOsmPacDataUrl(parsed.directive)
      await session.defaultSession.setProxy({ mode: 'pac_script', pacScript })
      await session.defaultSession.closeAllConnections()
      return undefined
    }

    await session.defaultSession.setProxy({ mode: 'system' })
    await session.defaultSession.closeAllConnections()
    return undefined
  } catch (err) {
    console.error('[settings] 应用代理失败:', err)
    return '应用代理配置失败，请检查代理格式或稍后重试'
  }
}

/** 初始化设置：从 userData/settings.json 读取并应用代理配置 */
export async function initSettings(userDataDir: string): Promise<void> {
  settingsFile = join(userDataDir, 'settings.json')
  try {
    const text = readFileSync(settingsFile, 'utf-8')
    currentSettings = sanitizeSettings(JSON.parse(text), DEFAULT_SETTINGS)
  } catch {
    currentSettings = { ...DEFAULT_SETTINGS }
  }
  const err = await applyOsmProxy(currentSettings)
  if (err) {
    console.warn('[settings] 忽略无效的 OSM 代理配置:', err)
    try {
      await session.defaultSession.setProxy({ mode: 'system' })
    } catch {
      // 忽略回退失败，确保不阻断应用启动
    }
  }
}

export function getSettings(): AppSettings {
  return { ...currentSettings }
}

/** 串行队列：防止并发 updateSettings 交错读写导致先前的修改被覆盖 */
let updateChain: Promise<unknown> = Promise.resolve()

/** 更新部分设置：校验代理、应用会话代理并持久化 */
export function updateSettings(patch: Partial<AppSettings>): Promise<SettingsUpdateResult> {
  const run = async (): Promise<SettingsUpdateResult> => {
    const next = sanitizeSettings(patch, currentSettings)
    const proxyChanged =
      next.osmProxyMode !== currentSettings.osmProxyMode ||
      next.osmProxyUrl !== currentSettings.osmProxyUrl

    if (next.osmProxyMode === 'custom' && next.osmProxyUrl) {
      const parsed = parseProxyForPac(next.osmProxyUrl)
      if ('error' in parsed) {
        return { settings: getSettings(), error: parsed.error }
      }
      next.osmProxyUrl = parsed.normalized
    }

    if (proxyChanged) {
      const err = await applyOsmProxy(next)
      if (err) {
        return { settings: getSettings(), error: err }
      }
    }

    currentSettings = next
    saveSettingsFile(currentSettings)
    return { settings: getSettings() }
  }

  const result = updateChain.then(run, run)
  updateChain = result.catch(() => undefined)
  return result
}
