#!/usr/bin/env python3
"""Закреплённый комплект исходников; SHA не заменяет проверку лицензий."""
import argparse
import hashlib
import json
import re
import shutil
import subprocess
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from urllib.parse import quote, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

from alt_snapshot_proxy import allowed

PLATFORMS = ("p10", "p11")
HEX = re.compile(r"[0-9a-f]{64}")
SRPM = re.compile(r"[A-Za-z0-9._+~^%-]+\.src\.rpm")
FIELDS = ("NAME", "EPOCH", "VERSION", "RELEASE", "ARCH", "LICENSE", "SOURCERPM")
NOTICES = ("license.all.html", "license.ru.html")
GPL = Path("/usr/share/common-licenses/GPL-3")
GPL_SHA256 = "3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986"
LIMIT = 512 * 1024 * 1024
README = """Соответствующие исходные RPM официальных платформ ALT p10/p11.
Производные образы ALT p10/p11 распространяются как композиция под GNU GPLv3
(GPL-3.0-only; полный текст в GPL-3.0.txt и в самих образах). Лицензии отдельных
компонентов сохраняются; исходный код WebAssistant остаётся под Unlicense.
index.json связывает бинарные RPM и базовые образы с исходниками и SHA-256.
Исходные архивы сохранены без изменений; лицензии и уведомления внутри них
и внутри исходных бинарных пакетов сохраняются. EULA базовых образов прилагаются.
Получатели могут извлечь каталог /sources из закреплённого OCI-образа
командами docker create (без запуска) и docker cp.
"""


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read(path):
    return json.loads(path.read_bytes())


def write(path, data):
    path.write_text(json.dumps(data, sort_keys=True, indent=2, ensure_ascii=False) + "\n",
                    encoding="utf-8")


def source_url(platform, name):
    require(platform in PLATFORMS and isinstance(name, str) and SRPM.fullmatch(name),
            "Недопустимый SRPM")
    return (f"https://download.basealt.ru/pub/distributions/ALTLinux/{platform}/branch/files/SRPMS/"
            + quote(name, safe="-._~"))


def manifest_parts(manifest, platform):
    require(set(manifest) == {"schema", "platform", "records"} and
            manifest["schema"] == 1 and manifest["platform"] == platform, "Манифест")
    rpms, indexes = {}, {}
    for url, item in manifest["records"].items():
        require(allowed(url, platform) and set(item) == {"status", "sha256", "size"} and
                item["status"] == 200 and HEX.fullmatch(item["sha256"]) and
                type(item["size"]) is int and item["size"] > 0, "HTTP объект")
        path = urlsplit(url).path
        if path.endswith(".rpm"):
            rpms[url] = item["sha256"]
        else:
            require(re.search(r"/(?:x86_64|noarch)/base/(?:pkglist\.classic\.xz|release(?:\.classic)?)$",
                              path), "Неутверждённый тип индекса")
            indexes[url] = item["status"]
    require(rpms and indexes, "Пустая область снимка")
    return rpms, indexes


def rows(reg, section):
    result = []
    for row in reg[section]:
        item = {key: row[key] for key in FIELDS}
        require(all(isinstance(item[k], str) and item[k] for k in FIELDS if k != "EPOCH"),
                "Неполные метаданные RPM")
        require(row["SOURCE_URL_CANDIDATE"] == source_url(reg["platform"], item["SOURCERPM"]),
                "Адрес SRPM")
        if section == "rpm_objects":
            item.update(BINARY_URL=row["BINARY_URL"], SHA256=row["SHA256"])
        result.append(item)
    return sorted(result, key=lambda x: json.dumps(x, sort_keys=True))


def composition(reg, meta, manifest):
    platform = reg["platform"]
    require(platform in PLATFORMS and all(reg[k] == meta[k] for k in
            ("platform", "source_sha", "manifest_sha256", "base_image_id", "base_repo_digests")),
            "Идентичность реестра")
    refs = meta["base_repo_digests"]
    require(len(refs) == 1 and re.fullmatch(
        rf"registry\.altlinux\.org/{platform}/alt@sha256:[0-9a-f]{{64}}", refs[0]) and
        re.fullmatch(r"sha256:[0-9a-f]{64}", meta["base_image_id"]), "Base digest")
    binary, indexes = manifest_parts(manifest, platform)
    rpm, base = rows(reg, "rpm_objects"), rows(reg, "base_rpms")
    require(len(rpm) == len(binary) and {x["BINARY_URL"]: x["SHA256"] for x in rpm} == binary,
            "RPM не соответствуют манифесту")
    other = {x["url"]: {k: x[k] for k in ("status", "sha256", "size")} for x in reg["other_objects"]}
    require(len(other) == len(reg["other_objects"]) == len(indexes) and
            other == {url: manifest["records"][url] for url in indexes}, "Индексы реестра")
    require(base, "Пустой base inventory")
    return dict(base_image_id=meta["base_image_id"], base_repo_digests=refs,
                rpm_objects=rpm, base_rpms=base, index_urls=indexes)


def required_files(index):
    require(set(index) == {"schema", "platforms", "files"} and index["schema"] == 1 and
            set(index["platforms"]) == set(PLATFORMS), "Схема комплекта")
    result = {"README.txt": None, "GPL-3.0.txt": None}
    for platform, item in index["platforms"].items():
        require(set(item) == {"base_image_id", "base_repo_digests", "rpm_objects", "base_rpms",
                              "index_urls"}, "Схема платформы")
        for name in NOTICES:
            result[f"{platform}/{name}"] = None
        for row in item["rpm_objects"] + item["base_rpms"]:
            name = row["SOURCERPM"]
            result[f"{platform}/{name}"] = source_url(platform, name)
    require(set(index["files"]) == set(result), "Неполный комплект исходников")
    for path, url in result.items():
        entry = index["files"][path]
        require(set(entry) == {"sha256", "size", "url", "source_license"} and
                entry["url"] == url and HEX.fullmatch(entry["sha256"]) and
                type(entry["size"]) is int and 0 < entry["size"] <= LIMIT and
                ((url is None and entry["source_license"] is None) or
                 (url is not None and isinstance(entry["source_license"], str)
                  and bool(entry["source_license"]))), "Запись файла")
    require(index["files"]["GPL-3.0.txt"]["sha256"] == GPL_SHA256, "Точный текст GPLv3")
    return result


def files_at(root):
    require(root.is_dir() and not root.is_symlink(), "Каталог комплекта")
    paths = list(root.rglob("*"))
    require(all(not p.is_symlink() and (p.is_dir() or p.is_file()) for p in paths),
            "Ссылки или специальные файлы")
    return {p.relative_to(root).as_posix() for p in paths if p.is_file()}


def load_index(root, approved):
    require(isinstance(approved, str) and HEX.fullmatch(approved) and
            sha(root / "index.json") == approved, "Неутверждённый SHA индекса исходников")
    index = read(root / "index.json")
    required_files(index)
    return index


def check_file(root, name, entry):
    p = root / name
    require(p.is_file() and not p.is_symlink() and p.stat().st_size == entry["size"] and
            sha(p) == entry["sha256"], "Изменён файл: " + name)


def verify_bundle(root, approved):
    index = load_index(root, approved)
    require(files_at(root) == {"index.json", *index["files"]}, "Лишние/отсутствующие файлы")
    for name, entry in index["files"].items():
        check_file(root, name, entry)
    return index


def match_export(index, directory, register=None):
    meta, manifest = read(directory / "metadata.json"), read(directory / "manifest.json")
    require(sha(directory / "manifest.json") == meta["manifest_sha256"], "SHA манифеста")
    expected = index["platforms"][meta["platform"]]
    require(meta["base_image_id"] == expected["base_image_id"] and
            meta["base_repo_digests"] == expected["base_repo_digests"], "Изменён base")
    binary, indexes = manifest_parts(manifest, meta["platform"])
    require(binary == {x["BINARY_URL"]: x["SHA256"] for x in expected["rpm_objects"]},
            "Новый/изменённый RPM: требуется проверка")
    # Одобрение индекса охватывает обновление байтов только этих официальных APT-индексов.
    require(indexes == expected["index_urls"], "Новый тип/адрес индекса")
    if register is not None:
        require(composition(read(register), meta, manifest) == expected, "Изменён реестр RPM")


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def download(url, path):
    opener = build_opener(ProxyHandler({}), NoRedirect())
    with opener.open(Request(url, headers={"Accept-Encoding": "identity"}), timeout=90) as res:
        require(res.status == 200 and res.headers.get("Content-Encoding", "identity") == "identity",
                "Ответ SRPM")
        size = 0
        with path.open("xb") as stream:
            while block := res.read(1024 * 1024):
                size += len(block)
                require(size <= LIMIT, "Предельный размер SRPM")
                stream.write(block)
        require(size > 0 and (res.headers.get("Content-Length") is None or
                int(res.headers["Content-Length"]) == size), "Неполный SRPM")
    path.chmod(0o444)


def run(*args):
    return subprocess.check_output(args)


def query(image, executable, *args, mount=None):
    common = ["docker", "run", "--rm", "--pull=never", "--network", "none", "--read-only",
              "--cap-drop", "ALL", "--security-opt", "no-new-privileges"]
    if mount is not None:
        common += ["--mount", f"type=bind,source={mount.resolve()},target=/sources,readonly"]
    return run(*common, "--entrypoint", executable, image, *args)


def entry(path, url=None, license=None):
    return dict(sha256=sha(path), size=path.stat().st_size, url=url, source_license=license)


def review(evidence, bundle, output):
    bundle.mkdir()
    output.mkdir()
    index = dict(schema=1, platforms={}, files={})
    (bundle / "README.txt").write_text(README, encoding="utf-8")
    index["files"]["README.txt"] = entry(bundle / "README.txt")
    shutil.copyfile(GPL, bundle / "GPL-3.0.txt")
    index["files"]["GPL-3.0.txt"] = entry(bundle / "GPL-3.0.txt")
    for platform in PLATFORMS:
        d = evidence / platform
        meta, manifest, reg = (read(d / name) for name in
                               ("metadata.json", "manifest.json", "rpm-register.json"))
        require(sha(d / "manifest.json") == meta["manifest_sha256"], "SHA манифеста")
        item = composition(reg, meta, manifest)
        require(meta["platform"] == platform, "Платформа")
        index["platforms"][platform] = item
        image = item["base_repo_digests"][0]
        run("docker", "pull", image)
        require(run("docker", "image", "inspect", "-f", "{{.Id}}", image).decode().strip()
                == item["base_image_id"], "Base image ID")
        qf = "\t".join("%{" + k + "}" for k in FIELDS) + "\n"
        installed = []
        for line in query(image, "rpm", "-qa", "--qf", qf).decode().splitlines():
            values = line.split("\t")
            require(len(values) == len(FIELDS), "RPM DB")
            installed.append(dict(zip(FIELDS, (v if v not in ("", "(none)") else None for v in values))))
        require(sorted(installed, key=lambda x: json.dumps(x, sort_keys=True)) == item["base_rpms"],
                "Base RPM DB не совпадает")
        folder = bundle / platform
        folder.mkdir()
        folder.chmod(0o755)
        for notice in NOTICES:
            path = folder / notice
            path.write_bytes(query(image, "cat", "/usr/share/alt-notes/" + notice))
            require(0 < path.stat().st_size <= 1024 * 1024, "EULA")
            index["files"][f"{platform}/{notice}"] = entry(path)
        names = sorted({row["SOURCERPM"] for row in item["rpm_objects"] + item["base_rpms"]})
        with ThreadPoolExecutor(max_workers=6) as pool:
            list(pool.map(lambda name: download(source_url(platform, name), folder / name), names))
        fmt = "%{NAME}-%{VERSION}-%{RELEASE}.src.rpm\t%{LICENSE}\t%{SOURCEPACKAGE}\n"
        lines = query(image, "rpm", "-qp", "--qf", fmt,
                      *("/sources/" + n for n in names), mount=folder).decode().splitlines()
        require(len(lines) == len(names), "Число заголовков SRPM")
        for name, line in zip(names, lines):
            fields = line.split("\t")
            require(len(fields) == 3 and fields[0] == name and fields[2] == "1" and fields[1],
                    "Заголовок SRPM")
            index["files"][f"{platform}/{name}"] = entry(folder / name, source_url(platform, name),
                                                       fields[1])
    write(bundle / "index.json", index)
    approved = sha(bundle / "index.json")
    verify_bundle(bundle, approved)
    # Только индекс и уведомления; исходные RPM не передаются в Actions artifacts.
    for name in ("index.json", *(n for n, x in index["files"].items() if x["url"] is None)):
        target = output / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(bundle / name, target)
    print("ALT_SOURCE_REVIEW_SHA256=" + approved)


def hydrate(evidence, bundle, approved):
    index = load_index(evidence, approved)
    small = {n for n, x in index["files"].items() if x["url"] is None}
    require(files_at(evidence) == {"index.json", *small}, "Состав свидетельства")
    bundle.mkdir()
    shutil.copyfile(evidence / "index.json", bundle / "index.json")
    for name, item in index["files"].items():
        dest = bundle / name
        dest.parent.mkdir(parents=True, exist_ok=True)
        if name in small:
            check_file(evidence, name, item)
            shutil.copyfile(evidence / name, dest)
    def fetch(pair):
        name, item = pair
        if item["url"] is not None:
            download(item["url"], bundle / name)
            check_file(bundle, name, item)
    with ThreadPoolExecutor(max_workers=6) as pool:
        list(pool.map(fetch, index["files"].items()))
    verify_bundle(bundle, approved)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    for action in ("review", "hydrate"):
        p = sub.add_parser(action)
        p.add_argument("evidence", type=Path)
        p.add_argument("bundle", type=Path)
        p.add_argument("output" if action == "review" else "approved",
                       type=Path if action == "review" else str)
    p = sub.add_parser("verify")
    p.add_argument("bundle", type=Path)
    p.add_argument("approved")
    p.add_argument("exports", type=Path, nargs="*")
    p.add_argument("--register", type=Path)
    args = parser.parse_args()
    if args.action == "review":
        review(args.evidence, args.bundle, args.output)
    elif args.action == "hydrate":
        hydrate(args.evidence, args.bundle, args.approved)
    else:
        index = verify_bundle(args.bundle, args.approved)
        require(args.register is None or len(args.exports) == 1, "Область реестра")
        for directory in args.exports:
            match_export(index, directory, args.register)
        print("ALT_SOURCE_BUNDLE_VERIFIED=PASS")
