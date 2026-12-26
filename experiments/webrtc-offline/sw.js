const CACHE='opendrop-offline-1';
const root=new URL('./',self.location.href).href;
self.addEventListener('install',event=>event.waitUntil(caches.open(CACHE).then(c=>c.addAll(['./','./offline.js'].map(u=>new Request(new URL(u,root),{cache:'reload'})))).then(()=>self.skipWaiting())));
self.addEventListener('activate',event=>event.waitUntil(self.clients.claim()));
self.addEventListener('fetch',event=>{
 const u=new URL(event.request.url), r=new URL(root);
 if(event.request.method!=='GET'||u.origin!==r.origin)return;
 if(u.pathname===r.pathname||u.pathname===r.pathname+'index.html'){
  event.respondWith(fetch(event.request).catch(()=>caches.open(CACHE).then(c=>c.match(root))));return;
 }
 if(u.href===new URL('offline.js',root).href)event.respondWith(fetch(event.request).catch(()=>caches.match(u.href)));
});
