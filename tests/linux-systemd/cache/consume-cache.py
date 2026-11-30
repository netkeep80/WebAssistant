#!/usr/bin/env python3
"""Потребитель одобренного digest пары. Без записи в registry."""
import argparse
import importlib.util
import json
import re
import subprocess
import tempfile
import time
from pathlib import Path

from alt_snapshot_proxy import Snapshot

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("publication", HERE / "cache-publication.py")
pub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pub)
PLATFORMS = pub.PLATFORMS
HEX = re.compile(r"[0-9a-f]{64}")
SHA = re.compile(r"[0-9a-f]{40}")
LOCAL = "127.0.0.1:5000/webassistant-alt-cache-"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def command(*args, capture=False):
    return subprocess.run(args, check=True, text=True,
                          stdout=subprocess.PIPE if capture else None).stdout


def regular(path):
    return path.is_file() and not path.is_symlink()


def read(path):
    require(regular(path), f"Необычный файл: {path.name}")
    return json.loads(path.read_text(encoding="utf-8"))


def validate_pair(pair, now):
    require(set(pair) == {"schema", "source_sha", "run_id", "run_attempt",
                          "expires_at", "platforms"}, "Схема пары")
    require(pair["schema"] == 1 and SHA.fullmatch(pair["source_sha"]), "SHA источника")
    for key in ("run_id", "run_attempt"):
        require(re.fullmatch(r"[1-9][0-9]*", pair[key]), "Идентичность запуска")
    require(set(pair["platforms"]) == set(PLATFORMS), "Неполная пара")
    for platform, entry in pair["platforms"].items():
        require(set(entry) == {"ref", "image_id", "metadata_sha256", "manifest_sha256",
                               "captured_at", "recipe", "base_image_id", "base_repo_digests"},
                "Схема платформы")
        prefix = pub.PREFIX + platform + "@"
        require(entry["ref"].startswith(prefix) and pub.digest(entry["ref"][len(prefix):]),
                "Чужой registry/platform/digest")
        require(pub.digest(entry["image_id"]) and pub.digest(entry["base_image_id"]), "Image ID")
        require(all(HEX.fullmatch(entry[k]) for k in ("metadata_sha256", "manifest_sha256")),
                "SHA метаданных")
        require(type(entry["captured_at"]) is int and 0 < entry["captured_at"] <= now,
                "Время получения снимка")
        require(set(entry["recipe"]) == set(pub.RECIPE) and
                all(HEX.fullmatch(v) for v in entry["recipe"].values()), "Схема рецепта")
        base = f"registry.altlinux.org/{platform}/alt@"
        refs = entry["base_repo_digests"]
        require(isinstance(refs, list) and refs and
                all(isinstance(ref, str) and ref.startswith(base) and
                    pub.digest(ref[len(base):]) for ref in refs), "Чужой base digest")
    require(type(pair["expires_at"]) is int and pair["expires_at"] ==
            min(e["captured_at"] for e in pair["platforms"].values()) + pub.MAX_AGE,
            "Некорректный срок свежести")


def validate_snapshot(root, platform, pair):
    entry = pair["platforms"][platform]
    require(root.is_dir() and not root.is_symlink(), "Корень снимка")
    require({p.name for p in root.iterdir()} == {"metadata.json", "manifest.json", "objects"},
            "Лишний/отсутствующий файл снимка")
    objects = root / "objects"
    require(objects.is_dir() and not objects.is_symlink(), "Каталог objects")
    meta = read(root / "metadata.json")
    read(root / "manifest.json")
    require(pub.sha(root / "metadata.json") == entry["metadata_sha256"] and
            pub.sha(root / "manifest.json") == entry["manifest_sha256"], "SHA снимка")
    expected = {k: entry[k] for k in ("base_image_id", "base_repo_digests",
                                     "captured_at", "manifest_sha256", "recipe")}
    expected.update(schema=1, architecture="amd64", platform=platform,
                    source_sha=pair["source_sha"])
    require(meta == expected, "Metadata не соответствует паре")
    # Принятый Snapshot проверяет все URL, типы, размеры и SHA каждого объекта.
    snapshot = Snapshot(root, platform, "replay")
    names = {e["sha256"] for e in snapshot.records.values()}
    require({p.name for p in objects.iterdir()} == names and
            all(regular(p) for p in objects.iterdir()), "Лишний объект/ссылка/каталог")
    require(any(url.endswith(".rpm") and e["status"] == 200
                for url, e in snapshot.records.items()) and
            any("pkglist" in url and e["status"] == 200
                for url, e in snapshot.records.items()), "Нет RPM/индексов")
    return snapshot


def inspect(ref):
    return json.loads(command("docker", "image", "inspect", ref, capture=True))[0]


def pull(ref):
    command("docker", "pull", ref)
    info = inspect(ref)
    require(ref in (info["RepoDigests"] or []), "Pull не подтвердил digest")
    return info


def copy_from(ref, path, destination):
    cid = command("docker", "create", "--pull=never", "--network", "none",
                  "--entrypoint", "/never-execute", ref, capture=True).strip()
    try:
        command("docker", "cp", cid + ":" + path, str(destination))
    finally:
        command("docker", "rm", "-f", cid)


def registry_ref(ref, fixture):
    return LOCAL + ref[len(pub.PREFIX):] if fixture else ref


def verify_image(root, platform, pair, fixture):
    entry = pair["platforms"][platform]
    ref = registry_ref(entry["ref"], fixture)
    start = time.monotonic()
    image = pull(ref)
    print(f"ALT_CACHE_PULL_SECONDS platform={platform} seconds={time.monotonic()-start:.2f}", flush=True)
    require(image["Id"] == entry["image_id"] and image["Architecture"] == "amd64" and
            image["Os"] == "linux", "Чужой image ID/architecture")
    # Точный официальный base, не latest. Docker переиспользует общие слои.
    base = pull(entry["base_repo_digests"][0])
    require(base["Id"] == entry["base_image_id"] and base["Architecture"] == "amd64" and
            base["Os"] == "linux", "Чужой base image")
    require(image["RootFS"]["Layers"][:-1] == base["RootFS"]["Layers"], "Слои base не совпали")
    require(len(image["RootFS"]["Layers"]) == len(base["RootFS"]["Layers"]) + 1,
            "Неверное число слоёв")
    copy_from(ref, "/wa-ci-snapshot", root)
    validate_snapshot(root, platform, pair)
    # Только после всех проверок содержимого допускается выполнить rpm в образе.
    fmt = "%{NAME}\\t%{EPOCH}\\t%{VERSION}\\t%{RELEASE}\\t%{ARCH}\\n"
    def inventory(image_id):
        return sorted(command("docker", "run", "--rm", "--pull=never", "--network", "none",
                              "--entrypoint", "rpm", image_id, "-qa", "--qf", fmt,
                              capture=True).splitlines())
    a, b = inventory(base["Id"]), inventory(image["Id"])
    require(a and a == b and not any(x.split("\t")[0] == "sane-airscan" for x in b),
            "RPM base/inventory не совпали")
    print(f"ALT_CACHE_IMAGE_VERIFIED=PASS platform={platform} ref={ref}", flush=True)
    return image["Id"]


def source_compatible(source, fixture):
    head = command("git", "rev-parse", "HEAD", capture=True).strip()
    if fixture:
        require(source == head, "Локальный fixture другого source")
    else:
        # Доверие к digest задаёт владелец; дополнительно проверяется история main.
        # Checkout для production должен содержать origin/main и нужную историю.
        command("git", "merge-base", "--is-ancestor", source, "refs/remotes/origin/main")
    return command("git", "diff", "--name-only", source, head, "--",
                   "webassist/install/linux/", "webassist/build/linux/package.sh",
                   capture=True).strip() == ""


def choose(pair, now, verify, compatible):
    # INVALID никогда не преобразуется в STALE/INCOMPATIBLE.
    validate_pair(pair, now)
    images = {platform: verify(platform) for platform in PLATFORMS}
    source_ok = compatible(pair["source_sha"])
    if now >= pair["expires_at"]:
        return "STALE", images
    if not source_ok or any(e["recipe"] != pub.recipe() for e in pair["platforms"].values()):
        return "INCOMPATIBLE", images
    return "VERIFIED_CACHE", images


def execute(state, platforms, artifact, evidence, images, roots):
    # Единственный выбор до начала испытания. Исключения не перехватываются.
    print(f"ALT_CACHE_SELECTION={state}", flush=True)
    for platform in platforms:
        dest = evidence / platform
        dest.mkdir()
        if state == "VERIFIED_CACHE":
            command("bash", str(HERE / "run-cache-lifecycle.sh"), platform, artifact,
                    str(dest), "", images[platform], str(roots[platform]))
        else:
            require(state in ("DISABLED", "FORCED_ONLINE", "NOT_AVAILABLE", "STALE", "INCOMPATIBLE"),
                    "INVALID не допускает fallback")
            # Штатный путь с тем же ZIP и теми же проверками.
            command("env", "-u", "ALT_CACHE_NETNS", "-u", "ALT_CACHE_BASE_IMAGE",
                    "-u", "ALT_CACHE_CONFIG", f"ALT_ACCEPTANCE_SCOPE={platform}",
                    "bash", str(HERE.parent / "run-installer-acceptance.sh"),
                    artifact, artifact + ".sha256", artifact + ".provenance.json")


def consume(args):
    evidence = args.evidence.resolve()
    evidence.mkdir(parents=True, exist_ok=True)
    require(not any(evidence.iterdir()), "Каталог свидетельств не пуст")
    artifact = str(args.artifact.resolve())
    platforms = PLATFORMS if args.platform == "both" else (args.platform,)
    if args.mode != "auto" or not args.pin:
        state = {"disabled": "DISABLED", "online": "FORCED_ONLINE"}.get(args.mode, "NOT_AVAILABLE")
        execute(state, platforms, artifact, evidence, {}, {})
        return
    require(pub.digest(args.pin), "Неверный одобренный digest пары")
    ref = (LOCAL if args.local_fixture else pub.PREFIX) + "pair@" + args.pin
    with tempfile.TemporaryDirectory() as work:
        work = Path(work)
        pull(ref)
        copy_from(ref, "/pair.json", work / "pair.json")
        pair = read(work / "pair.json")
        roots = {p: work / p for p in PLATFORMS}
        state, images = choose(pair, int(time.time()),
            lambda p: verify_image(roots[p], p, pair, args.local_fixture),
            lambda source: source_compatible(source, args.local_fixture))
        print(f"ALT_CACHE_PIN={ref} trust={'LOCAL_FIXTURE' if args.local_fixture else 'OWNER_APPROVED'}",
              flush=True)
        (evidence / "pair.json").write_bytes((work / "pair.json").read_bytes())
        execute(state, platforms, artifact, evidence, images, roots)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("platform", choices=(*PLATFORMS, "both"))
    parser.add_argument("artifact", type=Path)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--pin", default="")
    parser.add_argument("--mode", choices=("disabled", "online", "auto"), default="disabled")
    parser.add_argument("--local-fixture", action="store_true")
    consume(parser.parse_args())
