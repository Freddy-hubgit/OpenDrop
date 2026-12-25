import sys
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'src/OpenDrop.QuickShare'))
from nearshare.core.peer_names import PeerNames


def peer(endpoint='NSUR', host='192.0.2.10', name='Phone (NSUR)', public=False):
    return SimpleNamespace(endpoint_id=endpoint, host=host, device_name=name, has_public_name=public)


class PeerNamesTests(unittest.TestCase):
    def setUp(self):
        self.now = 0
        self.cache = PeerNames(ttl=60, limit=2, clock=lambda: self.now)

    def label(self, p):
        return list(self.cache.labels([p]))[0][1:]

    def test_exact_endpoint_and_ip_only(self):
        self.assertTrue(self.cache.remember('NSUR', '192.0.2.10', 'S23U'))
        self.assertEqual(self.label(peer()), ('S23U', True))
        self.assertEqual(self.label(peer(endpoint='ABCD')), ('Phone (NSUR)', False))
        self.assertEqual(self.label(peer(host='192.0.2.11')), ('Phone (NSUR)', False))

    def test_public_name_wins(self):
        self.cache.remember('NSUR', '192.0.2.10', 'Old name')
        self.assertEqual(self.label(peer(name='Current name', public=True)), ('Current name', False))

    def test_ambiguous_endpoint_not_labeled(self):
        self.cache.remember('NSUR', '192.0.2.10', 'S23U')
        self.assertEqual([x[2] for x in self.cache.labels([peer(), peer()])], [False, False])

    def test_expires(self):
        self.cache.remember('NSUR', '192.0.2.10', 'S23U')
        self.now = 60
        self.assertTrue(self.cache.expire())
        self.assertEqual(self.label(peer()), ('Phone (NSUR)', False))
        self.assertFalse(self.cache.expire())

    def test_invalid_key_or_unknown_name(self):
        for endpoint, host, name in [('????', '192.0.2.10', 'S23U'), ('NSUR', None, 'S23U'),
                                     ('NSUR', '192.0.2.10', 'Unknown device'), ('NSUR', '192.0.2.10', '\n')]:
            self.assertFalse(self.cache.remember(endpoint, host, name))
        self.assertEqual(self.label(peer()), ('Phone (NSUR)', False))

    def test_sanitized_and_bounded(self):
        self.cache.remember('NSUR', '192.0.2.10', 'S\n23U')
        self.assertEqual(self.label(peer()), ('S23U', True))
        self.cache.remember('ABCD', '192.0.2.10', 'B' * 100)
        self.assertEqual(self.label(peer(endpoint='ABCD')), ('B' * 80, True))
        self.cache.remember('EFGH', '192.0.2.10', 'C')
        self.assertEqual(self.label(peer()), ('Phone (NSUR)', False))

    def test_session_not_persistent(self):
        self.cache.remember('NSUR', '192.0.2.10', 'S23U')
        self.assertFalse(list(PeerNames().labels([peer()]))[0][2])


if __name__ == '__main__':
    unittest.main()
