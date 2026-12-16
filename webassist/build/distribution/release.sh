#!/usr/bin/env bash
set -euo pipefail

fail() { printf 'release: %s\n' "$*" >&2; exit 1; }
require_command() { command -v "$1" >/dev/null 2>&1 || fail "missing command: $1"; }
for tool in jq sha256sum stat find sort cmp; do require_command "$tool"; done

validate_product() {
  [[ "$1" =~ ^[a-zA-Z0-9][a-zA-Z0-9._-]*$ ]] && [[ "$1" != '.' && "$1" != '..' ]] || fail 'invalid product identifier'
}
validate_version() {
  [[ "$1" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || fail 'invalid VERSION'
}
validate_source() {
  [[ "$1" =~ ^[0-9a-f]{40}$ ]] || fail 'invalid source commit'
}
# One closed platform table for producers and verification.
platform_spec() {
  case "$1" in
    altlinux-x64) os=altlinux; rid=linux-x64; format=zip; suffix="-linux-x64-$version.zip"; entrypoint=build/linux/package.sh ;;
    windows-x64) os=windows; rid=win-x64; format=exe; suffix="-win-x64-nsis-$version.exe"; entrypoint=build/windows/nsis/package.sh ;;
    *) fail 'unsupported platform' ;;
  esac
}
verify_manifest() {
  local manifest="$1" product="$2" version="$3" commit="$4"
  shift 4
  validate_product "$product"; validate_version "$version"; validate_source "$commit"
  [[ -f "$manifest" && ! -L "$manifest" ]] || fail 'missing manifest'
  local platforms
  platforms="$(printf '%s\n' "$@" | jq -R . | jq -sc 'sort')"
  jq -e --arg p "$product" --arg v "$version" --arg c "$commit" --argjson platforms "$platforms" '
    (keys | sort) == ["artifacts","product","schemaVersion","source","version"] and
    .schemaVersion == 1 and .product == $p and .version == $v and
    (.source | keys) == ["commit"] and .source.commit == $c and
    (.artifacts | keys) == $platforms
  ' "$manifest" >/dev/null || fail 'invalid manifest metadata or platform set'
}
verify_release() {
  local root="$1" product="$2" version="$3" commit="$4"
  shift 4
  local manifest="$root/manifest.json" platform os rid format suffix entrypoint relative name artifact sha size expected actual
  local -a inventory=(manifest.json)
  validate_product "$product"; validate_version "$version"; validate_source "$commit"
  [[ -d "$root" && ! -L "$root" && -f "$manifest" && ! -L "$manifest" ]] || fail 'missing release directory or manifest'
  verify_manifest "$manifest" "$product" "$version" "$commit" "$@"
  for platform in "$@"; do
    platform_spec "$platform"
    jq -e --arg k "$platform" --arg os "$os" --arg rid "$rid" --arg fmt "$format" '
      .artifacts[$k] |
      (keys | sort) == ["arch","file","format","os","provenance","rid","sha256","sha256File","size"] and
      .os == $os and .arch == "x64" and .rid == $rid and .format == $fmt and
      (.size | type) == "number" and .size > 0 and (.sha256 | test("^[0-9a-f]{64}$"))
    ' "$manifest" >/dev/null || fail 'invalid platform metadata'
    relative="$(jq -er --arg k "$platform" '.artifacts[$k].file' "$manifest")"
    name="${relative#"$platform/"}"
    [[ "$relative" == "$platform/$name" && "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ && "$name" != *..* && "$name" == *"$suffix" && "$name" != "$suffix" ]] || fail 'invalid artifact relative path or name'
    jq -e --arg k "$platform" --arg f "$relative" '
      .artifacts[$k] | .sha256File == ($f + ".sha256") and .provenance == ($f + ".provenance.json")
    ' "$manifest" >/dev/null || fail 'invalid evidence relative paths'
    inventory+=("$platform" "$relative" "$relative.sha256" "$relative.provenance.json")
    [[ -d "$root/$platform" && ! -L "$root/$platform" ]] || fail 'invalid artifact directory'
    artifact="$root/$relative"
    for file in "$artifact" "$artifact.sha256" "$artifact.provenance.json"; do
      [[ -f "$file" && ! -L "$file" ]] || fail 'missing/symlink evidence'
    done
    sha="$(sha256sum "$artifact" | cut -d' ' -f1)"
    size="$(stat -c %s "$artifact")"
    [[ "$sha" == "$(jq -er --arg k "$platform" '.artifacts[$k].sha256' "$manifest")" ]] || fail 'manifest SHA mismatch'
    [[ "$size" == "$(jq -er --arg k "$platform" '.artifacts[$k].size' "$manifest")" ]] || fail 'manifest size mismatch'
    [[ "$(cat "$artifact.sha256")" == "$sha  $name" ]] || fail 'noncanonical checksum file'
    (cd "$root/$platform" && sha256sum -c --status "$name.sha256") || fail 'checksum file mismatch'
    jq -e --arg f "$name" --arg v "$version" --arg c "$commit" --arg sha "$sha" --argjson size "$size" --arg rid "$rid" --arg ep "$entrypoint" '
      .artifact == $f and .version == $v and .sourceSha == $c and
      .rid == $rid and .sha256 == $sha and .size == $size and .packageEntrypoint == $ep
    ' "$artifact.provenance.json" >/dev/null || fail 'provenance mismatch'
  done
  expected="$(printf '%s\n' "${inventory[@]}" | LC_ALL=C sort)"
  actual="$(cd "$root" && find . -mindepth 1 -printf '%P\n' | LC_ALL=C sort)"
  [[ "$actual" == "$expected" ]] || fail 'release contains missing or extra entries'
}
# Build one verified platform in the local release layout. The caller chooses
# the required set explicitly; a partial release can never pass verify-multi.
assemble_platform() {
  local package_dir="$1" release="$2" platform="$3" version="$4"
  local os rid format suffix entrypoint artifact name sha size f
  platform_spec "$platform"
  [[ -d "$package_dir" && ! -L "$package_dir" ]] || fail 'package directory not found'
  local -a packages
  mapfile -d '' -t packages < <(find "$package_dir" -maxdepth 1 -type f -name "*.$format" -print0)
  [[ ${#packages[@]} == 1 ]] || fail 'expected exactly one platform artifact'
  artifact="${packages[0]}"; name="$(basename "$artifact")"
  [[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ && "$name" != *..* && "$name" == *"$suffix" && "$name" != "$suffix" ]] || fail 'unexpected artifact version/name'
  for f in "$artifact.sha256" "$artifact.provenance.json"; do
    [[ -f "$f" && ! -L "$f" ]] || fail 'missing packaging evidence'
  done
  mkdir -- "$release/$platform"
  cp -- "$artifact" "$artifact.sha256" "$artifact.provenance.json" "$release/$platform/"
  sha="$(sha256sum "$release/$platform/$name" | cut -d' ' -f1)"
  size="$(stat -c %s "$release/$platform/$name")"
  jq -n --arg k "$platform" --arg os "$os" --arg rid "$rid" --arg fmt "$format" \
    --arg f "$platform/$name" --arg sha "$sha" --argjson size "$size" \
    '{($k):{os:$os,arch:"x64",rid:$rid,format:$fmt,file:$f,size:$size,sha256:$sha,sha256File:($f+".sha256"),provenance:($f+".provenance.json")}}'
}
assemble_release() {
  local output_root="$1" product="$2" version="$3" commit="$4"
  shift 4
  local release="$output_root/products/$product/releases/$version" platform package fragment entries='{}'
  local -a platforms=()
  validate_product "$product"; validate_version "$version"; validate_source "$commit"
  [[ ! -e "$release" && ! -L "$release" ]] || fail 'local release already exists'
  mkdir -p -- "$release"
  while (( $# )); do
    platform="$1"; package="$2"; shift 2
    fragment="$(assemble_platform "$package" "$release" "$platform" "$version")"
    entries="$(jq -cn --argjson a "$entries" --argjson b "$fragment" '$a + $b')"
    platforms+=("$platform")
  done
  jq -n --arg p "$product" --arg v "$version" --arg c "$commit" --argjson a "$entries" \
    '{schemaVersion:1,product:$p,version:$v,source:{commit:$c},artifacts:$a}' > "$release/manifest.json"
  verify_release "$release" "$product" "$version" "$commit" "${platforms[@]}"
  printf 'release assembled and verified: products/%s/releases/%s\n' "$product" "$version"
}
case "${1:-}" in
  assemble)
    [[ $# == 6 ]] || fail 'usage: release.sh assemble PACKAGE_DIR OUTPUT_ROOT PRODUCT VERSION SOURCE_SHA'
    assemble_release "$3" "$4" "$5" "$6" altlinux-x64 "$2"
    ;;
  assemble-platform)
    [[ $# == 7 ]] || fail 'usage: release.sh assemble-platform PLATFORM PACKAGE_DIR OUTPUT_ROOT PRODUCT VERSION SOURCE_SHA'
    assemble_release "$4" "$5" "$6" "$7" "$2" "$3"
    ;;
  assemble-multi)
    [[ $# == 7 ]] || fail 'usage: release.sh assemble-multi ALT_DIR WINDOWS_DIR OUTPUT_ROOT PRODUCT VERSION SOURCE_SHA'
    assemble_release "$4" "$5" "$6" "$7" altlinux-x64 "$2" windows-x64 "$3"
    ;;
  merge-manifests)
    [[ $# == 6 ]] || fail 'usage: release.sh merge-manifests ALT_MANIFEST WINDOWS_MANIFEST PRODUCT VERSION SOURCE_SHA'
    verify_manifest "$2" "$4" "$5" "$6" altlinux-x64
    verify_manifest "$3" "$4" "$5" "$6" windows-x64
    jq -s '.[0] + {artifacts:(.[0].artifacts + .[1].artifacts)}' "$2" "$3"
    ;;
  verify|verify-multi)
    [[ $# == 5 ]] || fail 'usage: release.sh verify|verify-multi RELEASE_DIR PRODUCT VERSION SOURCE_SHA'
    platforms=(altlinux-x64)
    if [[ "$1" == verify-multi ]]; then platforms+=(windows-x64); fi
    verify_release "$2" "$3" "$4" "$5" "${platforms[@]}"
    echo 'release verified'
    ;;
  verify-platform)
    [[ $# == 6 ]] || fail 'usage: release.sh verify-platform PLATFORM RELEASE_DIR PRODUCT VERSION SOURCE_SHA'
    verify_release "$3" "$4" "$5" "$6" "$2"
    echo 'platform verified'
    ;;
  *) fail 'usage: release.sh assemble|assemble-platform|assemble-multi|verify|verify-platform|verify-multi ...' ;;
esac
