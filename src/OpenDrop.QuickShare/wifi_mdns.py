import asyncio
import socket
import time

from zeroconf import DNSAddress, DNSIncoming, DNSOutgoing, DNSPointer, DNSService, DNSText

GROUP = "224.0.0.251"
PORT = 5353
TTL = 120
IN = 1
CACHE_FLUSH = 0x8001
A, PTR, TXT, SRV, ANY = 1, 12, 16, 33, 255


class WifiAdvertisement:
    def __init__(self, address, service_type, instance, port, endpoint_info):
        self.address = socket.inet_aton(address)
        self.service_type = service_type
        self.instance = instance
        self.port = port
        self.host = f"{instance.split('.')[0]}.local."
        txt_entry = f"n={endpoint_info}".encode("ascii")
        self.txt = bytes([len(txt_entry)]) + txt_entry
        self.socket = None
        self.reader = None

    def records(self, ttl):
        return (
            DNSPointer(self.service_type, PTR, IN, ttl, self.instance),
            DNSService(self.instance, SRV, CACHE_FLUSH, ttl, 0, 0, self.port, self.host),
            DNSText(self.instance, TXT, CACHE_FLUSH, ttl, self.txt),
            DNSAddress(self.host, A, CACHE_FLUSH, ttl, self.address),
        )

    async def start(self):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            sock.bind(("", PORT))
            sock.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP,
                            socket.inet_aton(GROUP) + self.address)
            sock.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, self.address)
            sock.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 255)
            sock.setsockopt(socket.IPPROTO_IP, socket.IP_TTL, 255)
            sock.setblocking(False)
            self.socket = sock
            await self.send((GROUP, PORT), TTL)
            self.reader = asyncio.create_task(self.listen())
        except BaseException:
            self.socket = None
            sock.close()
            raise

    async def send(self, destination, ttl, query=None, legacy=False):
        reply = DNSOutgoing(0x8400, multicast=not legacy, id_=query.id if legacy else 0)
        if legacy:
            for question in query.questions:
                reply.add_question(question)
            ttl = min(ttl, 10)
        for record in self.records(ttl):
            reply.add_answer_at_time(record, 0)
        loop = asyncio.get_running_loop()
        for packet in reply.packets():
            await loop.sock_sendto(self.socket, packet, destination)

    async def listen(self):
        loop = asyncio.get_running_loop()
        last_multicast = 0.0
        while True:
            try:
                payload, source = await asyncio.wait_for(loop.sock_recvfrom(self.socket, 9000), 30)
            except TimeoutError:
                await self.send((GROUP, PORT), TTL)
                continue
            query = DNSIncoming(payload)
            if not query.valid or not query.is_query():
                continue
            matches = [
                q for q in query.questions
                if q.class_ in (IN, ANY) and (
                    (q.name.lower() == self.service_type.lower() and q.type in (PTR, ANY)) or
                    (q.name.lower() == self.instance.lower() and q.type in (SRV, TXT, ANY)) or
                    (q.name.lower() == self.host.lower() and q.type in (A, ANY))
                )
            ]
            if not matches:
                continue
            legacy = source[1] != PORT
            unicast = legacy or all(q.unicast for q in matches)
            if unicast:
                await self.send(source, TTL, query, legacy)
            elif time.monotonic() - last_multicast >= 0.25:
                await self.send((GROUP, PORT), TTL)
                last_multicast = time.monotonic()

    async def stop(self):
        if self.socket is None:
            return
        if self.reader is not None:
            self.reader.cancel()
            await asyncio.gather(self.reader, return_exceptions=True)
        try:
            await self.send((GROUP, PORT), 0)
        finally:
            self.socket.close()
            self.socket = None
