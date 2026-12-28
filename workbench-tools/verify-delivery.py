"""Check downloaded native-host artifacts against the exact qualification and product revisions."""

import argparse
import hashlib
import json
from pathlib import Path
import plistlib
import re
import sys
import zipfile


WINDOWS_CHECKS = frozenset("""
    toolchain inputs publish smoke-build standalone-runtime status-progress editor-and-pdf pdf-open
    live-property explorer-preview-registration typing-paint local-agent local-agent-page
    local-agent-objects local-agent-formatting local-agent-tables local-agent-pictures pinch-zoom
    gui-live-properties gui-agent-chat gui-workspace-color gui-workspace-toolbar
    gui-workspace-settings gui-workspace-panels make-pdf-fixture large-report-pdf
    native-cell-paragraph-styles nested-table-grid nested-cell-retained-borders
    nested-picture-insertion native-ime-editing large-report-input-to-tile gui-large-report-memory
    gui-pdf-progress gui-table-edge-drag gui-status-progress gui-tab-paint gui-tab-transfer
    gui-key-paint baseline-lookup gui-explorer-preview document-backup document-history
    document-recovery workspace shortcut-settings app-update local-agent-batch
    local-agent-conversation local-agent-review native-rich-clipboard gui-workspace-restart
    windows-update-helper unsigned-msix gui-startup-visibility startup-capabilities
""".split())


def require(value, message):
    if not value:
        raise ValueError(message)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def checksum(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def listed_file(root, relative):
    path = (root / relative).resolve()
    require(not Path(relative).is_absolute() and path.is_relative_to(root) and path.is_file(),
            f"unavailable package file: {relative}")
    return path


def check_host(root, revision, pins, system, architecture, native_name):
    require(read_json(root / "product-sources.json") == pins, f"{system} product inputs differ")
    manifest = read_json(root / "manifest.json")
    require((manifest["schemaVersion"], manifest["platform"], manifest["architecture"],
             manifest["declaredSourceRevision"]) == (1, system, architecture, revision),
            f"wrong {system} native host or build revision")
    files = manifest["files"]
    library = f"lib/{native_name}"
    require(manifest["artifact"] == {"path": library, "sha256": files[library]}, "native library record differs")
    for relative, expected in files.items():
        require(checksum(listed_file(root, relative)) == expected, f"{system} checksum differs: {relative}")
    return files


def windows(root, revision, pins):
    dll = "lib/rhwp_native_ffi.dll"
    files = check_host(root, revision, pins, "Windows", "x86_64", Path(dll).name)
    client = root / "client"
    evidence = client / "evidence"
    require(read_json(client / "product-sources.json") == pins, "WinUI product inputs differ")
    runner = read_json(evidence / "runner-exit.json")
    require(runner["exitCode"] == 0 and runner["buildRevision"] == revision,
            "Windows acceptance did not exit successfully for this build")
    acceptance = read_json(evidence / "acceptance.json")
    require(acceptance["source"] == revision and acceptance["status"] == "passed" and
            acceptance["hostPackageMatched"] is True, "Windows interactive acceptance did not pass")
    checks = acceptance["checks"]
    missing = sorted(WINDOWS_CHECKS - checks.keys())
    failed = sorted(name for name, result in checks.items() if result["status"] != "passed")
    require(not (missing or failed), f"Windows checks missing {missing}, failed {failed}")
    receipt = read_json(client / "build-receipt.json")
    exe = client / "Rhwp.WinUI.exe"
    digest = checksum(exe)
    require(receipt["sourceRevision"] == revision and receipt["sourceTree"] == acceptance["tree"] and
            receipt["nativeSha256"] == acceptance["nativeSha256"] == files[dll] and
            receipt["executableSha256"] == acceptance["executableSha256"] == digest and
            receipt["executableBytes"] == acceptance["executableBytes"] == exe.stat().st_size and
            (client / "Rhwp.WinUI.exe.sha256").read_text(encoding="ascii").split() == [digest, exe.name],
            "WinUI executable or native build receipt differs")
    msix = read_json(evidence / "unsigned-msix.json")
    metadata = read_json(client / "msix/install-manifest.json")
    name = msix["packageFile"]
    require(re.fullmatch(r"rhwp-winui-\d+\.\d+\.\d+\.\d+-x64\.unsigned\.msix", name) and
            metadata["file"] == name and metadata["name"] == "Rhwp.WinUI" and metadata["signed"] is False,
            "unsigned package identity differs")
    package = listed_file(client, f"msix/{name}")
    package_digest = checksum(package)
    require(msix["status"] == "passed" and msix["unsignedRejected"] is True and
            {".hwp", ".hwpx", ".pdf"} <= set(msix["fileTypes"]) and msix["nativeSha256"].lower() == files[dll] and
            msix["packageSha256"].lower() == metadata["sha256"].lower() == package_digest and
            msix["packageBytes"] == package.stat().st_size and
            (package.parent / (name + ".sha256")).read_text(encoding="utf-8-sig").split() ==
            [metadata["sha256"], name], "MSIX bytes, file associations or verification receipt differ")
    with zipfile.ZipFile(package) as archive:
        require("AppxSignature.p7x" not in archive.namelist() and archive.getinfo("Rhwp.WinUI.exe").file_size > 0,
                "unexpected MSIX signature or empty application executable")
        with archive.open("rhwp_native_ffi.dll") as source:
            require(hashlib.file_digest(source, "sha256").hexdigest() == files[dll], "MSIX native library differs")
    return {"executable": str(exe), "sha256": digest, "unsignedMsix": str(package),
            "msixSha256": package_digest, "checksPassed": len(checks)}


def macos(root, revision, pins):
    files = check_host(root, revision, pins, "Darwin", "aarch64", "librhwp_native_ffi.dylib")
    name = "RHWP-macOS.zip"
    require(name in files, "macOS package does not contain the AppKit application")
    app = root / name
    with zipfile.ZipFile(app) as archive:
        base = "RHWP.app/Contents/"
        info = plistlib.loads(archive.read(base + "Info.plist"))
        require(info["CFBundleIdentifier"] == "kr.rhwp.appkit" and info["CFBundleExecutable"] == "RhwpAppKit",
                "unexpected AppKit application identity")
        require(any("com.adobe.pdf" in entry.get("LSItemContentTypes", [])
                    for entry in info["CFBundleDocumentTypes"]), "AppKit PDF association is missing")
        executable = archive.getinfo(base + "MacOS/RhwpAppKit")
        require(executable.file_size > 0 and (executable.external_attr >> 16) & 0o111,
                "AppKit executable is missing or cannot be started after extraction")
        for member in ("Frameworks/librhwp_native_ffi.dylib", "Resources/RHWP.icns", "_CodeSignature/CodeResources"):
            require(archive.getinfo(base + member).file_size > 0, f"empty AppKit archive member {member}")
    return {"appArchive": str(app), "sha256": files[name]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--revision", required=True, help="full qualification build SHA")
    parser.add_argument("--pins", required=True, type=Path, help="product-sources.json from the qualification commit")
    parser.add_argument("--windows", type=Path, help="downloaded Windows artifact directory")
    parser.add_argument("--linux", type=Path, help="downloaded Linux artifact directory")
    parser.add_argument("--macos", type=Path, help="downloaded macOS artifact directory")
    args = parser.parse_args()
    if not (args.windows or args.linux or args.macos) or not re.fullmatch(r"[0-9a-f]{40}", args.revision):
        parser.error("provide a full qualification SHA and at least one downloaded platform directory")
    pins = read_json(args.pins)
    result = {"build": args.revision, "core": pins["core"], "app": pins["app"]}
    if args.windows:
        result["windows"] = windows(args.windows.resolve(), args.revision, pins)
    if args.linux:
        library = "librhwp_native_ffi.so"
        files = check_host(args.linux.resolve(), args.revision, pins, "Linux", "x86_64", library)
        result["linux"] = {"sha256": files[f"lib/{library}"]}
    if args.macos:
        result["macos"] = macos(args.macos.resolve(), args.revision, pins)
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (KeyError, OSError, TypeError, ValueError, zipfile.BadZipFile) as error:
        sys.exit(f"Delivery verification failed: {error}")
