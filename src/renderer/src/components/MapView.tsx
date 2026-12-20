import { useEffect, useMemo, useRef, useState } from 'react'
import { MapContainer, TileLayer, useMap } from 'react-leaflet'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import 'leaflet.markercluster'
import 'leaflet.markercluster/dist/MarkerCluster.css'
import 'leaflet.markercluster/dist/MarkerCluster.Default.css'
import type { BasemapId, Photo } from '../../../shared/types'
import { wgs84ToGcj02 } from '../utils/coord'

interface BasemapDef {
  id: BasemapId
  name: string
  url: string
  subdomains?: string
  /** 底图使用 GCJ-02（火星坐标），需要把照片 WGS-84 坐标纠偏 */
  gcj02: boolean
  attribution: string
}

const BASEMAPS: BasemapDef[] = [
  {
    id: 'amap',
    name: '高德',
    url: 'https://webrd0{s}.is.autonavi.com/appmaptile?lang=zh_cn&size=1&scale=1&style=8&x={x}&y={y}&z={z}',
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
    subdomains: 'abc', // URL 无 {s}，但 Leaflet 仍会访问 subdomains，需提供非空值避免崩溃
    gcj02: false,
    attribution: '© OpenStreetMap'
  },
  {
    id: 'arcgis',
    name: 'ARCGIS',
    url: 'https://server.arcgisonline.com/ArcGIS/rest/services/World_Street_Map/MapServer/tile/{z}/{y}/{x}',
    subdomains: 'abc', // URL 无 {s}，但 Leaflet 仍会访问 subdomains，需提供非空值避免崩溃
    gcj02: false,
    attribution: '© Esri'
  }
]

/** 照片坐标 → 地图坐标（按底图坐标系转换），返回 [lat, lng] */
function toMapCoords(p: Photo, gcj02: boolean): [number, number] {
  if (p.gpsLat == null || p.gpsLng == null) return [0, 0]
  if (!gcj02) return [p.gpsLat, p.gpsLng]
  const [lng, lat] = wgs84ToGcj02(p.gpsLng, p.gpsLat)
  return [lat, lng]
}

interface MapViewProps {
  /** 带 GPS 的照片 */
  photos: Photo[]
  /** 文件夹照片总数（含无 GPS），用于提示未显示数量 */
  total: number
  /** 设置项解析后的初始底图 */
  defaultBasemap: BasemapId
  /** OSM 代理变更计数：变化时重载 OSM 瓦片 */
  osmProxyVersion: number
  /** 用户在地图内手动切换底图时通知外层记住 */
  onBasemapChange: (id: BasemapId) => void
  onOpenPhoto: (photo: Photo) => void
}

/** 监听地图容器尺寸变化（如拖拽/收起侧边栏），及时通知 Leaflet 重新计算视口并加载瓦片 */
function MapResizeObserver(): null {
  const map = useMap()
  useEffect(() => {
    const container = map.getContainer()
    const ro = new ResizeObserver(() => {
      map.invalidateSize({ animate: false })
    })
    ro.observe(container)
    return () => ro.disconnect()
  }, [map])
  return null
}

/** 聚簇图层：缩略图 marker + markercluster 聚合 + 自适应视野 */
function ClusterLayer({
  photos,
  basemap,
  onOpenPhoto
}: {
  photos: Photo[]
  basemap: BasemapDef
  onOpenPhoto: (p: Photo) => void
}): React.JSX.Element | null {
  const map = useMap()
  const onOpenRef = useRef(onOpenPhoto)
  const photosRef = useRef(photos)
  const photosByIdRef = useRef(new Map<number, Photo>())
  // 记录上次 fitBounds 对应的位置签名，区分「照片集合/坐标变化」与「仅改星级/收藏或切换底图」
  const fittedKeyRef = useRef<string | null>(null)

  useEffect(() => {
    onOpenRef.current = onOpenPhoto
  }, [onOpenPhoto])

  useEffect(() => {
    photosRef.current = photos
    const byId = new Map<number, Photo>()
    for (const p of photos) byId.set(p.id, p)
    photosByIdRef.current = byId
  }, [photos])

  const layoutKey = useMemo(
    () => photos.map((p) => `${p.id}:${p.gpsLat}:${p.gpsLng}:${p.thumbPath ?? ''}`).join('|'),
    [photos]
  )

  useEffect(() => {
    const list = photosRef.current
    if (list.length === 0) {
      fittedKeyRef.current = null
      return
    }

    const layer = L.markerClusterGroup({
      chunkedLoading: true,
      maxClusterRadius: 60,
      showCoverageOnHover: false
    })
    const coords: [number, number][] = []

    for (const p of list) {
      const pos = toMapCoords(p, basemap.gcj02)
      coords.push(pos)
      const iconUrl = p.thumbPath ? window.api.thumbUrl(p.thumbPath) : window.api.photoUrl(p.path)
      // 用真实 DOM 节点构建标记，避免路径含单引号/特殊字符导致 CSS url() 断裂或 HTML 注入
      const markerEl = document.createElement('div')
      markerEl.className = 'photo-marker'
      markerEl.style.backgroundImage = `url("${iconUrl.replace(/(["\\])/g, '\\$1')}")`
      const icon = L.divIcon({
        className: '',
        html: markerEl,
        iconSize: [44, 44],
        iconAnchor: [22, 22]
      })
      const marker = L.marker(pos, { icon, title: p.filename })
      const photoId = p.id
      marker.on('click', () => onOpenRef.current(photosByIdRef.current.get(photoId) ?? p))
      layer.addLayer(marker)
    }

    map.addLayer(layer)

    // 仅在照片集合/坐标变化时自适应视野；改星级/收藏或切换底图时保持当前缩放与中心
    if (fittedKeyRef.current !== layoutKey) {
      fittedKeyRef.current = layoutKey
      map.fitBounds(L.latLngBounds(coords), { padding: [48, 48], maxZoom: 15 })
    }

    return () => {
      map.removeLayer(layer)
    }
  }, [layoutKey, basemap, map])

  return null
}

function MapView({
  photos,
  total,
  defaultBasemap,
  osmProxyVersion,
  onBasemapChange,
  onOpenPhoto
}: MapViewProps): React.JSX.Element {
  // 记录用户在地图内手动切换的底图；当设置中的默认底图变更时自动同步到新默认底图
  const [override, setOverride] = useState<{ base: BasemapId; id: BasemapId } | null>(null)
  const basemapId: BasemapId =
    override && override.base === defaultBasemap ? override.id : defaultBasemap
  const basemap = BASEMAPS.find((b) => b.id === basemapId) ?? BASEMAPS[0]
  const noGps = total - photos.length

  return (
    <div className="map-view">
      <MapContainer center={[30, 105]} zoom={4} className="map-canvas" scrollWheelZoom>
        <TileLayer
          key={basemap.id === 'osm' ? `${basemap.id}-${osmProxyVersion}` : basemap.id}
          url={basemap.url}
          subdomains={basemap.subdomains}
          attribution={basemap.attribution}
        />
        <MapResizeObserver />
        <ClusterLayer photos={photos} basemap={basemap} onOpenPhoto={onOpenPhoto} />
      </MapContainer>
      <div className="basemap-switch">
        {BASEMAPS.map((b) => (
          <button
            key={b.id}
            className={b.id === basemapId ? 'on' : ''}
            title={b.name}
            onClick={() => {
              setOverride({ base: defaultBasemap, id: b.id })
              onBasemapChange(b.id)
            }}
          >
            {b.name}
          </button>
        ))}
      </div>
      {photos.length === 0 && <div className="map-note">该文件夹暂无带位置信息的照片</div>}
      {photos.length > 0 && noGps > 0 && (
        <div className="map-note">{noGps} 张照片没有位置信息，未在地图上显示</div>
      )}
    </div>
  )
}

export default MapView
