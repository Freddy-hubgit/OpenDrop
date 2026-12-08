import asyncio
import base64
import ctypes
import ipaddress
import logging
import os
import sys
import tempfile
import threading
from pathlib import Path

from nearshare.core.connection import Events, InboundConnection, build_endpoint_info, random_endpoint_id
from nearshare.core.mdns import SERVICE_TYPE, encode_instance_name
from windows_mdns import WindowsAdvertisement

log = logging.getLogger("OpenDrop.QuickShare")
MAX_FILE_SIZE = 100 * 1024 * 1024


def confirm(request):
    if len(request.files) != 1 or request.total_size > MAX_FILE_SIZE:
        return False
    file = request.files[0]
    sender = "".join(c for c in request.device_name if c.isprintable())[:80]
    message = (
        f"{sender} möchte dir diese Datei über Quick Share senden:\n\n"
        f"{file.name} ({file.size:,} Byte)\n\n"
        f"Code: {request.pin}\n"
        "Stimmt der Code auf beiden Geräten überein?"
    )
    flags = 0x4 | 0x20 | 0x100 | 0x10000  # Yes/No, question, default No, foreground
    return ctypes.windll.user32.MessageBoxW(None, message, "OpenDrop · Quick Share", flags) == 6


class Receiver:
    def __init__(self, device_name, inbox):
        self.device_name = device_name
        self.inbox = inbox
        self.active = None
        self.prompt = None

    async def accept(self, request):
        if self.prompt is not None and not self.prompt.done():
            return False
        self.prompt = asyncio.create_task(asyncio.to_thread(confirm, request))
        return await asyncio.shield(self.prompt)

    def complete(self, sender, paths):
        for path in paths:
            for index in range(1000):
                name = path.name if index == 0 else f"{path.stem} ({index}){path.suffix}"
                try:
                    os.rename(path, self.inbox / name)
                    log.info("File saved (%d bytes)", (self.inbox / name).stat().st_size)
                    break
                except FileExistsError:
                    continue
            else:
                raise OSError("No available destination filename")

    async def receive(self, reader, writer):
        if self.active is not None:
            writer.close()
            await writer.wait_closed()
            return
        self.active = asyncio.current_task()
        events = Events(on_transfer_request=self.accept, on_complete=self.complete)
        try:
            with tempfile.TemporaryDirectory(prefix=".opendrop-quick-", dir=self.inbox) as staging:
                connection = InboundConnection(reader, writer, events, self.device_name, Path(staging))
                await asyncio.wait_for(connection.run(), 360)
        except (OSError, ValueError, TimeoutError):
            log.exception("Incoming transfer failed")
        finally:
            writer.close()
            self.active = None


async def run(address, index, inbox, name):
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()

    def watch_parent():
        sys.stdin.buffer.read()
        loop.call_soon_threadsafe(stop.set)

    threading.Thread(target=watch_parent, daemon=True).start()
    inbox.mkdir(parents=True, exist_ok=True)
    receiver = Receiver(name, inbox)
    server = await asyncio.start_server(receiver.receive, address, 0)
    port = server.sockets[0].getsockname()[1]
    service_name = f"{encode_instance_name(random_endpoint_id())}.{SERVICE_TYPE}"
    endpoint_info = base64.urlsafe_b64encode(build_endpoint_info(name)).decode("ascii").rstrip("=")
    advertisement = WindowsAdvertisement(address, index, service_name, port, endpoint_info)
    try:
        async with server:
            await asyncio.to_thread(advertisement.start)
            print("READY", flush=True)
            await stop.wait()
    finally:
        try:
            await asyncio.to_thread(advertisement.stop)
        finally:
            if receiver.active is not None:
                receiver.active.cancel()
                await asyncio.gather(receiver.active, return_exceptions=True)


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO)
    address = str(ipaddress.IPv4Address(sys.argv[1]))
    asyncio.run(run(address, int(sys.argv[2]), Path(sys.argv[3]).resolve(), sys.argv[4]))
