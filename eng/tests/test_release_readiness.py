from __future__ import annotations

import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from eng import release_readiness


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "eng" / "release_readiness.py"


def build_version(minimum: str, sdk: str = "27.3") -> str:
    """What `vtool -show-build` writes for one architecture."""
    return (
        "Load command 10\n      cmd LC_BUILD_VERSION\n  cmdsize 32\n platform MACOS\n"
        f"    minos {minimum}\n      sdk {sdk}\n   ntools 1\n     tool LD\n  version 1267.0\n"
    )


class ReleaseReadinessTests(unittest.TestCase):
    def test_authoritative_header_contains_frozen_export_floor(self) -> None:
        header_exports = release_readiness.parse_header_exports(
            release_readiness.HEADER.read_text(encoding="utf-8")
        )
        frozen_exports = release_readiness.parse_frozen_exports(
            release_readiness.FROZEN_EXPORTS.read_text(encoding="utf-8")
        )

        self.assertTrue(frozen_exports)
        self.assertTrue(frozen_exports <= header_exports)
        self.assertIn("neoastra_app_retain", header_exports)
        self.assertIn("neoastra_stream_release", header_exports)

    def test_mobile_rids_name_their_library_kinds(self) -> None:
        self.assertEqual(release_readiness.SUPPORTED_RIDS["ios-arm64"], "libneoastra_native.a")
        self.assertEqual(release_readiness.SUPPORTED_RIDS["iossimulator-arm64"], "libneoastra_native.a")
        self.assertEqual(release_readiness.SUPPORTED_RIDS["android-arm64"], "libneoastra_native.so")
        self.assertEqual(release_readiness.SUPPORTED_RIDS["android-x64"], "libneoastra_native.so")

    def test_version_is_read_from_public_version_header(self) -> None:
        version = release_readiness.parse_version(
            release_readiness.VERSION_HEADER.read_text(encoding="utf-8")
        )

        # The pre-release ABI was intentionally reset to 1.0; release pairing is a separate gate.
        self.assertEqual({"major": 1, "minor": 0}, version)

    def test_version_parser_reads_explicit_numeric_components(self) -> None:
        for major, minor in ((1, 0), (1, 9), (12, 34)):
            with self.subTest(major=major, minor=minor):
                text = (
                    "#pragma once\n"
                    f"#define NEOASTRA_ABI_VERSION_MINOR\t{minor}\n"
                    f"#define NEOASTRA_ABI_VERSION_MAJOR {major}   \n"
                )
                self.assertEqual({"major": major, "minor": minor}, release_readiness.parse_version(text))

    def test_version_parser_rejects_missing_or_malformed_components(self) -> None:
        for text in (
            "",
            "#define NEOASTRA_ABI_VERSION_MAJOR 1\n",
            "#define NEOASTRA_ABI_VERSION_MINOR 0\n",
            "#define NEOASTRA_ABI_VERSION_MAJOR -1\n#define NEOASTRA_ABI_VERSION_MINOR 0\n",
            "#define NEOASTRA_ABI_VERSION_MAJOR 1\n#define NEOASTRA_ABI_VERSION_MINOR invalid\n",
        ):
            with self.subTest(text=text), self.assertRaises(ValueError):
                release_readiness.parse_version(text)

    def test_checksum_manifest_is_sorted_and_does_not_hash_itself(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            directory = Path(temporary_directory)
            (directory / "nested").mkdir()
            (directory / "z.txt").write_bytes(b"z")
            (directory / "nested" / "a.txt").write_bytes(b"a")

            manifest = release_readiness.write_checksums(directory)
            lines = manifest.read_text(encoding="utf-8").splitlines()

            self.assertEqual(
                [
                    f"{hashlib.sha256(b'a').hexdigest()}  nested/a.txt",
                    f"{hashlib.sha256(b'z').hexdigest()}  z.txt",
                ],
                lines,
            )

    def test_checksum_command_fails_when_artifacts_are_missing(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            result = subprocess.run(
                [sys.executable, str(SCRIPT), "checksums", "--directory", temporary_directory],
                cwd=ROOT,
                text=True,
                capture_output=True,
            )

        self.assertEqual(1, result.returncode)
        self.assertIn("No release-readiness artifacts were found", result.stderr)

    def test_native_command_fails_when_built_binary_is_missing(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            directory = Path(temporary_directory)
            result = subprocess.run(
                [
                    sys.executable,
                    str(SCRIPT),
                    "native",
                    "--rid",
                    "win-x64",
                    "--binary",
                    str(directory / "neoastra_native.dll"),
                    "--runtime-binary",
                    str(directory / "runtime" / "neoastra_native.dll"),
                    "--output",
                    str(directory / "readiness"),
                ],
                cwd=ROOT,
                text=True,
                capture_output=True,
            )

        self.assertEqual(1, result.returncode)
        self.assertIn("Required built native binary was not found", result.stderr)

    def test_macos_library_must_have_the_documented_minimum_version(self) -> None:
        def verify(rid: str, output: str) -> None:
            with (
                mock.patch.object(release_readiness, "find_tool", return_value="vtool"),
                mock.patch.object(release_readiness, "run_capture", return_value=output),
            ):
                release_readiness.verify_macos_minimum_version(rid, Path("libneoastra_native.dylib"))

        verify("osx-x64", build_version("15.0"))
        verify("osx-arm64", build_version("26.0"))
        for rid, output in (
            ("osx-arm64", build_version("27.0")),
            ("osx-arm64", build_version("15.0")),
            ("osx-x64", build_version("26.0")),
            # Every architecture of a universal library counts.
            ("osx-arm64", build_version("26.0") + build_version("27.0")),
            # The version of the SDK is not the minimum.
            ("osx-arm64", build_version("27.0", sdk="26.0")),
            ("osx-arm64", ""),
        ):
            with self.subTest(rid=rid, output=output), self.assertRaisesRegex(RuntimeError, "minimum macOS version"):
                verify(rid, output)

    def test_macos_presets_and_documentation_name_the_same_minimum_versions(self) -> None:
        presets = {
            preset["name"]: preset
            for preset in json.loads((ROOT / "CMakePresets.json").read_text(encoding="utf-8"))["configurePresets"]
        }

        def deployment_target(name: str) -> str | None:
            preset = presets[name]
            target = preset.get("cacheVariables", {}).get("CMAKE_OSX_DEPLOYMENT_TARGET")
            return target or (deployment_target(preset["inherits"]) if "inherits" in preset else None)

        support = (ROOT / "doc" / "platform-support.md").read_text(encoding="utf-8")
        for rid, architecture in (("osx-x64", "x64"), ("osx-arm64", "arm64")):
            minimum = release_readiness.MACOS_MINIMUM_VERSIONS[rid]
            for configuration in ("debug", "release"):
                with self.subTest(rid=rid, configuration=configuration):
                    self.assertEqual(minimum, deployment_target(f"macos-{architecture}-{configuration}"))
            with self.subTest(rid=rid, document="platform-support.md"):
                self.assertRegex(support, rf"(?m)^\| macOS {minimum.removesuffix('.0')} or later \| \w+ / `{rid}` \|")

    @unittest.skipUnless(sys.platform == "darwin", "vtool comes with the developer tools of macOS")
    def test_shipped_macos_libraries_have_the_documented_minimum_version(self) -> None:
        for rid in release_readiness.MACOS_MINIMUM_VERSIONS:
            with self.subTest(rid=rid):
                release_readiness.verify_macos_minimum_version(
                    rid, ROOT / "src" / "NeoAstra.Core" / "runtimes" / rid / "native" / release_readiness.SUPPORTED_RIDS[rid]
                )

    @unittest.skipIf(sys.platform == "win32", "Creating symlinks is not generally permitted on Windows")
    def test_absolute_path_preserves_symlink_name(self) -> None:
        with tempfile.TemporaryDirectory() as temporary_directory:
            directory = Path(temporary_directory)
            versioned = directory / "libneoastra_native.so.0.1.0"
            versioned.touch()
            symbolic = directory / "libneoastra_native.so"
            symbolic.symlink_to(versioned.name)

            self.assertEqual("libneoastra_native.so", release_readiness.absolute_path(symbolic).name)
            self.assertEqual("libneoastra_native.so.0.1.0", symbolic.resolve().name)


if __name__ == "__main__":
    unittest.main()
