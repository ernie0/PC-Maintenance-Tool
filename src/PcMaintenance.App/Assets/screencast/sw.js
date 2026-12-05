const CACHE_NAME = 'screen-assistant-pwa-v1';
const STATIC_ASSETS = [
  './icons/icon.svg',
  './icons/icon-192.png',
  './icons/icon-512.png',
  './icons/icon-maskable-512.png',
  './icons/apple-touch-icon.png',
  './manifest-screen.webmanifest',
  './manifest-mobile.webmanifest'
];

const OPTIONAL_SHELL_ASSETS = [
  './',
  './index.html',
  './screen.html',
  './mobile.html',
  './firebase-config.js',
  './manifest.webmanifest'
];

self.addEventListener('install', (event) => {
  event.waitUntil((async () => {
    const cache = await caches.open(CACHE_NAME);
    await cache.addAll(STATIC_ASSETS);
    await Promise.allSettled(
      OPTIONAL_SHELL_ASSETS.map(async (asset) => {
        try {
          const res = await fetch(asset, { cache: 'no-cache' });
          if (res.ok) await cache.put(asset, res);
        } catch (e) {}
      })
    );
    await self.skipWaiting();
  })());
});

self.addEventListener('activate', (event) => {
  event.waitUntil((async () => {
    const keys = await caches.keys();
    await Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)));
    await self.clients.claim();
  })());
});

function isCacheableCdn(url) {
  return (
    url.hostname === 'cdnjs.cloudflare.com' ||
    (url.hostname === 'www.gstatic.com' && url.pathname.startsWith('/firebasejs/'))
  );
}

self.addEventListener('fetch', (event) => {
  const { request } = event;
  if (request.method !== 'GET') return;

  const url = new URL(request.url);
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return;

  // 同源靜態圖示：Stale-While-Revalidate
  if (url.origin === self.location.origin && url.pathname.includes('/icons/')) {
    event.respondWith((async () => {
      const cache = await caches.open(CACHE_NAME);
      const cached = await cache.match(url.pathname);
      const fetchPromise = fetch(request).then((res) => {
        if (res && res.ok) cache.put(url.pathname, res.clone());
        return res;
      }).catch(() => cached);
      return cached || fetchPromise;
    })());
    return;
  }

  // 同源頁面與設定檔：Network-First（確保隨時取得最新功能更新，斷線時回退快取）
  if (url.origin === self.location.origin) {
    event.respondWith((async () => {
      const cache = await caches.open(CACHE_NAME);
      try {
        const networkRes = await fetch(request);
        if (networkRes && networkRes.ok) {
          await cache.put(url.origin + url.pathname, networkRes.clone());
        }
        return networkRes;
      } catch (err) {
        const cached = await cache.match(url.origin + url.pathname) || await cache.match(request, { ignoreSearch: true });
        if (cached) return cached;
        throw err;
      }
    })());
    return;
  }

  // 允許快取的靜態前端 CDN 套件（QRCode.js / PDF.js / Firebase SDK）
  if (isCacheableCdn(url)) {
    event.respondWith((async () => {
      const cache = await caches.open(CACHE_NAME);
      const cached = await cache.match(request);
      const networkPromise = fetch(request).then((res) => {
        if (res && (res.ok || res.type === 'opaque')) {
          cache.put(request, res.clone());
        }
        return res;
      }).catch(() => cached);
      return cached || networkPromise;
    })());
  }
});
