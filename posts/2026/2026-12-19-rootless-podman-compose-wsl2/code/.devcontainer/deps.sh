#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
compose=(docker-compose -f compose.yml)

case "${1:-}" in
  connected|hermetic) "${compose[@]}" --profile "$1" up -d ;;
  mongo|lgtm) "${compose[@]}" up -d "$1" ;;
  *) printf 'Usage: bash %s {connected|hermetic|mongo|lgtm}\n' "$0" >&2; exit 2 ;;
esac

if [[ $1 == lgtm ]]; then
  exit 0
fi

mongo_eval() { "${compose[@]}" exec -T mongo mongosh --quiet --eval "$1"; }
for ((i = 0; i < 30; i++)); do
  if mongo_eval 'quit(db.adminCommand({ping:1}).ok ? 0 : 1)' >/dev/null 2>&1; then
    mongo_eval '
      try { rs.status(); }
      catch (e) {
        if (e.code !== 94) throw e;
        const result = rs.initiate({_id:"devrs", members:[{_id:0, host:"localhost:27017"}]});
        if (result.ok !== 1 && result.code !== 23) throw Error(EJSON.stringify(result));
      }'
    for ((j = 0; j < 30; j++)); do
      if mongo_eval 'quit(db.hello().isWritablePrimary ? 0 : 1)'; then
        printf 'MongoDB is writable on SDK loopback.\n'
        exit 0
      fi
      sleep 2
    done
    printf 'MongoDB did not elect a writable primary.\n' >&2
    exit 1
  fi
  sleep 2
done
printf 'MongoDB did not answer ping. Inspect docker-compose logs mongo.\n' >&2
exit 1
