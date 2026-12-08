import ctypes as c
import socket
import sys
import threading
from ctypes import wintypes as w

api = c.WinDLL("dnsapi")
callback_type = c.WINFUNCTYPE(None, w.DWORD, c.c_void_p, c.c_void_p)
class Request(c.Structure):
    _fields_ = [("version", w.ULONG), ("index", w.ULONG), ("instance", c.c_void_p),
                ("callback", callback_type), ("context", c.c_void_p),
                ("credentials", c.c_void_p), ("unicast", w.BOOL)]

api.DnsServiceConstructInstance.argtypes = [c.c_wchar_p, c.c_wchar_p, c.POINTER(w.ULONG),
    c.c_void_p, w.WORD, w.WORD, w.WORD, w.DWORD, c.POINTER(c.c_wchar_p), c.POINTER(c.c_wchar_p)]
api.DnsServiceConstructInstance.restype = c.c_void_p
api.DnsServiceRegister.argtypes = api.DnsServiceDeRegister.argtypes = [c.POINTER(Request), c.c_void_p]
api.DnsServiceFreeInstance.argtypes = [c.c_void_p]
api.DnsServiceFreeInstance.restype = None


class WindowsAdvertisement:
    def __init__(self, address, index, instance_name, port, endpoint_info):
        ip = w.ULONG(int.from_bytes(socket.inet_aton(address), "little"))
        keys = (c.c_wchar_p * 1)("n")
        values = (c.c_wchar_p * 1)(endpoint_info)
        self.instance = api.DnsServiceConstructInstance(
            instance_name, f"{socket.gethostname()}-opendrop.local.", c.byref(ip), None,
            port, 0, 0, 1, keys, values)
        if not self.instance:
            raise OSError("Quick Share DNS service instance could not be created")
        self.done = threading.Event()
        self.status = None
        self.callback = callback_type(self.completed)
        self.request = Request(1, index, self.instance, self.callback, None, None, False)

    def completed(self, status, _, instance):
        if instance and instance != self.instance:
            api.DnsServiceFreeInstance(instance)
        self.status = status
        self.done.set()

    def invoke(self, method):
        self.done.clear()
        immediate = method(c.byref(self.request), None)
        if immediate != 9506:
            raise OSError(f"{method.__name__}: {immediate}")
        if not self.done.wait(6):
            # A callback may still be pending; exit the companion without freeing its context.
            import os
            os._exit(1)
        if self.status:
            raise OSError(f"{method.__name__}: {self.status}")

    def start(self):
        try:
            self.invoke(api.DnsServiceRegister)
        except OSError:
            self.free()
            raise

    def stop(self):
        if self.instance:
            try:
                self.invoke(api.DnsServiceDeRegister)
            finally:
                self.free()

    def free(self):
        api.DnsServiceFreeInstance(self.instance)
        self.instance = None
