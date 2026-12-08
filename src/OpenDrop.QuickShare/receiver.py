import asyncio
import base64
import ctypes
import ipaddress
import logging
import os
import sys
import tempfile
import threading
from ctypes import wintypes
from pathlib import Path

from nearshare.core.connection import Events, InboundConnection, build_endpoint_info, random_endpoint_id
from nearshare.core.mdns import SERVICE_TYPE, encode_instance_name
from wifi_mdns import WifiAdvertisement

log = logging.getLogger("OpenDrop.QuickShare")
MAX_FILE_SIZE = 100 * 1024 * 1024


def confirm(request, dialog_thread):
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
    dialog_thread.append(ctypes.windll.kernel32.GetCurrentThreadId())
    flags = 0x1 | 0x20 | 0x100 | 0x10000  # OK/Cancel, question, default Cancel, foreground
    return ctypes.windll.user32.MessageBoxW(None, message, "OpenDrop · Quick Share", flags) == 1


def close_confirmation(thread_id):
    user32 = ctypes.windll.user32
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user32.EnumThreadWindows.argtypes = [wintypes.DWORD, callback_type, wintypes.LPARAM]
    user32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]

    @callback_type
    def close_dialog(window, _):
        name = ctypes.create_unicode_buffer(32)
        user32.GetClassNameW(window, name, len(name))
        if name.value == "#32770":
            user32.PostMessageW(window, 0x0010, 0, 0)  # WM_CLOSE, equivalent to Cancel
        return True

    user32.EnumThreadWindows(thread_id, close_dialog, 0)


class Receiver:
    def __init__(self, device_name, inbox):
        self.device_name = device_name
        self.inbox = inbox
        self.active = None
        self.prompt = None

    async def accept(self, request):
        if self.prompt is not None and not self.prompt.done():
            return False
        dialog_thread = []
        self.prompt = asyncio.create_task(asyncio.to_thread(confirm, request, dialog_thread))
        try:
            return await asyncio.shield(self.prompt)
        except asyncio.CancelledError:
            while not self.prompt.done():
                if dialog_thread:
                    close_confirmation(dialog_thread[0])
                await asyncio.sleep(0.05)
            raise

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


async def run(address, inbox, name):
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
    advertisement = WifiAdvertisement(address, SERVICE_TYPE, service_name, port, endpoint_info)
    try:
        async with server:
            await advertisement.start()
            print("READY", flush=True)
            stop_task = asyncio.create_task(stop.wait())
            try:
                done, _ = await asyncio.wait((stop_task, advertisement.reader), return_when=asyncio.FIRST_COMPLETED)
                if advertisement.reader in done:
                    advertisement.reader.result()
            finally:
                stop_task.cancel()
                await asyncio.gather(stop_task, return_exceptions=True)
    finally:
        try:
            await advertisement.stop()
        finally:
            if receiver.active is not None:
                receiver.active.cancel()
                await asyncio.gather(receiver.active, return_exceptions=True)


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO)
    address = str(ipaddress.IPv4Address(sys.argv[1]))
    asyncio.run(run(address, Path(sys.argv[2]).resolve(), sys.argv[3]))
