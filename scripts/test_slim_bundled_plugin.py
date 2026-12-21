from __future__ import annotations

import hashlib
import importlib.util
import json
import subprocess
import sys
from pathlib import Path
from typing import Any

import pytest

SCRIPT = Path(__file__).with_name("slim-bundled-plugin.py")
SPEC = importlib.util.spec_from_file_location("slim_bundled_plugin", SCRIPT)
assert SPEC is not None
assert SPEC.loader is not None
slim: Any = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = slim
SPEC.loader.exec_module(slim)


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().lower()


def _create_sample_plugin(
    tmp_path: Path,
    *,
    tfms: tuple[str, ...] = ("net10.0", "net8.0"),
    include_bc: bool = True,
    include_pdb: bool = True,
    include_case_variants: bool = False,
) -> Path:
    plugin_dir = tmp_path / "dotrack-plugin-demo"
    targets: dict[str, Any] = {}

    for tfm in tfms:
        tfm_dir = plugin_dir / "dotrack" / tfm
        tfm_dir.mkdir(parents=True, exist_ok=True)
        entry_bytes = f"entry-assembly-{tfm}".encode("utf-8")
        entry_file = tfm_dir / "Dotrack.Plugin.Demo.dll"
        entry_file.write_bytes(entry_bytes)
        (tfm_dir / "Dotrack.Plugin.Demo.deps.json").write_text("{}", encoding="utf-8")
        if include_pdb:
            (tfm_dir / "Dotrack.Plugin.Demo.pdb").write_bytes(b"debug-symbols")
        if include_bc:
            (tfm_dir / "BouncyCastle.Cryptography.dll").write_bytes(b"x" * 200_000)
        if include_case_variants and tfm == "net10.0":
            (tfm_dir / "A_upper.dll").write_bytes(b"upper")
            (tfm_dir / "a_lower.dll").write_bytes(b"lower")
        targets[tfm] = {
            "assembly": f"dotrack/{tfm}/Dotrack.Plugin.Demo.dll",
            "depsFile": f"dotrack/{tfm}/Dotrack.Plugin.Demo.deps.json",
            "entryType": "Dotrack.Plugin.Demo.DemoPlugin",
            "sha256": _sha256_bytes(entry_bytes),
        }

    manifest = {
        "schemaVersion": 1,
        "id": "dotrack-plugin-demo",
        "version": "0.1.0",
        "targets": targets,
        "checksum": {
            "algorithm": "SHA256",
            "filesHash": "0" * 64,
        },
    }
    (plugin_dir / "dotrack-plugin.json").write_text(
        json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
    )
    return plugin_dir


def _reference_csharp_files_hash(plugin_root: Path) -> str:
    """Independent reference matching PayloadChecksumCalculator.ComputeDirectoryFilesHash."""
    pairs: list[tuple[str, str]] = []
    for p in (plugin_root / "dotrack").rglob("*"):
        if not p.is_file():
            continue
        rel = p.relative_to(plugin_root).as_posix()
        pairs.append((rel, _sha256_bytes(p.read_bytes())))
    pairs.sort(key=lambda item: [ord(ch) for ch in item[0]])
    h = hashlib.sha256()
    for rel, digest in pairs:
        h.update(f"{rel}\n{digest}\n".encode("utf-8"))
    return h.hexdigest().lower()


def test_compute_files_hash_matches_csharp_ordinal_contract(tmp_path: Path) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, include_bc=False, include_case_variants=True)
    # Uppercase 'A' (65) must precede lowercase 'a' (97) under Ordinal sorting.
    actual = slim.compute_files_hash(plugin_dir)
    expected = _reference_csharp_files_hash(plugin_dir)
    assert actual == expected


def test_single_tfm_pruning_strips_pdb_and_updates_manifest(tmp_path: Path) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net10.0", "net8.0"), include_bc=False)
    result = slim.slim_bundled_plugin(plugin_dir, target_tfm="net10.0", trim_deps=False)

    assert result["keptTfms"] == ["net10.0"]
    assert result["removedTfms"] == ["net8.0"]
    assert result["removedPdbCount"] == 1
    assert not result["fallbackKeptAll"]
    assert (plugin_dir / "dotrack" / "net10.0").is_dir()
    assert not (plugin_dir / "dotrack" / "net8.0").exists()
    assert list((plugin_dir / "dotrack").rglob("*.pdb")) == []

    manifest = json.loads((plugin_dir / "dotrack-plugin.json").read_text(encoding="utf-8"))
    assert list(manifest["targets"].keys()) == ["net10.0"]
    assert manifest["checksum"]["filesHash"] == _reference_csharp_files_hash(plugin_dir)


def test_missing_target_tfm_falls_back_and_keeps_original_tfms(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net8.0",), include_bc=False)
    result = slim.slim_bundled_plugin(plugin_dir, target_tfm="net10.0", trim_deps=False)

    assert result["fallbackKeptAll"] is True
    assert result["keptTfms"] == ["net8.0"]
    assert (plugin_dir / "dotrack" / "net8.0").is_dir()
    manifest = json.loads((plugin_dir / "dotrack-plugin.json").read_text(encoding="utf-8"))
    assert list(manifest["targets"].keys()) == ["net8.0"]
    assert manifest["checksum"]["filesHash"] == _reference_csharp_files_hash(plugin_dir)
    assert "not found" in capsys.readouterr().err


def test_keep_all_tfms_and_keep_pdb_flags(tmp_path: Path) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net10.0", "net8.0"), include_bc=False)
    result = slim.slim_bundled_plugin(
        plugin_dir,
        target_tfm="net10.0",
        keep_all_tfms=True,
        keep_pdb=True,
        trim_deps=False,
    )

    assert result["keptTfms"] == ["net10.0", "net8.0"]
    assert result["removedTfms"] == []
    assert result["removedPdbCount"] == 0
    assert (plugin_dir / "dotrack" / "net8.0").is_dir()
    assert len(list((plugin_dir / "dotrack").rglob("*.pdb"))) == 2
    manifest = json.loads((plugin_dir / "dotrack-plugin.json").read_text(encoding="utf-8"))
    assert set(manifest["targets"].keys()) == {"net10.0", "net8.0"}
    assert manifest["checksum"]["filesHash"] == _reference_csharp_files_hash(plugin_dir)


def test_trim_deps_uses_pure_hintpath_and_preserves_entry_assembly(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net10.0", "net8.0"), include_bc=True)
    orig_entry_hash = _sha256_bytes((plugin_dir / "dotrack" / "net10.0" / "Dotrack.Plugin.Demo.dll").read_bytes())
    captured_csproj: dict[str, str] = {}
    captured_cmd: dict[str, list[str]] = {}

    def fake_run(cmd: list[str], **_kwargs: Any) -> subprocess.CompletedProcess[str]:
        captured_cmd["cmd"] = cmd
        csproj_path = Path(cmd[2])
        captured_csproj["xml"] = csproj_path.read_text(encoding="utf-8")
        out_idx = cmd.index("-o") + 1
        pub_dir = Path(cmd[out_idx])
        pub_dir.mkdir(parents=True, exist_ok=True)
        (pub_dir / "BouncyCastle.Cryptography.dll").write_bytes(b"b" * 61_952)
        return subprocess.CompletedProcess(cmd, 0, "", "")

    monkeypatch.setattr(slim.subprocess, "run", fake_run)
    result = slim.slim_bundled_plugin(
        plugin_dir,
        target_tfm="net10.0",
        trim_deps=True,
        restore_source=tmp_path / "feed",
    )

    xml = captured_csproj["xml"]
    assert "<PublishTrimmed>true</PublishTrimmed>" in xml
    assert "<TrimMode>partial</TrimMode>" in xml
    assert "<TreatWarningsAsErrors>false</TreatWarningsAsErrors>" in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Plugin.Demo" />' in xml
    assert '<TrimmableAssembly Include="BouncyCastle.Cryptography" />' in xml
    assert any(arg.startswith("-p:RestoreAdditionalProjectSources=") for arg in captured_cmd["cmd"])

    assert result["bouncyCastleBeforeBytes"] == 200_000
    assert result["bouncyCastleAfterBytes"] == 61_952
    assert (plugin_dir / "dotrack" / "net10.0" / "BouncyCastle.Cryptography.dll").stat().st_size == 61_952
    assert _sha256_bytes((plugin_dir / "dotrack" / "net10.0" / "Dotrack.Plugin.Demo.dll").read_bytes()) == orig_entry_hash

    manifest = json.loads((plugin_dir / "dotrack-plugin.json").read_text(encoding="utf-8"))
    assert manifest["checksum"]["filesHash"] == _reference_csharp_files_hash(plugin_dir)


def test_trim_deps_rejects_oversized_trimmed_assembly(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net10.0",), include_bc=True)

    def fake_run(cmd: list[str], **_kwargs: Any) -> subprocess.CompletedProcess[str]:
        pub_dir = Path(cmd[cmd.index("-o") + 1])
        pub_dir.mkdir(parents=True, exist_ok=True)
        (pub_dir / "BouncyCastle.Cryptography.dll").write_bytes(b"z" * (160 * 1024))
        return subprocess.CompletedProcess(cmd, 0, "", "")

    monkeypatch.setattr(slim.subprocess, "run", fake_run)
    with pytest.raises(RuntimeError, match="exceeds limit"):
        slim.slim_bundled_plugin(plugin_dir, target_tfm="net10.0", trim_deps=True)


def test_no_trim_deps_skips_dotnet_publish(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    plugin_dir = _create_sample_plugin(tmp_path, tfms=("net10.0",), include_bc=True)
    called = False

    def fake_run(*_args: Any, **_kwargs: Any) -> subprocess.CompletedProcess[str]:
        nonlocal called
        called = True
        raise AssertionError("subprocess.run must not be called when trim_deps=False")

    monkeypatch.setattr(slim.subprocess, "run", fake_run)
    result = slim.slim_bundled_plugin(plugin_dir, target_tfm="net10.0", trim_deps=False)
    assert called is False
    assert result["bouncyCastleBeforeBytes"] is None
    assert (plugin_dir / "dotrack" / "net10.0" / "BouncyCastle.Cryptography.dll").stat().st_size == 200_000


def test_emit_cotrim_targets_includes_plugin_and_host_roots_with_dedup(tmp_path: Path) -> None:
    plugin1 = _create_sample_plugin(tmp_path / "p1", tfms=("net10.0",), include_bc=True)
    plugin2 = tmp_path / "p2" / "dotrack-plugin-extra"
    p2_tfm = plugin2 / "dotrack" / "net10.0"
    p2_tfm.mkdir(parents=True, exist_ok=True)
    (p2_tfm / "Dotrack.Plugin.Extra.dll").write_bytes(b"extra")
    # Duplicate assembly name should be deduplicated cleanly.
    (p2_tfm / "BouncyCastle.Cryptography.dll").write_bytes(b"dup")

    out_targets = tmp_path / "out" / "cotrim.targets"
    exit_code = slim.main(
        [
            "--emit-cotrim-targets",
            str(out_targets),
            "--target-tfm",
            "net10.0",
            "--exclude-from-single-file",
            str(plugin1),
            str(plugin2),
        ]
    )
    assert exit_code == 0
    xml = out_targets.read_text(encoding="utf-8")
    assert '<Reference Include="Dotrack.Plugin.Demo">' in xml
    assert '<Reference Include="Dotrack.Plugin.Extra">' in xml
    assert xml.count('<Reference Include="BouncyCastle.Cryptography">') == 1
    assert "<ExcludeFromSingleFile>true</ExcludeFromSingleFile>" in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Plugin.Demo" />' in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Plugin.Extra" />' in xml
    assert '<TrimmerRootAssembly Include="BouncyCastle.Cryptography" />' in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Abstractions" />' in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Core" />' in xml
    assert '<TrimmerRootAssembly Include="Dotrack.Plugins" />' in xml


def test_emit_cotrim_targets_without_exclude_and_missing_tfm(tmp_path: Path) -> None:
    plugin = _create_sample_plugin(tmp_path, tfms=("net10.0",), include_bc=False)
    out_targets = tmp_path / "cotrim.targets"
    slim.write_cotrim_targets(out_targets, [plugin], target_tfm="net10.0", exclude_from_single_file=False)
    xml = out_targets.read_text(encoding="utf-8")
    assert "<ExcludeFromSingleFile>" not in xml

    with pytest.raises(FileNotFoundError, match="net10.0"):
        slim.write_cotrim_targets(out_targets, [tmp_path / "missing"], target_tfm="net10.0")


def test_main_rejects_multiple_dirs_without_emit_cotrim_targets(tmp_path: Path) -> None:
    p1 = _create_sample_plugin(tmp_path / "a", tfms=("net10.0",), include_bc=False)
    p2 = _create_sample_plugin(tmp_path / "b", tfms=("net10.0",), include_bc=False)
    assert slim.main([str(p1), str(p2)]) == 2
