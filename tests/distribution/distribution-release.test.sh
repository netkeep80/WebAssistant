#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
root="$repo_root/webassist"
release_tool="$root/build/distribution/release.sh"
remote="$root/build/distribution/remote-publish.sh"
tmp="$(mktemp -d)"
trap 'rm -rf -- "$tmp"' EXIT
version=0.3.77
product=generic-product
commit=0123456789abcdef0123456789abcdef01234567
package="$tmp/packaged"
mkdir -p "$package"
zipname="CustomInstaller-linux-x64-${version}.zip"
printf 'simulated exact archive bytes\n' > "$package/$zipname"
sha="$(sha256sum "$package/$zipname" | cut -d' ' -f1)"
size="$(stat -c %s "$package/$zipname")"
(cd "$package" && sha256sum "$zipname" > "$zipname.sha256")
jq -n --arg f "$zipname" --arg v "$version" --arg c "$commit" --arg s "$sha" --argjson size "$size" '{artifact:$f,version:$v,sourceSha:$c,rid:"linux-x64",sha256:$s,size:$size,packageEntrypoint:"build/linux/package.sh"}' > "$package/$zipname.provenance.json"
bash "$release_tool" assemble "$package" "$tmp/out" "$product" "$version" "$commit"
release="$tmp/out/products/$product/releases/$version"
bash "$release_tool" verify "$release" "$product" "$version" "$commit"
fail_expected() {
  if "$@" >"$tmp/rejected.log" 2>&1; then
    echo "Expected command to reject invalid input: $*" >&2
    exit 1
  fi
}
fail_expected bash "$release_tool" assemble "$package" "$tmp/out" "$product" "$version" "$commit"
fail_expected bash "$release_tool" verify "$release" "$product" "$version" deadbeef
cp -a "$release" "$tmp/tampered"
printf 'tampering' >> "$tmp/tampered/altlinux-x64/$zipname"
fail_expected bash "$release_tool" verify "$tmp/tampered" "$product" "$version" "$commit"
cp -a "$release" "$tmp/extra"
printf x > "$tmp/extra/unknown"
fail_expected bash "$release_tool" verify "$tmp/extra" "$product" "$version" "$commit"

# Multi-platform release contract, while old ALT-only releases remain readable.
winpackage="$tmp/windows-packaged"
mkdir -p "$winpackage"
exename="CustomInstaller-win-x64-nsis-${version}.exe"
printf 'simulated exact NSIS bytes\n' > "$winpackage/$exename"
winsha="$(sha256sum "$winpackage/$exename" | cut -d' ' -f1)"
winsize="$(stat -c %s "$winpackage/$exename")"
(cd "$winpackage" && sha256sum "$exename" > "$exename.sha256")
jq -n --arg f "$exename" --arg v "$version" --arg c "$commit" --arg s "$winsha" --argjson size "$winsize" '{artifact:$f,version:$v,sourceSha:$c,rid:"win-x64",sha256:$s,size:$size,packageEntrypoint:"build/windows/nsis/package.sh"}' > "$winpackage/$exename.provenance.json"
bash "$release_tool" assemble-platform windows-x64 "$winpackage" "$tmp/win-out" "$product" "$version" "$commit"
winrelease="$tmp/win-out/products/$product/releases/$version"
bash "$release_tool" verify-platform windows-x64 "$winrelease" "$product" "$version" "$commit"
fail_expected bash "$release_tool" verify-multi "$winrelease" "$product" "$version" "$commit"
fail_expected bash "$release_tool" verify-multi "$release" "$product" "$version" "$commit"
bash "$release_tool" assemble-multi "$package" "$winpackage" "$tmp/multi-out" "$product" "$version" "$commit"
multi="$tmp/multi-out/products/$product/releases/$version"
bash "$release_tool" verify-multi "$multi" "$product" "$version" "$commit"
jq -e '(.artifacts | keys) == ["altlinux-x64","windows-x64"] and .artifacts["windows-x64"].rid == "win-x64"' "$multi/manifest.json" >/dev/null
cmp "$winpackage/$exename" "$multi/windows-x64/$exename"
cmp "$package/$zipname" "$multi/altlinux-x64/$zipname"
fail_expected bash "$release_tool" verify "$multi" "$product" "$version" "$commit"
cp -a "$multi" "$tmp/multi-tampered"
printf changed >> "$tmp/multi-tampered/windows-x64/$exename"
fail_expected bash "$release_tool" verify-multi "$tmp/multi-tampered" "$product" "$version" "$commit"
cp -a "$multi" "$tmp/multi-wrong-source"
jq '.sourceSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"' "$multi/windows-x64/$exename.provenance.json" > "$tmp/multi-wrong-source/windows-x64/$exename.provenance.json"
fail_expected bash "$release_tool" verify-multi "$tmp/multi-wrong-source" "$product" "$version" "$commit"
cp -a "$multi" "$tmp/multi-link"
rm "$tmp/multi-link/windows-x64/$exename"
ln -s "$winpackage/$exename" "$tmp/multi-link/windows-x64/$exename"
fail_expected bash "$release_tool" verify-multi "$tmp/multi-link" "$product" "$version" "$commit"
cp -a "$multi" "$tmp/multi-extra"
touch "$tmp/multi-extra/windows-x64/extra"
fail_expected bash "$release_tool" verify-multi "$tmp/multi-extra" "$product" "$version" "$commit"

# Storage operations: independent pipeline/source-bound platform receipts.
mkdir -p "$tmp/storage"
root_b64="$(printf '%s' "$tmp/storage" | base64 -w0)"
pipe=111
fail_expected bash "$remote" prepare-platform "$root_b64" "$product" "$version" "$pipe" "$commit" 222 altlinux-x64
[[ ! -e "$tmp/storage/$product" ]]
mkdir -p "$tmp/storage/$product" "$tmp/storage/another-product"
parent="$tmp/storage/$product/releases"
pending="$parent/.$version.pending-$pipe-$commit"
hashes_for() {
  local dir="$1" platform="$2" name="$3" f
  hashes=()
  for f in manifest.json "$platform/$name" "$platform/$name.sha256" "$platform/$name.provenance.json"; do
    hashes+=("$(sha256sum "$dir/$f" | cut -d' ' -f1)")
  done
}
stage_bundle() {
  local platform="$1" dir="$2" name="$3" job="$4" stage
  stage="$(bash "$remote" prepare-platform "$root_b64" "$product" "$version" "$pipe" "$commit" "$job" "$platform")"
  cp -a "$dir/." "$pending/$stage/"
  hashes_for "$dir" "$platform" "$name"
  bash "$remote" commit-platform "$root_b64" "$product" "$version" "$pipe" "$commit" "$platform" "$stage" "$name" "${hashes[@]}"
  [[ ! -e "$pending/$stage" ]]
}
stage="$(bash "$remote" prepare-platform "$root_b64" "$product" "$version" "$pipe" "$commit" 222 altlinux-x64)"
cp -a "$release/." "$pending/$stage/"
hashes_for "$release" altlinux-x64 "$zipname"
fail_expected bash "$remote" commit-platform "$root_b64" "$product" "$version" "$pipe" "$commit" altlinux-x64 "$stage" "$zipname" bad "${hashes[@]:1}"
bash "$remote" commit-platform "$root_b64" "$product" "$version" "$pipe" "$commit" altlinux-x64 "$stage" "$zipname" "${hashes[@]}"
[[ ! -e "$pending/$stage" && ! -e "$parent/$version" ]]
fail_expected bash "$remote" collect-release "$root_b64" "$product" "$version" "$pipe" "$commit"
stage_bundle windows-x64 "$winrelease" "$exename" 223
stage_bundle altlinux-x64 "$release" "$zipname" 224 # byte-identical retry
[[ ! -e "$parent/$version" ]]
fail_expected bash "$remote" collect-release "$root_b64" "$product" "$version" 112 "$commit"
fail_expected bash "$remote" collect-release "$root_b64" "$product" "$version" "$pipe" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
other_stage="$(bash "$remote" prepare-platform "$root_b64" another-product "$version" 115 "$commit" 226 windows-x64)"
bash "$remote" discard-platform "$root_b64" another-product "$version" 115 "$commit" windows-x64 "$other_stage"
[[ -d "$pending/altlinux-x64" && -d "$pending/windows-x64" ]]
metadata="$(bash "$remote" collect-release "$root_b64" "$product" "$version" "$pipe" "$commit")"
mapfile -t manifests <<< "$metadata"
[[ ${#manifests[@]} == 2 ]]
printf '%s' "${manifests[0]}" | base64 -d > "$tmp/alt.json"
printf '%s' "${manifests[1]}" | base64 -d > "$tmp/win.json"
bash "$release_tool" merge-manifests "$tmp/alt.json" "$tmp/win.json" "$product" "$version" "$commit" > "$tmp/merged.json"
cmp "$tmp/merged.json" "$multi/manifest.json"
fail_expected bash "$release_tool" merge-manifests "$tmp/alt.json" "$tmp/alt.json" "$product" "$version" "$commit"
merged="$(base64 -w0 "$tmp/merged.json")"
ah="$(sha256sum "$tmp/alt.json" | cut -d' ' -f1)"
wh="$(sha256sum "$tmp/win.json" | cut -d' ' -f1)"
finalize() {
  bash "$remote" finalize-release "$root_b64" "$product" "$version" "$pipe" "$commit" "$merged" "$ah" "$wh"
}
# Wrong receipt hash, mutated platform, or incomplete existing final never publish.
fail_expected bash "$remote" finalize-release "$root_b64" "$product" "$version" "$pipe" "$commit" "$merged" "$wh" "$ah"
printf changed >> "$pending/windows-x64/windows-x64/$exename"
fail_expected finalize
[[ ! -e "$parent/$version" ]]
cp -- "$winrelease/windows-x64/$exename" "$pending/windows-x64/windows-x64/$exename"
mkdir -p "$parent/$version"
cp -- "$multi/manifest.json" "$parent/$version/manifest.json"
fail_expected finalize
[[ -f "$parent/$version/manifest.json" && ! -e "$parent/$version/altlinux-x64/$zipname" ]]
rm -rf -- "$parent/$version" # isolated fixture, never production
finalize
diff -qr "$multi" "$parent/$version"
bash "$release_tool" verify-multi "$parent/$version" "$product" "$version" "$commit"
finalize # promotion retry, no rebuild
# Different valid bytes for the same version must be rejected, both in this
# pipeline and in another pipeline with the same source.
conflict="$tmp/conflict-package"
cp -a "$winpackage" "$conflict"
printf changed >> "$conflict/$exename"
csha="$(sha256sum "$conflict/$exename" | cut -d' ' -f1)"
csize="$(stat -c %s "$conflict/$exename")"
(cd "$conflict" && sha256sum "$exename" > "$exename.sha256")
jq --arg s "$csha" --argjson n "$csize" '.sha256=$s | .size=$n' "$winpackage/$exename.provenance.json" > "$conflict/$exename.provenance.json"
bash "$release_tool" assemble-platform windows-x64 "$conflict" "$tmp/conflict-out" "$product" "$version" "$commit"
conflictrelease="$tmp/conflict-out/products/$product/releases/$version"
fail_expected stage_bundle windows-x64 "$conflictrelease" "$exename" 225
diff -qr "$multi" "$parent/$version"
# A separate pipeline may stage different bytes but cannot overwrite an existing VERSION.
original_pipe="$pipe"; original_pending="$pending"
pipe=112
pending="$parent/.$version.pending-$pipe-$commit"
stage_bundle altlinux-x64 "$release" "$zipname" 227
stage_bundle windows-x64 "$conflictrelease" "$exename" 228
bash "$release_tool" merge-manifests "$release/manifest.json" "$conflictrelease/manifest.json" "$product" "$version" "$commit" > "$tmp/conflict-merged.json"
conflict_merged="$(base64 -w0 "$tmp/conflict-merged.json")"
conflict_wh="$(sha256sum "$conflictrelease/manifest.json" | cut -d' ' -f1)"
fail_expected bash "$remote" finalize-release "$root_b64" "$product" "$version" "$pipe" "$commit" "$conflict_merged" "$ah" "$conflict_wh"
diff -qr "$multi" "$parent/$version"
pipe="$original_pipe"; pending="$original_pending"

# Missing/extra/symlink final files must not be accepted as idempotent.
touch "$parent/$version/extra"
fail_expected finalize
rm "$parent/$version/extra"
rm "$parent/$version/windows-x64/$exename"
ln -s "$winrelease/windows-x64/$exename" "$parent/$version/windows-x64/$exename"
fail_expected finalize
rm "$parent/$version/windows-x64/$exename"
cp "$winrelease/windows-x64/$exename" "$parent/$version/windows-x64/$exename"
finalize
bash "$remote" cleanup-release "$root_b64" "$product" "$version" "$pipe" "$commit"
[[ ! -e "$pending" ]]
diff -qr "$multi" "$parent/$version"
if grep -Fq 'mv -T' "$remote"; then echo 'atomic rename assumption found' >&2; exit 1; fi
# The complete publish-ssh wrapper is exercised through an SSH command shim;
# no actual remote host is contacted in this local test.
mkdir -p "$tmp/mock-bin"
cat > "$tmp/mock-bin/ssh" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
while [[ $# -gt 0 ]]; do
  case "$1" in
    -o|-i) shift 2 ;;
    -T) shift ;;
    *) break ;;
  esac
done
[[ $# == 2 ]] || exit 2
shift # fake destination
bash -c "$1"
MOCK
chmod +x "$tmp/mock-bin/ssh"
cat > "$tmp/mock-bin/ssh-agent" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
case "${1:-}" in
  -s) printf '%s\n' 'SSH_AUTH_SOCK=mock; export SSH_AUTH_SOCK; SSH_AGENT_PID=1234; export SSH_AGENT_PID;' ;;
  -k) exit 0 ;;
  *) exit 2 ;;
esac
MOCK
cat > "$tmp/mock-bin/ssh-add" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
[[ $# == 1 && -s "$1" ]] || exit 2
[[ "${SSH_ASKPASS_REQUIRE:-}" == force && -x "${SSH_ASKPASS:-}" ]] || exit 3
[[ "$("$SSH_ASKPASS")" == "${CI_SSH_ID_RSA_SECRET}" ]] || exit 4
MOCK
chmod +x "$tmp/mock-bin/ssh-agent" "$tmp/mock-bin/ssh-add"
cat > "$tmp/mock-bin/sudo" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
[[ "${1:-}" == -n && "${2:-}" == install ]] || exit 2
[[ "${MOCK_SUDO_DENY:-0}" != 1 ]] || exit 1
shift
exec "$@"
MOCK
chmod +x "$tmp/mock-bin/sudo"
export PATH="$tmp/mock-bin:$PATH"
export CI_BUILD_PROJECT_PATH="$tmp/full-wrapper-store"
mkdir -p "$CI_BUILD_PROJECT_PATH"
export CI_SSH_HOST=example.test
export CI_SSH_USER=builder
export CI_SSH_ID_RSA='mock inherited private key'
export CI_SSH_ID_RSA_SECRET='mock inherited passphrase'
export CI_PIPELINE_ID=203
export CI_JOB_ID=204

# Early validation must reject every unset, placeholder or malformed mandatory
# setting without a real SSH connection, release directory or package build.
publisher="$root/build/distribution/publish-ssh.sh"
bash "$publisher" --check-ci-environment
preflight_reject() {
  expected="$1"; shift
  if "$@" >"$tmp/preflight-rejected.log" 2>&1; then
    echo "Preflight accepted invalid CI configuration" >&2
    exit 1
  fi
  grep -Fq "$expected" "$tmp/preflight-rejected.log" || {
    echo "Unexpected preflight diagnostic; expected: $expected" >&2
    cat "$tmp/preflight-rejected.log" >&2
    exit 1
  }
}
for bad in '' null masked_null; do
  preflight_reject "required CI variable not configured: CI_BUILD_PROJECT_PATH" env CI_BUILD_PROJECT_PATH="$bad" bash "$publisher" --check-ci-environment
  preflight_reject "required CI variable not configured: CI_SSH_ID_RSA" env CI_SSH_ID_RSA="$bad" bash "$publisher" --check-ci-environment
done
preflight_reject "required CI variable not configured: CI_SSH_HOST" env -u CI_SSH_HOST bash "$publisher" --check-ci-environment
preflight_reject "required CI variable not configured: CI_SSH_USER" env CI_SSH_USER=null bash "$publisher" --check-ci-environment
preflight_reject "required CI variable not configured: CI_PIPELINE_ID" env CI_PIPELINE_ID=masked_null bash "$publisher" --check-ci-environment
preflight_reject "required CI variable not configured: CI_JOB_ID" env -u CI_JOB_ID bash "$publisher" --check-ci-environment
for bad in / relative; do
  preflight_reject "invalid storage root" env CI_BUILD_PROJECT_PATH="$bad" bash "$publisher" --check-ci-environment
done
preflight_reject "invalid storage root" env CI_BUILD_PROJECT_PATH="$(printf '/tmp/storage\ninvalid')" bash "$publisher" --check-ci-environment
preflight_reject "invalid inherited SSH target" env CI_SSH_HOST='invalid host' bash "$publisher" --check-ci-environment
preflight_reject "invalid inherited SSH target" env CI_SSH_USER='invalid user' bash "$publisher" --check-ci-environment
preflight_reject "invalid job identifiers" env CI_PIPELINE_ID=abc bash "$publisher" --check-ci-environment
preflight_reject "invalid job identifiers" env CI_JOB_ID=4x bash "$publisher" --check-ci-environment
# The group SSH passphrase remains optional (unencrypted private keys).
env -u CI_SSH_ID_RSA_SECRET bash "$publisher" --check-ci-environment

# Manual storage bootstrap: reuse real SSH wrapper; sudo is simulated locally.
manual_root="$tmp/manual-storage"
mkdir -p "$manual_root"
manual_dir="$manual_root/$product"
env CI_BUILD_PROJECT_PATH="$manual_root" bash "$publisher" --init-storage "$product"
[[ -d "$manual_dir" && -w "$manual_dir" && "$(stat -c %a "$manual_dir")" == 750 ]]
[[ "$(stat -c %U "$manual_dir")" == "$(id -un)" ]]
[[ ! -d "$manual_dir/releases" ]] # no release tree or artifacts created
printf 'keep' > "$manual_dir/existing"
env CI_BUILD_PROJECT_PATH="$manual_root" bash "$publisher" --init-storage "$product"
[[ "$(cat "$manual_dir/existing")" == keep ]] # idempotent, no recursive changes
other_product=another-product
env CI_BUILD_PROJECT_PATH="$manual_root" bash "$publisher" --init-storage "$other_product"
[[ -d "$manual_root/$other_product" && "$(stat -c %a "$manual_root/$other_product")" == 750 ]]
[[ -f "$manual_dir/existing" && ! -d "$manual_root/products" ]] # isolated siblings, no duplicate products/
preflight_reject "build storage root missing or symlinked" env CI_BUILD_PROJECT_PATH="$tmp/missing-root" bash "$publisher" --init-storage "$product"
ln -s "$manual_dir" "$manual_root/symlink"
preflight_reject "project storage directory is a symlink" env CI_BUILD_PROJECT_PATH="$manual_root" bash "$publisher" --init-storage symlink
ln -s "$manual_root" "$tmp/linked-build-root"
preflight_reject "build storage root missing or symlinked" env CI_BUILD_PROJECT_PATH="$tmp/linked-build-root" bash "$publisher" --init-storage "$product"
preflight_reject "storage initialization requires permitted passwordless sudo" env CI_BUILD_PROJECT_PATH="$manual_root" MOCK_SUDO_DENY=1 bash "$publisher" --init-storage other-product

# Publication must reject a missing group root rather than create it.
preflight_reject "build storage root missing or symlinked" env CI_BUILD_PROJECT_PATH="$tmp/absent-shared-root" bash "$publisher" --stage-platform altlinux-x64 "$release" "$product" "$version" "$commit"

preflight_reject "project storage directory missing or not writable; run prepare-release-storage" bash "$publisher" --stage-platform altlinux-x64 "$release" "$product" "$version" "$commit"
[[ ! -e "$CI_BUILD_PROJECT_PATH/$product" ]]
bash "$publisher" --init-storage "$product"
env CI_JOB_ID=205 bash "$publisher" --stage-platform altlinux-x64 "$release" "$product" "$version" "$commit" &
alt_pid=$!
env CI_JOB_ID=206 bash "$publisher" --stage-platform windows-x64 "$winrelease" "$product" "$version" "$commit" &
win_pid=$!
wait "$alt_pid"
wait "$win_pid"
[[ ! -e "$CI_BUILD_PROJECT_PATH/$product/releases/$version" ]]
bash "$publisher" --finalize-release "$product" "$version" "$commit"
diff -qr "$multi" "$CI_BUILD_PROJECT_PATH/$product/releases/$version"
# Simulate a failed downstream promotion: retry the same publish job.
bash "$publisher" --finalize-release "$product" "$version" "$commit"
bash "$publisher" --cleanup-release "$product" "$version" "$commit"
[[ ! -e "$CI_BUILD_PROJECT_PATH/$product/releases/.$version.pending-$CI_PIPELINE_ID-$commit" ]]
diff -qr "$multi" "$CI_BUILD_PROJECT_PATH/$product/releases/$version"
[[ ! -e "$CI_BUILD_PROJECT_PATH/products" ]] # the group root itself is the products directory
echo 'distribution release assembly, verification, SSH transfer, idempotence, tamper rejection: PASS'
