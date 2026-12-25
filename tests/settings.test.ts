import { mkdtempSync, rmSync } from 'fs'
import { tmpdir } from 'os'
import { join } from 'path'
import { afterEach, describe, expect, it, vi } from 'vitest'

const { setProxyMock, closeAllConnectionsMock } = vi.hoisted(() => ({
  setProxyMock: vi.fn(async () => undefined),
  closeAllConnectionsMock: vi.fn(async () => undefined)
}))

vi.mock('electron', () => ({
  session: {
    defaultSession: {
      setProxy: setProxyMock,
      closeAllConnections: closeAllConnectionsMock
    }
  }
}))

import {
  buildOsmPacDataUrl,
  getSettings,
  initSettings,
  parseProxyForPac,
  sanitizeSettings,
  updateSettings
} from '../src/main/settings'
import { DEFAULT_SETTINGS } from '../src/shared/types'

describe('parseProxyForPac', () => {
  it('解析常规 http / socks5 / 无协议前缀地址', () => {
    expect(parseProxyForPac('http://127.0.0.1:7890')).toEqual({
      directive: 'PROXY 127.0.0.1:7890',
      normalized: 'http://127.0.0.1:7890'
    })
    expect(parseProxyForPac('127.0.0.1:7890')).toEqual({
      directive: 'PROXY 127.0.0.1:7890',
      normalized: 'http://127.0.0.1:7890'
    })
    expect(parseProxyForPac('socks5://127.0.0.1:1080')).toEqual({
      directive: 'SOCKS5 127.0.0.1:1080',
      normalized: 'socks5://127.0.0.1:1080'
    })
    expect(parseProxyForPac('http://[::1]:7890')).toEqual({
      directive: 'PROXY [::1]:7890',
      normalized: 'http://[::1]:7890'
    })
  })

  it('正确支持显式默认端口 :80 与 :443', () => {
    expect(parseProxyForPac('http://127.0.0.1:80')).toEqual({
      directive: 'PROXY 127.0.0.1:80',
      normalized: 'http://127.0.0.1:80'
    })
    expect(parseProxyForPac('https://proxy.example.com:443')).toEqual({
      directive: 'HTTPS proxy.example.com:443',
      normalized: 'https://proxy.example.com:443'
    })
  })

  it('拒绝空值、缺端口、不支持协议、带认证及非法主机字符', () => {
    expect('error' in parseProxyForPac('   ')).toBe(true)
    expect('error' in parseProxyForPac('http://127.0.0.1')).toBe(true)
    expect('error' in parseProxyForPac('ftp://127.0.0.1:21')).toBe(true)
    expect('error' in parseProxyForPac('http://user:pass@127.0.0.1:7890')).toBe(true)
    expect('error' in parseProxyForPac("http://127.0.0.1';alert(1)//:7890")).toBe(true)
  })
})

describe('buildOsmPacDataUrl & sanitizeSettings', () => {
  it('生成的 PAC 脚本仅代理 openstreetmap 域名', () => {
    const url = buildOsmPacDataUrl('PROXY 127.0.0.1:7890')
    const base64 = url.replace('data:application/x-ns-proxy-autoconfig;base64,', '')
    const script = Buffer.from(base64, 'base64').toString('utf-8')
    expect(script).toContain("host === 'tile.openstreetmap.org'")
    expect(script).toContain("return 'PROXY 127.0.0.1:7890';")
    expect(script).toContain("return 'DIRECT';")
  })

  it('过滤非法枚举字段并保留合法值（含主题、双击、底图记住、自动扫描与缓存上限）', () => {
    const out = sanitizeSettings(
      {
        theme: 'system',
        lightboxWheelMode: 'invalid',
        lightboxDoubleClick: 'actual',
        slideshowInterval: 9999,
        slideshowLoop: true,
        defaultBasemap: 'remember',
        lastBasemap: 'osm',
        autoScanOnStartup: 'active',
        previewCacheLimitMb: 500,
        diskIoMode: 'hdd',
        cacheDir: tmpdir()
      },
      DEFAULT_SETTINGS
    )
    expect(out.theme).toBe('system')
    expect(DEFAULT_SETTINGS.lightboxWheelMode).toBe('zoom')
    expect(out.lightboxWheelMode).toBe(DEFAULT_SETTINGS.lightboxWheelMode)
    expect(out.lightboxDoubleClick).toBe('actual')
    expect(out.slideshowInterval).toBe(DEFAULT_SETTINGS.slideshowInterval)
    expect(out.slideshowLoop).toBe(true)
    expect(out.defaultBasemap).toBe('remember')
    expect(out.lastBasemap).toBe('osm')
    expect(out.autoScanOnStartup).toBe('active')
    expect(out.previewCacheLimitMb).toBe(500)
    expect(out.diskIoMode).toBe('hdd')
    expect(out.cacheDir).toBe(tmpdir().replace(/[\\/]+$/, '') || tmpdir())

    const fallback = sanitizeSettings(
      {
        theme: 'sepia',
        lightboxDoubleClick: 'unknown',
        defaultBasemap: 'google',
        lastBasemap: 'remember',
        autoScanOnStartup: 'always',
        previewCacheLimitMb: 999,
        diskIoMode: 'tape',
        cacheDir: 'relative/invalid'
      },
      DEFAULT_SETTINGS
    )
    expect(fallback.theme).toBe(DEFAULT_SETTINGS.theme)
    expect(fallback.lightboxDoubleClick).toBe(DEFAULT_SETTINGS.lightboxDoubleClick)
    expect(fallback.defaultBasemap).toBe(DEFAULT_SETTINGS.defaultBasemap)
    expect(fallback.lastBasemap).toBe(DEFAULT_SETTINGS.lastBasemap)
    expect(fallback.autoScanOnStartup).toBe(DEFAULT_SETTINGS.autoScanOnStartup)
    expect(fallback.previewCacheLimitMb).toBe(DEFAULT_SETTINGS.previewCacheLimitMb)
    expect(fallback.diskIoMode).toBe(DEFAULT_SETTINGS.diskIoMode)
    expect(fallback.cacheDir).toBe('')
  })
})

describe('updateSettings 串行并发保护', () => {
  let tmpDir: string | null = null

  afterEach(() => {
    setProxyMock.mockClear()
    closeAllConnectionsMock.mockClear()
    if (tmpDir) {
      rmSync(tmpDir, { recursive: true, force: true })
      tmpDir = null
    }
  })

  it('并发更新不会互相覆盖不同字段', async () => {
    tmpDir = mkdtempSync(join(tmpdir(), 'pb-settings-'))
    await initSettings(tmpDir)

    let releaseFirst!: () => void
    const gate = new Promise<void>((resolve) => {
      releaseFirst = resolve
    })
    setProxyMock.mockImplementationOnce(() => gate)

    const p1 = updateSettings({ osmProxyMode: 'custom', osmProxyUrl: 'http://127.0.0.1:7890' })
    const p2 = updateSettings({ slideshowLoop: true, defaultBasemap: 'arcgis' })
    releaseFirst()
    await Promise.all([p1, p2])

    const finalSettings = getSettings()
    expect(finalSettings.osmProxyMode).toBe('custom')
    expect(finalSettings.osmProxyUrl).toBe('http://127.0.0.1:7890')
    expect(finalSettings.slideshowLoop).toBe(true)
    expect(finalSettings.defaultBasemap).toBe('arcgis')
  })
})
