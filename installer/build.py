"""Developer build only. Customer PCs need neither Go nor the .NET SDK."""
import argparse
from datetime import datetime, timezone
import json
import logging
import os
from pathlib import Path
import shutil
import subprocess
import sys
import urllib.request
import hashlib
import zipfile

BASE = Path(__file__).resolve().parent
ARTIFACTS = BASE / "artifacts"


def run(args, cwd):
    logging.info("Running %s", Path(str(args[0])).name)
    subprocess.run([str(x) for x in args], cwd=cwd, check=True)


def notices(go):
    # The module graph also contains unused tooling dependencies without a Dir.
    # Attribute modules actually compiled into this helper instead.
    raw = subprocess.check_output([go, "list", "-deps", "-f", "{{with .Module}}{{.Path}}|{{.Version}}|{{.Dir}}{{end}}", "."], cwd=BASE / "network-gateway", text=True, encoding="utf-8")
    modules = []
    for line in sorted(set(raw.splitlines())):
        if not line.strip():
            continue
        name, version, directory = line.split("|", 2)
        if version:
            modules.append({"Path": name, "Version": version, "Dir": directory})
    sections = ["Claudome - bundled gateway dependency notices\n\n"
                "Project code is MIT. Third-party licenses below retain their own terms.\n"
                "Cage was studied as a design reference; its code is not included.\n"]
    goroot = Path(subprocess.check_output([go, "env", "GOROOT"], text=True).strip())
    sections.append("Go runtime\n" + (goroot / "LICENSE").read_text(encoding="utf-8"))
    inventory = []
    for module in modules:
        if module.get("Main"):
            continue
        directory = Path(module["Dir"])
        licenses = sorted({p for p in directory.iterdir() if p.is_file() and p.name.upper().split(".")[0] in {"LICENSE", "LICENCE", "COPYING", "NOTICE", "COPYRIGHT"}})
        if not licenses:
            raise RuntimeError("Missing license: " + module["Path"])
        sections.append("\n\n=== " + module["Path"] + " " + module["Version"] + " ===\n")
        for file in licenses:
            sections.append("\n" + file.name + "\n" + file.read_text(encoding="utf-8"))
        inventory.append({"module": module["Path"], "version": module["Version"], "licenses": [p.name for p in licenses]})
    (ARTIFACTS / "Gateway-THIRD-PARTY-NOTICES.txt").write_text("\n".join(sections), encoding="utf-8")
    (ARTIFACTS / "gateway-dependencies.json").write_text(json.dumps(inventory, indent=2), encoding="utf-8")


def guest_network(dotnet):
    destination = ARTIFACTS / "wintun"
    destination.mkdir(exist_ok=True)
    archive = ARTIFACTS / "wintun-0.14.1.zip"
    if not archive.exists():
        with urllib.request.urlopen("https://www.wintun.net/builds/wintun-0.14.1.zip", timeout=60) as response:
            archive.write_bytes(response.read())
    if hashlib.sha256(archive.read_bytes()).hexdigest() != "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51":
        raise RuntimeError("Official Wintun archive SHA-256 mismatch")
    with zipfile.ZipFile(archive) as content:
        (destination / "wintun.dll").write_bytes(content.read("wintun/bin/amd64/wintun.dll"))
        (destination / "LICENSE.txt").write_bytes(content.read("wintun/LICENSE.txt"))
    run([dotnet, "publish", BASE / "GuestNetwork" / "GuestNetwork.csproj", "-c", "Release", "--nologo", "-o", ARTIFACTS / "guest-network"], BASE)
    shutil.copy2(ARTIFACTS / "guest-network" / "ClaudomeGuestNetwork.exe", ARTIFACTS / "ClaudomeGuestNetwork.exe")
    with (ARTIFACTS / "Gateway-THIRD-PARTY-NOTICES.txt").open("a", encoding="utf-8") as output:
        output.write("\n\n=== Official unmodified Wintun 0.14.1 signed binary ===\n")
        output.write((destination / "LICENSE.txt").read_text(encoding="utf-8"))


def shared_drive(dotnet):
    """Pinned upstream, unmodified signed installer; no host driver installation."""
    dep = ARTIFACTS / "shared-drive"
    dep.mkdir(exist_ok=True)
    msi = dep / "winfsp-2.1.25156.msi"
    expected = "073a70e00f77423e34bed98b86e600def93393ba5822204fac57a29324db9f7a"
    if not msi.exists():
        run(["curl.exe", "--noproxy", "*", "-fLsS", "--connect-timeout", "10", "--max-time", "90",
             "https://github.com/winfsp/winfsp/releases/download/v2.1/" + msi.name, "-o", msi], BASE)
    if hashlib.sha256(msi.read_bytes()).hexdigest() != expected:
        raise RuntimeError("WinFsp upstream installer SHA-256 mismatch")
    pwsh = shutil.which("pwsh")
    if not pwsh:
        raise RuntimeError("PowerShell 7 is required to verify the dependency signature")
    env = dict(os.environ, CLAUDOME_DEPENDENCY=str(msi))
    subprocess.run([pwsh,"-NoLogo","-NoProfile","-Command",
        "$s=Get-AuthenticodeSignature -LiteralPath $env:CLAUDOME_DEPENDENCY; if($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'NAVIMATICS LLC'){exit 1}"],env=env,check=True)
    reference = dep / "winfsp-msil.dll"
    if not reference.exists():
        sdk = dep / "sdk"
        sdk.mkdir(exist_ok=True)
        result = subprocess.run(["msiexec.exe", "/a", str(msi), "/qn", "TARGETDIR="+str(sdk)])
        if result.returncode not in (0,3010):
            raise RuntimeError("WinFsp administrative extraction failed")
        shutil.copy2(next(sdk.rglob("winfsp-msil.dll")), reference)
    run([dotnet,"publish",BASE / "GuestDrive" / "GuestDrive.csproj","-c","Release","--nologo","-o",dep / "guest"],BASE)
    license_path = BASE / "Shared" / "WinFsp-LICENSE.txt"
    with (ARTIFACTS / "Gateway-THIRD-PARTY-NOTICES.txt").open("a",encoding="utf-8") as output:
        output.write("\n\n=== WinFsp 2.1.25156 (unmodified installer / FLOSS linking exception) ===\n")
        output.write("WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\nhttps://github.com/winfsp/winfsp\n")
        output.write(license_path.read_text(encoding="utf-8"))
    (dep / "dependency.json").write_text(json.dumps({"name":msi.name,"version":"2.1.25156","sha256":expected,
        "source":"https://github.com/winfsp/winfsp/releases/tag/v2.1","signature":"NAVIMATICS LLC / Valid",
        "license":"GPLv3 + FLOSS exception; Claudome MIT; unmodified installer", "hostDriverInstalled":False},indent=2),encoding="utf-8")


def desktop_notices(project, obj_dir):
    assets = json.loads((obj_dir / "project.assets.json").read_text(encoding="utf-8"))
    roots = [Path(p) for p in assets["packageFolders"]]
    dependencies = {}
    for framework in assets["project"]["frameworks"].values():
        for item in framework.get("downloadDependencies", []):
            if item["name"].lower() in {"microsoft.netcore.app.runtime.win-x64", "microsoft.windowsdesktop.app.runtime.win-x64"}:
                version = item["version"].strip("[]").split(",")[0].strip()
                dependencies[item["name"]] = (item["name"].lower() + "/" + version, version)
    if len(dependencies) != 2:
        raise RuntimeError("Cannot identify both actual .NET runtime packs for license collection")
    notices_path = ARTIFACTS / "Gateway-THIRD-PARTY-NOTICES.txt"
    with notices_path.open("a", encoding="utf-8") as output:
        for name, (relative, version) in dependencies.items():
            directory = next((p / relative for p in roots if (p / relative).is_dir()), None)
            if directory is None:
                raise RuntimeError("Missing runtime license directory: " + name)
            files = [p for p in directory.iterdir() if p.is_file() and (p.name.upper().split(".")[0] == "LICENSE" or "NOTICES" in p.name.upper())]
            if not files:
                raise RuntimeError("Missing runtime license: " + name)
            output.write("\n\n=== " + name + " " + version + " ===\n")
            for file in files:
                output.write(file.read_text(encoding="utf-8-sig"))
        license_file = ARTIFACTS / "YamlDotNet-18.1.0-LICENSE.txt"
        if not license_file.exists():
            with urllib.request.urlopen("https://raw.githubusercontent.com/aaubry/YamlDotNet/v18.1.0/LICENSE.txt", timeout=30) as response:
                data = response.read(32769)
            if len(data) > 32768 or b"Antoine Aubry" not in data or b"Permission is hereby granted" not in data:
                raise RuntimeError("YamlDotNet upstream license could not be verified")
            license_file.write_bytes(data)
        output.write("\n\n=== YamlDotNet 18.1.0 ===\n" + license_file.read_text(encoding="utf-8"))


def verify_published_zip(zip_path: Path, expected_product: str, expected_version: str, expected_files: list[str], publish_dir: Path, temp_root: Path):
    verify_dir = temp_root / ("verify-" + zip_path.stem)
    if verify_dir.exists():
        shutil.rmtree(verify_dir)
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            actual_entries = sorted(info.filename for info in zf.infolist() if not info.is_dir())
            expected_entries = sorted(expected_files)
            if actual_entries != expected_entries:
                raise RuntimeError(f"ZIP entry set mismatch: actual={actual_entries}, expected={expected_entries}")
            zf.extractall(verify_dir)
        for rel in expected_entries:
            extracted = verify_dir / rel
            source = publish_dir / rel
            if not extracted.is_file() or not source.is_file():
                raise RuntimeError(f"Missing release file '{rel}' during ZIP verification")
            if hashlib.sha256(extracted.read_bytes()).hexdigest() != hashlib.sha256(source.read_bytes()).hexdigest():
                raise RuntimeError(f"SHA-256 mismatch between ZIP and publish output for '{rel}'")
        exe_path = verify_dir / "Claudome.exe"
        ps_cmd = (
            "$vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($env:CHECK_EXE); "
            "Write-Output ($vi.ProductName + '|' + $vi.FileVersion + '|' + $vi.ProductVersion)"
        )
        env = dict(os.environ, CHECK_EXE=str(exe_path))
        meta = subprocess.check_output([shutil.which("pwsh") or "pwsh", "-NoLogo", "-NoProfile", "-Command", ps_cmd], env=env, text=True, encoding="utf-8").strip()
        product_name, file_version, product_version = meta.split("|", 2)
        if product_name != expected_product:
            raise RuntimeError(f"Unexpected ProductName '{product_name}', expected '{expected_product}'")
        if not file_version.startswith(expected_version + ".") and not product_version.startswith(expected_version):
            raise RuntimeError(f"Unexpected version '{file_version}' / '{product_version}', expected '{expected_version}'")
    finally:
        if verify_dir.exists():
            shutil.rmtree(verify_dir, ignore_errors=True)


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--dotnet", default=shutil.which("dotnet"))
    parser.add_argument("--go", default=shutil.which("go"))
    parser.add_argument("--edition", choices=["standard", "hyperv"], default="standard")
    parser.add_argument("--version", default=None)
    parser.add_argument("--test", action="store_true")
    parser.add_argument("--ui-test", action="store_true", help="Render WPF and run synthetic UI scenarios without VM actions")
    parser.add_argument("--publish", action="store_true")
    args = parser.parse_args()
    edition = args.edition
    version = args.version or ("0.5.2" if edition == "hyperv" else "0.4.10")
    edition_props = [f"-p:ClaudomeEdition={edition}", f"-p:Version={version}"]
    is_hyperv = edition == "hyperv"
    edition_artifacts = ARTIFACTS / "hyperv" if is_hyperv else ARTIFACTS
    edition_artifacts.mkdir(parents=True, exist_ok=True)
    ARTIFACTS.mkdir(exist_ok=True)
    logging.basicConfig(level=logging.INFO, handlers=[logging.FileHandler(edition_artifacts / "build.log", encoding="utf-8"), logging.StreamHandler()])
    try:
        if os.name != "nt" or not args.go or not args.dotnet:
            raise RuntimeError("Windows developer build needs Go and .NET 10 SDK. Specify --go / --dotnet if they are not on PATH.")
        gateway = BASE / "network-gateway"
        if args.test:
            run([args.go, "test", "./...", "-count=1"], gateway)
        run([args.go, "build", "-trimpath", "-buildvcs=false", "-ldflags=-s -w", "-o", ARTIFACTS / "ClaudeNetworkGateway.exe", "."], gateway)
        run([args.go, "build", "-trimpath", "-buildvcs=false", "-ldflags=-s -w -H=windowsgui",
             "-o", ARTIFACTS / "ClaudomeClipboardLauncher.exe", "./cmd/clipboard-launcher"], gateway)
        notices(args.go)
        guest_network(args.dotnet)
        if is_hyperv:
            shared_drive(args.dotnet)
        project = BASE / "ClaudeSetup" / "ClaudeSetup.csproj"
        run([args.dotnet, "restore", project, *edition_props, "--nologo"], BASE)
        obj_dir = (ARTIFACTS / "build" / "hyperv" / "obj" / "ClaudeSetup") if is_hyperv else (project.parent / "obj")
        desktop_notices(project, obj_dir)
        run([args.dotnet, "build", project, "-c", "Release", *edition_props, "--nologo"], BASE)
        executable = (ARTIFACTS / "build" / "hyperv" / "bin" / "ClaudeSetup" / "Release" / "net10.0-windows" / "win-x64" / "Claudome.exe") if is_hyperv else (BASE / "ClaudeSetup" / "bin" / "Release" / "net10.0-windows" / "win-x64" / "Claudome.exe")
        tests_out = edition_artifacts / "tests"
        ui_tests_out = edition_artifacts / "ui-tests"
        if args.test:
            run([executable, "--self-test", tests_out], BASE)
            self_report = json.loads((tests_out / "installer-tests.json").read_text(encoding="utf-8"))
            if self_report.get("failed", 1) != 0:
                raise RuntimeError("Desktop self-tests reported failures")
            pwsh = shutil.which("pwsh")
            if not pwsh:
                raise RuntimeError("Developer offline PowerShell fixtures require PowerShell 7")
            for name in ("RegionRetry", "HyperVPolicy", "InteractivePlan", "GuestSource", "ReleaseReview", "HyperVRecovery", "HyperVDiskExpansion", "HyperVGpuAndResources", "HyperVInitialization", "GuestBridge", "SharedDriveInstall", "Alignment", "Experience"):
                fixture_args = ["-ProjectAssetsPath", obj_dir / "project.assets.json"] if name == "Experience" else []
                run([pwsh, "-NoLogo", "-NoProfile", "-File", BASE / "tests" / (name + ".Tests.ps1"), "-OutputDirectory", tests_out, *fixture_args], BASE)
            run([sys.executable, BASE / "tests" / "VBoxCliContract.py", "--output-directory", tests_out], BASE)
        if args.ui_test:
            run([executable, "--preview", ui_tests_out], BASE)
            report = json.loads((ui_tests_out / "customer-feedback-ui-tests.json").read_text(encoding="utf-8"))
            if report["failed"]:
                raise RuntimeError("WPF UI regression tests failed")
        if args.publish:
            publish_dir = edition_artifacts / ("Claudome-HyperV-publish" if is_hyperv else "Claudome-publish")
            if publish_dir.exists():
                shutil.rmtree(publish_dir)
            run([args.dotnet, "publish", project, "-c", "Release", "--no-restore", *edition_props, "--nologo", "-o", publish_dir], BASE)
            shutil.copy2(ARTIFACTS / "Gateway-THIRD-PARTY-NOTICES.txt", publish_dir)
            shutil.copy2(BASE.parent / "LICENSE", publish_dir / "PROJECT-LICENSE.txt")
            quickstart_name = "快速开始-HyperV.txt" if is_hyperv else "快速开始.txt"
            shutil.copy2(BASE / quickstart_name, publish_dir / quickstart_name)
            pkg_prefix = "Claudome-HyperV" if is_hyperv else "Claudome"
            zip_name = f"Claudome-{version}.zip" if is_hyperv else f"{pkg_prefix}_{version}_win-x64.zip"
            zip_path = edition_artifacts / zip_name
            symbols_dir = edition_artifacts / "symbols"
            if symbols_dir.exists():
                shutil.rmtree(symbols_dir)
            pdb_files = sorted(publish_dir.glob("*.pdb"))
            if pdb_files:
                symbols_dir.mkdir(parents=True, exist_ok=True)
                for pdb in pdb_files:
                    shutil.copy2(pdb, symbols_dir / pdb.name)
            release_files = ["Claudome.exe", "Gateway-THIRD-PARTY-NOTICES.txt", "PROJECT-LICENSE.txt", quickstart_name]
            with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
                for rel in release_files:
                    src = publish_dir / rel
                    if not src.is_file():
                        raise RuntimeError(f"Missing release file in publish directory: {rel}")
                    zf.write(src, rel)
            zip_sha = hashlib.sha256(zip_path.read_bytes()).hexdigest().lower()
            exe_sha = hashlib.sha256((publish_dir / "Claudome.exe").read_bytes()).hexdigest().lower()
            (edition_artifacts / "SHA256SUMS.txt").write_text(
                f"{zip_sha}  {zip_name}\n{exe_sha}  Claudome.exe\n",
                encoding="utf-8",
            )
            if is_hyperv:
                manifest = {
                    "version": version,
                    "tag": f"hyperv-v{version}",
                    "zipName": zip_name,
                    "zipSha256": zip_sha,
                    "exeSha256": exe_sha,
                    "notes": f"Claudome Hyper-V v{version} (Windows 11 x64)",
                    "publishedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                    "channel": "hyperv",
                }
                (edition_artifacts / "hyperv-latest.json").write_text(
                    json.dumps(manifest, indent=2, ensure_ascii=False) + "\n",
                    encoding="utf-8",
                )
            verify_published_zip(
                zip_path,
                "Claudome Hyper-V" if is_hyperv else "Claudome",
                version,
                release_files,
                publish_dir,
                edition_artifacts,
            )
            setup_exe_sha = None
            setup_exe_path = None
            if is_hyperv:
                payload_dir = edition_artifacts / "setup-payload"
                if payload_dir.exists():
                    shutil.rmtree(payload_dir)
                payload_dir.mkdir(parents=True, exist_ok=True)
                shutil.copy2(zip_path, payload_dir / "payload.zip")
                payload_meta = {
                    "Version": version,
                    "Channel": "hyperv",
                    "ProductName": "Claudome Hyper-V",
                    "ZipName": zip_name,
                    "ZipSha256": zip_sha,
                    "ExeSha256": exe_sha,
                    "ReleaseFiles": release_files,
                }
                (payload_dir / "payload-metadata.json").write_text(
                    json.dumps(payload_meta, indent=2, ensure_ascii=False) + "\n",
                    encoding="utf-8",
                )
                installer_proj = BASE / "Claudome.Installer" / "Claudome.Installer.csproj"
                setup_publish_dir = edition_artifacts / "Claudome-Setup-publish"
                if setup_publish_dir.exists():
                    shutil.rmtree(setup_publish_dir)
                run([
                    args.dotnet, "publish", installer_proj, "-c", "Release",
                    *edition_props,
                    f"-p:SetupPayloadZip={payload_dir / 'payload.zip'}",
                    f"-p:SetupPayloadMeta={payload_dir / 'payload-metadata.json'}",
                    "--nologo", "-o", setup_publish_dir,
                ], BASE)
                setup_exe_path = edition_artifacts / f"Claudome-Setup-{version}.exe"
                shutil.copy2(setup_publish_dir / "Claudome-Setup.exe", setup_exe_path)
                setup_exe_sha = hashlib.sha256(setup_exe_path.read_bytes()).hexdigest().lower()
                # Verify Claudome-Setup.exe embedded payload matches published ZIP and EXE byte-for-byte.
                inspect_out = edition_artifacts / "setup-payload-inspect.json"
                run([setup_exe_path, "--inspect-payload", inspect_out], BASE)
                inspected = json.loads(inspect_out.read_text(encoding="utf-8"))
                if not inspected.get("zipMatch") or inspected.get("liveZipSha256") != zip_sha or inspected.get("ExeSha256") != exe_sha:
                    raise RuntimeError(f"Claudome-Setup.exe embedded payload mismatch: {inspected}")
                (edition_artifacts / "SHA256SUMS.txt").write_text(
                    f"{zip_sha}  {zip_name}\n{exe_sha}  Claudome.exe\n{setup_exe_sha}  Claudome-Setup.exe\n",
                    encoding="utf-8",
                )
                logging.info("Published verified setup installer: %s (%s)", setup_exe_path, setup_exe_sha)
            logging.info("Published verified package: %s (%s)", zip_path, zip_sha)
        logging.info("Build complete. Live boundary checks are required before VM start; physical VM acceptance has not been run.")
        return 0
    except Exception:
        logging.exception("Build failed")
        return 1


if __name__ == "__main__":
    sys.exit(main())
