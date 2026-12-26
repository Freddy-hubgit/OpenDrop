"""Short-lived display labels from user-approved, completed inbound transfers.

Neither an endpoint ID nor a source IP is an authenticated identity. Never
use these labels for authorization, automatic acceptance or contact visibility.
"""
from collections import Counter
from ipaddress import IPv4Address
from time import monotonic


class PeerNames:
    def __init__(self, ttl=600, limit=128, clock=monotonic):
        self.ttl = ttl
        self.limit = limit
        self.clock = clock
        self._entries = {}

    @staticmethod
    def _key(endpoint_id, host):
        if (not isinstance(endpoint_id, str) or len(endpoint_id) != 4
                or not endpoint_id.isascii() or not endpoint_id.isalnum()):
            return None
        try:
            return endpoint_id, str(IPv4Address(host))
        except (ValueError, TypeError):
            return None

    def expire(self):
        now = self.clock()
        expired = [key for key, (_, until) in self._entries.items() if until <= now]
        for key in expired:
            del self._entries[key]
        return bool(expired)

    def remember(self, endpoint_id, host, name):
        """Only call after successful storage of a user-approved transfer."""
        key = self._key(endpoint_id, host)
        cleaned = ''.join(c for c in name if c.isprintable()).strip()[:80]
        if key is None or not cleaned or cleaned == 'Unknown device':
            return False
        self.expire()
        self._entries.pop(key, None)
        while len(self._entries) >= self.limit:
            del self._entries[next(iter(self._entries))]
        self._entries[key] = (cleaned, self.clock() + self.ttl)
        return True

    def labels(self, peers):
        """Return (peer, display_name, learned) tuples; public names win."""
        self.expire()
        peers = list(peers)
        keys = [self._key(p.endpoint_id, p.host) for p in peers]
        counts = Counter(keys)
        for peer, key in zip(peers, keys):
            learned = (self._entries.get(key) if key is not None and counts[key] == 1
                       and not peer.has_public_name else None)
            yield peer, learned[0] if learned else peer.device_name, learned is not None
