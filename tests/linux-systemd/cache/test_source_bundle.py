import importlib.util
import tempfile
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location("sources", Path(__file__).with_name("source-bundle.py"))
s = importlib.util.module_from_spec(spec)
spec.loader.exec_module(s)


class SourceTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.bundle = self.root / "sources"
        self.bundle.mkdir()
        self.index = {"schema": 1, "platforms": {}, "files": {}}
        self.export = self.root / "export"
        self.export.mkdir()
        self.put("README.txt", b"notice")
        self.put("GPL-3.0.txt", s.GPL.read_bytes())
        for platform in s.PLATFORMS:
            url = f"http://ftp.altlinux.org/pub/distributions/ALTLinux/{platform}/branch/noarch/RPMS.classic/x-1-alt1.noarch.rpm"
            index_url = f"http://ftp.altlinux.org/pub/distributions/ALTLinux/{platform}/branch/noarch/base/release"
            row = dict(NAME="x", EPOCH=None, VERSION="1", RELEASE="alt1", ARCH="noarch",
                       LICENSE="GPLv2+", SOURCERPM="x-1-alt1.src.rpm")
            binary = dict(row, BINARY_URL=url, SHA256="a"*64)
            base_id = "sha256:" + "b"*64
            self.index["platforms"][platform] = dict(base_image_id=base_id,
                base_repo_digests=[f"registry.altlinux.org/{platform}/alt@{base_id}"],
                rpm_objects=[binary], base_rpms=[row], index_urls={index_url: 200})
            for notice in s.NOTICES:
                self.put(f"{platform}/{notice}", b"EULA")
            self.put(f"{platform}/x-1-alt1.src.rpm", b"source",
                     s.source_url(platform, row["SOURCERPM"]))
            if platform == "p10":
                self.meta = dict(platform=platform, base_image_id=base_id,
                                 base_repo_digests=self.index["platforms"][platform]["base_repo_digests"])
                self.manifest = dict(schema=1, platform=platform, records={
                    url: dict(sha256="a"*64, size=1, status=200),
                    index_url: dict(sha256="c"*64, size=1, status=200)})
        s.write(self.bundle / "index.json", self.index)
        self.approved = s.sha(self.bundle / "index.json")
        self.save_export()

    def put(self, name, data, url=None):
        p = self.bundle / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
        self.index["files"][name] = s.entry(p, url, "GPLv2+" if url else None)

    def save_export(self):
        s.write(self.export / "manifest.json", self.manifest)
        self.meta["manifest_sha256"] = s.sha(self.export / "manifest.json")
        s.write(self.export / "metadata.json", self.meta)

    def verify(self):
        idx = s.verify_bundle(self.bundle, self.approved)
        s.match_export(idx, self.export)

    def test_reject_substituted_gpl_even_with_new_approved_index(self):
        self.put("GPL-3.0.txt", b"not GPLv3")
        s.write(self.bundle / "index.json", self.index)
        with self.assertRaises(ValueError):
            s.verify_bundle(self.bundle, s.sha(self.bundle / "index.json"))

    def test_exact_and_index_content_refresh(self):
        self.verify()
        for url, item in self.manifest["records"].items():
            if not url.endswith(".rpm"):
                item["sha256"] = "d"*64
        self.save_export()
        self.verify()

    def test_changed_binary(self):
        next(v for k, v in self.manifest["records"].items() if k.endswith(".rpm"))["sha256"] = "e"*64
        self.save_export()
        with self.assertRaises(ValueError):
            self.verify()

    def test_changed_base(self):
        self.meta["base_image_id"] = "sha256:" + "e"*64
        self.save_export()
        with self.assertRaises(ValueError):
            self.verify()

    def test_unknown_index(self):
        url = next(k for k in self.manifest["records"] if k.endswith("/release"))
        self.manifest["records"][url + ".other"] = self.manifest["records"][url]
        self.save_export()
        with self.assertRaises(ValueError):
            self.verify()

    def test_unapproved_index(self):
        with self.assertRaises(ValueError):
            s.verify_bundle(self.bundle, "f"*64)

    def test_missing_and_modified_source(self):
        path = self.bundle / "p10/x-1-alt1.src.rpm"
        path.write_bytes(b"tamper")
        with self.assertRaises(ValueError):
            self.verify()
        path.unlink()
        with self.assertRaises(ValueError):
            self.verify()

    def test_source_name_escape(self):
        with self.assertRaises(ValueError):
            s.source_url("p10", "../x.src.rpm")

    def test_extra_file(self):
        (self.bundle / "unapproved").write_bytes(b"x")
        with self.assertRaises(ValueError):
            self.verify()
