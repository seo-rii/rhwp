"""Pin a product stack and verify the inputs in the qualification checkout."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tomllib


ROOT = Path(__file__).resolve().parents[1]
PINS = ROOT / "workbench-tools/product-sources.json"
PROFILE = {"lto": "thin", "codegen-units": 16}
INPUTS = (
    "apps/AppKit", "apps/Gtk", "apps/Shared", "apps/WinUI", "apps/WinUI.Smoke", "bindings/Native", "bindings/csharp",
    "bindings/swift", "build.rs", "crates", "data", "src", "template", "ttfs", "vendor",
    "Cargo.lock", "assets/font-rules", "assets/fonts", "assets/native-skia", "assets/logo",
    "rhwp-desk/icons", "LICENSE", "THIRD_PARTY.md",
    "THIRD_PARTY_LICENSES.md", "licenses", "samples", "tests/fixtures",
    "pdf/hwp_table_test-hwp-2020.pdf", "saved/blank2010.hwp",
)


def git(*args):
    return subprocess.check_output(
        ["git", "-c", "gc.auto=0", "-c", "maintenance.auto=false", *args],
        cwd=ROOT, text=True, encoding="utf-8",
    ).strip()


def object_id(revision):
    return git("rev-parse", "--verify", "--end-of-options", revision)


def cargo_definition(revision, *, qualification):
    cargo = tomllib.loads(git("show", f"{revision}:Cargo.toml"))
    profile = cargo["profile"]["release"]
    if qualification and any(profile.get(key) != value for key, value in PROFILE.items()):
        raise ValueError(f"unexpected qualification release profile: {profile}")
    profile.update(PROFILE)
    canonical = json.dumps(cargo, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    return hashlib.sha256(canonical.encode()).hexdigest()


def generate(core, app):
    core = object_id(f"{core}^{{commit}}")
    app = object_id(f"{app}^{{commit}}")
    git("merge-base", "--is-ancestor", core, app)
    return {
        "core": core, "app": app,
        "appTree": object_id(f"{app}^{{tree}}"), "coreTree": object_id(f"{core}^{{tree}}"),
        "inputs": {path: object_id(f"{app}:{path}") for path in INPUTS},
        "cargoDefinitionSha256": cargo_definition(app, qualification=False),
        "releaseProfile": PROFILE,
    }


def verify(pins, revision):
    actual = object_id("HEAD^{commit}")
    if revision and actual != revision:
        raise ValueError(f"checkout {actual} differs from requested build {revision}")
    for field in ("app", "core", "appTree", "coreTree"):
        if not re.fullmatch(r"[0-9a-f]{40}", pins[field]):
            raise ValueError(f"invalid {field} reference")
    if set(pins["inputs"]) != set(INPUTS) or pins["releaseProfile"] != PROFILE:
        raise ValueError("product input list or qualification release profile is incomplete")
    different = [path for path, expected in pins["inputs"].items()
                 if object_id(f"HEAD:{path}") != expected]
    if different:
        raise ValueError("qualification differs from the product in " + ", ".join(different))
    if cargo_definition("HEAD", qualification=True) != pins["cargoDefinitionSha256"]:
        raise ValueError("qualification Cargo.toml differs outside the declared release profile")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    make = commands.add_parser("generate")
    make.add_argument("--core", required=True)
    make.add_argument("--app", required=True)
    make.add_argument("--output", type=Path, default=PINS)
    check = commands.add_parser("verify")
    check.add_argument("--pins", type=Path, default=PINS)
    check.add_argument("--revision")
    args = parser.parse_args()
    if args.command == "generate":
        pins = generate(args.core, args.app)
        verify(pins, None)
        args.output.write_text(json.dumps(pins, indent=2) + "\n", encoding="utf-8")
    else:
        verify(json.loads(args.pins.read_text(encoding="utf-8")), args.revision)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (KeyError, OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Product source check failed: {error}")
