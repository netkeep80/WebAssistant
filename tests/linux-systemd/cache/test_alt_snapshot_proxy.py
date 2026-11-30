import json
from pathlib import Path
import tempfile
import socket
import subprocess
import sys
import time
import threading
from concurrent.futures import ThreadPoolExecutor
from urllib.error import HTTPError, URLError
import http.client
import unittest
from unittest.mock import patch

from alt_snapshot_proxy import Snapshot, allowed, fetch, MAX_PARALLEL_FETCHES

URL = "http://ftp.altlinux.org/pub/distributions/ALTLinux/p10/branch/x86_64/base/pkglist.classic.xz"
MISSING = URL + ".missing"


class SnapshotTests(unittest.TestCase):
    def test_origin_boundary(self):
        self.assertTrue(allowed(URL, "p10"))
        for url in (URL.replace("ftp.altlinux.org", "example.org"),
                    URL.replace("p10", "p11"), URL + "?x=1",
                    URL + "/%2e%2e/a", URL.replace("http://", "file://")):
            self.assertFalse(allowed(url, "p10"), url)

    def test_record_and_replay_exact_bytes_and_status(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            with patch("alt_snapshot_proxy.fetch", side_effect=[(200, b"index"), (404, b"missing")]) as fetch:
                self.assertEqual(writer.get(URL), (200, b"index"))
                self.assertEqual(writer.get(URL), (200, b"index"))
                self.assertEqual(writer.get(MISSING), (404, b"missing"))
                self.assertEqual(fetch.call_count, 2)
            with patch("alt_snapshot_proxy.fetch", side_effect=AssertionError("network forbidden")):
                reader = Snapshot(root, "p10", "replay")
                self.assertEqual(reader.get(URL), (200, b"index"))
                self.assertEqual(reader.get(MISSING), (404, b"missing"))
                with self.assertRaises(KeyError):
                    reader.get(URL + ".unknown")
                with self.assertRaises(ValueError):
                    reader.get(URL.replace("p10", "p11"))
                with self.assertRaises(ValueError):
                    Snapshot(root, "p11", "replay")

    def test_corruption_detected_at_start_and_read(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            with patch("alt_snapshot_proxy.fetch", return_value=(200, b"index")):
                writer.get(URL)
            reader = Snapshot(root, "p10", "replay")
            manifest = json.loads((Path(root) / "manifest.json").read_text())
            path = Path(root) / "objects" / manifest["records"][URL]["sha256"]
            path.write_bytes(b"xxxxx")
            with self.assertRaises(ValueError):
                reader.get(URL)
            with self.assertRaises(ValueError):
                Snapshot(root, "p10", "replay")

    def test_unix_transport_and_probe_do_not_access_upstream(self):
        # Реальные процессы, TCP -> Unix socket -> HTTP handler.
        with tempfile.TemporaryDirectory() as root:
            root = Path(root)
            script = Path(__file__).with_name("alt_snapshot_proxy.py")
            with socket.socket() as reserved:
                reserved.bind(("127.0.0.1", 0))
                port = reserved.getsockname()[1]
            sock = root / "proxy.sock"
            probe = root / "probe"
            probe.touch()
            common = ["--probe-file", str(probe), "--probe-log", str(root / "probe.log"),
                      "--error-file", str(root / "errors")]
            processes = []
            try:
                for name, command in (
                    ("proxy", ["--platform", "p10", "--mode", "record",
                               "--snapshot", str(root / "snapshot"), "--unix-socket", str(sock)] + common),
                    ("relay", ["--relay-socket", str(sock), "--port", str(port)]),
                ):
                    ready = root / (name + ".ready")
                    p = subprocess.Popen([sys.executable, str(script)] + command +
                                         ["--ready-file", str(ready), "--pid-file", str(root / (name + ".pid"))])
                    processes.append(p)
                    for _ in range(100):
                        if ready.exists():
                            break
                        self.assertIsNone(p.poll())
                        time.sleep(0.02)
                    self.assertTrue(ready.exists())
                client = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
                try:
                    client.request("GET", URL)
                    response = client.getresponse()
                    self.assertEqual(response.status, 503)
                    response.read()
                finally:
                    client.close()
                self.assertEqual((root / "probe.log").read_text(), "GET " + URL + "\n")
                self.assertEqual(json.loads((root / "snapshot/manifest.json").read_text())["records"], {})
                self.assertFalse((root / "errors").exists())
            finally:
                for p in reversed(processes):
                    p.terminate()
                    p.wait(timeout=5)

    def test_upstream_failure_does_not_become_a_cached_success(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            with patch("alt_snapshot_proxy.fetch", side_effect=TimeoutError):
                with self.assertRaises(TimeoutError):
                    writer.get(URL)
            self.assertEqual(writer.records, {})
            with self.assertRaises(ValueError):
                Snapshot(root, "p10", "replay")


    def test_slow_url_does_not_block_independent_url_and_coalesces_duplicates(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            entered, release = threading.Event(), threading.Event()
            calls = []
            def slow(url, platform):
                calls.append(url)
                if url == URL:
                    entered.set()
                    if not release.wait(5):
                        raise TimeoutError("test gate")
                return 200, b"same bytes"
            with patch("alt_snapshot_proxy.fetch", side_effect=slow):
                with ThreadPoolExecutor(max_workers=8) as pool:
                    first = pool.submit(writer.get, URL)
                    try:
                        self.assertTrue(entered.wait(2))
                        duplicates = [pool.submit(writer.get, URL) for _ in range(5)]
                        other = pool.submit(writer.get, MISSING)
                        self.assertEqual(other.result(timeout=2), (200, b"same bytes"))
                        self.assertFalse(first.done())
                    finally:
                        release.set()
                    self.assertEqual(first.result(timeout=2), (200, b"same bytes"))
                    for future in duplicates:
                        self.assertEqual(future.result(timeout=2), (200, b"same bytes"))
            self.assertCountEqual(calls, [URL, MISSING])
            self.assertEqual(len(list(writer.objects.iterdir())), 1)
            reader = Snapshot(root, "p10", "replay")
            self.assertEqual(reader.get(URL), reader.get(MISSING))
            self.assertEqual(set(reader.records), {URL, MISSING})

    def test_parallelism_is_bounded(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            lock, full, release = threading.Lock(), threading.Event(), threading.Event()
            active = peak = 0
            def load(url, platform):
                nonlocal active, peak
                with lock:
                    active += 1
                    peak = max(peak, active)
                    if active == MAX_PARALLEL_FETCHES:
                        full.set()
                try:
                    if not release.wait(5):
                        raise TimeoutError("test gate")
                    return 200, url.encode()
                finally:
                    with lock:
                        active -= 1
            urls = [URL + str(i) for i in range(2 * MAX_PARALLEL_FETCHES)]
            with patch("alt_snapshot_proxy.fetch", side_effect=load):
                with ThreadPoolExecutor(max_workers=len(urls)) as pool:
                    tasks = [pool.submit(writer.get, url) for url in urls]
                    try:
                        self.assertTrue(full.wait(3))
                    finally:
                        release.set()
                    for task in tasks:
                        task.result(timeout=3)
            self.assertEqual(peak, MAX_PARALLEL_FETCHES)
            self.assertEqual(set(Snapshot(root, "p10", "replay").records), set(urls))

    def test_failed_manifest_commit_leaves_no_object_or_record(self):
        with tempfile.TemporaryDirectory() as root:
            writer = Snapshot(root, "p10", "record")
            with patch("alt_snapshot_proxy.fetch", return_value=(200, b"data")), \
                 patch.object(writer, "save", side_effect=OSError("disk failure")):
                with self.assertRaises(OSError):
                    writer.get(URL)
            self.assertEqual(writer.records, {})
            self.assertEqual(list(writer.objects.iterdir()), [])
            self.assertEqual(json.loads(writer.manifest.read_text())["records"], {})
            self.assertEqual(writer.inflight, {})

    def test_transient_retry_bounded_and_integrity_failure_not_retried(self):
        with patch("alt_snapshot_proxy.time.sleep"):
            for exc in (TimeoutError("slow"), URLError(ConnectionResetError()),
                        HTTPError(URL, 503, "busy", {}, None)):
                with patch("alt_snapshot_proxy.fetch_once", side_effect=[exc, (200, b"ok")]) as call:
                    self.assertEqual(fetch(URL, "p10"), (200, b"ok"))
                    self.assertEqual(call.call_count, 2)
            with patch("alt_snapshot_proxy.fetch_once", side_effect=TimeoutError) as call:
                with self.assertRaises(TimeoutError):
                    fetch(URL, "p10")
                self.assertEqual(call.call_count, 2)
            with patch("alt_snapshot_proxy.fetch_once", side_effect=ValueError("invalid bytes")) as call:
                with self.assertRaises(ValueError):
                    fetch(URL, "p10")
                self.assertEqual(call.call_count, 1)


if __name__ == "__main__":
    unittest.main()
