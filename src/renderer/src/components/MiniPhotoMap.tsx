import { useEffect } from 'react'
import { MapContainer, TileLayer, useMap } from 'react-leaflet'
import L from 'leaflet'
import 'leaflet/dist/leaflet.css'
import type { BasemapId, Photo } from '../../../shared/types'
import { getBasemapDef, toMapCoords, type BasemapDef } from '../utils/basemaps'

const DEFAULT_ZOOM = 15

interface Props {
  photo: Photo
  basemapId: BasemapId
  osmProxyVersion: number
  theme: 'light' | 'dark'
}

/** 监听小地图容器尺寸变化，及时刷新瓦片视口 */
function MiniMapResizeObserver(): null {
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

/** 单张照片的圆形缩略图标记（与主地图视图保持一致），切图时自动平滑移回中心 */
function SinglePhotoMarker({ photo, basemap }: { photo: Photo; basemap: BasemapDef }): null {
  const map = useMap()
  const [lat, lng] = toMapCoords(photo, basemap.gcj02)
  const iconUrl = photo.thumbPath
    ? window.api.thumbUrl(photo.thumbPath, photo.mtime)
    : window.api.photoUrl(photo.path)

  useEffect(() => {
    const pos: [number, number] = [lat, lng]
    const markerEl = document.createElement('div')
    markerEl.className = 'photo-marker'
    markerEl.style.backgroundImage = `url("${iconUrl.replace(/(["\\])/g, '\\$1')}")`
    const icon = L.divIcon({
      className: '',
      html: markerEl,
      iconSize: [44, 44],
      iconAnchor: [22, 22]
    })
    const marker = L.marker(pos, { icon, title: photo.filename })
    // 点击标记可快速居中复位
    marker.on('click', () => {
      map.setView(pos, Math.max(map.getZoom(), DEFAULT_ZOOM), { animate: true })
    })
    marker.addTo(map)
    map.setView(pos, DEFAULT_ZOOM, { animate: false })

    return () => {
      marker.remove()
    }
  }, [map, lat, lng, iconUrl, photo.filename])

  return null
}

/** 大图右侧信息栏内嵌的迷你位置地图：沿用当前底图与深浅色主题，展示当前照片圆形标记 */
function MiniPhotoMap({ photo, basemapId, osmProxyVersion, theme }: Props): React.JSX.Element {
  const basemap = getBasemapDef(basemapId)
  const isDark = theme === 'dark'
  const tileUrl = isDark && basemap.darkUrl ? basemap.darkUrl : basemap.url
  const overlayUrl = isDark ? basemap.darkOverlayUrl : undefined
  const useDarkFilter = isDark && basemap.darkTileFilter === true
  const tileKey =
    basemap.id === 'osm'
      ? `${basemap.id}-${osmProxyVersion}`
      : `${basemap.id}-${isDark && basemap.darkUrl ? 'dark' : 'light'}`
  const initialCenter = toMapCoords(photo, basemap.gcj02)

  return (
    <div
      className={`side-mini-map${useDarkFilter ? ' map-dark-tiles' : ''}`}
      onClick={(e) => e.stopPropagation()}
      onDoubleClick={(e) => e.stopPropagation()}
    >
      <MapContainer
        center={initialCenter}
        zoom={DEFAULT_ZOOM}
        className="side-mini-map-canvas"
        zoomControl={false}
        attributionControl={false}
        scrollWheelZoom
      >
        <TileLayer
          key={tileKey}
          url={tileUrl}
          subdomains={basemap.subdomains}
          maxNativeZoom={isDark && basemap.darkUrl ? basemap.darkMaxNativeZoom : undefined}
        />
        {overlayUrl && (
          <TileLayer
            key={`${tileKey}-ref`}
            url={overlayUrl}
            subdomains={basemap.subdomains}
            maxNativeZoom={basemap.darkMaxNativeZoom}
          />
        )}
        <MiniMapResizeObserver />
        <SinglePhotoMarker photo={photo} basemap={basemap} />
      </MapContainer>
    </div>
  )
}

export default MiniPhotoMap
