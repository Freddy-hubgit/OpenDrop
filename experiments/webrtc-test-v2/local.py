import argparse, io, ipaddress, json, secrets, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlencode

p=argparse.ArgumentParser(); p.add_argument('ip',help='Lokale WLAN IPv4 des Laptops'); p.add_argument('--page',default='https://freddy-hubgit.github.io/OpenDrop/webrtc-test-v2/'); args=p.parse_args()
ip=ipaddress.IPv4Address(args.ip)
if not any(ip in ipaddress.ip_network(n) for n in ('10.0.0.0/8','172.16.0.0/12','192.168.0.0/16')): p.error('Private WLAN-Adresse erforderlich')
from urllib.parse import urlsplit
u=urlsplit(args.page)
if u.scheme!='https' or not u.hostname or u.username or u.password or u.fragment: p.error('HTTPS-Seite erforderlich')
origin=f'{u.scheme}://{u.netloc}'
sid=secrets.token_hex(16); secret=secrets.token_hex(32)
url=args.page+'#'+urlencode({'id':sid,'ip':str(ip),'k':secret})
state={'offer':None,'answer':None}; lock=threading.Lock(); expires=time.monotonic()+600
page=Path(__file__).with_name('index.html').read_bytes()
try:
    import qrcode
    b=io.BytesIO(); qrcode.make(url).save(b,format='PNG'); qr=b.getvalue()
except ImportError: qr=None
class Handler(BaseHTTPRequestHandler):
    def log_message(self,*a): pass
    def reply(self,status,data=b'',ctype='application/json',cors=False):
        if not isinstance(data,bytes): data=json.dumps(data).encode()
        self.send_response(status); self.send_header('Content-Type',ctype); self.send_header('Content-Length',str(len(data))); self.send_header('Cache-Control','no-store'); self.send_header('X-Content-Type-Options','nosniff'); self.send_header('Referrer-Policy','no-referrer')
        if cors:
            self.send_header('Access-Control-Allow-Origin',origin);self.send_header('Vary','Origin');self.send_header('Access-Control-Allow-Methods','GET, POST, OPTIONS');self.send_header('Access-Control-Allow-Headers','Content-Type');self.send_header('Access-Control-Allow-Private-Network','true')
        if ctype=='text/html': self.send_header('Content-Security-Policy',"default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'")
        self.end_headers();self.wfile.write(data)
    def local(self): return self.server.server_address[0]=='127.0.0.1' and self.headers.get('Host')=='127.0.0.1:5181'
    def remote(self): return self.server.server_address[0]==str(ip) and self.headers.get('Host')==f'{ip}:5181' and self.headers.get('Origin')==origin and self.path=='/signal/'+sid and time.monotonic()<expires
    def do_OPTIONS(self): self.reply(204 if self.remote() else 403,cors=self.remote())
    def do_GET(self):
        if self.local():
            if urlsplit(self.path).path=='/': return self.reply(200,page,'text/html')
            if self.path=='/config': return self.reply(200,{'session':sid,'secret':secret,'url':url,'hasQr':qr is not None})
            if self.path=='/qr' and qr: return self.reply(200,qr,'image/png')
            if self.path=='/answer':
                with lock: return self.reply(200,{'answer':state['answer']})
        if self.remote():
            with lock: v=state['offer']
            print('Handy: lokales Angebot abgefragt',flush=True)
            return self.reply(200 if v else 409,v or {},cors=True)
        self.reply(404)
    def do_POST(self):
        local=self.local() and self.path=='/offer' and self.headers.get('Origin')=='http://127.0.0.1:5181'
        remote=self.remote()
        if not (local or remote): return self.reply(403)
        try:
            length=int(self.headers.get('Content-Length','0')); assert 0<length<=65536
            v=json.loads(self.rfile.read(length)); assert set(v)=={'iv','ct'} and len(bytes.fromhex(v['iv']))==12 and 16<=len(bytes.fromhex(v['ct']))<=32768
        except (ValueError,TypeError,AssertionError,KeyError): return self.reply(400,cors=remote)
        with lock:
            k='offer' if local else 'answer'
            if state[k] is not None or (remote and state['offer'] is None): return self.reply(409,cors=remote)
            state[k]=v
        print('Laptop: Angebot bereit' if local else 'Handy: verschlüsselte Antwort angekommen',flush=True);self.reply(200,{'ok':True},cors=remote)
servers=[ThreadingHTTPServer((addr,5181),Handler) for addr in ('127.0.0.1',str(ip))]
for s in servers: threading.Thread(target=s.serve_forever,daemon=True).start()
print('Am Laptop öffnen: http://127.0.0.1:5181\nEinladung gilt 10 Minuten. Strg+C beendet den Test.',flush=True)
if qr is None: print('QR-Code nicht verfügbar; Link wird trotzdem im Desktop-Browser angezeigt. Installiere qrcode[pil] für QR.',flush=True)
try:
    while True: time.sleep(1)
except KeyboardInterrupt:
    for s in servers: s.shutdown();s.server_close()
