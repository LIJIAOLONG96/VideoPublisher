#!/usr/bin/env bash
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
if [[ "$(uname -s)" != Linux || "$(uname -m)" != x86_64 ]]; then
  printf '%s\n' 'Build this package on x64 Linux (GitHub Actions is supported).' >&2
  exit 1
fi
for tool in dotnet clang zip unzip curl sha256sum; do
  command -v "$tool" >/dev/null
done

dotnet run --project tests/VideoPublisher.Checks/VideoPublisher.Checks.csproj -c Release
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
dotnet publish src/VideoPublisher/VideoPublisher.csproj -c Release -r linux-x64 \
  --self-contained true -p:PublishAot=true -p:IlcOptimizationPreference=Size \
  -p:StripSymbols=true -p:DebugType=None -p:DebugSymbols=false \
  -p:ILLinkTreatWarningsAsErrors=true -o "$work/publish"

if [[ -f "$work/publish/VideoPublisher.dll" ]]; then
  printf '%s\n' 'Refusing to package a managed build as Native AOT.' >&2
  exit 1
fi
bash scripts/smoke-linux.sh "$work/publish/VideoPublisher"

stage="$work/package"
mkdir -p "$stage/deploy" artifacts
install -m 755 "$work/publish/VideoPublisher" "$stage/VideoPublisher"
install -m 644 "$work/publish/openapi.json" "$stage/openapi.json"
install -m 644 README.md "$stage/README.md"
install -m 644 VideoPublisher.http "$stage/VideoPublisher.http"
install -m 644 deploy/video-publisher.service "$stage/deploy/video-publisher.service"
install -m 644 deploy/video-publisher.env.example "$stage/deploy/video-publisher.env.example"
install -m 644 deploy/nginx.conf.example "$stage/deploy/nginx.conf.example"
archive="$root/artifacts/VideoPublisher-linux-x64.zip"
if [[ -e "$archive" ]]; then rm -- "$archive"; fi
(cd "$stage" && zip -q -9 -r "$archive" .)
(cd artifacts && sha256sum VideoPublisher-linux-x64.zip > VideoPublisher-linux-x64.zip.sha256)
unzip -t "$archive"
printf 'Native executable: %s bytes\n' "$(stat -c %s "$stage/VideoPublisher")"
printf 'ZIP: %s bytes\n' "$(stat -c %s "$archive")"