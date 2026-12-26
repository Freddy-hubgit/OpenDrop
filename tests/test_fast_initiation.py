import asyncio
from contextlib import asynccontextmanager
import hashlib
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src/OpenDrop.QuickShare"))
from nearshare.core.fast_init import FastInitiation, build_payload


class FastInitiationTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.payloads = []
        self.closed = 0
        self.refreshes = 0
        self.states = []

    @asynccontextmanager
    async def fake_advertise(self, data):
        self.payloads.append(data)
        try:
            yield asyncio.Event()
        finally:
            self.closed += 1

    def refresh(self):
        self.refreshes += 1

    def make(self, **kwargs):
        return FastInitiation("ABCD", self.refresh, self.states.append,
                              advertise=self.fake_advertise, duration=0.1,
                              interval=0.01, **kwargs)

    async def until(self, condition):
        for _ in range(100):
            if condition():
                return
            await asyncio.sleep(.005)
        self.fail("Fast Initiation did not reach expected state")

    def test_wire_format(self):
        with patch("nearshare.core.fast_init.secrets.token_bytes", return_value=b"\x7b"):
            data = build_payload("ABCD")
        self.assertEqual(len(data), 23)
        self.assertEqual(data[:14], bytes.fromhex("fc128e0042") + bytes(9))
        self.assertEqual(data[14], 0x7b)
        self.assertEqual(data[15:], hashlib.sha256(b"ABCD").digest()[:8])

    async def test_no_background_broadcast_and_expiry(self):
        pulse = self.make(platform="linux")
        await asyncio.sleep(.02)
        self.assertEqual(self.payloads, [])
        pulse.request()
        await self.until(lambda: pulse.state == "active")
        await self.until(lambda: pulse.state == "idle")
        self.assertEqual(self.closed, 1)
        self.assertGreater(self.refreshes, 1)
        await pulse.close()

    async def test_renewal_and_stop_do_not_overlap(self):
        pulse = self.make(platform="linux")
        pulse.request()
        await self.until(lambda: pulse.state == "active")
        pulse.request()
        await self.until(lambda: len(self.payloads) == 2)
        self.assertEqual(self.closed, 1)
        pulse.stop()
        await self.until(lambda: pulse.state == "idle")
        self.assertEqual(self.closed, 2)
        await pulse.close()

    async def test_close_releases_advertisement(self):
        pulse = self.make(platform="linux")
        pulse.request()
        await self.until(lambda: pulse.state == "active")
        await pulse.close()
        self.assertEqual(self.closed, 1)

    async def test_windows_never_registers(self):
        pulse = self.make(platform="win32")
        pulse.request()
        await asyncio.sleep(.02)
        self.assertEqual(self.payloads, [])
        self.assertEqual(pulse.state, "unsupported")

    async def test_adapter_failure_falls_back(self):
        @asynccontextmanager
        async def fail(_):
            raise RuntimeError("test: adapter busy")
            yield
        pulse = FastInitiation("ABCD", self.refresh, self.states.append,
                               advertise=fail, platform="linux")
        pulse.request()
        await self.until(lambda: pulse.state == "unavailable")
        await pulse.close()

    async def test_stop_during_start(self):
        started = asyncio.Event()
        proceed = asyncio.Event()

        @asynccontextmanager
        async def slow(data):
            started.set()
            await proceed.wait()
            async with self.fake_advertise(data) as released:
                yield released

        pulse = FastInitiation("ABCD", self.refresh, self.states.append,
                               advertise=slow, platform="linux")
        pulse.request()
        await asyncio.wait_for(started.wait(), 1)
        pulse.stop()
        proceed.set()
        await self.until(lambda: pulse.state == "idle")
        self.assertEqual(self.closed, 1)
        self.assertNotIn("active", self.states)
        await pulse.close()


if __name__ == "__main__":
    unittest.main()
