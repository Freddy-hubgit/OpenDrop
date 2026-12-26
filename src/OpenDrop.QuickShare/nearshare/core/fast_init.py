"""Bounded Quick Share Fast Initiation discovery, optional on Linux.

The public protocol header is documented in google/nearby discussion #2446;
a manual 23-byte broadcast triggered public names on a Samsung S23 Ultra.
Only a fresh local session salt/hash is advertised, never account information.
"""
import asyncio
from contextlib import asynccontextmanager
import hashlib
import logging
import secrets
import sys

log = logging.getLogger("nearshare.fast_init")
UUID = "0000fe2c-0000-1000-8000-00805f9b34fb"
SECONDS = 45
QUERY_INTERVAL = 4
AD_PATH = "/io/github/opendrop/FastInitiation"
MANAGER = "org.bluez.LEAdvertisingManager1"
ADAPTER = "org.bluez.Adapter1"


def build_payload(endpoint_id: str) -> bytes:
    """No UWB or sender certificate; a fresh salt and local endpoint hash."""
    endpoint = endpoint_id.encode("ascii")
    if len(endpoint) != 4:
        raise ValueError("Expected a four-byte sender endpoint ID")
    return (bytes.fromhex("fc128e0042") + bytes(9)
            + secrets.token_bytes(1) + hashlib.sha256(endpoint).digest()[:8])


@asynccontextmanager
async def bluez_advertisement(payload):
    # Lazy import: Windows and older Linux installations can still use mDNS.
    from dbus_next import BusType, PropertyAccess, Variant
    from dbus_next.aio import MessageBus
    from dbus_next.service import ServiceInterface, dbus_property, method

    class Advertisement(ServiceInterface):
        def __init__(self):
            super().__init__("org.bluez.LEAdvertisement1")
            self.released = asyncio.Event()

        @dbus_property(access=PropertyAccess.READ)
        def Type(self) -> 's':
            return "broadcast"

        @dbus_property(access=PropertyAccess.READ)
        def ServiceData(self) -> 'a{sv}':
            return {UUID: Variant("ay", payload)}

        @dbus_property(access=PropertyAccess.READ)
        def Timeout(self) -> 'q':
            return SECONDS

        @method()
        def Release(self) -> '':
            self.released.set()

    bus = MessageBus(bus_type=BusType.SYSTEM)
    manager = None
    registered = False
    try:
        await asyncio.wait_for(bus.connect(), 5)
        root = await asyncio.wait_for(bus.introspect("org.bluez", "/"), 5)
        objects = bus.get_proxy_object("org.bluez", "/", root)
        managed = await asyncio.wait_for(
            objects.get_interface("org.freedesktop.DBus.ObjectManager").call_get_managed_objects(), 5)
        adapters = [
            path for path, interfaces in sorted(managed.items())
            if MANAGER in interfaces and ADAPTER in interfaces
            and interfaces[ADAPTER].get("Powered", Variant("b", False)).value
            and interfaces[MANAGER].get("SupportedInstances", Variant("y", 1)).value > 0
        ]
        if not adapters:
            raise RuntimeError("No powered BlueZ adapter with a free advertising instance")
        path = adapters[0]
        node = await asyncio.wait_for(bus.introspect("org.bluez", path), 5)
        manager = bus.get_proxy_object("org.bluez", path, node).get_interface(MANAGER)
        advertisement = Advertisement()
        bus.export(AD_PATH, advertisement)
        await asyncio.wait_for(manager.call_register_advertisement(AD_PATH, {}), 5)
        registered = True
        yield advertisement.released
    finally:
        try:
            if registered and not advertisement.released.is_set():
                try:
                    await asyncio.wait_for(manager.call_unregister_advertisement(AD_PATH), 2)
                except Exception:
                    log.debug("BlueZ advertisement already stopped or disconnected", exc_info=True)
        finally:
            # Losing the D-Bus owner's connection also releases the advertisement.
            bus.disconnect()


class FastInitiation:
    """One explicit refresh lease, renewed only by another explicit request."""

    def __init__(self, endpoint_id, refresh, report, *, platform=sys.platform,
                 advertise=bluez_advertisement, duration=SECONDS, interval=QUERY_INTERVAL):
        self.endpoint_id = endpoint_id
        self.refresh = refresh
        self.report = report
        self.supported = platform.startswith("linux")
        self.advertise = advertise
        self.duration = duration
        self.interval = interval
        self.changed = asyncio.Event()
        self.wanted = False
        self.task = None
        self.state = "idle" if self.supported else "unsupported"

    def _state(self, value):
        if self.state != value:
            self.state = value
            self.report(value)

    def request(self):
        if not self.supported:
            return
        self.wanted = True
        self.changed.set()
        if self.task is None or self.task.done():
            self.task = asyncio.create_task(self._run())

    def stop(self):
        self.wanted = False
        self.changed.set()

    async def close(self):
        self.stop()
        if self.task is not None:
            self.task.cancel()
            await asyncio.gather(self.task, return_exceptions=True)

    async def _run(self):
        try:
            while self.wanted:
                self.changed.clear()
                self._state("starting")
                try:
                    async with self.advertise(build_payload(self.endpoint_id)) as released:
                        # If a stop or renewal arrived while registering, do not
                        # keep the previous advertisement running.
                        if not self.wanted or self.changed.is_set():
                            continue
                        self._state("active")
                        loop = asyncio.get_running_loop()
                        deadline = loop.time() + self.duration
                        changed = asyncio.create_task(self.changed.wait())
                        removed = asyncio.create_task(released.wait())
                        try:
                            while self.wanted and not self.changed.is_set():
                                remaining = deadline - loop.time()
                                if remaining <= 0 or released.is_set():
                                    self.wanted = False
                                    break
                                self.refresh()
                                done, _ = await asyncio.wait(
                                    (changed, removed),
                                    timeout=min(self.interval, remaining),
                                    return_when=asyncio.FIRST_COMPLETED)
                                if removed in done and not self.changed.is_set():
                                    self.wanted = False
                        finally:
                            for task in (changed, removed):
                                task.cancel()
                            await asyncio.gather(changed, removed, return_exceptions=True)
                except Exception as error:
                    log.info("Fast Initiation unavailable; continuing with Wi-Fi discovery: %s", error)
                    self.wanted = False
                    self._state("unavailable")
                    return
            self._state("idle")
        except asyncio.CancelledError:
            self._state("idle")
            raise
