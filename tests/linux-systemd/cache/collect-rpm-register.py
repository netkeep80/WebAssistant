#!/usr/bin/env python3
"""Получение реестра RPM из точного локального снимка; не разрешает публикацию."""
import argparse
import hashlib
import json
import re
import subprocess
import shutil
import tempfile
from contextlib import contextmanager
from pathlib import Path
from urllib.parse import quote, unquote, urlsplit

from alt_snapshot_proxy import Snapshot

FIELDS = ("NAME", "EPOCH", "VERSION", "RELEASE", "ARCH", "LICENSE", "SOURCERPM")
QF = "\t".join("%{" + k + "}" for k in FIELDS) + "\n"
NEVRA = FIELDS[:5]


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def regular(path):
    return path.is_file() and not path.is_symlink()


def parse(line):
    values = line.split("\t")
    require(len(values) == len(FIELDS), "Некорректный заголовок RPM")
    result = {k: v if v not in ("", "(none)") else None for k, v in zip(FIELDS, values)}
    require(all(result[k] for k in ("NAME", "VERSION", "RELEASE", "ARCH")), "Неполная NEVRA")
    return result


def candidate(platform, srpm):
    if srpm and re.fullmatch(r"[A-Za-z0-9._+~^%-]+\.src\.rpm", srpm):
        return ("https://download.basealt.ru/pub/distributions/ALTLinux/"
                f"{platform}/branch/files/SRPMS/{quote(srpm, safe='-._~')}")
    return None


def collect(root, image_id, inventory, rpm_query, base_query):
    require(root.is_dir() and not root.is_symlink(), "Корень снимка")
    require({p.name for p in root.iterdir()} == {"manifest.json", "metadata.json", "objects"},
            "Состав снимка")
    manifest, metadata = root / "manifest.json", root / "metadata.json"
    require(regular(manifest) and regular(metadata), "Метаданные снимка")
    meta = json.loads(metadata.read_bytes())
    platform = meta["platform"]
    require(platform in ("p10", "p11"), "Платформа")
    require(meta["base_image_id"] == image_id, "Идентичность base")
    require(sha(manifest) == meta["manifest_sha256"], "SHA манифеста")
    objects = root / "objects"
    require(objects.is_dir() and not objects.is_symlink(), "Каталог objects")
    snapshot = Snapshot(root, platform, "replay")
    names = {entry["sha256"] for entry in snapshot.records.values()}
    require({p.name for p in objects.iterdir()} == names and
            all(regular(p) for p in objects.iterdir()), "Лишние объекты или ссылки")
    rpm_objects, other = [], []
    for url, entry in sorted(snapshot.records.items()):
        path = objects / entry["sha256"]
        require(path.stat().st_size == entry["size"] and sha(path) == entry["sha256"],
                "SHA/size объекта")
        if entry["status"] == 200 and urlsplit(url).path.endswith(".rpm"):
            rpm_objects.append((url, entry))
        else:
            other.append(dict(url=url, **entry))
    require(rpm_objects, "Нет бинарных RPM")
    lines = rpm_query([entry["sha256"] for _, entry in rpm_objects]).splitlines()
    require(len(lines) == len(rpm_objects), "Количество заголовков RPM")
    result = []
    for (url, entry), line in zip(rpm_objects, lines):
        h = parse(line)
        filename = unquote(urlsplit(url).path.rsplit("/", 1)[-1])
        require(filename == f"{h['NAME']}-{h['VERSION']}-{h['RELEASE']}.{h['ARCH']}.rpm",
                "Имя RPM не соответствует заголовку: " + url)
        result.append(dict(h, SHA256=entry["sha256"], BINARY_URL=url, SOURCE_URL=None,
                           SOURCE_URL_CANDIDATE=candidate(platform, h["SOURCERPM"]),
                           STATUS="REVIEW_REQUIRED"))
    base = [parse(line) for line in base_query().splitlines()]
    def key(h):
        return tuple(h[k] or "(none)" for k in NEVRA)
    expected = sorted(tuple(line.split("\t")) for line in inventory.splitlines())
    require(base and sorted(map(key, base)) == expected, "NEVRA базового образа")
    installed = [dict(h, SHA256=None, BASE_IMAGE_ID=image_id, SOURCE_URL=None,
                      SOURCE_URL_CANDIDATE=candidate(platform, h["SOURCERPM"]),
                      STATUS="REVIEW_REQUIRED") for h in sorted(base, key=key)]
    return dict(schema=1, platform=platform, manifest_sha256=meta["manifest_sha256"],
                base_image_id=image_id, base_repo_digests=meta["base_repo_digests"],
                source_sha=meta["source_sha"], rpm_objects=result, base_rpms=installed,
                other_objects=other, publication="NOT_AUTHORIZED")


@contextmanager
def readable_rpm_view(objects, digests):
    """Отдельная копия для чтения без DAC capabilities; оригинал неизменен."""
    with tempfile.TemporaryDirectory(prefix="wa-rpm-query-") as private:
        view = Path(private) / "objects"
        view.mkdir(mode=0o755)
        view.chmod(0o755)
        for digest in set(digests):
            require(re.fullmatch(r"[0-9a-f]{64}", digest), "SHA объекта")
            source = objects / digest
            require(regular(source), "Тип RPM")
            target = view / (digest + ".rpm")
            shutil.copyfile(source, target)
            require(sha(target) == digest, "SHA копии RPM")
            target.chmod(0o444)
        yield view


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("snapshot", type=Path)
    parser.add_argument("base_image_id")
    parser.add_argument("inventory", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    require(re.fullmatch(r"sha256:[0-9a-f]{64}", args.base_image_id), "Image ID")
    root = args.snapshot.resolve(strict=True)
    def run(*cmd):
        return subprocess.check_output(cmd, text=True)
    actual = run("docker", "image", "inspect", "-f", "{{.Id}}", args.base_image_id).strip()
    require(actual == args.base_image_id, "Локальный base ID")
    common = ["docker", "run", "--rm", "--pull=never", "--network", "none", "--read-only",
              "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--entrypoint", "rpm"]
    def rpm_query(digests):
        with readable_rpm_view(root / "objects", digests) as view:
            return run(*common, "--mount", f"type=bind,source={view},target=/objects,readonly",
                       actual, "-qp", "--qf", QF,
                       *("/objects/" + digest + ".rpm" for digest in digests))
    def base_query():
        return run(*common, actual, "-qa", "--qf", QF)
    result = collect(root, actual, args.inventory.read_text(), rpm_query, base_query)
    with args.output.open("x", encoding="utf-8") as stream:
        json.dump(result, stream, ensure_ascii=False, indent=2)
        stream.write("\n")
    print(f"ALT_RPM_REGISTER=PASS platform={result['platform']} "
          f"rpm={len(result['rpm_objects'])} base={len(result['base_rpms'])} "
          "publication=NOT_AUTHORIZED")


if __name__ == "__main__":
    main()
