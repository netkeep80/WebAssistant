import hashlib
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("register", Path(__file__).with_name("collect-rpm-register.py"))
register = importlib.util.module_from_spec(spec)
spec.loader.exec_module(register)


class RegisterTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        (self.root / "objects").mkdir()
        self.data = b"fixture"
        self.digest = hashlib.sha256(self.data).hexdigest()
        self.path = self.root / "objects" / self.digest
        self.path.write_bytes(self.data)
        self.image = "sha256:" + "1" * 64
        self.url = "http://ftp.altlinux.org/pub/distributions/ALTLinux/p10/branch/noarch/RPMS.classic/test-1-alt1.noarch.rpm"
        manifest = {"schema": 1, "platform": "p10", "records": {
            self.url: {"sha256": self.digest, "size": len(self.data), "status": 200}}}
        (self.root / "manifest.json").write_text(json.dumps(manifest))
        self.meta = {"platform": "p10", "base_image_id": self.image,
                     "base_repo_digests": ["registry.altlinux.org/p10/alt@" + self.image],
                     "source_sha": "2" * 40,
                     "manifest_sha256": register.sha(self.root / "manifest.json")}
        (self.root / "metadata.json").write_text(json.dumps(self.meta))
        self.header = "test\t(none)\t1\talt1\tnoarch\tGPLv3+\ttest-1-alt1.src.rpm\n"
        self.inventory = "test\t(none)\t1\talt1\tnoarch\n"

    def collect(self, image=None, header=None, inventory=None):
        def query(digests):
            self.assertEqual(digests, [self.digest])
            return self.header if header is None else header
        return register.collect(self.root, self.image if image is None else image,
                                self.inventory if inventory is None else inventory,
                                query, lambda: self.header)

    def test_exact_metadata_not_authorization(self):
        r = self.collect()
        self.assertEqual(r["rpm_objects"][0]["SHA256"], self.digest)
        self.assertEqual(r["rpm_objects"][0]["LICENSE"], "GPLv3+")
        self.assertEqual(r["rpm_objects"][0]["SOURCERPM"], "test-1-alt1.src.rpm")
        self.assertIsNone(r["rpm_objects"][0]["SOURCE_URL"])
        self.assertIsNone(r["base_rpms"][0]["SHA256"])
        self.assertEqual(r["publication"], "NOT_AUTHORIZED")

    def test_wrong_base(self):
        with self.assertRaises(ValueError):
            self.collect(image="sha256:" + "3" * 64)

    def test_wrong_header(self):
        with self.assertRaises(ValueError):
            self.collect(header=self.header.replace("test\t", "other\t", 1))

    def test_wrong_inventory(self):
        with self.assertRaises(ValueError):
            self.collect(inventory=self.inventory.replace("test", "other"))

    def test_corrupted_object(self):
        self.path.write_bytes(b"tamper!")
        with self.assertRaises(ValueError):
            self.collect()

    def test_extra_object(self):
        (self.root / "objects" / ("0" * 64)).write_bytes(b"extra")
        with self.assertRaises(ValueError):
            self.collect()

    def test_readable_view_preserves_private_original(self):
        self.path.chmod(0o600)
        (self.root / "objects").chmod(0o700)
        with register.readable_rpm_view(self.root / "objects", [self.digest]) as view:
            copy = view / (self.digest + ".rpm")
            self.assertEqual(view.stat().st_mode & 0o777, 0o755)
            self.assertEqual(copy.stat().st_mode & 0o777, 0o444)
            self.assertEqual(copy.read_bytes(), self.data)
            self.assertEqual(self.path.stat().st_mode & 0o777, 0o600)
            self.assertEqual((self.root / "objects").stat().st_mode & 0o777, 0o700)
            self.assertNotEqual(copy.stat().st_ino, self.path.stat().st_ino)
        self.assertFalse(view.exists())

    def test_readable_view_rejects_tampered_copy_source(self):
        self.path.write_bytes(b"tamper!")
        with self.assertRaises(ValueError):
            with register.readable_rpm_view(self.root / "objects", [self.digest]):
                self.fail("Повреждённая копия допущена")
