#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

VERSION=""
OUTPUT_DIR="${REPO_ROOT}/artifacts/packages"
DOTRACK_FEED=""
SKIP_TESTS="false"
PLUGIN_FILTERS=()

usage() {
  cat <<'EOF'
Usage: bash scripts/pack-plugins.sh [options]

Options:
  --plugin <name>           Filter plugins to pack by project name or PackageId (repeatable)
  --version <semver>        Override NuGet package version (default: each plugin .csproj <VersionPrefix>)
  --output <dir>            Output directory for packed .nupkg files (default: ./artifacts/packages)
  --dotrack-feed <dir>      Optional local Dotrack NuGet feed (default: ./artifacts/dotrack-feed if present)
  --skip-tests              Skip running plugin unit tests before packing
  -h, --help                Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --plugin)
      PLUGIN_FILTERS+=("${2:?--plugin requires a value}")
      shift 2
      ;;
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

extract_package_id() {
  local csproj="$1"
  local pkg_id
  pkg_id="$(sed -n 's/.*<PackageId>\([^<]*\)<\/PackageId>.*/\1/p' "${csproj}" | head -n 1 | tr -d '\r' | xargs)"
  if [[ -n "${pkg_id}" ]]; then
    printf '%s' "${pkg_id}"
  else
    basename "${csproj}" .csproj
  fi
}

to_lower() {
  printf '%s' "$1" | tr '[:upper:]' '[:lower:]'
}

matches_plugin_filter() {
  local proj_name="$1"
  local pkg_id="$2"
  if [[ "${#PLUGIN_FILTERS[@]}" -eq 0 ]]; then
    return 0
  fi

  local proj_lower
  local pkg_lower
  proj_lower="$(to_lower "${proj_name}")"
  pkg_lower="$(to_lower "${pkg_id}")"
  local filter
  for filter in "${PLUGIN_FILTERS[@]}"; do
    local filter_lower
    filter_lower="$(to_lower "${filter}")"
    if [[ "${filter_lower}" == "${proj_lower}" || "${filter_lower}" == "${pkg_lower}" ]]; then
      return 0
    fi
  done
  return 1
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

shopt -s nullglob
ALL_PLUGIN_PROJECTS=("${REPO_ROOT}"/plugins/*/*.csproj)
ALL_UNIT_TEST_PROJECTS=()
for test_proj in "${REPO_ROOT}"/tests/*.Tests/*.csproj; do
  case "$(basename "${test_proj}")" in
    *.E2E.Tests.csproj) ;;
    *) ALL_UNIT_TEST_PROJECTS+=("${test_proj}") ;;
  esac
done
shopt -u nullglob

if [[ "${#ALL_PLUGIN_PROJECTS[@]}" -eq 0 ]]; then
  echo "Error: no plugin .csproj files found under plugins/." >&2
  exit 1
fi

SELECTED_PLUGIN_PROJECTS=()
SELECTED_PLUGIN_NAMES=()
for proj in "${ALL_PLUGIN_PROJECTS[@]}"; do
  proj_name="$(basename "${proj}" .csproj)"
  pkg_id="$(extract_package_id "${proj}")"
  if matches_plugin_filter "${proj_name}" "${pkg_id}"; then
    SELECTED_PLUGIN_PROJECTS+=("${proj}")
    SELECTED_PLUGIN_NAMES+=("${proj_name}")
  fi
done

if [[ "${#SELECTED_PLUGIN_PROJECTS[@]}" -eq 0 ]]; then
  echo "Error: no plugin projects matched --plugin filter(s): ${PLUGIN_FILTERS[*]}" >&2
  exit 1
fi

mkdir -p "${OUTPUT_DIR}"
ABS_OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"
rm -f "${ABS_OUTPUT_DIR}"/*.nupkg "${ABS_OUTPUT_DIR}"/*.snupkg
OUTPUT_NATIVE="$(to_native_path "${ABS_OUTPUT_DIR}")"

SLN_NATIVE="$(to_native_path "${REPO_ROOT}/Dotrack.Plugins.sln")"

echo "==> Building Dotrack.Plugins.sln (Release, net8.0 + net10.0)..."
dotnet build "${SLN_NATIVE}" -c Release ${EXTRA_PROPS[@]+"${EXTRA_PROPS[@]}"}

if [[ "${SKIP_TESTS}" != "true" ]]; then
  SELECTED_TEST_PROJECTS=()
  if [[ "${#PLUGIN_FILTERS[@]}" -eq 0 ]]; then
    SELECTED_TEST_PROJECTS=("${ALL_UNIT_TEST_PROJECTS[@]}")
  else
    for test_proj in "${ALL_UNIT_TEST_PROJECTS[@]}"; do
      test_name="$(to_lower "$(basename "${test_proj}" .csproj)")"
      for proj_name in "${SELECTED_PLUGIN_NAMES[@]}"; do
        if [[ "${test_name}" == "$(to_lower "${proj_name}").tests" ]]; then
          SELECTED_TEST_PROJECTS+=("${test_proj}")
          break
        fi
      done
    done
  fi

  for test_proj in "${SELECTED_TEST_PROJECTS[@]}"; do
    echo "==> Running dual-target pure unit tests $(basename "${test_proj}") (Category!=Integration)..."
    dotnet test "$(to_native_path "${test_proj}")" -c Release --no-build --filter "Category!=Integration"
  done
fi

for proj in "${SELECTED_PLUGIN_PROJECTS[@]}"; do
  pkg_id="$(extract_package_id "${proj}")"
  echo "==> Packing plugin $(basename "${proj}") (PackageId: ${pkg_id})..."
  dotnet pack "$(to_native_path "${proj}")" -c Release -o "${OUTPUT_NATIVE}" ${EXTRA_PROPS[@]+"${EXTRA_PROPS[@]}"}
done

shopt -s nullglob
PACKED_FILES=("${ABS_OUTPUT_DIR}"/*.nupkg)
shopt -u nullglob

if [[ "${#PACKED_FILES[@]}" -lt "${#SELECTED_PLUGIN_PROJECTS[@]}" ]]; then
  echo "Error: expected at least ${#SELECTED_PLUGIN_PROJECTS[@]} .nupkg package(s), found ${#PACKED_FILES[@]}." >&2
  exit 1
fi

echo "==> Packed ${#PACKED_FILES[@]} Dotrack plugin package(s) (SHA-256):"
(
  cd "${ABS_OUTPUT_DIR}"
  for pkg in *.nupkg; do
    compute_sha256 "${pkg}"
  done
)
