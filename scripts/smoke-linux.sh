#!/usr/bin/env bash
set -euo pipefail

binary="$(realpath "${1:?Pass the published Native AOT executable path}")"
work="$(mktemp -d)"
key='offline-smoke-test-service-key-0123456789'
pid=''
cleanup() {
  if [[ -n "$pid" ]]; then
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT
Publisher__ApiKey="$key" \
Publisher__CallbackUri='https://publisher.example.com/oauth/tiktok/callback' \
  "$binary" --urls http://127.0.0.1:18087 >"$work/server.log" 2>&1 &
pid=$!
if ! curl --silent --show-error --fail --retry 20 --retry-connrefused \
  --retry-delay 1 --retry-max-time 30 --max-time 3 \
  http://127.0.0.1:18087/health >"$work/health.json"; then
  cat "$work/server.log" >&2
  exit 1
fi
grep -q '"status":"ok"' "$work/health.json"
status="$(curl --silent --show-error -o "$work/unauthorized.json" -w '%{http_code}' \
  -H 'Content-Type: application/json' --data '{}' http://127.0.0.1:18087/api/tiktok/authorizations)"
[[ "$status" == 401 ]]
curl --silent --show-error --fail -H "Authorization: Bearer $key" \
  http://127.0.0.1:18087/openapi/v1.json >"$work/openapi.json"
grep -q '"openapi":' "$work/openapi.json"
status="$(curl --silent --show-error -o "$work/authorization.json" -w '%{http_code}' \
  -H "Authorization: Bearer $key" -H 'Content-Type: application/json' \
  --data '{"client_key":"offline","client_secret":"offline-not-real","redirect_uri":"https://publisher.example.com/oauth/tiktok/callback"}' \
  http://127.0.0.1:18087/api/tiktok/authorizations)"
[[ "$status" == 200 ]]
grep -q 'video.publish' "$work/authorization.json"
if grep -q 'offline-not-real' "$work/authorization.json"; then exit 1; fi
status="$(curl --silent --show-error -o "$work/invalid.json" -w '%{http_code}' \
  -H "Authorization: Bearer $key" -H 'Content-Type: application/json' \
  --data '{"request_id":"413b871c-05a6-44da-b7ee-3bb28cfe4c8f","access_token":"offline","video_size":10,"video_duration_seconds":1,"user_confirmed":false,"post_info":{"title":"test","privacy_level":"SELF_ONLY","disable_comment":true,"disable_duet":true,"disable_stitch":true}}' \
  http://127.0.0.1:18087/api/tiktok/videos/init)"
[[ "$status" == 400 ]]
grep -q 'confirmation_required' "$work/invalid.json"
status="$(curl --silent --show-error -o "$work/callback.json" -w '%{http_code}' \
  'http://127.0.0.1:18087/oauth/tiktok/callback?state=invalid&code=offline')"
[[ "$status" == 400 ]]
printf '%s\n' 'PASS: Linux Native AOT startup, OpenAPI, authentication, OAuth serialization, and invalid publish checks. No TikTok calls.'