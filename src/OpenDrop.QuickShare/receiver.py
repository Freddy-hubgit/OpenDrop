import asyncio
import base64
import ctypes
import errno
import ipaddress
import json
import logging
import os
import shutil
import sys
import tempfile
import threading
import uuid
from pathlib import Path

from nearshare.core.connection import Events, InboundConnection, OutboundConnection, TransferDeclined, build_endpoint_info, random_endpoint_id
from nearshare.core.mdns import Browser, SERVICE_TYPE, encode_instance_name
from nearshare.core.peer_names import PeerNames
from nearshare.core.fast_init import FastInitiation
from wifi_mdns import WifiAdvertisement

log = logging.getLogger("OpenDrop.QuickShare")
MAX_FILE_SIZE = 100 * 1024 * 1024


def publish_received(source, destination):
    """Move a staged file without replacing an existing destination."""
    if os.name == "nt":
        os.rename(source, destination)
        return
    try:
        # The staging directory lives in the inbox, so this is normally
        # an atomic, no-replace operation on the same filesystem.
        os.link(source, destination, follow_symlinks=False)
    except FileExistsError:
        raise
    except OSError as error:
        if error.errno not in (errno.EXDEV, errno.EPERM, errno.EACCES,
                               errno.EOPNOTSUPP, errno.ENOSYS):
            raise
        # Filesystems without hard links (e.g. some removable drives).
        # Exclusive creation also protects against concurrent receivers.
        created = False
        try:
            with source.open("rb") as incoming:
                with destination.open("xb") as outgoing:
                    created = True
                    shutil.copyfileobj(incoming, outgoing)
                    outgoing.flush()
        except BaseException:
            if created:
                destination.unlink(missing_ok=True)
            raise
    source.unlink()


def self_test():
    from unittest.mock import patch

    from contextlib import nullcontext

    with tempfile.TemporaryDirectory() as folder:
        root = Path(folder)
        for fallback in (False, True):
            staged = root / "incoming"
            target = root / "existing"
            staged.write_bytes(b"new")
            target.write_bytes(b"existing")
            factory = (lambda: patch("os.link", side_effect=OSError(errno.EOPNOTSUPP, "no hardlinks"))) \
                if fallback and os.name != "nt" else nullcontext
            with factory():
                try:
                    publish_received(staged, target)
                except FileExistsError:
                    pass
                else:
                    raise AssertionError("existing file was replaced")
            assert target.read_bytes() == b"existing"
            assert staged.read_bytes() == b"new"
            target.unlink()
            with factory():
                publish_received(staged, target)
            assert target.read_bytes() == b"new"
            assert not staged.exists()
        if os.name != "nt":
            staged.write_bytes(b"new")
            target.unlink()
            with patch("os.link", side_effect=OSError(errno.EOPNOTSUPP, "no hardlinks")), \
                    patch("shutil.copyfileobj", side_effect=OSError("simulated write failure")):
                try:
                    publish_received(staged, target)
                except OSError:
                    pass
                else:
                    raise AssertionError("simulated write failure did not propagate")
            assert staged.read_bytes() == b"new"
            assert not target.exists()
    if sys.platform.startswith("linux"):
        from dbus_next import BusType, PropertyAccess, Variant
        from dbus_next.aio import MessageBus
        from dbus_next.service import ServiceInterface, dbus_property, method
        from nearshare.core.fast_init import build_payload
        assert len(Variant("ay", build_payload("AB12")).value) == 23
    print("Quick Share self-test: OK", flush=True)


class Receiver:
    def __init__(self, device_name, inbox, on_received_name, fast_init=None):
        self.fast_init = fast_init
        self.on_received_name = on_received_name
        self.device_name = device_name
        self.inbox = inbox
        self.active = None
        self.prompt = None
        self.outgoing = None

    async def accept(self, request):
        if len(request.files) != 1 or request.total_size > MAX_FILE_SIZE:
            return False
        offer = request.files[0]
        request_id = uuid.uuid4().hex
        decision = asyncio.get_running_loop().create_future()
        self.prompt = (request_id, decision)
        try:
            print("REQUEST " + json.dumps({
                "id": request_id,
                "sender": "".join(c for c in request.device_name if c.isprintable())[:80],
                "name": offer.name, "size": offer.size, "pin": request.pin,
            }), flush=True)
            return await decision
        finally:
            self.prompt = None
            print("CLOSED " + request_id, flush=True)

    def respond(self, line, browser):
        if line == "REFRESH":
            browser.refresh()
            if self.fast_init is not None:
                self.fast_init.request()
            return
        if line == "STOP_SEARCH":
            if self.fast_init is not None:
                self.fast_init.stop()
            return
        if line.startswith("SEND "):
            self.start_send(json.loads(line[5:]), browser)
            return
        request_id, separator, answer = line.partition(" ")
        if separator and self.prompt is not None:
            current_id, decision = self.prompt
            if request_id == current_id and answer in ("accept", "decline") and not decision.done():
                decision.set_result(answer == "accept")

    def start_send(self, request, browser):
        if self.outgoing is not None and not self.outgoing.done():
            return
        peer = next((p for p in browser.peers.values() if p.instance == request["id"]), None)
        path = Path(request["path"])
        self.outgoing = asyncio.create_task(self.send(peer, path))

    async def send(self, peer, path):
        pin = None

        def report(state):
            print("SEND_STATE " + json.dumps({"state": state, "pin": pin}), flush=True)

        def show_pin(_, code):
            nonlocal pin
            pin = code
            report("pin")

        try:
            if peer is None or not peer.port or not path.is_file():
                report("unavailable")
                return
            size = path.stat().st_size
            if size > MAX_FILE_SIZE:
                report("unavailable")
                return
            events = Events(on_pin=show_pin)
            report("connecting")
            connection = OutboundConnection(peer.host, peer.port, events, self.device_name, [path],
                                            peer_name=peer.device_name)
            await asyncio.wait_for(connection.run(), 360)
            print("SEND_STATE " + json.dumps({
                "state": "sent", "pin": pin, "fileName": path.name, "bytes": size,
                "recipient": peer.device_name,
            }), flush=True)
        except TransferDeclined:
            report("declined")
        except Exception as error:
            log.info("Outgoing transfer failed: %s", error)
            report("failed")

    def complete(self, sender, paths):
        for path in paths:
            for index in range(1000):
                name = path.name if index == 0 else f"{path.stem} ({index}){path.suffix}"
                try:
                    publish_received(path, self.inbox / name)
                    size = (self.inbox / name).stat().st_size
                    print("RECEIVED " + json.dumps({"name": name, "bytes": size, "sender": sender}), flush=True)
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
        print("RECEIVING 1", flush=True)
        peername = writer.get_extra_info("peername")
        host = peername[0] if peername else None

        def complete(sender, paths):
            self.complete(sender, paths)
            if paths:
                self.on_received_name(connection.peer_endpoint_id, host, sender)

        events = Events(on_transfer_request=self.accept, on_complete=complete)
        try:
            with tempfile.TemporaryDirectory(prefix=".opendrop-quick-", dir=self.inbox) as staging:
                connection = InboundConnection(reader, writer, events, self.device_name, Path(staging))
                await asyncio.wait_for(connection.run(), 360)
        except (OSError, ValueError, TimeoutError):
            log.exception("Incoming transfer failed")
        finally:
            writer.close()
            self.active = None
            print("RECEIVING 0", flush=True)


async def run(address, inbox, name):
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()

    inbox.mkdir(parents=True, exist_ok=True)
    names = PeerNames()

    def report_peers(peers):
        labels = names.labels(peer for peer in peers.values() if peer.port)
        sendable = sorted(labels, key=lambda item: not (item[0].has_public_name or item[2]))
        print("PEERS " + json.dumps([
            {"id": peer.instance, "name": display_name,
             "hasPublicName": peer.has_public_name, "learnedName": learned}
            for peer, display_name, learned in sendable[:32]
        ]), flush=True)

    endpoint_id = random_endpoint_id()
    browser = Browser(report_peers, address=address)
    browser.ignore_instance(endpoint_id)

    def received_name(endpoint, host, sender):
        if names.remember(endpoint, host, sender):
            report_peers(browser.peers)

    fast_init = FastInitiation(endpoint_id, browser.refresh,
                               lambda state: print("FAST_INIT " + state, flush=True))
    receiver = Receiver(name, inbox, received_name, fast_init)

    async def expire_names():
        while True:
            await asyncio.sleep(10)
            if names.expire():
                report_peers(browser.peers)

    def watch_parent():
        for line in sys.stdin:
            loop.call_soon_threadsafe(receiver.respond, line.strip(), browser)
        loop.call_soon_threadsafe(stop.set)

    threading.Thread(target=watch_parent, daemon=True).start()
    server = await asyncio.start_server(receiver.receive, address, 0)
    port = server.sockets[0].getsockname()[1]
    service_name = f"{encode_instance_name(endpoint_id)}.{SERVICE_TYPE}"
    endpoint_info = base64.urlsafe_b64encode(build_endpoint_info(name)).decode("ascii").rstrip("=")
    advertisement = WifiAdvertisement(address, SERVICE_TYPE, service_name, port, endpoint_info)
    try:
        async with server:
            await advertisement.start()
            await browser.start()
            print("READY", flush=True)
            stop_task = asyncio.create_task(stop.wait())
            expiry_task = asyncio.create_task(expire_names())
            try:
                done, _ = await asyncio.wait((stop_task, advertisement.reader), return_when=asyncio.FIRST_COMPLETED)
                if advertisement.reader in done:
                    advertisement.reader.result()
            finally:
                stop_task.cancel()
                expiry_task.cancel()
                await asyncio.gather(stop_task, expiry_task, return_exceptions=True)
    finally:
        try:
            await fast_init.close()
            await browser.stop()
            await advertisement.stop()
        finally:
            if receiver.outgoing is not None:
                receiver.outgoing.cancel()
                await asyncio.gather(receiver.outgoing, return_exceptions=True)
            if receiver.active is not None:
                receiver.active.cancel()
                await asyncio.gather(receiver.active, return_exceptions=True)


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        self_test()
        sys.exit(0)
    if os.name == "nt":
        set_app_id = ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID
        set_app_id.argtypes = [ctypes.c_wchar_p]
        set_app_id("OpenDrop.Windows")
    if len(sys.argv) != 4:
        sys.exit("Usage: OpenDrop.QuickShare <IPv4> <inbox> <name>")
    logging.basicConfig(level=logging.INFO)
    address = str(ipaddress.IPv4Address(sys.argv[1]))
    asyncio.run(run(address, Path(sys.argv[2]).resolve(), sys.argv[3]))
