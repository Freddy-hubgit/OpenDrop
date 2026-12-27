'use strict';
const desktop=location.hostname==='127.0.0.1';
const $=id=>document.getElementById(desktop?'offline-'+id:id), log=s=>{$('log').textContent+=s+'\n';};
const params=new URLSearchParams(location.hash.slice(1));
const enc=new TextEncoder(), dec=new TextDecoder();
const hex=b=>Array.from(b,x=>x.toString(16).padStart(2,'0')).join('');
const bytes=s=>Uint8Array.from(s.match(/../g)||[],x=>parseInt(x,16));
let pc, key, session, callback, testId;
function assert(x,m){if(!x)throw Error(m)}
async function seal(value,role){const iv=crypto.getRandomValues(new Uint8Array(12));const data=await crypto.subtle.encrypt({name:'AES-GCM',iv,additionalData:enc.encode('ODropRTC3:'+session+':'+role)},key,enc.encode(JSON.stringify(value)));return {iv:hex(iv),ct:hex(new Uint8Array(data))};}
async function unseal(o,role){assert(o&&/^[0-9a-f]{24}$/.test(o.iv)&&/^(?:[0-9a-f]{2})+$/.test(o.ct),'Ungültige Nachricht');return JSON.parse(dec.decode(await crypto.subtle.decrypt({name:'AES-GCM',iv:bytes(o.iv),additionalData:enc.encode('ODropRTC3:'+session+':'+role)},key,bytes(o.ct))));}
async function req(path,body){const opts={cache:'no-store',credentials:'omit',redirect:'error',signal:AbortSignal.timeout(desktop?100000:10000)};if(body!==undefined){opts.method='POST';opts.headers={'Content-Type':'application/json',...(desktop?{'X-OpenDrop-UI':'nearby'}:{})};opts.body=JSON.stringify(body);}const r=await fetch(path,opts);if(!r.ok){let msg='HTTP '+r.status;try{const e=await r.json();msg=e.detail||e.message||(typeof e==='string'?e:msg);}catch{}throw Error(msg);}return r.json();}
async function gather(){if(pc.iceGatheringState==='complete')return;await new Promise((ok,no)=>{const t=setTimeout(()=>{pc.removeEventListener('icegatheringstatechange',done);no(Error('ICE-Zeitlimit'));},12000);function done(){if(pc.iceGatheringState==='complete'){clearTimeout(t);pc.removeEventListener('icegatheringstatechange',done);ok();}}pc.addEventListener('icegatheringstatechange',done);done();});}
const CHUNK=32768, FILE_LIMIT=150_000_000;
let dc,tx=null,rx=null,downloadUrl=null,runId=0;
const controls=$('transfer'), sendBtn=$('sendFile'), selectFile=$('file');
function ui(){const open=dc?.readyState==='open';controls.hidden=!open;sendBtn.disabled=!open||!!tx||!!rx||!selectFile.files.length;}
selectFile.onchange=ui;
function signal(m){assert(dc?.readyState==='open','Datenkanal geschlossen');dc.send(JSON.stringify(m));}
function timed(label,ms=120000){let resolve,reject;const promise=new Promise((a,b)=>{resolve=a;reject=b});promise.catch(()=>{});const timer=setTimeout(()=>reject(Error(label+': Zeitlimit')),ms);return {promise,resolve:v=>{clearTimeout(timer);resolve(v)},reject:e=>{clearTimeout(timer);reject(e)}};}
function report(label,n,ms){log(`${label}: ${(n/1e6).toFixed(2)} MB | ${(ms/1000).toFixed(2)} s | ${(n/ms/1000).toFixed(2)} MB/s | ${(n/ms/125).toFixed(1)} Mbit/s`);}
function stopTransfer(e){log('TRANSFERFEHLER: '+e.message);tx?.accept.reject(e);tx?.done.reject(e);tx=rx=null;pc?.close();ui();}
async function drain(){while(dc.bufferedAmount>1024*1024){assert(dc.readyState==='open','Datenkanal geschlossen');await new Promise(r=>setTimeout(r,10));}}
async function sendPayload(kind,size,source,name=''){
 assert(!tx&&!rx&&dc?.readyState==='open','Andere Übertragung aktiv');
 const id=hex(crypto.getRandomValues(new Uint8Array(8))), accept=timed('Annahme',90000),done=timed('Empfangsbestätigung',600000);
 tx={id,accept,done};ui();
 try{
  const digest=hex(new Uint8Array(await crypto.subtle.digest('SHA-256',await source.arrayBuffer())));
  tx.digest=digest;signal({t:'offer',kind,id,size,name,sha256:digest});await accept.promise;
  const start=performance.now();let seq=0;
  for(let offset=0;offset<size;offset+=CHUNK){await drain();const n=Math.min(CHUNK,size-offset),payload=new Uint8Array(await source.slice(offset,offset+n).arrayBuffer());assert(payload.length===n,'Dateigröße geändert');const frame=new Uint8Array(n+4);new DataView(frame.buffer).setUint32(0,seq++);frame.set(payload,4);dc.send(frame);if(seq%128===0){$('progress').textContent=`Sende ${(Math.min(offset+n,size)/1e6).toFixed(1)} / ${(size/1e6).toFixed(1)} MB`;await new Promise(r=>setTimeout(r,0));}}
  signal({t:'end',id});await done.promise;report('Datei gesendet',size,Math.max(1,performance.now()-start));$('progress').textContent='Übertragung abgeschlossen · SHA-256 bestätigt.';
 }catch(e){if(e.message!=='Abgelehnt')stopTransfer(e);throw e;}finally{tx=null;ui();}
}
function validOffer(m){return /^[a-f0-9]{16}$/.test(m.id||'')&&Number.isSafeInteger(m.size)&&m.size>=0&&m.kind==='file'&&m.size<=FILE_LIMIT&&typeof m.name==='string'&&m.name.length>0&&m.name.length<=255&&/^[a-f0-9]{64}$/.test(m.sha256||'');}
async function onControl(m){
 if(m.t==='offer'){
  assert(validOffer(m),'Ungültiges Angebot');
  if(tx||rx||!confirm(`Datei empfangen?\n${m.name}\n${(m.size/1e6).toFixed(2)} MB`)){signal({t:'reject',id:m.id});return;}
  rx={...m,received:0,seq:0,start:performance.now(),parts:[]};signal({t:'accept',id:m.id});ui();return;
 }
 if(m.t==='accept'||m.t==='reject'||m.t==='ack'){
  assert(tx&&m.id===tx.id,'Unpassende Antwort');
  if(m.t==='accept')tx.accept.resolve();else if(m.t==='reject'){tx.accept.reject(Error('Abgelehnt'));tx.done.reject(Error('Abgelehnt'));}else {assert(m.sha256===tx.digest,'SHA-256-Bestätigung stimmt nicht');tx.done.resolve();}return;
 }
 if(m.t==='end'){
  assert(rx&&m.id===rx.id&&rx.received===rx.size,'Unvollständige Übertragung');
  const r=rx, blob=new Blob(r.parts,{type:'application/octet-stream'});
  const digest=hex(new Uint8Array(await crypto.subtle.digest('SHA-256',await blob.arrayBuffer())));
  assert(digest===r.sha256,'SHA-256-Prüfung fehlgeschlagen');
  assert(rx===r&&dc?.readyState==='open','Verbindung beendet');
  const safe=r.name.replace(/[\\/\x00-\x1f]/g,'_').replace(/^\.+$/,'Datei')||'Datei';
  if(desktop){
   const response=await fetch('/owner/offline/save?name='+encodeURIComponent(safe),{method:'POST',headers:{'X-OpenDrop-UI':'nearby','Content-Type':'application/octet-stream'},body:blob});
   assert(response.ok,'Speichern im Empfangsordner fehlgeschlagen: HTTP '+response.status);
  }else{
   if(downloadUrl)URL.revokeObjectURL(downloadUrl);downloadUrl=URL.createObjectURL(blob);
   const a=$('download');a.href=downloadUrl;a.download=safe;a.textContent='Empfangene Datei speichern: '+safe;a.hidden=false;
  }
  rx=null;report('Datei empfangen',r.size,Math.max(1,performance.now()-r.start));signal({t:'ack',id:r.id,sha256:digest});$('progress').textContent='Empfang abgeschlossen · SHA-256 bestätigt.';ui();return;
 }
 throw Error('Unbekannte Nachricht');
}
function onBinary(buf){assert(rx&&buf instanceof ArrayBuffer&&buf.byteLength>=5&&buf.byteLength<=CHUNK+4,'Ungültiger Datenblock');const n=buf.byteLength-4;assert(new DataView(buf).getUint32(0)===rx.seq++&&n===Math.min(CHUNK,rx.size-rx.received),'Block fehlt oder Größe ungültig');if(rx.parts)rx.parts.push(new Uint8Array(buf,4));rx.received+=n;if(rx.seq%128===0)$('progress').textContent=`Empfange ${(rx.received/1e6).toFixed(1)} / ${(rx.size/1e6).toFixed(1)} MB`;}
function channel(ch){dc=ch;ch.binaryType='arraybuffer';ch.onopen=()=>{log('DataChannel geöffnet: DTLS-verschlüsselt');$('status').textContent='Direktverbindung erfolgreich';if(!desktop){testId=hex(crypto.getRandomValues(new Uint8Array(16)));ch.send('TEST:'+testId);}ui();};ch.onmessage=e=>{try{if(desktop&&typeof e.data==='string'&&/^TEST:[0-9a-f]{32}$/.test(e.data)){log('Verbindung bestätigt.');ch.send('OK:'+e.data.slice(5));}else if(!desktop&&e.data==='OK:'+testId){log('Antwort vom Laptop empfangen. TEST BESTANDEN.');$('status').textContent='Verbunden. Dateien können übertragen werden.';}else if(typeof e.data==='string'){void onControl(JSON.parse(e.data)).catch(stopTransfer);}else onBinary(e.data);}catch(err){stopTransfer(err);}};ch.onerror=()=>stopTransfer(Error('Datenkanalfehler'));ch.onclose=()=>{tx?.accept.reject(Error('Verbindung getrennt'));tx?.done.reject(Error('Verbindung getrennt'));ui();};}
sendBtn.onclick=async()=>{const f=selectFile.files[0];if(!f)return;if(f.size>FILE_LIMIT){log('Dateilimit: 150 MB.');return;}try{await sendPayload('file',f.size,f,f.name);}catch(e){log(e.message);}};
async function init(secret){assert(isSecureContext&&crypto.subtle,'Kein sicherer Browserkontext');assert(/^[0-9a-f]{64}$/.test(secret),'Ungültiger Schlüssel');key=await crypto.subtle.importKey('raw',bytes(secret),'AES-GCM',false,['encrypt','decrypt']);pc=new RTCPeerConnection({iceServers:[]});pc.oniceconnectionstatechange=()=>log('ICE: '+pc.iceConnectionState);pc.onconnectionstatechange=()=>log('WebRTC: '+pc.connectionState);}
async function laptop(){const generation=runId;const cfg=await req('/owner/offline/config');assert(runId===generation,'Einladung beendet');session=cfg.session;await init(cfg.secret);assert(runId===generation,'Einladung beendet');channel(pc.createDataChannel('test'));await pc.setLocalDescription(await pc.createOffer());await gather();assert(runId===generation,'Einladung beendet');await req('/owner/offline/offer',await seal(pc.localDescription,'offer'));assert(runId===generation,'Einladung beendet');$('invite').textContent='Mit dem Smartphone scannen. Browser-Netzwerkzugriff erlauben.';const a=document.createElement('a');a.textContent='Einladungslink kopieren/öffnen';a.href=cfg.url;$('invite').append(document.createElement('br'),a);if(cfg.hasQr){$('qr-toggle').textContent='QR-Code ausblenden';$('qr').src='/owner/offline/qr?wifi=false&t='+Date.now();$('qr-tile').hidden=false;$('qr-toggle').hidden=false;}log('Warte auf Antwort des Handys (max. 300 Sekunden).');for(let i=0;i<300;i++){assert(runId===generation,'Einladung beendet');const r=await req('/owner/offline/answer');assert(runId===generation,'Einladung beendet');if(r.answer){await pc.setRemoteDescription(await unseal(r.answer,'answer'));log('Authentifizierte Antwort angenommen.');return;}await new Promise(r=>setTimeout(r,1000));}throw Error('Keine Antwort innerhalb von 300 Sekunden');}
async function phone(){session=params.get('id');const ip=params.get('ip');assert(/^[0-9a-f]{32}$/.test(session||''),'QR-Code fehlt oder ungültig');assert(/^(?:10\.|192\.168\.|172\.(?:1[6-9]|2\d|3[01])\.)[0-9.]+$/.test(ip||'')&&ip.split('.').length===4&&ip.split('.').every(x=>/^\d{1,3}$/.test(x)&&+x<=255),'Keine private IPv4-Adresse');callback='http://'+ip+':5181';await init(params.get('k')||'');history.replaceState(null,'',location.pathname);log('Sicherer Kontext: '+isSecureContext);log('Teste lokalen HTTP-Rückkanal …');const offer=await req(callback+'/signal/'+session);log('Lokaler HTTP-Zugriff erfolgreich.');await pc.setRemoteDescription(await unseal(offer,'offer'));log('Angebot authentifiziert.');pc.ondatachannel=e=>channel(e.channel);await pc.setLocalDescription(await pc.createAnswer());await gather();await req(callback+'/signal/'+session,await seal(pc.localDescription,'answer'));log('Verschlüsselte Antwort an Laptop gesendet.');}
if(desktop){
 let supported=false, platform="";
 async function status(){
  const data=await req('/owner/offline/status');supported=data.supported;platform=data.platform;
  $('feature').hidden=!supported;
  if(supported){$('start').disabled=data.active; $('stop').hidden=!data.active;if(data.recoveryError)$('status').textContent=data.recoveryError;else if(data.active)$('status').textContent='Hotspot aktiv. Zum erneuten Verbinden zuerst beenden.';}
 }
 async function action(path){return req('/owner/offline/'+path,{});}
 $('start').onclick=async()=>{
  if(!supported||!confirm(platform==='Windows'?'OpenDrop erstellt ein lokales Wi-Fi-Direct-Netz. Die bestehende WLAN-Verbindung kann bestehen bleiben; Internet wird nicht benötigt. Fortfahren?':'OpenDrop erstellt einen temporären Hotspot. Die aktuelle WLAN-Verbindung wird getrennt und beim Beenden wiederhergestellt. Fortfahren?'))return;
  $('start').disabled=true;$('status').textContent='Hotspot wird eingerichtet …';$('log').textContent='';
  const generation=++runId;
  try{
   const data=await action('start');$('stop').hidden=false;$('wifi-panel').hidden=false;$('wifi').src='/owner/offline/qr?wifi=true&t='+Date.now();$('ssid').textContent=data.ssid;
   $('status').textContent='Warte auf Smartphone …';await laptop();
  }catch(e){if(runId===generation){$('status').textContent=e.message;pc?.close();try{await status();}catch{}}}
 };
 $('stop').onclick=async()=>{
  if((tx||rx)&&!confirm('Laufende Übertragung abbrechen?'))return;
  $('stop').disabled=true;++runId;pc?.close();tx=rx=null;dc=null;ui();
  try{await action('stop');$('wifi-panel').hidden=true;$('qr-tile').hidden=true;$('qr-toggle').hidden=true;$('invite').textContent='';$('start').disabled=false;$('stop').hidden=true;$('status').textContent='Hotspot beendet.';}
  catch(e){$('status').textContent=e.message;}finally{$('stop').disabled=false;}
 };
 $('qr-toggle').onclick=()=>{const tile=$('qr-tile');tile.hidden=!tile.hidden;$('qr-toggle').textContent=tile.hidden?'QR-Code anzeigen':'QR-Code ausblenden';};
 void status().catch(()=>{});
}else{
 $('start').onclick=async()=>{$('start').disabled=true;try{await phone();}catch(e){log('FEHLER: '+e.message);$('status').textContent='Verbindung fehlgeschlagen. Neue Einladung scannen.';pc?.close();}};
 if('serviceWorker' in navigator){navigator.serviceWorker.register('./sw.js').then(()=>navigator.serviceWorker.ready).then(()=>log('Offline-Seite 1 zwischengespeichert.')).catch(e=>log('Offline-Speicher nicht verfügbar: '+e.message));}
 $('status').textContent=params.has('id')?'Einladung erkannt. Bitte verbinden und gegebenenfalls Zugriff auf das lokale Netzwerk erlauben.':'Bereit für Offline-Transfer. QR-Code von OpenDrop scannen.';
}
