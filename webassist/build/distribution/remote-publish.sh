#!/usr/bin/env bash
# Runs on the storage host through SSH. It never builds product artifacts.
set -euo pipefail
fail() { printf 'remote-publish: %s\n' "$*" >&2; exit 1; }
[[ $# -ge 3 ]] || fail 'missing operation/root/product'
operation="$1"; root_b64="$2"; product="$3"; version="${4:-}"
[[ "$root_b64" =~ ^[A-Za-z0-9+/=]+$ ]] || fail 'invalid encoded storage path'
root="$(printf '%s' "$root_b64" | base64 -d)" || fail 'invalid storage path encoding'
[[ "$root" == /* && "$root" != / && "$root" != *$'\n'* && "$root" != *$'\r'* ]] || fail 'invalid storage path'
[[ "$product" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ && "$product" != '.' && "$product" != '..' ]] || fail 'invalid product'
if [[ "$operation" != init-storage ]]; then
  [[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] || fail 'invalid version'
fi
parent="$root/$product/releases"
final="$parent/$version"
lock="$parent/.${version}.publish-lock"
[[ -d "$root" && ! -L "$root" ]] || fail 'build storage root missing or symlinked'
[[ ! -L "$root/$product" ]] || fail 'project storage directory is a symlink'

check_storage() {
  [[ -d "$root/$product" && ! -L "$root/$product" && -x "$root/$product" && -w "$root/$product" ]] || fail 'project storage directory missing or not writable; run prepare-release-storage'
  [[ ! -L "$parent" ]] || fail 'release parent is a symlink'
}
set_pending() {
  pipeline="$1"; commit="$2"
  [[ "$pipeline" =~ ^[0-9]+$ && "$commit" =~ ^[0-9a-f]{40}$ ]] || fail 'invalid pipeline/source identity'
  pending="$parent/.$version.pending-$pipeline-$commit"
  check_storage
  [[ ! -L "$pending" ]] || fail 'pending directory is a symlink'
}
check_platform() {
  case "$1" in
    altlinux-x64) suffix="-linux-x64-$version.zip" ;;
    windows-x64) suffix="-win-x64-nsis-$version.exe" ;;
    *) fail 'unsupported platform' ;;
  esac
}
check_stage_name() {
  [[ "$1" =~ ^\.[0-9]+\.[0-9]+\.[0-9]+\.tmp-[0-9]+-[0-9]+\.[A-Za-z0-9]+$ && "$1" == ".$version.tmp-$pipeline-"* ]] || fail 'invalid staging name'
}
check_record() {
  local platform="$1" name="$2" hash
  shift 2
  local suffix
  check_platform "$platform"
  [[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ && "$name" != *..* && "$name" == *"$suffix" && "$name" != "$suffix" ]] || fail 'invalid artifact basename'
  [[ $# == 4 ]] || fail 'expected four SHA-256 values'
  for hash in "$@"; do [[ "$hash" =~ ^[0-9a-f]{64}$ ]] || fail 'invalid SHA-256'; done
}
check_file() {
  [[ -f "$1" && ! -L "$1" ]] || fail "missing or symlink: $1"
  [[ "$(sha256sum "$1" | cut -d' ' -f1)" == "$2" ]] || fail "transferred or copied bytes differ: $1"
}
check_tree() {
  local dir="$1" expected actual
  shift
  [[ -d "$dir" && ! -L "$dir" ]] || fail 'missing or symlinked release tree'
  expected="$(printf '%s\n' "$@" | LC_ALL=C sort)"
  actual="$(cd "$dir" && find . -mindepth 1 -printf '%P\n' | LC_ALL=C sort)"
  [[ "$expected" == "$actual" ]] || fail 'release structure mismatch'
}
check_payload() {
  local dir="$1" platform="$2" name="$3"
  [[ -d "$dir/$platform" && ! -L "$dir/$platform" ]] || fail 'missing or symlinked platform directory'
  check_file "$dir/$platform/$name" "$4"
  check_file "$dir/$platform/$name.sha256" "$5"
  check_file "$dir/$platform/$name.provenance.json" "$6"
}
check_bundle() {
  local dir="$1" platform="$2" name="$3"
  check_record "$platform" "$name" "${@:4}"
  check_tree "$dir" manifest.json "$platform" "$platform/$name" "$platform/$name.sha256" "$platform/$name.provenance.json"
  check_file "$dir/manifest.json" "$4"
  check_payload "$dir" "$platform" "$name" "$5" "$6" "$7"
}
# Immutable receipts bind all four transferred files to this pipeline/source.
read_receipt() {
  local platform="$1" receipt="$pending/$1.receipt"
  [[ -f "$receipt" && ! -L "$receipt" ]] || fail "missing platform receipt: $platform"
  local -a lines
  mapfile -t lines < "$receipt"
  [[ ${#lines[@]} == 1 ]] || fail 'invalid receipt'
  read -r -a record <<< "${lines[0]}"
  [[ ${#record[@]} == 5 ]] || fail 'invalid receipt fields'
  check_bundle "$pending/$platform" "$platform" "${record[@]}"
}
read_both() {
  [[ -d "$pending" && ! -L "$pending" ]] || fail 'missing pipeline staging directory'
  read_receipt altlinux-x64; alt_record=("${record[@]}")
  read_receipt windows-x64; win_record=("${record[@]}")
}
check_final() {
  local alt="${alt_record[0]}" win="${win_record[0]}"
  check_tree "$final" manifest.json altlinux-x64 "altlinux-x64/$alt" "altlinux-x64/$alt.sha256" "altlinux-x64/$alt.provenance.json" windows-x64 "windows-x64/$win" "windows-x64/$win.sha256" "windows-x64/$win.provenance.json"
  check_file "$final/manifest.json" "$manifest_hash"
  check_payload "$final" altlinux-x64 "$alt" "${alt_record[@]:2}"
  check_payload "$final" windows-x64 "$win" "${win_record[@]:2}"
}
acquire_lock() {
  local requested="$1"
  mkdir -- "$requested" || fail 'publication lock exists; investigate stale transaction before retry'
  owned_lock="$requested"
  trap 'rmdir -- "$owned_lock"' EXIT
}

case "$operation" in
  init-storage)
    [[ $# == 3 ]] || fail 'init-storage requires storage root and product'
    project_dir="$root/$product"
    sudo -n install -d -o "$(id -un)" -g "$(id -gn)" -m 750 -- "$project_dir" || fail 'storage initialization requires permitted passwordless sudo'
    [[ -d "$project_dir" && ! -L "$project_dir" && -w "$project_dir" ]] || fail 'initialized storage directory is not writable'
    echo 'release storage directory ready'
    ;;
  prepare-platform)
    [[ $# == 8 ]] || fail 'prepare-platform requires pipeline, source, job and platform'
    set_pending "$5" "$6"; job="$7"; platform="$8"
    [[ "$job" =~ ^[0-9]+$ ]] || fail 'invalid job ID'
    check_platform "$platform"
    mkdir -p -- "$pending"
    [[ -d "$pending" && ! -L "$pending" ]] || fail 'invalid pending directory'
    stage="$(mktemp -d "$pending/.$version.tmp-$pipeline-$job.XXXXXXXX")"
    basename -- "$stage"
    ;;
  commit-platform)
    [[ $# == 13 ]] || fail 'commit-platform requires pipeline, source, platform, stage, name and four hashes'
    set_pending "$5" "$6"; platform="$7"; stage_name="$8"
    check_platform "$platform"; check_stage_name "$stage_name"
    record=("${@:9}")
    stage="$pending/$stage_name"; destination="$pending/$platform"; receipt="$pending/$platform.receipt"
    acquire_lock "$pending/$platform.lock"
    check_bundle "$stage" "$platform" "${record[@]}"
    if [[ -e "$destination" || -L "$destination" ]]; then
      check_bundle "$destination" "$platform" "${record[@]}"
    else
      mkdir -- "$destination"
      cp -a -- "$stage/." "$destination/"
      check_bundle "$destination" "$platform" "${record[@]}"
    fi
    if [[ -e "$receipt" || -L "$receipt" ]]; then
      [[ -f "$receipt" && ! -L "$receipt" && "$(cat "$receipt")" == "${record[*]}" ]] || fail 'immutable platform receipt conflict'
    else
      (set -o noclobber; printf '%s\n' "${record[*]}" > "$receipt")
    fi
    rm -rf -- "$stage"
    echo 'platform staged and verified'
    ;;
  discard-platform)
    [[ $# == 8 ]] || fail 'discard-platform requires pipeline, source, platform and stage'
    set_pending "$5" "$6"; platform="$7"; stage_name="$8"
    check_platform "$platform"; check_stage_name "$stage_name"
    [[ -d "$pending" ]] || exit 0
    acquire_lock "$pending/$platform.lock"
    [[ ! -L "$pending/$stage_name" ]] || fail 'staging directory is a symlink'
    if [[ -e "$pending/$stage_name" ]]; then rm -rf -- "$pending/$stage_name"; fi
    ;;
  collect-release)
    [[ $# == 6 ]] || fail 'collect-release requires pipeline and source'
    set_pending "$5" "$6"
    read_both
    # Return only exact manifest bytes, not the installer payloads.
    for platform in altlinux-x64 windows-x64; do
      base64 -w0 "$pending/$platform/manifest.json"; printf '\n'
    done
    ;;
  finalize-release)
    [[ $# == 9 ]] || fail 'finalize-release requires pipeline, source, merged manifest and two manifest hashes'
    set_pending "$5" "$6"
    acquire_lock "$lock"
    read_both
    [[ "$8" == "${alt_record[1]}" && "$9" == "${win_record[1]}" ]] || fail 'platform manifests changed after collection'
    [[ "$7" =~ ^[A-Za-z0-9+/=]+$ ]] || fail 'invalid encoded manifest'
    manifest_hash="$(printf '%s' "$7" | base64 -d | sha256sum | cut -d' ' -f1)"
    manifest="$pending/manifest.json"
    if [[ -e "$manifest" || -L "$manifest" ]]; then
      check_file "$manifest" "$manifest_hash"
    else
      (set -o noclobber; printf '%s' "$7" | base64 -d > "$manifest")
      check_file "$manifest" "$manifest_hash"
    fi
    if [[ -e "$final" || -L "$final" ]]; then
      check_final
      echo 'immutable release already exists; exact-byte no-op'
    else
      # External storage may not implement atomic rename. Copy, then verify all
      # final bytes; a partial destination is never a successful publication.
      mkdir -- "$final" || fail 'cannot create final release directory'
      cp -a -- "$pending/altlinux-x64/altlinux-x64" "$pending/windows-x64/windows-x64" "$final/" || fail 'release copy failed; final directory may be incomplete'
      cp -- "$manifest" "$final/manifest.json"
      check_final
      echo 'immutable multi-platform release published'
    fi
    # Keep verified platform inputs until VERSION promotion succeeds.
    ;;
  cleanup-release)
    [[ $# == 6 ]] || fail 'cleanup-release requires pipeline and source'
    set_pending "$5" "$6"
    acquire_lock "$lock"
    read_both
    [[ -f "$pending/manifest.json" && ! -L "$pending/manifest.json" ]] || fail 'missing finalized manifest'
    manifest_hash="$(sha256sum "$pending/manifest.json" | cut -d' ' -f1)"
    check_final
    for platform in altlinux-x64 windows-x64; do
      [[ ! -e "$pending/$platform.lock" && ! -L "$pending/$platform.lock" ]] || fail 'platform publication still active'
    done
    rm -rf -- "$pending"
    echo 'verified staging removed'
    ;;
  *) fail 'unknown operation' ;;
esac
