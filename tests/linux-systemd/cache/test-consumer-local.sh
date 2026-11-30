#!/usr/bin/env bash
set -Eeuo pipefail
artifact="$(realpath "$1")"
evidence="$(realpath -m "$2")"
mkdir -p "$evidence"
work="$(mktemp -d)"
registry=""
cleanup() {
    set +e
    [[ -z "$registry" ]] || docker rm -f "$registry"
    rm -rf "$work"
}
trap cleanup EXIT
prefix=127.0.0.1:5000/webassistant-alt-cache-
source_sha="$(git rev-parse HEAD)"
# Registry только loopback одноразового runner, без внешней публикации.
registry="$(docker run -d --publish 127.0.0.1:5000:5000 registry:2)"
for attempt in {1..30}; do
    if curl --fail --silent http://127.0.0.1:5000/v2/ >/dev/null; then break; fi
    sleep 1
done
curl --fail --silent http://127.0.0.1:5000/v2/ >/dev/null
push_digest() {
    local ref="$1" log="$2"
    docker push "$ref" | tee "$log" >&2
    local digest
    digest="$(sed -nE 's/^.*digest: (sha256:[0-9a-f]{64}) size: [0-9]+.*$/\1/p' "$log")"
    [[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]
    printf '%s\n' "$digest"
}
declare -A digests
for platform in p10 p11; do
    bash tests/linux-systemd/cache/run-cache-lifecycle.sh "$platform" "$artifact" \
        "$evidence/producer-$platform" "$work/$platform"
    docker load -i "$work/$platform/cache.tar"
    image="$(jq -er .image_id "$work/$platform/receipt.json")"
    [[ "$(docker image inspect -f '{{.Id}}' "$image")" == "$image" ]]
    ref="$prefix$platform:generation"
    docker tag "$image" "$ref"
    digests[$platform]="$(push_digest "$ref" "$evidence/$platform-push.log")"
    # Удаляем tag и сам cache image, не утверждаем, что общие base layers удалены.
    docker image rm "$ref"
    docker image rm "webassistant-alt-cache-local:$platform-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-1}"
    if docker image inspect "$image" >/dev/null 2>&1; then docker image rm "$image"; fi
    if docker image inspect "$image" >/dev/null 2>&1; then exit 1; fi
done
mkdir "$work/pair"
python3 tests/linux-systemd/cache/cache-publication.py pair "$source_sha" "$work/p10" "$work/p11" \
    "${digests[p10]}" "${digests[p11]}" "$work/pair/pair.json"
cp "$work/pair/pair.json" "$evidence/approved-pair.json"
printf 'FROM scratch\nCOPY pair.json /pair.json\n' > "$work/pair/Dockerfile"
pair_ref="$prefix""pair"
docker build --network none -t "$pair_ref:ready" "$work/pair"
approved="$(push_digest "$pair_ref:ready" "$evidence/pair-push.log")"
# Единственное разрешение ready; доверенный pin fixture получен из результата push.
docker pull "$pair_ref:ready"
resolved="$(docker image inspect -f '{{range .RepoDigests}}{{println .}}{{end}}' "$pair_ref:ready" |
    grep -Fx "$pair_ref@$approved")"
[[ "$resolved" == "$pair_ref@$approved" ]]
printf '%s\n' "$resolved" > "$evidence/pinned-pair.txt"
# C02: сдвигаем ready на другое (намеренно непригодное) поколение.
printf '{}\n' > "$work/pair/pair.json"
docker build --network none -t "$pair_ref:ready" "$work/pair"
changed="$(push_digest "$pair_ref:ready" "$evidence/changed-pair-push.log")"
[[ "$approved" != "$changed" ]]
echo "ALT_CACHE_C02_READY_CHANGED=PASS old=$approved new=$changed"
python3 tests/linux-systemd/cache/consume-cache.py both "$artifact" "$evidence/consumer" \
    --mode auto --pin "$approved" --local-fixture
cmp "$evidence/approved-pair.json" "$evidence/consumer/pair.json"
for platform in p10 p11; do
    cmp "$evidence/producer-$platform/replay-inventory.txt" "$evidence/consumer/$platform/replay-inventory.txt"
done
echo "ALT_CACHE_C15_C16_CONSUMER_EQUIVALENCE=PASS"
