#!/usr/bin/env python3
"""Slim an unpacked Dotrack bundled plugin directory for portable distribution.

Default optimizations (Tier A, zero Dotrack host changes, NuGet .nupkg untouched):
1. Keep only the target host TFM directory (default: net10.0) and shrink dotrack-plugin.json targets.
   Falls back safely to keeping all TFMs if the target TFM is absent.
2. Remove *.pdb debug symbols under dotrack/.
3. Use ILLink (TrimMode=partial) with the plugin entry assembly rooted and only
   BouncyCastle.Cryptography marked trimmable to shrink BouncyCastle.Cryptography.dll (~60.5 KiB).
   Uses pure HintPath references to the unpacked plugin DLLs so no Dotrack.Sdk restore is required.
4. Recompute dotrack-plugin.json checksum.filesHash using the exact same contract as
   Dotrack.Plugins.Manifest.PayloadChecksumCalculator.ComputeDirectoryFilesHash.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Any
from xml.sax.saxutils import escape, quoteattr

BOUNCY_CASTLE_DLL_NAME = "BouncyCastle.Cryptography.dll"
BOUNCY_CASTLE_ASSEMBLY_NAME = "BouncyCastle.Cryptography"
DEFAULT_TARGET_TFM = "net10.0"
DEFAULT_MAX_TRIMMED_BC_BYTES = 150 * 1024  # 150 KiB hard ceiling (~60.5 KiB expected)
MANIFEST_FILE_NAME = "dotrack-plugin.json"
HOST_ROOT_ASSEMBLIES = ("Dotrack.Abstractions", "Dotrack.Core", "Dotrack.Plugins")


def sha256_file(path: Path) -> str:
    """Return lowercase hex SHA-256 digest of a file."""
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(65536), b""):
            digest.update(chunk)
    return digest.hexdigest().lower()


def compute_files_hash(plugin_root: Path) -> str:
    """Replica of Dotrack.Plugins.Manifest.PayloadChecksumCalculator.ComputeDirectoryFilesHash.

    Scans all files under dotrack/, normalizes relative paths to POSIX forward slashes,
    sorts ascending by Ordinal code point order, and hashes ``"{rel}\\n{sha256_lower}\\n"`` (UTF-8).
    """
    payload_root = plugin_root / "dotrack"
    if not payload_root.is_dir():
        raise FileNotFoundError(f"Plugin payload directory not found: {payload_root}")

    entries: list[tuple[str, str]] = []
    for path in payload_root.rglob("*"):
        if not path.is_file():
            continue
        rel = path.relative_to(plugin_root).as_posix()
        if rel.lower() == MANIFEST_FILE_NAME:
            continue
        entries.append((rel, sha256_file(path)))

    # Python str comparison matches .NET StringComparer.Ordinal (UTF-16/Unicode scalar order for ASCII/BMP).
    entries.sort(key=lambda item: item[0])

    digest = hashlib.sha256()
    for rel, file_hash in entries:
        digest.update(f"{rel}\n{file_hash}\n".encode("utf-8"))
    return digest.hexdigest().lower()


def _build_trim_csproj_xml(
    target_tfm: str,
    entry_assembly_name: str,
    reference_dlls: list[Path],
    root_assembly_names: list[str],
    trimmable_assembly_name: str,
) -> str:
    ref_lines: list[str] = []
    for dll in reference_dlls:
        asm_name = dll.stem
        ref_lines.append(
            f"    <Reference Include={quoteattr(asm_name)}>\n"
            f"      <HintPath>{escape(str(dll))}</HintPath>\n"
            f"      <Private>true</Private>\n"
            f"    </Reference>"
        )

    root_lines = [
        f"    <TrimmerRootAssembly Include={quoteattr(name)} />"
        for name in root_assembly_names
    ]
    if entry_assembly_name not in root_assembly_names:
        root_lines.insert(0, f"    <TrimmerRootAssembly Include={quoteattr(entry_assembly_name)} />")

    refs_block = "\n".join(ref_lines)
    roots_block = "\n".join(root_lines)

    return (
        '<Project Sdk="Microsoft.NET.Sdk">\n'
        "  <PropertyGroup>\n"
        "    <OutputType>Exe</OutputType>\n"
        f"    <TargetFramework>{escape(target_tfm)}</TargetFramework>\n"
        "    <PublishTrimmed>true</PublishTrimmed>\n"
        "    <TrimMode>partial</TrimMode>\n"
        "    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>\n"
        "    <DebugType>none</DebugType>\n"
        "    <DebugSymbols>false</DebugSymbols>\n"
        "  </PropertyGroup>\n"
        "  <ItemGroup>\n"
        f"{refs_block}\n"
        f"{roots_block}\n"
        f"    <TrimmableAssembly Include={quoteattr(trimmable_assembly_name)} />\n"
        "  </ItemGroup>\n"
        "</Project>\n"
    )


def trim_dependency_assembly(
    tfm_dir: Path,
    entry_rel_path: str,
    target_tfm: str,
    *,
    restore_source: Path | None = None,
    max_trimmed_bytes: int = DEFAULT_MAX_TRIMMED_BC_BYTES,
    plugin_root: Path,
) -> tuple[int, int]:
    """Trim BouncyCastle.Cryptography.dll in-place via ILLink partial mode.

    Returns ``(original_bytes, trimmed_bytes)``.
    """
    bc_dll = tfm_dir / BOUNCY_CASTLE_DLL_NAME
    if not bc_dll.is_file():
        raise FileNotFoundError(f"Expected dependency not found: {bc_dll}")

    entry_dll = plugin_root / Path(*entry_rel_path.split("/"))
    if not entry_dll.is_file():
        raise FileNotFoundError(f"Entry assembly not found: {entry_dll}")

    original_entry_hash = sha256_file(entry_dll)
    original_bc_size = bc_dll.stat().st_size

    reference_dlls = sorted(p.resolve() for p in tfm_dir.glob("*.dll") if p.is_file())
    root_assembly_names = [
        p.stem for p in reference_dlls if p.name.lower() != BOUNCY_CASTLE_DLL_NAME.lower()
    ]

    with tempfile.TemporaryDirectory(prefix="dotrack-illink-trim-") as tmp:
        tmp_path = Path(tmp)
        proj_path = tmp_path / "TrimDeps.csproj"
        prog_path = tmp_path / "Program.cs"
        pub_dir = tmp_path / "pub"

        proj_xml = _build_trim_csproj_xml(
            target_tfm=target_tfm,
            entry_assembly_name=entry_dll.stem,
            reference_dlls=reference_dlls,
            root_assembly_names=root_assembly_names,
            trimmable_assembly_name=BOUNCY_CASTLE_ASSEMBLY_NAME,
        )
        proj_path.write_text(proj_xml, encoding="utf-8", newline="\n")
        prog_path.write_text('System.Console.WriteLine("trim");\n', encoding="utf-8", newline="\n")

        cmd = [
            "dotnet",
            "publish",
            str(proj_path),
            "-c",
            "Release",
            "-o",
            str(pub_dir),
            "--self-contained",
            "true",
        ]
        if restore_source is not None:
            cmd.append(f"-p:RestoreAdditionalProjectSources={restore_source.resolve()}")

        proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
        if proc.returncode != 0:
            sys.stderr.write(proc.stdout)
            sys.stderr.write(proc.stderr)
            raise RuntimeError(
                f"ILLink trim publish failed with exit code {proc.returncode} for {bc_dll}."
            )

        trimmed_bc = pub_dir / BOUNCY_CASTLE_DLL_NAME
        if not trimmed_bc.is_file():
            raise FileNotFoundError(
                f"Trimmed {BOUNCY_CASTLE_DLL_NAME} not found in publish output: {pub_dir}"
            )

        trimmed_size = trimmed_bc.stat().st_size
        if trimmed_size <= 0:
            raise RuntimeError(f"Trimmed {BOUNCY_CASTLE_DLL_NAME} is empty.")
        if trimmed_size >= max_trimmed_bytes:
            raise RuntimeError(
                f"Trimmed {BOUNCY_CASTLE_DLL_NAME} size ({trimmed_size} bytes) exceeds "
                f"limit ({max_trimmed_bytes} bytes)."
            )

        shutil.copy2(trimmed_bc, bc_dll)

    after_entry_hash = sha256_file(entry_dll)
    if after_entry_hash != original_entry_hash:
        raise RuntimeError(
            f"Safety check failed: entry assembly {entry_dll} hash changed during dependency trim."
        )

    return original_bc_size, trimmed_size


def slim_bundled_plugin(
    plugin_dir: Path,
    *,
    target_tfm: str = DEFAULT_TARGET_TFM,
    keep_all_tfms: bool = False,
    keep_pdb: bool = False,
    trim_deps: bool = True,
    plugin_csproj: Path | None = None,
    restore_source: Path | None = None,
    max_trimmed_bc_bytes: int = DEFAULT_MAX_TRIMMED_BC_BYTES,
) -> dict[str, Any]:
    """Apply Tier A slimming to an unpacked bundled plugin directory and update its manifest."""
    del plugin_csproj  # Accepted for CLI/future fallback compatibility; pure HintPath needs no SDK restore.

    plugin_root = plugin_dir.resolve()
    manifest_path = plugin_root / MANIFEST_FILE_NAME
    payload_root = plugin_root / "dotrack"

    if not manifest_path.is_file():
        raise FileNotFoundError(f"Manifest not found: {manifest_path}")
    if not payload_root.is_dir():
        raise FileNotFoundError(f"Payload directory not found: {payload_root}")

    manifest: dict[str, Any] = json.loads(manifest_path.read_text(encoding="utf-8"))
    targets = manifest.get("targets")
    if not isinstance(targets, dict) or not targets:
        raise ValueError(f"Invalid or empty 'targets' in {manifest_path}")

    fallback_kept_all = False
    removed_tfms: list[str] = []

    if not keep_all_tfms:
        target_dir = payload_root / target_tfm
        if target_dir.is_dir() and target_tfm in targets:
            for child in sorted(payload_root.iterdir()):
                if child.is_dir() and child.name != target_tfm:
                    removed_tfms.append(child.name)
                    shutil.rmtree(child)
            manifest["targets"] = {target_tfm: targets[target_tfm]}
        else:
            fallback_kept_all = True
            sys.stderr.write(
                f"Note: target TFM '{target_tfm}' not found in {plugin_root}; "
                f"keeping original target(s): {', '.join(sorted(targets.keys()))}\n"
            )

    removed_pdbs: list[str] = []
    if not keep_pdb:
        for pdb in sorted(payload_root.rglob("*.pdb")):
            if pdb.is_file():
                removed_pdbs.append(pdb.relative_to(plugin_root).as_posix())
                pdb.unlink()

    bc_trimmed: tuple[int, int] | None = None
    active_targets: dict[str, Any] = manifest["targets"]
    if trim_deps and target_tfm in active_targets:
        tfm_dir = payload_root / target_tfm
        bc_dll = tfm_dir / BOUNCY_CASTLE_DLL_NAME
        if bc_dll.is_file():
            entry_info = active_targets[target_tfm]
            if not isinstance(entry_info, dict) or "assembly" not in entry_info:
                raise ValueError(f"Target '{target_tfm}' missing 'assembly' field in {manifest_path}")
            bc_trimmed = trim_dependency_assembly(
                tfm_dir=tfm_dir,
                entry_rel_path=str(entry_info["assembly"]),
                target_tfm=target_tfm,
                restore_source=restore_source,
                max_trimmed_bytes=max_trimmed_bc_bytes,
                plugin_root=plugin_root,
            )

    # Verify entry assembly hashes still match manifest before writing filesHash.
    for tfm, info in active_targets.items():
        if not isinstance(info, dict):
            continue
        asm_rel = info.get("assembly")
        expected_sha = info.get("sha256")
        if asm_rel and expected_sha:
            asm_path = plugin_root / Path(*str(asm_rel).split("/"))
            actual_sha = sha256_file(asm_path)
            if actual_sha != str(expected_sha).lower():
                raise RuntimeError(
                    f"Target '{tfm}' assembly SHA-256 mismatch for {asm_rel}: "
                    f"expected {expected_sha}, got {actual_sha}"
                )

    new_files_hash = compute_files_hash(plugin_root)
    checksum = manifest.get("checksum")
    if not isinstance(checksum, dict):
        checksum = {"algorithm": "SHA256"}
        manifest["checksum"] = checksum
    checksum["algorithm"] = checksum.get("algorithm") or "SHA256"
    checksum["filesHash"] = new_files_hash

    manifest_path.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
        newline="\n",
    )

    total_bytes = sum(p.stat().st_size for p in plugin_root.rglob("*") if p.is_file())
    return {
        "pluginDir": str(plugin_root),
        "keptTfms": sorted(active_targets.keys()),
        "removedTfms": removed_tfms,
        "fallbackKeptAll": fallback_kept_all,
        "removedPdbCount": len(removed_pdbs),
        "bouncyCastleBeforeBytes": bc_trimmed[0] if bc_trimmed else None,
        "bouncyCastleAfterBytes": bc_trimmed[1] if bc_trimmed else None,
        "filesHash": new_files_hash,
        "totalBytes": total_bytes,
    }


def build_cotrim_targets_xml(
    plugin_dirs: list[Path],
    *,
    target_tfm: str = DEFAULT_TARGET_TFM,
    exclude_from_single_file: bool = False,
    host_root_assemblies: tuple[str, ...] = HOST_ROOT_ASSEMBLIES,
) -> str:
    """Build MSBuild CustomAfterMicrosoftCommonTargets XML for co-trimming Dotrack.Host + plugins."""
    seen_asm_names: set[str] = set()
    ref_lines: list[str] = []
    root_names: list[str] = []

    for plugin_dir in plugin_dirs:
        tfm_dir = plugin_dir.resolve() / "dotrack" / target_tfm
        if not tfm_dir.is_dir():
            raise FileNotFoundError(
                f"Expected target TFM directory '{tfm_dir}' when generating co-trim targets."
            )
        dlls = sorted(p for p in tfm_dir.glob("*.dll") if p.is_file())
        if not dlls:
            raise FileNotFoundError(f"No *.dll assemblies found in '{tfm_dir}'.")

        for dll in dlls:
            asm_name = dll.stem
            key = asm_name.lower()
            if key in seen_asm_names:
                continue
            seen_asm_names.add(key)
            extra = (
                "\n      <ExcludeFromSingleFile>true</ExcludeFromSingleFile>"
                if exclude_from_single_file
                else ""
            )
            ref_lines.append(
                f"    <Reference Include={quoteattr(asm_name)}>\n"
                f"      <HintPath>{escape(dll.as_posix())}</HintPath>\n"
                "      <Private>true</Private>"
                f"{extra}\n"
                "    </Reference>"
            )
            root_names.append(asm_name)

    for host_asm in host_root_assemblies:
        if host_asm.lower() not in seen_asm_names:
            seen_asm_names.add(host_asm.lower())
            root_names.append(host_asm)

    refs_block = "\n".join(ref_lines)
    roots_block = "\n".join(
        f"    <TrimmerRootAssembly Include={quoteattr(name)} />" for name in root_names
    )
    return (
        "<Project>\n"
        "  <ItemGroup>\n"
        f"{refs_block}\n"
        f"{roots_block}\n"
        "  </ItemGroup>\n"
        "</Project>\n"
    )


def write_cotrim_targets(
    output_path: Path,
    plugin_dirs: list[Path],
    *,
    target_tfm: str = DEFAULT_TARGET_TFM,
    exclude_from_single_file: bool = False,
) -> Path:
    """Write co-trim MSBuild targets file and return its resolved path."""
    xml = build_cotrim_targets_xml(
        plugin_dirs,
        target_tfm=target_tfm,
        exclude_from_single_file=exclude_from_single_file,
    )
    resolved = output_path.resolve()
    resolved.parent.mkdir(parents=True, exist_ok=True)
    resolved.write_text(xml, encoding="utf-8", newline="\n")
    return resolved


def _parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description=(
            "Slim an unpacked Dotrack bundled plugin directory and recompute checksum.filesHash, "
            "or emit MSBuild co-trim targets for --variant lite."
        )
    )
    parser.add_argument(
        "plugin_dirs",
        nargs="+",
        type=Path,
        help="Path(s) to unpacked bundled plugin directory containing dotrack-plugin.json and dotrack/.",
    )
    parser.add_argument(
        "--emit-cotrim-targets",
        type=Path,
        default=None,
        help="Generate MSBuild CustomAfterMicrosoftCommonTargets XML for co-trimming Dotrack.Host with plugin_dirs.",
    )
    parser.add_argument(
        "--exclude-from-single-file",
        action="store_true",
        help="Mark plugin references with <ExcludeFromSingleFile>true</ExcludeFromSingleFile> in emitted co-trim targets.",
    )
    parser.add_argument(
        "--target-tfm",
        default=DEFAULT_TARGET_TFM,
        help=f"Host target framework to retain (default: {DEFAULT_TARGET_TFM}).",
    )
    parser.add_argument(
        "--keep-all-tfms",
        action="store_true",
        help="Keep all TFMs under dotrack/ instead of pruning to --target-tfm.",
    )
    parser.add_argument(
        "--keep-pdb",
        action="store_true",
        help="Keep *.pdb symbol files under dotrack/.",
    )
    trim_group = parser.add_mutually_exclusive_group()
    trim_group.add_argument(
        "--trim-deps",
        dest="trim_deps",
        action="store_true",
        default=True,
        help="Run ILLink partial trim on BouncyCastle.Cryptography.dll (default).",
    )
    trim_group.add_argument(
        "--no-trim-deps",
        dest="trim_deps",
        action="store_false",
        help="Disable ILLink trimming of BouncyCastle.Cryptography.dll.",
    )
    parser.add_argument(
        "--plugin-csproj",
        type=Path,
        default=None,
        help="Optional path to the source plugin .csproj (accepted for build-bundle.sh compatibility).",
    )
    parser.add_argument(
        "--restore-source",
        type=Path,
        default=None,
        help="Optional extra NuGet restore source directory for dotnet publish.",
    )
    parser.add_argument(
        "--max-trimmed-bc-bytes",
        type=int,
        default=DEFAULT_MAX_TRIMMED_BC_BYTES,
        help=f"Upper bound for trimmed {BOUNCY_CASTLE_DLL_NAME} size in bytes (default: {DEFAULT_MAX_TRIMMED_BC_BYTES}).",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = _parse_args(argv)
    if args.emit_cotrim_targets is not None:
        out_path = write_cotrim_targets(
            args.emit_cotrim_targets,
            args.plugin_dirs,
            target_tfm=args.target_tfm,
            exclude_from_single_file=args.exclude_from_single_file,
        )
        print(
            f"Generated co-trim targets: {out_path} "
            f"(plugins={len(args.plugin_dirs)}, exclude_from_single_file={args.exclude_from_single_file})"
        )
        return 0

    if len(args.plugin_dirs) != 1:
        sys.stderr.write("Error: slimming mode expects exactly one plugin directory argument.\n")
        return 2

    result = slim_bundled_plugin(
        args.plugin_dirs[0],
        target_tfm=args.target_tfm,
        keep_all_tfms=args.keep_all_tfms,
        keep_pdb=args.keep_pdb,
        trim_deps=args.trim_deps,
        plugin_csproj=args.plugin_csproj,
        restore_source=args.restore_source,
        max_trimmed_bc_bytes=args.max_trimmed_bc_bytes,
    )
    bc_info = "untouched"
    if result["bouncyCastleBeforeBytes"] is not None:
        bc_info = (
            f"{result['bouncyCastleBeforeBytes']:,} -> {result['bouncyCastleAfterBytes']:,} B"
        )
    print(
        f"Slimmed {Path(result['pluginDir']).name}: "
        f"tfms={','.join(result['keptTfms'])} "
        f"removed_pdbs={result['removedPdbCount']} "
        f"bc={bc_info} "
        f"total={result['totalBytes']:,} B "
        f"filesHash={result['filesHash']}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
