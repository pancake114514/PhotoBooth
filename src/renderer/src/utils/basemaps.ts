import type { BasemapId, Photo } from '../../../shared/types'
import { wgs84ToGcj02 } from './coord'

export interface BasemapDef {
  id: BasemapId
  name: string
  url: string
  /** 暗黑模式下的官方原生暗黑瓦片地址（如 ArcGIS Dark Gray Base）；未配置则复用 url */
  darkUrl?: string
  /** 暗黑模式下的叠加标注图层（如 ArcGIS Dark Gray Reference） */
  darkOverlayUrl?: string
  /** 原生暗黑瓦片最大缩放级别，超限时自动放大避免 404 */
  darkMaxNativeZoom?: number
  /** 暗黑模式下是否对瓦片图层应用保色反色滤镜（街道图开启，卫星图与原生暗黑图关闭） */
  darkTileFilter?: boolean
  subdomains?: string
  /** 底图使用 GCJ-02（火星坐标），需要把照片 WGS-84 坐标纠偏 */
  gcj02: boolean
  attribution: string
}

export const BASEMAPS: BasemapDef[] = [
  {
    id: 'amap',
    name: '高德',
    url: 'https://webrd0{s}.is.autonavi.com/appmaptile?lang=zh_cn&size=1&scale=1&style=8&x={x}&y={y}&z={z}',
    darkTileFilter: true,
    subdomains: '1234',
    gcj02: true,
    attribution: '© 高德地图'
  },
  {
    id: 'amap-sat',
    name: '卫星',
    url: 'https://webst0{s}.is.autonavi.com/appmaptile?style=6&x={x}&y={y}&z={z}',
    subdomains: '1234',
    gcj02: true,
    attribution: '© 高德地图'
  },
  {
    id: 'osm',
    name: 'OSM',
    url: 'https://tile.openstreetmap.org/{z}/{x}/{y}.png',
    darkTileFilter: true,
    subdomains: 'abc', // URL 无 {s}，但 Leaflet 仍会访问 subdomains，需提供非空值避免崩溃
    gcj02: false,
    attribution: '© OpenStreetMap'
  },
  {
    id: 'arcgis',
    name: 'ARCGIS',
    url: 'https://server.arcgisonline.com/ArcGIS/rest/services/World_Street_Map/MapServer/tile/{z}/{y}/{x}',
    darkUrl:
      'https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer/tile/{z}/{y}/{x}',
    darkOverlayUrl:
      'https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Reference/MapServer/tile/{z}/{y}/{x}',
    darkMaxNativeZoom: 16,
    subdomains: 'abc', // URL 无 {s}，但 Leaflet 仍会访问 subdomains，需提供非空值避免崩溃
    gcj02: false,
    attribution: '© Esri'
  }
]

export function getBasemapDef(id: BasemapId): BasemapDef {
  return BASEMAPS.find((b) => b.id === id) ?? BASEMAPS[0]
}

/** 照片坐标 → 地图坐标（按底图坐标系转换），返回 [lat, lng] */
export function toMapCoords(p: Photo, gcj02: boolean): [number, number] {
  if (p.gpsLat == null || p.gpsLng == null) return [0, 0]
  if (!gcj02) return [p.gpsLat, p.gpsLng]
  const [lng, lat] = wgs84ToGcj02(p.gpsLng, p.gpsLat)
  return [lat, lng]
}
