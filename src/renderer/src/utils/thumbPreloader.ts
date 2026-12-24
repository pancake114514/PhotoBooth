/**
 * 渲染进程缩略图预解码与内存 LRU 缓存：
 * 1. 顺着滚动方向提前触发 thumbs:// 拉取与 img.decode()，让即将进入视口的卡片 0 帧出图；
 * 2. 持有最近 ~240 张已解码的 HTMLImageElement 引用，避免虚拟网格卸载后 Chromium 回收解码位图，
 *    上下往返滚动时零灰闪。
 */

const MAX_DECODED_IMAGES = 240
const MAX_PRELOAD_CONCURRENCY = 6

const decodedLru = new Map<string, HTMLImageElement>()
const inflight = new Set<string>()
let pendingQueue: string[] = []
let activeCount = 0

function touchLru(url: string, img: HTMLImageElement): void {
  decodedLru.delete(url)
  decodedLru.set(url, img)
  while (decodedLru.size > MAX_DECODED_IMAGES) {
    const oldest = decodedLru.keys().next().value
    if (oldest === undefined) break
    decodedLru.delete(oldest)
  }
}

function pump(): void {
  while (activeCount < MAX_PRELOAD_CONCURRENCY && pendingQueue.length > 0) {
    const url = pendingQueue.shift()!
    if (decodedLru.has(url) || inflight.has(url)) continue
    inflight.add(url)
    activeCount++

    const img = new Image()
    img.decoding = 'async'
    img.src = url

    const finish = (ok: boolean): void => {
      inflight.delete(url)
      activeCount--
      if (ok) touchLru(url, img)
      pump()
    }

    if (typeof img.decode === 'function') {
      img
        .decode()
        .then(() => finish(true))
        .catch(() => finish(img.complete && img.naturalWidth > 0))
    } else {
      img.onload = () => finish(true)
      img.onerror = () => finish(false)
    }
  }
}

/** 用当前滚动方向上的预取列表替换待解码队列（已命中 LRU 的仅刷新热度） */
export function setThumbPreloadUrls(urls: string[]): void {
  const next: string[] = []
  for (const url of urls) {
    const existing = decodedLru.get(url)
    if (existing) {
      touchLru(url, existing)
      continue
    }
    if (!inflight.has(url)) {
      next.push(url)
    }
  }
  pendingQueue = next
  pump()
}

/** 高速拖动滚动条时暂停离屏预解码，把全部解码与协议带宽让给当前视口 */
export function pauseThumbPreload(): void {
  pendingQueue = []
}
