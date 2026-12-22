#!/usr/bin/env bash
# Build portable self-contained Dotrack + bundled plugin archives across target RIDs.
# Compatible with Bash 3.2+ (macOS default Bash, Linux, Windows Git Bash).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

PLUGINS=()
VARIANT="standard"
BUNDLE_NAME=""
VERSION=""
VERSION_EXPLICIT="false"
HOST_VERSION=""
HOST_VERSION_EXPLICIT="false"
DOTRACK_REPO=""
HOST_DIST=""
PACKAGES_DIR=""
DEFAULT_RELAY="https://relay.example.com"
OUTPUT_DIR="${REPO_ROOT}/artifacts/bundle-dist"
SKIP_TESTS="false"
HOST_TFM="net10.0"
KEEP_ALL_TFMS="false"
KEEP_PDB="false"
TRIM_DEPS="true"
RIDS=()

DEFAULT_RIDS=(
  "win-x64"
  "win-arm64"
  "linux-x64"
  "linux-arm64"
  "osx-arm64"
  "osx-x64"
)

usage() {
  cat <<'EOF'
Usage: bash scripts/build-bundle.sh [options]

Options:
  --plugin <name>           Plugin project name or PackageId to bundle (repeatable; default: dotrack-plugin-mirror)
  --variant <standard|lite> Bundle variant (default: standard). 'lite' co-trims Dotrack.Host with bundled plugin(s)
                            for smaller downloads (~10.1-10.4 MiB); cannot be combined with --host-dist.
  --bundle-name <name>      Archive/folder name prefix (default: <packageId>-bundle / dotrack-bundle for standard,
                            <packageId>-lite / dotrack-lite for lite)
  --version <semver>        Plugin & bundle version without leading 'v' (default: single plugin .csproj <VersionPrefix>; required for multiple plugins)
  --host-version <semver>   Dotrack host version without leading 'v' (default: Dotrack.Sdk version in Directory.Packages.props)
  --dotrack-repo <dir>      Path to local dotrack repository (default: ../dotrack; unused when --host-dist is set)
  --host-dist <dir>         Directory containing prebuilt dotrack-<host-version>-<rid>.{zip,tar.gz} host archives
                            (skips building Dotrack host from --dotrack-repo; verifies checksums.txt if present)
  --packages-dir <dir>      Directory containing pre-packed <packageId>.<version>.nupkg plugin package(s)
                            (skips running scripts/pack-plugins.sh)
  --rid <csv>               Target RID(s), repeatable or comma-separated
                            Supported: win-x64, win-arm64, linux-x64, linux-arm64, osx-arm64, osx-x64
                            Default: win-x64,win-arm64,linux-x64,linux-arm64,osx-arm64,osx-x64
  --default-relay <url>     Default mirror relay URL for defaults/config.json
                            (default: https://relay.example.com; pass "" to skip writing defaults/config.json)
  --output <dir>            Output directory for bundle archives and checksums.txt (default: ./artifacts/bundle-dist)
  --skip-tests              Skip running plugin unit tests before packing
  --keep-all-tfms           Keep all TFMs under bundled-plugins/<id>/dotrack/ (default: keep net10.0 only)
  --keep-pdb                Keep *.pdb symbol files inside bundled plugins (default: strip *.pdb)
  --no-trim-deps            Disable ILLink partial trimming of BouncyCastle.Cryptography.dll
  -h, --help                Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --plugin)
      [[ $# -ge 2 ]] || { echo "Error: --plugin requires a value." >&2; exit 2; }
      PLUGINS+=("$2")
      shift 2
      ;;
    --variant)
      [[ $# -ge 2 ]] || { echo "Error: --variant requires a value (standard or lite)." >&2; exit 2; }
      VARIANT="$2"
      shift 2
      ;;
    --bundle-name)
      [[ $# -ge 2 ]] || { echo "Error: --bundle-name requires a value." >&2; exit 2; }
      BUNDLE_NAME="$2"
      shift 2
      ;;
    --version)
      [[ $# -ge 2 ]] || { echo "Error: --version requires a value." >&2; exit 2; }
      VERSION="$2"
      VERSION_EXPLICIT="true"
      shift 2
      ;;
    --host-version)
      [[ $# -ge 2 ]] || { echo "Error: --host-version requires a value." >&2; exit 2; }
      HOST_VERSION="$2"
      HOST_VERSION_EXPLICIT="true"
      shift 2
      ;;
    --dotrack-repo)
      [[ $# -ge 2 ]] || { echo "Error: --dotrack-repo requires a value." >&2; exit 2; }
      DOTRACK_REPO="$2"
      shift 2
      ;;
    --host-dist)
      [[ $# -ge 2 ]] || { echo "Error: --host-dist requires a value." >&2; exit 2; }
      HOST_DIST="$2"
      shift 2
      ;;
    --packages-dir)
      [[ $# -ge 2 ]] || { echo "Error: --packages-dir requires a value." >&2; exit 2; }
      PACKAGES_DIR="$2"
      shift 2
      ;;
    --rid)
      [[ $# -ge 2 ]] || { echo "Error: --rid requires a value." >&2; exit 2; }
      RAW_RID="$2"
      IFS=',' read -r -a SPLIT_RIDS <<< "${RAW_RID}"
      for item in "${SPLIT_RIDS[@]+"${SPLIT_RIDS[@]}"}"; do
        trimmed="$(printf '%s' "${item}" | tr -d '[:space:]')"
        if [[ -n "${trimmed}" ]]; then
          RIDS+=("${trimmed}")
        fi
      done
      shift 2
      ;;
    --default-relay)
      [[ $# -ge 2 ]] || { echo "Error: --default-relay requires a value (pass \"\" to skip)." >&2; exit 2; }
      DEFAULT_RELAY="$2"
      shift 2
      ;;
    --output)
      [[ $# -ge 2 ]] || { echo "Error: --output requires a value." >&2; exit 2; }
      OUTPUT_DIR="$2"
      shift 2
      ;;
    --skip-tests)
      SKIP_TESTS="true"
      shift
      ;;
    --keep-all-tfms)
      KEEP_ALL_TFMS="true"
      shift
      ;;
    --keep-pdb)
      KEEP_PDB="true"
      shift
      ;;
    --no-trim-deps)
      TRIM_DEPS="false"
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

if [[ "${VERSION_EXPLICIT}" == "true" ]]; then
  VERSION="${VERSION#v}"
  if [[ -z "${VERSION}" ]]; then
    echo "Error: --version must not be empty." >&2
    exit 2
  fi
fi
if [[ "${HOST_VERSION_EXPLICIT}" == "true" ]]; then
  HOST_VERSION="${HOST_VERSION#v}"
  if [[ -z "${HOST_VERSION}" ]]; then
    echo "Error: --host-version must not be empty." >&2
    exit 2
  fi
fi

if [[ "${#PLUGINS[@]}" -eq 0 ]]; then
  PLUGINS=("dotrack-plugin-mirror")
fi

if [[ "${#RIDS[@]}" -eq 0 ]]; then
  RIDS=("${DEFAULT_RIDS[@]}")
fi

case "${VARIANT}" in
  standard|lite) ;;
  *)
    echo "Error: invalid --variant '${VARIANT}'. Expected 'standard' or 'lite'." >&2
    exit 2
    ;;
esac

if [[ "${VARIANT}" == "lite" && -n "${HOST_DIST}" ]]; then
  echo "Error: --variant lite cannot be combined with --host-dist; it must co-trim Dotrack.Host from --dotrack-repo." >&2
  exit 2
fi

HOST_PUBLISH_SCRIPT=""
HOST_CSPROJ=""
if [[ -n "${HOST_DIST}" ]]; then
  if [[ ! -d "${HOST_DIST}" ]]; then
    echo "Error: prebuilt host archive directory not found: ${HOST_DIST}" >&2
    exit 1
  fi
  HOST_DIST="$(cd "${HOST_DIST}" && pwd)"
else
  if [[ -z "${DOTRACK_REPO}" ]]; then
    DOTRACK_REPO="${REPO_ROOT}/../dotrack"
  fi
  if [[ ! -d "${DOTRACK_REPO}" ]]; then
    echo "Error: dotrack repository directory not found: ${DOTRACK_REPO}" >&2
    exit 1
  fi
  DOTRACK_REPO="$(cd "${DOTRACK_REPO}" && pwd)"
  if [[ "${VARIANT}" == "lite" ]]; then
    if [[ -f "${DOTRACK_REPO}/src/Dotrack.Host/Dotrack.Host.csproj" ]]; then
      HOST_CSPROJ="${DOTRACK_REPO}/src/Dotrack.Host/Dotrack.Host.csproj"
    elif [[ -f "${DOTRACK_REPO}/src/DotRack.Host/Dotrack.Host.csproj" ]]; then
      HOST_CSPROJ="${DOTRACK_REPO}/src/DotRack.Host/Dotrack.Host.csproj"
    else
      echo "Error: Dotrack.Host.csproj not found under ${DOTRACK_REPO}/src/Dotrack.Host or src/DotRack.Host." >&2
      exit 1
    fi
  else
    HOST_PUBLISH_SCRIPT="${DOTRACK_REPO}/scripts/publish-host-binaries.sh"
    if [[ ! -f "${HOST_PUBLISH_SCRIPT}" ]]; then
      echo "Error: host publish script not found: ${HOST_PUBLISH_SCRIPT}" >&2
      exit 1
    fi
  fi
fi

if [[ -n "${PACKAGES_DIR}" ]]; then
  if [[ ! -d "${PACKAGES_DIR}" ]]; then
    echo "Error: pre-packed plugin packages directory not found: ${PACKAGES_DIR}" >&2
    exit 1
  fi
  PACKAGES_DIR="$(cd "${PACKAGES_DIR}" && pwd)"
fi

is_supported_rid() {
  case "$1" in
    win-x64|win-arm64|linux-x64|linux-arm64|osx-arm64|osx-x64)
      return 0
      ;;
    *)
      return 1
      ;;
  esac
}

VALID_RIDS=()
for rid in "${RIDS[@]}"; do
  if ! is_supported_rid "${rid}"; then
    echo "Error: unsupported RID '${rid}'. Supported: win-x64 win-arm64 linux-x64 linux-arm64 osx-arm64 osx-x64" >&2
    exit 2
  fi
  already="false"
  for existing in "${VALID_RIDS[@]+"${VALID_RIDS[@]}"}"; do
    if [[ "${existing}" == "${rid}" ]]; then
      already="true"
      break
    fi
  done
  if [[ "${already}" == "false" ]]; then
    VALID_RIDS+=("${rid}")
  fi
done

to_lower() {
  printf '%s' "$1" | tr '[:upper:]' '[:lower:]'
}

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

extract_version_prefix() {
  local csproj="$1"
  sed -n 's/.*<VersionPrefix>\([^<]*\)<\/VersionPrefix>.*/\1/p' "${csproj}" | head -n 1 | tr -d '\r\n '
}

extract_dotrack_sdk_version() {
  local props_file="$1"
  sed -n 's/.*<PackageVersion Include="Dotrack\.Sdk" Version="\([^"]*\)".*/\1/p' "${props_file}" | head -n 1 | tr -d '\r\n '
}

hash_file() {
  local filename="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "${filename}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "${filename}" | awk '{gsub(/^\*/, "", $2); printf "%s  %s\n", tolower($1), $2}'
  else
    echo "Error: neither sha256sum nor shasum is available." >&2
    exit 1
  fi
}

verify_checksums() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum -c checksums.txt
  elif command -v shasum >/dev/null 2>&1; then
    shasum -a 256 -c checksums.txt
  else
    echo "Error: neither sha256sum nor shasum is available for verification." >&2
    exit 1
  fi
}

find_python() {
  if command -v python3 >/dev/null 2>&1; then
    printf 'python3'
  elif command -v python >/dev/null 2>&1; then
    printf 'python'
  else
    printf ''
  fi
}

extract_zip() {
  local zip_path="$1"
  local dest_dir="$2"
  mkdir -p "${dest_dir}"
  local py
  py="$(find_python)"
  if command -v unzip >/dev/null 2>&1; then
    unzip -q -o "${zip_path}" -d "${dest_dir}"
  elif [[ -n "${py}" ]]; then
    "${py}" - "$(to_native_path "${zip_path}")" "$(to_native_path "${dest_dir}")" <<'PY'
import sys, zipfile
with zipfile.ZipFile(sys.argv[1], "r") as zf:
    zf.extractall(sys.argv[2])
PY
  elif command -v powershell.exe >/dev/null 2>&1; then
    powershell.exe -NoProfile -NonInteractive -Command \
      "Expand-Archive -LiteralPath '$(to_native_path "${zip_path}")' -DestinationPath '$(to_native_path "${dest_dir}")' -Force"
  else
    echo "Error: no zip extractor (unzip, python3, python, or powershell.exe) available." >&2
    exit 1
  fi
}

create_bundle_zip() {
  local stage_parent="$1"
  local dir_name="$2"
  local dest_zip="$3"
  rm -f "${dest_zip}"
  local py
  py="$(find_python)"
  if command -v zip >/dev/null 2>&1; then
    (cd "${stage_parent}" && zip -q -r "${dest_zip}" "${dir_name}")
  elif [[ -n "${py}" ]]; then
    "${py}" - "$(to_native_path "${stage_parent}")" "${dir_name}" "$(to_native_path "${dest_zip}")" <<'PY'
import os, sys, zipfile
stage_parent, dir_name, dest_zip = sys.argv[1], sys.argv[2], sys.argv[3]
root_dir = os.path.join(stage_parent, dir_name)
with zipfile.ZipFile(dest_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
    for dp, dns, fns in os.walk(root_dir):
        dns.sort()
        fns.sort()
        for fn in fns:
            full = os.path.join(dp, fn)
            rel = os.path.relpath(full, stage_parent).replace("\\", "/")
            zf.write(full, rel)
PY
  elif command -v powershell.exe >/dev/null 2>&1; then
    powershell.exe -NoProfile -NonInteractive -Command \
      "Compress-Archive -LiteralPath '$(to_native_path "${stage_parent}/${dir_name}")' -DestinationPath '$(to_native_path "${dest_zip}")' -Force"
  else
    echo "Error: no zip creator (zip, python3, python, or powershell.exe) available." >&2
    exit 1
  fi
}

create_bundle_targz() {
  local stage_parent="$1"
  local dir_name="$2"
  local dest_tgz="$3"
  rm -f "${dest_tgz}"
  local py
  py="$(find_python)"
  if [[ -n "${py}" ]]; then
    # Use Python tarfile so POSIX mode bits (0755 on dotrack binary & dirs, 0644 on files)
    # are guaranteed even when cross-packaging on Windows NTFS.
    "${py}" - "$(to_native_path "${stage_parent}")" "${dir_name}" "$(to_native_path "${dest_tgz}")" <<'PY'
import os, sys, tarfile
stage_parent, dir_name, dest_tgz = sys.argv[1], sys.argv[2], sys.argv[3]
root_dir = os.path.join(stage_parent, dir_name)
exec_rel = dir_name + "/dotrack"

def _filter(ti):
    ti.uid = 0
    ti.gid = 0
    ti.uname = ""
    ti.gname = ""
    if ti.isdir() or ti.name == exec_rel:
        ti.mode = 0o755
    else:
        ti.mode = 0o644
    return ti

with tarfile.open(dest_tgz, "w:gz") as tf:
    tf.add(root_dir, arcname=dir_name, recursive=True, filter=_filter)
PY
  else
    tar -czf "${dest_tgz}" -C "${stage_parent}" "${dir_name}"
  fi
}

write_defaults_config() {
  local relay_url="$1"
  local dest_file="$2"
  mkdir -p "$(dirname "${dest_file}")"
  local py
  py="$(find_python)"
  if [[ -n "${py}" ]]; then
    "${py}" - "${relay_url}" "$(to_native_path "${dest_file}")" <<'PY'
import json, sys
url, dest = sys.argv[1], sys.argv[2]
with open(dest, "w", encoding="utf-8", newline="\n") as f:
    json.dump({"mirror": {"relayUrl": url, "allowCleartextSecretFallback": True}}, f, indent=2)
    f.write("\n")
PY
  else
    local escaped
    escaped="$(printf '%s' "${relay_url}" | sed 's/\\/\\\\/g; s/"/\\"/g')"
    printf '{\n  "mirror": {\n    "relayUrl": "%s",\n    "allowCleartextSecretFallback": true\n  }\n}\n' "${escaped}" > "${dest_file}"
  fi
}

# Resolve matching plugin PackageIds from plugins/*/*.csproj.
shopt -s nullglob
ALL_PLUGIN_PROJECTS=("${REPO_ROOT}"/plugins/*/*.csproj)
shopt -u nullglob

if [[ "${#ALL_PLUGIN_PROJECTS[@]}" -eq 0 ]]; then
  echo "Error: no plugin .csproj files found under ${REPO_ROOT}/plugins/." >&2
  exit 1
fi

SELECTED_PKG_IDS=()
SELECTED_PROJS=()
for req_plugin in "${PLUGINS[@]}"; do
  req_lower="$(to_lower "${req_plugin}")"
  matched_pkg=""
  matched_proj=""
  for proj in "${ALL_PLUGIN_PROJECTS[@]}"; do
    proj_name="$(basename "${proj}" .csproj)"
    pkg_id="$(extract_package_id "${proj}")"
    if [[ "${req_lower}" == "$(to_lower "${proj_name}")" || "${req_lower}" == "$(to_lower "${pkg_id}")" ]]; then
      matched_pkg="${pkg_id}"
      matched_proj="${proj}"
      break
    fi
  done
  if [[ -z "${matched_pkg}" ]]; then
    echo "Error: plugin '${req_plugin}' did not match any project under ${REPO_ROOT}/plugins/." >&2
    exit 1
  fi
  already="false"
  for existing in "${SELECTED_PKG_IDS[@]+"${SELECTED_PKG_IDS[@]}"}"; do
    if [[ "$(to_lower "${existing}")" == "$(to_lower "${matched_pkg}")" ]]; then
      already="true"
      break
    fi
  done
  if [[ "${already}" == "false" ]]; then
    SELECTED_PKG_IDS+=("${matched_pkg}")
    SELECTED_PROJS+=("${matched_proj}")
  fi
done

if [[ -z "${VERSION}" ]]; then
  if [[ "${#SELECTED_PROJS[@]}" -eq 1 ]]; then
    VERSION="$(extract_version_prefix "${SELECTED_PROJS[0]}")"
    VERSION="${VERSION#v}"
    if [[ -z "${VERSION}" ]]; then
      echo "Error: <VersionPrefix> not found in '${SELECTED_PROJS[0]}'. Pass --version explicitly." >&2
      exit 1
    fi
  else
    echo "Error: --version is required when bundling multiple plugins (${SELECTED_PKG_IDS[*]})." >&2
    exit 2
  fi
fi

if [[ -z "${HOST_VERSION}" ]]; then
  PROPS_FILE="${REPO_ROOT}/Directory.Packages.props"
  if [[ ! -f "${PROPS_FILE}" ]]; then
    echo "Error: '${PROPS_FILE}' not found. Pass --host-version explicitly." >&2
    exit 1
  fi
  HOST_VERSION="$(extract_dotrack_sdk_version "${PROPS_FILE}")"
  HOST_VERSION="${HOST_VERSION#v}"
  if [[ -z "${HOST_VERSION}" ]]; then
    echo "Error: Dotrack.Sdk <PackageVersion> not found in '${PROPS_FILE}'. Pass --host-version explicitly." >&2
    exit 1
  fi
fi

if [[ -z "${BUNDLE_NAME}" ]]; then
  if [[ "${VARIANT}" == "lite" ]]; then
    if [[ "${#SELECTED_PKG_IDS[@]}" -eq 1 ]]; then
      BUNDLE_NAME="${SELECTED_PKG_IDS[0]}-lite"
    else
      BUNDLE_NAME="dotrack-lite"
    fi
  else
    if [[ "${#SELECTED_PKG_IDS[@]}" -eq 1 ]]; then
      BUNDLE_NAME="${SELECTED_PKG_IDS[0]}-bundle"
    else
      BUNDLE_NAME="dotrack-bundle"
    fi
  fi
fi

mkdir -p "${OUTPUT_DIR}"
ABS_OUTPUT_DIR="$(cd "${OUTPUT_DIR}" && pwd)"

TMP_ROOT="$(mktemp -d "${TMPDIR:-/tmp}/dotrack-bundle.XXXXXX")"
trap 'rm -rf "${TMP_ROOT}"' EXIT

PKG_OUT_DIR="${TMP_ROOT}/packages"
HOST_OUT_DIR="${TMP_ROOT}/host-dist"
PLUGINS_UNPACKED_DIR="${TMP_ROOT}/plugins-unpacked"
mkdir -p "${PKG_OUT_DIR}" "${HOST_OUT_DIR}" "${PLUGINS_UNPACKED_DIR}"

echo "==> Building portable bundle '${BUNDLE_NAME}' v${VERSION} (variant=${VARIANT}, host v${HOST_VERSION})"
echo "    Plugins: ${SELECTED_PKG_IDS[*]}"
echo "    RIDs:    ${VALID_RIDS[*]}"
if [[ -n "${DEFAULT_RELAY}" ]]; then
  echo "    Relay:   ${DEFAULT_RELAY}"
else
  echo "    Relay:   (skipped)"
fi

# 1. Pack selected plugins via scripts/pack-plugins.sh (or reuse pre-packed --packages-dir).
if [[ -n "${PACKAGES_DIR}" ]]; then
  PKG_OUT_DIR="${PACKAGES_DIR}"
  echo "==> Step 1/4: Reusing pre-packed plugin package(s) from ${PKG_OUT_DIR}..."
else
  PACK_ARGS=(
    "--version" "${VERSION}"
    "--output" "${PKG_OUT_DIR}"
  )
  for pkg_id in "${SELECTED_PKG_IDS[@]}"; do
    PACK_ARGS+=("--plugin" "${pkg_id}")
  done
  if [[ "${SKIP_TESTS}" == "true" ]]; then
    PACK_ARGS+=("--skip-tests")
  fi

  echo "==> Step 1/4: Packing plugin NuGet package(s)..."
  bash "${REPO_ROOT}/scripts/pack-plugins.sh" "${PACK_ARGS[@]}"
fi

# 2. Unpack .nupkg payload (dotrack-plugin.json + dotrack/) and apply Tier A slimming.
echo "==> Step 2/4: Extracting and slimming bundled plugin payload(s)..."
SLIM_PY="$(find_python)"
if [[ -z "${SLIM_PY}" ]]; then
  echo "Error: python3 or python is required to slim bundled plugin payload(s) and recompute filesHash." >&2
  exit 1
fi
for i in "${!SELECTED_PKG_IDS[@]}"; do
  pkg_id="${SELECTED_PKG_IDS[$i]}"
  proj_path="${SELECTED_PROJS[$i]}"
  nupkg_path="${PKG_OUT_DIR}/${pkg_id}.${VERSION}.nupkg"
  if [[ ! -f "${nupkg_path}" ]]; then
    # Fallback case-insensitive lookup.
    shopt -s nullglob
    for cand in "${PKG_OUT_DIR}"/*.nupkg; do
      if [[ "$(to_lower "$(basename "${cand}")")" == "$(to_lower "${pkg_id}.${VERSION}.nupkg")" ]]; then
        nupkg_path="${cand}"
        break
      fi
    done
    shopt -u nullglob
  fi
  if [[ ! -f "${nupkg_path}" ]]; then
    echo "Error: expected packed plugin '${pkg_id}.${VERSION}.nupkg' not found in ${PKG_OUT_DIR}." >&2
    ls -la "${PKG_OUT_DIR}" >&2
    exit 1
  fi

  raw_dir="${TMP_ROOT}/nupkg-raw/${pkg_id}"
  dest_dir="${PLUGINS_UNPACKED_DIR}/${pkg_id}"
  extract_zip "${nupkg_path}" "${raw_dir}"

  if [[ ! -f "${raw_dir}/dotrack-plugin.json" ]]; then
    echo "Error: '${nupkg_path}' does not contain root 'dotrack-plugin.json'." >&2
    exit 1
  fi
  if [[ ! -d "${raw_dir}/dotrack" ]]; then
    echo "Error: '${nupkg_path}' does not contain root 'dotrack/' payload directory." >&2
    exit 1
  fi

  mkdir -p "${dest_dir}"
  cp "${raw_dir}/dotrack-plugin.json" "${dest_dir}/dotrack-plugin.json"
  cp -R "${raw_dir}/dotrack" "${dest_dir}/dotrack"

  SLIM_ARGS=(
    "$(to_native_path "${dest_dir}")"
    "--target-tfm" "${HOST_TFM}"
    "--plugin-csproj" "$(to_native_path "${proj_path}")"
  )
  if [[ "${KEEP_ALL_TFMS}" == "true" ]]; then
    SLIM_ARGS+=("--keep-all-tfms")
  fi
  if [[ "${KEEP_PDB}" == "true" ]]; then
    SLIM_ARGS+=("--keep-pdb")
  fi
  if [[ "${TRIM_DEPS}" != "true" ]]; then
    SLIM_ARGS+=("--no-trim-deps")
  fi

  "${SLIM_PY}" "$(to_native_path "${SCRIPT_DIR}/slim-bundled-plugin.py")" "${SLIM_ARGS[@]}"
  echo "  -> staged bundled-plugins/${pkg_id}/"
done

# 3. Publish self-contained single-file Dotrack host binaries (or reuse prebuilt --host-dist).
if [[ "${VARIANT}" == "lite" ]]; then
  COTRIM_TARGETS="${TMP_ROOT}/cotrim.targets"
  COTRIM_ARGS=(
    "--emit-cotrim-targets" "$(to_native_path "${COTRIM_TARGETS}")"
    "--target-tfm" "${HOST_TFM}"
    "--exclude-from-single-file"
  )
  # Co-trim against the raw (un-trimmed) .nupkg assemblies so the lite host preserves
  # BCL facades/types (e.g. System.Runtime.Intrinsics for official BouncyCastle.Cryptography)
  # needed when users later install or upgrade the plugin from a standard .nupkg.
  # Because --exclude-from-single-file is set, raw plugin DLLs are excluded from the single-file
  # host while Step 4 still ships the Tier-A slimmed payload under bundled-plugins/.
  for pkg_id in "${SELECTED_PKG_IDS[@]}"; do
    COTRIM_ARGS+=("$(to_native_path "${TMP_ROOT}/nupkg-raw/${pkg_id}")")
  done
  echo "==> Step 3/4: Generating co-trim targets and publishing lite Dotrack host v${HOST_VERSION}..."
  "${SLIM_PY}" "$(to_native_path "${SCRIPT_DIR}/slim-bundled-plugin.py")" "${COTRIM_ARGS[@]}"

  HOST_CSPROJ_NATIVE="$(to_native_path "${HOST_CSPROJ}")"
  COTRIM_TARGETS_NATIVE="$(to_native_path "${COTRIM_TARGETS}")"
  for rid in "${VALID_RIDS[@]}"; do
    pub_dir="${TMP_ROOT}/lite-pub-${rid}"
    mkdir -p "${pub_dir}"
    echo "  -> dotnet publish lite (${rid}, ${HOST_TFM}, PublishTrimmed=true, TrimMode=partial)..."
    dotnet publish "${HOST_CSPROJ_NATIVE}" \
      -c Release -f "${HOST_TFM}" -r "${rid}" --self-contained true \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:EnableCompressionInSingleFile=true \
      -p:PublishTrimmed=true \
      -p:TrimMode=partial \
      -p:JsonSerializerIsReflectionEnabledByDefault=true \
      -p:TreatWarningsAsErrors=false \
      -p:InvariantGlobalization=true \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:Version="${HOST_VERSION}" \
      -p:CustomAfterMicrosoftCommonTargets="${COTRIM_TARGETS_NATIVE}" \
      -o "$(to_native_path "${pub_dir}")"
  done
elif [[ -n "${HOST_DIST}" ]]; then
  HOST_OUT_DIR="${HOST_DIST}"
  echo "==> Step 3/4: Verifying prebuilt Dotrack host v${HOST_VERSION} archives in ${HOST_OUT_DIR}..."
  for rid in "${VALID_RIDS[@]}"; do
    if [[ "${rid}" == win-* ]]; then
      expected_archive="dotrack-${HOST_VERSION}-${rid}.zip"
    else
      expected_archive="dotrack-${HOST_VERSION}-${rid}.tar.gz"
    fi
    if [[ ! -f "${HOST_OUT_DIR}/${expected_archive}" ]]; then
      echo "Error: missing prebuilt host archive '${expected_archive}' in ${HOST_OUT_DIR}." >&2
      ls -la "${HOST_OUT_DIR}" >&2
      exit 1
    fi
    if [[ -f "${HOST_OUT_DIR}/checksums.txt" ]]; then
      expected_hash="$(awk -v target="${expected_archive}" '{
        f = $2
        sub(/^\*/, "", f)
        if (f == target) {
          print tolower($1)
          exit
        }
      }' "${HOST_OUT_DIR}/checksums.txt")"
      if [[ -z "${expected_hash}" ]]; then
        echo "Error: checksum entry for '${expected_archive}' not found in ${HOST_OUT_DIR}/checksums.txt." >&2
        exit 1
      fi
      actual_hash="$(cd "${HOST_OUT_DIR}" && hash_file "${expected_archive}" | awk '{print tolower($1)}')"
      if [[ "${actual_hash}" != "${expected_hash}" ]]; then
        echo "Error: SHA-256 mismatch for '${expected_archive}': expected ${expected_hash}, got ${actual_hash}." >&2
        exit 1
      fi
    fi
  done
else
  RID_CSV=""
  for rid in "${VALID_RIDS[@]}"; do
    if [[ -n "${RID_CSV}" ]]; then
      RID_CSV="${RID_CSV},${rid}"
    else
      RID_CSV="${rid}"
    fi
  done

  echo "==> Step 3/4: Publishing Dotrack host v${HOST_VERSION} for RID(s): ${RID_CSV}..."
  bash "${HOST_PUBLISH_SCRIPT}" \
    --version "${HOST_VERSION}" \
    --output "${HOST_OUT_DIR}" \
    --rid "${RID_CSV}"
fi

# 4. Assemble flat portable bundle archives per RID and generate checksums.txt.
echo "==> Step 4/4: Assembling portable bundle archives..."
ARCHIVES=()
for rid in "${VALID_RIDS[@]}"; do
  BUNDLE_DIR_NAME="${BUNDLE_NAME}-${VERSION}-${rid}"
  STAGE_PARENT="${TMP_ROOT}/stage-${rid}"
  BUNDLE_ROOT="${STAGE_PARENT}/${BUNDLE_DIR_NAME}"
  HOST_BIN_DIR="${TMP_ROOT}/host-bin-${rid}"
  mkdir -p "${BUNDLE_ROOT}/bundled-plugins" "${HOST_BIN_DIR}"

  if [[ "${VARIANT}" == "lite" ]]; then
    if [[ "${rid}" == win-* ]]; then
      LITE_BIN="${TMP_ROOT}/lite-pub-${rid}/Dotrack.Host.exe"
      if [[ ! -f "${LITE_BIN}" ]]; then
        echo "Error: 'Dotrack.Host.exe' missing from lite publish output for ${rid}." >&2
        exit 1
      fi
      cp "${LITE_BIN}" "${BUNDLE_ROOT}/dotrack.exe"
    else
      LITE_BIN="${TMP_ROOT}/lite-pub-${rid}/Dotrack.Host"
      if [[ ! -f "${LITE_BIN}" ]]; then
        echo "Error: 'Dotrack.Host' missing from lite publish output for ${rid}." >&2
        exit 1
      fi
      cp "${LITE_BIN}" "${BUNDLE_ROOT}/dotrack"
      chmod 0755 "${BUNDLE_ROOT}/dotrack"
    fi
  elif [[ "${rid}" == win-* ]]; then
    HOST_ARCHIVE="${HOST_OUT_DIR}/dotrack-${HOST_VERSION}-${rid}.zip"
    extract_zip "${HOST_ARCHIVE}" "${HOST_BIN_DIR}"
    if [[ ! -f "${HOST_BIN_DIR}/dotrack.exe" ]]; then
      echo "Error: 'dotrack.exe' missing from ${HOST_ARCHIVE}." >&2
      exit 1
    fi
    cp "${HOST_BIN_DIR}/dotrack.exe" "${BUNDLE_ROOT}/dotrack.exe"
  else
    HOST_ARCHIVE="${HOST_OUT_DIR}/dotrack-${HOST_VERSION}-${rid}.tar.gz"
    tar -xzf "${HOST_ARCHIVE}" -C "${HOST_BIN_DIR}"
    if [[ ! -f "${HOST_BIN_DIR}/dotrack" ]]; then
      echo "Error: 'dotrack' missing from ${HOST_ARCHIVE}." >&2
      exit 1
    fi
    cp "${HOST_BIN_DIR}/dotrack" "${BUNDLE_ROOT}/dotrack"
    chmod 0755 "${BUNDLE_ROOT}/dotrack"
  fi

  if [[ -n "${DEFAULT_RELAY}" ]]; then
    write_defaults_config "${DEFAULT_RELAY}" "${BUNDLE_ROOT}/defaults/config.json"
  fi

  for pkg_id in "${SELECTED_PKG_IDS[@]}"; do
    cp -R "${PLUGINS_UNPACKED_DIR}/${pkg_id}" "${BUNDLE_ROOT}/bundled-plugins/${pkg_id}"
  done

  if [[ "${rid}" == win-* ]]; then
    ARCHIVE_NAME="${BUNDLE_DIR_NAME}.zip"
    create_bundle_zip "${STAGE_PARENT}" "${BUNDLE_DIR_NAME}" "${ABS_OUTPUT_DIR}/${ARCHIVE_NAME}"
  else
    ARCHIVE_NAME="${BUNDLE_DIR_NAME}.tar.gz"
    create_bundle_targz "${STAGE_PARENT}" "${BUNDLE_DIR_NAME}" "${ABS_OUTPUT_DIR}/${ARCHIVE_NAME}"
  fi

  echo "  -> ${ARCHIVE_NAME}"
  ARCHIVES+=("${ARCHIVE_NAME}")
done

CHECKSUMS_PATH="${ABS_OUTPUT_DIR}/checksums.txt"
: > "${CHECKSUMS_PATH}"
(
  cd "${ABS_OUTPUT_DIR}"
  for archive in "${ARCHIVES[@]}"; do
    hash_file "${archive}" >> "${CHECKSUMS_PATH}"
  done
  echo "==> Verifying checksums.txt..."
  verify_checksums
)

echo "==> Done: ${#ARCHIVES[@]} bundle archive(s) + checksums.txt in ${ABS_OUTPUT_DIR}"
