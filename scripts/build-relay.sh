#!/usr/bin/env bash
set -euo pipefail

VERSION="0.1.0"
OUTPUT_DIR="./artifacts/relay-dist"
COMMIT=""
BUILD_DATE=""

usage() {
  cat <<'EOF'
Usage: scripts/build-relay.sh [options]

Options:
  --version <ver>       Release version without leading 'v' (default: 0.1.0)
  --output <dir>        Output directory for binaries and checksums.txt (default: ./artifacts/relay-dist)
  --commit <sha>        Git commit SHA to embed in binary (default: auto-detected)
  --build-date <iso>    UTC build timestamp to embed (default: current UTC time)
  -h, --help            Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)
      VERSION="${2:?--version requires a value}"
      shift 2
      ;;
    --output)
      OUTPUT_DIR="${2:?--output requires a value}"
      shift 2
      ;;
    --commit)
      COMMIT="${2:?--commit requires a value}"
      shift 2
      ;;
    --build-date)
      BUILD_DATE="${2:?--build-date requires a value}"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

VERSION="${VERSION#v}"
if [[ -z "${VERSION}" ]]; then
  echo "Version must not be empty" >&2
  exit 2
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
RELAY_DIR="${REPO_ROOT}/relays/dotrack-plugin-mirror-relay"

if [[ -z "${COMMIT}" ]]; then
  if command -v git >/dev/null 2>&1 && git -C "${REPO_ROOT}" rev-parse --short HEAD >/dev/null 2>&1; then
    COMMIT="$(git -C "${REPO_ROOT}" rev-parse --short HEAD)"
  else
    COMMIT="none"
  fi
fi

if [[ -z "${BUILD_DATE}" ]]; then
  BUILD_DATE="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
fi

mkdir -p "${OUTPUT_DIR}"
ABS_OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"

TARGETS=(
  "linux/amd64"
  "linux/arm64"
  "windows/amd64"
  "darwin/arm64"
  "darwin/amd64"
)

hash_file() {
  local filename="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "${filename}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "${filename}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  else
    echo "Neither sha256sum nor shasum is available" >&2
    exit 1
  fi
}

verify_checksums() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum -c checksums.txt
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 -c checksums.txt
  else
    echo "Neither sha256sum nor shasum is available for verification" >&2
    exit 1
  fi
}

LDFLAGS="-s -w -X main.Version=${VERSION} -X main.Commit=${COMMIT} -X main.BuildDate=${BUILD_DATE}"

echo "Building dotrack-plugin-mirror-relay ${VERSION} (commit=${COMMIT}, date=${BUILD_DATE}) into ${ABS_OUTPUT_DIR}"

ASSETS=()
for target in "${TARGETS[@]}"; do
  os="${target%/*}"
  arch="${target#*/}"
  asset="dotrack-plugin-mirror-relay-${VERSION}-${os}-${arch}"
  if [[ "${os}" == "windows" ]]; then
    asset="${asset}.exe"
  fi
  out_path="${ABS_OUTPUT_DIR}/${asset}"
  echo "  -> ${asset}"
  (
    cd "${RELAY_DIR}"
    CGO_ENABLED=0 GOOS="${os}" GOARCH="${arch}" \
      go build -trimpath -ldflags="${LDFLAGS}" -o "${out_path}" ./cmd/dotrack-plugin-mirror-relay
  )
  ASSETS+=("${asset}")
done

CHECKSUMS_PATH="${ABS_OUTPUT_DIR}/checksums.txt"
: > "${CHECKSUMS_PATH}"
(
  cd "${ABS_OUTPUT_DIR}"
  for asset in "${ASSETS[@]}"; do
    hash_file "${asset}" >> "${CHECKSUMS_PATH}"
  done
  echo "Verifying checksums.txt..."
  verify_checksums
)

echo "Build complete: ${#ASSETS[@]} binaries + checksums.txt in ${ABS_OUTPUT_DIR}"
