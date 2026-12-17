#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

VERSION=""
OUTPUT_DIR="${REPO_ROOT}/artifacts/packages"
DOTRACK_FEED=""
SKIP_TESTS="false"

usage() {
  cat <<'EOF'
Usage: bash scripts/pack-plugins.sh [options]

Options:
  --version <semver>        Override NuGet package version (default: Directory.Build.props VersionPrefix)
  --output <dir>            Output directory for packed .nupkg files (default: ./artifacts/packages)
  --dotrack-feed <dir>      Optional local DotRack NuGet feed (default: ./artifacts/dotrack-feed if present)
  --skip-tests              Skip running plugin unit tests before packing
  -h, --help                Show this help message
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
    --dotrack-feed)
      DOTRACK_FEED="${2:?--dotrack-feed requires a value}"
      shift 2
      ;;
    --skip-tests)
      SKIP_TESTS="true"
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: unknown option '$1'." >&2
      usage >&2
      exit 2
      ;;
  esac
done

to_native_path() {
  local input="$1"
  if command -v cygpath >/dev/null 2>&1; then
    cygpath -w "${input}"
  else
    printf '%s' "${input}"
  fi
}

compute_sha256() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "${file}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "${file}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  else
    echo "Warning: neither sha256sum nor shasum found; skipping hash for ${file}" >&2
  fi
}

if [[ -z "${DOTRACK_FEED}" && -d "${REPO_ROOT}/artifacts/dotrack-feed" ]]; then
  DOTRACK_FEED="${REPO_ROOT}/artifacts/dotrack-feed"
fi

EXTRA_PROPS=()
if [[ -n "${DOTRACK_FEED}" ]]; then
  FEED_NATIVE="$(to_native_path "$(cd "${DOTRACK_FEED}" && pwd)")"
  EXTRA_PROPS+=("-p:RestoreAdditionalProjectSources=${FEED_NATIVE}")
fi
if [[ -n "${VERSION}" ]]; then
  EXTRA_PROPS+=("-p:Version=${VERSION}" "-p:PackageVersion=${VERSION}")
fi

mkdir -p "${OUTPUT_DIR}"
ABS_OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"
rm -f "${ABS_OUTPUT_DIR}"/*.nupkg "${ABS_OUTPUT_DIR}"/*.snupkg
OUTPUT_NATIVE="$(to_native_path "${ABS_OUTPUT_DIR}")"

SLN_NATIVE="$(to_native_path "${REPO_ROOT}/DotRack.Mirror.sln")"
UNIT_TEST_PROJ="$(to_native_path "${REPO_ROOT}/tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj")"

echo "==> Building DotRack.Mirror.sln (Release, net8.0 + net10.0)..."
dotnet build "${SLN_NATIVE}" -c Release ${EXTRA_PROPS[@]+"${EXTRA_PROPS[@]}"}

if [[ "${SKIP_TESTS}" != "true" ]]; then
  echo "==> Running dual-target plugin unit & protocol contract tests..."
  dotnet test "${UNIT_TEST_PROJ}" -c Release --no-build
fi

shopt -s nullglob
PLUGIN_PROJECTS=("${REPO_ROOT}"/plugins/*/*.csproj)
shopt -u nullglob

if [[ "${#PLUGIN_PROJECTS[@]}" -eq 0 ]]; then
  echo "Error: no plugin .csproj files found under plugins/." >&2
  exit 1
fi

for proj in "${PLUGIN_PROJECTS[@]}"; do
  echo "==> Packing plugin $(basename "${proj}")..."
  dotnet pack "$(to_native_path "${proj}")" -c Release -o "${OUTPUT_NATIVE}" ${EXTRA_PROPS[@]+"${EXTRA_PROPS[@]}"}
done

shopt -s nullglob
PACKED_FILES=("${ABS_OUTPUT_DIR}"/*.nupkg)
shopt -u nullglob

if [[ "${#PACKED_FILES[@]}" -lt "${#PLUGIN_PROJECTS[@]}" ]]; then
  echo "Error: expected at least ${#PLUGIN_PROJECTS[@]} .nupkg package(s), found ${#PACKED_FILES[@]}." >&2
  exit 1
fi

echo "==> Packed ${#PACKED_FILES[@]} DotRack plugin package(s) (SHA-256):"
(
  cd "${ABS_OUTPUT_DIR}"
  for pkg in *.nupkg; do
    compute_sha256 "${pkg}"
  done
)
