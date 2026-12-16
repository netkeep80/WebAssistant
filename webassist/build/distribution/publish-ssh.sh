#!/usr/bin/env bash
set -euo pipefail

fail() { printf 'publish-ssh: %s\n' "$*" >&2; exit 1; }

# One validation path for early GitLab preflight and the actual publisher.
# Reuse inherited SSH credentials and the group-scoped build storage root.
check_ci_environment() {
  local var value
  for var in CI_BUILD_PROJECT_PATH CI_SSH_HOST CI_SSH_USER CI_SSH_ID_RSA CI_PIPELINE_ID CI_JOB_ID; do
    value="${!var:-}"
    [[ -n "$value" && "$value" != null && "$value" != masked_null ]] || fail "required CI variable not configured: $var"
  done
  [[ "$CI_BUILD_PROJECT_PATH" == /* && "$CI_BUILD_PROJECT_PATH" != / && "$CI_BUILD_PROJECT_PATH" != *$'\n'* ]] || fail 'invalid storage root'
  [[ "$CI_SSH_HOST" =~ ^[A-Za-z0-9._-]+$ && "$CI_SSH_USER" =~ ^[A-Za-z_][A-Za-z0-9_-]*$ ]] || fail 'invalid inherited SSH target'
  [[ "$CI_PIPELINE_ID" =~ ^[0-9]+$ && "$CI_JOB_ID" =~ ^[0-9]+$ ]] || fail 'invalid job identifiers'
}

if [[ $# == 1 && "${1:-}" == --check-ci-environment ]]; then
  check_ci_environment
  exit 0
fi

mode="${1:-}"
case "$mode" in
  --init-storage)
    [[ $# == 2 ]] || fail 'init-storage requires product'
    product="$2" ;;
  --stage-platform)
    [[ $# == 6 ]] || fail 'stage-platform requires platform, release, product, version and source'
    platform="$2"; release="$3"; product="$4"; version="$5"; commit="$6"
    ;;
  --finalize-release|--cleanup-release)
    [[ $# == 4 ]] || fail 'release operation requires product, version and source'
    product="$2"; version="$3"; commit="$4"
    ;;
  *) fail 'usage: publish-ssh.sh --init-storage|--stage-platform|--finalize-release|--cleanup-release ...' ;;
esac
[[ "$product" =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || fail 'invalid product'
check_ci_environment
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [[ "$mode" != --init-storage ]]; then
  [[ "$version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ && "$commit" =~ ^[0-9a-f]{40}$ ]] || fail 'invalid release identity'
fi
if [[ "$mode" == --stage-platform ]]; then
  [[ "$platform" == altlinux-x64 || "$platform" == windows-x64 ]] || fail 'invalid platform'
  bash "$script_dir/release.sh" verify-platform "$platform" "$release" "$product" "$version" "$commit"
fi

for executable in ssh ssh-agent ssh-add mktemp; do
  command -v "$executable" >/dev/null 2>&1 || fail "missing SSH tool: $executable"
done

# Authentication comes from inherited group variables. SSH host verification
# uses the standard OpenSSH known_hosts store; unknown host keys are accepted
# on first contact, while changed keys are rejected on later connections.
umask 077
ssh_dir="$(mktemp -d)"
stage=""
published=0
agent_started=0
cleanup() {
  if [[ -n "$stage" && "$published" != 1 ]]; then
    ssh "${ssh_options[@]}" "$target" "bash -s -- discard-platform $root_b64 $product $version $CI_PIPELINE_ID $commit $platform $stage" < "$remote" || true
  fi
  if [[ "$agent_started" == 1 ]]; then ssh-agent -k >/dev/null 2>&1 || true; fi
  rm -rf -- "$ssh_dir"
}
trap cleanup EXIT

private_key="$ssh_dir/id_rsa"
printf '%s\n' "$CI_SSH_ID_RSA" > "$private_key"

chmod 600 "$private_key"

# ssh-add in CI cannot reliably read a passphrase from stdin. Use an
# SSH_ASKPASS helper with no TTY; no private key/passphrase is logged.
cat > "$ssh_dir/askpass" <<'ASKPASS'
#!/bin/sh
printf '%s' "$CI_SSH_ID_RSA_SECRET"
ASKPASS
chmod 700 "$ssh_dir/askpass"
eval "$(ssh-agent -s)" >/dev/null
agent_started=1
if [[ -n "${CI_SSH_ID_RSA_SECRET:-}" && "${CI_SSH_ID_RSA_SECRET}" != null && "${CI_SSH_ID_RSA_SECRET}" != masked_null ]]; then
  DISPLAY="${DISPLAY:-:0}" SSH_ASKPASS="$ssh_dir/askpass" SSH_ASKPASS_REQUIRE=force ssh-add "$private_key" </dev/null >/dev/null || fail 'could not unlock inherited SSH private key'
else
  ssh-add "$private_key" </dev/null >/dev/null || fail 'could not load inherited SSH private key'
fi

target="${CI_SSH_USER}@${CI_SSH_HOST}"
ssh_options=( -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o IdentitiesOnly=yes -i "$private_key" -T )
remote="$script_dir/remote-publish.sh"
root_b64="$(printf '%s' "$CI_BUILD_PROJECT_PATH" | base64 -w0)"

case "$mode" in
  --init-storage)
    ssh "${ssh_options[@]}" "$target" "bash -s -- init-storage $root_b64 $product" < "$remote" || fail 'remote storage initialization failed'
    ;;
  --stage-platform)
    stage="$(ssh "${ssh_options[@]}" "$target" "bash -s -- prepare-platform $root_b64 $product $version $CI_PIPELINE_ID $commit $CI_JOB_ID $platform" < "$remote")" || fail 'remote platform preparation failed'
    [[ "$stage" =~ ^\.[0-9]+\.[0-9]+\.[0-9]+\.tmp-[0-9]+-[0-9]+\.[A-Za-z0-9]+$ && "$stage" == ".$version.tmp-$CI_PIPELINE_ID-$CI_JOB_ID."* ]] || { stage=""; fail 'remote returned invalid stage name'; }
    stage_full="${CI_BUILD_PROJECT_PATH}/$product/releases/.$version.pending-$CI_PIPELINE_ID-$commit/$stage"
    stage_b64="$(printf '%s' "$stage_full" | base64 -w0)"
    tar -C "$release" -cf - . | ssh "${ssh_options[@]}" "$target" \
      "bash -c 'set -e; dest=\$(printf %s $stage_b64 | base64 -d); tar -xf - -C \"\$dest\"'"
    relative="$(jq -er --arg k "$platform" '.artifacts[$k].file' "$release/manifest.json")"
    name="${relative#"$platform/"}"
    files=("manifest.json" "$relative" "$relative.sha256" "$relative.provenance.json")
    hashes=()
    for file in "${files[@]}"; do hashes+=("$(sha256sum "$release/$file" | cut -d' ' -f1)"); done
    ssh "${ssh_options[@]}" "$target" \
      "bash -s -- commit-platform $root_b64 $product $version $CI_PIPELINE_ID $commit $platform $stage $name ${hashes[*]}" < "$remote"
    published=1
    ;;
  --finalize-release)
    metadata="$(ssh "${ssh_options[@]}" "$target" "bash -s -- collect-release $root_b64 $product $version $CI_PIPELINE_ID $commit" < "$remote")"
    mapfile -t manifests <<< "$metadata"
    [[ ${#manifests[@]} == 2 ]] || fail 'expected two platform manifests'
    printf '%s' "${manifests[0]}" | base64 -d > "$ssh_dir/alt.json"
    printf '%s' "${manifests[1]}" | base64 -d > "$ssh_dir/win.json"
    bash "$script_dir/release.sh" merge-manifests "$ssh_dir/alt.json" "$ssh_dir/win.json" "$product" "$version" "$commit" > "$ssh_dir/manifest.json"
    combined="$(base64 -w0 "$ssh_dir/manifest.json")"
    alt_hash="$(sha256sum "$ssh_dir/alt.json" | cut -d' ' -f1)"
    win_hash="$(sha256sum "$ssh_dir/win.json" | cut -d' ' -f1)"
    ssh "${ssh_options[@]}" "$target" \
      "bash -s -- finalize-release $root_b64 $product $version $CI_PIPELINE_ID $commit $combined $alt_hash $win_hash" < "$remote"
    ;;
  --cleanup-release)
    ssh "${ssh_options[@]}" "$target" "bash -s -- cleanup-release $root_b64 $product $version $CI_PIPELINE_ID $commit" < "$remote"
    ;;
esac
