import copy
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from types import SimpleNamespace

import importlib.util
spec = importlib.util.spec_from_file_location("consumer", Path(__file__).with_name("consume-cache.py"))
c = importlib.util.module_from_spec(spec)
spec.loader.exec_module(c)

ID = "sha256:" + "a" * 64
SOURCE = "b" * 40
NOW = 200000


class ConsumerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.pair = dict(schema=1, source_sha=SOURCE, run_id="1", run_attempt="1",
                         expires_at=NOW + c.pub.MAX_AGE, platforms={})
        for platform in c.PLATFORMS:
            root = self.root / platform
            (root / "objects").mkdir(parents=True)
            data = b"test"
            sha = hashlib.sha256(data).hexdigest()
            (root / "objects" / sha).write_bytes(data)
            prefix = f"http://ftp.altlinux.org/{platform}/branch/"
            records = {prefix + name: dict(status=200, sha256=sha, size=len(data))
                       for name in ("pkglist.classic.xz", "a.rpm")}
            c.pub.write(root / "manifest.json", dict(schema=1, platform=platform, records=records))
            meta = dict(schema=1, architecture="amd64", platform=platform, source_sha=SOURCE,
                        base_image_id=ID, base_repo_digests=[f"registry.altlinux.org/{platform}/alt@{ID}"],
                        captured_at=NOW, manifest_sha256=c.pub.sha(root / "manifest.json"),
                        recipe=c.pub.recipe())
            c.pub.write(root / "metadata.json", meta)
            self.pair["platforms"][platform] = {k: meta[k] for k in
                ("base_image_id", "base_repo_digests", "captured_at", "manifest_sha256", "recipe")}
            self.pair["platforms"][platform].update(ref=c.pub.PREFIX + platform + "@" + ID,
                image_id=ID, metadata_sha256=c.pub.sha(root / "metadata.json"))

    def verify(self, platform):
        c.validate_snapshot(self.root / platform, platform, self.pair)
        return ID

    def choose(self, now=NOW, compatible=lambda source: True):
        return c.choose(self.pair, now, self.verify, compatible)[0]

    def test_c01_valid_pair(self):
        self.assertEqual(self.choose(), "VERIFIED_CACHE")

    def test_c03_missing_pin_and_c14_forced_online(self):
        for mode, pin, expected in (("auto", "", "NOT_AVAILABLE"), ("online", ID, "FORCED_ONLINE"),
                                    ("disabled", ID, "DISABLED")):
            with patch.object(c, "pull", side_effect=AssertionError("registry called")), \
                 patch.object(c, "execute") as run:
                args = SimpleNamespace(evidence=self.root / "evidence", artifact=self.root / "zip",
                    platform="both", mode=mode, pin=pin, local_fixture=True)
                c.consume(args)
                self.assertEqual(run.call_args.args[0], expected)

    def test_c04_stale(self):
        self.assertEqual(self.choose(NOW + c.pub.MAX_AGE), "STALE")

    def test_c05_incompatible(self):
        self.assertEqual(self.choose(compatible=lambda source: False), "INCOMPATIBLE")
        with patch.object(c.pub, "recipe", return_value={}):
            self.assertEqual(self.choose(), "INCOMPATIBLE")

    def test_c06_corrupt_object(self):
        next((self.root / "p10/objects").iterdir()).write_bytes(b"evil")
        with self.assertRaises(ValueError):
            self.choose()

    def test_c07_metadata(self):
        (self.root / "p11/metadata.json").write_text("{}")
        with self.assertRaises(ValueError):
            self.choose()

    def test_c08_wrong_platform_or_source(self):
        saved = copy.deepcopy(self.pair)
        self.pair["platforms"]["p10"]["ref"] = self.pair["platforms"]["p11"]["ref"]
        with self.assertRaises(ValueError):
            self.choose()
        self.pair = saved
        self.pair["source_sha"] = "c" * 40
        with self.assertRaises(ValueError):
            self.choose()

    def test_c09_partial_pair(self):
        del self.pair["platforms"]["p11"]
        with self.assertRaises(ValueError):
            self.choose()

    def test_c10_untrusted_pin_or_source(self):
        args = SimpleNamespace(evidence=self.root / "evidence", artifact=self.root / "zip",
                               platform="both", mode="auto", pin="ready", local_fixture=True)
        with patch.object(c, "pull", side_effect=AssertionError("registry called")):
            with self.assertRaises(ValueError):
                c.consume(args)
        with patch.object(c, "command", return_value="c" * 40 + "\n"):
            with self.assertRaises(ValueError):
                c.source_compatible(SOURCE, True)

    def test_c11_extra_file_and_symlinks(self):
        root = self.root / "p10"
        extra = root / "objects/extra"
        extra.write_text("x")
        with self.assertRaises(ValueError):
            self.choose()
        extra.unlink()
        extra.mkdir()
        with self.assertRaises(ValueError):
            self.choose()
        extra.rmdir()
        for name in ("objects", "metadata.json", "manifest.json"):
            path = root / name
            moved = self.root / ("moved-" + name)
            path.rename(moved)
            path.symlink_to(moved)
            with self.assertRaises(ValueError):
                self.choose()
            path.unlink()
            moved.rename(path)

    def test_c12_unknown_url(self):
        snapshot = c.validate_snapshot(self.root / "p10", "p10", self.pair)
        with self.assertRaises(KeyError):
            snapshot.get("http://ftp.altlinux.org/p10/branch/unknown.rpm")

    def test_c13_failed_lifecycle_no_fallback(self):
        with patch.object(c, "command", side_effect=RuntimeError("failure")) as run:
            with self.assertRaises(RuntimeError):
                c.execute("VERIFIED_CACHE", c.PLATFORMS, "zip", self.root / "p10",
                          {p: ID for p in c.PLATFORMS}, {p: self.root / p for p in c.PLATFORMS})
            self.assertEqual(run.call_count, 1)
            self.assertTrue(run.call_args.args[1].endswith("run-cache-lifecycle.sh"))

    def test_c17_stale_invalid_priority(self):
        self.pair["source_sha"] = "c" * 40
        with self.assertRaises(ValueError):
            self.choose(NOW + c.pub.MAX_AGE)
