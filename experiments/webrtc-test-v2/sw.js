const CACHE='opendrop-webrtc-test-v2-2';
self.addEventListener('install', event=>event.waitUntil(caches.open(CACHE).then(c=>c.add(new Request(new URL('./',self.location.href),{cache:'reload'}))).then(()=>self.skipWaiting())));
self.addEventListener('activate', event=>event.waitUntil(caches.delete('opendrop-webrtc-test-v2-1').then(()=>self.clients.claim())));
self.addEventListener('fetch', event=>{const u=new URL(event.request.url);if(event.request.method==='GET'&&event.request.mode==='navigate'&&u.origin===self.location.origin&&u.pathname===new URL('./',self.location.href).pathname){event.respondWith(fetch(event.request).catch(()=>caches.match('./')));}});
