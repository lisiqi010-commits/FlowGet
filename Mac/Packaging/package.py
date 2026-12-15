"""Produce a self-contained FlowGet.app zip on Windows or macOS using only Python and dotnet."""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET
import zipfile


ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "Mac/FlowGet.Mac.csproj"
VERSION = ET.parse(PROJECT).findtext("./PropertyGroup/Version")
APP = "FlowGet.app"
HOST = "FlowGet"
CHROME_ID = "lbflpgcmdfbicidccodbanjedapdiaab"
CPU = {"osx-arm64": 0x0100000C, "osx-x64": 0x01000007}
DARWIN = sys.platform == "darwin"


def require(value, message):
    if not value:
        raise RuntimeError(message)


def icon():
    """Use original sailboat PNGs from the project, including its 256px ICO rendition."""
    ico = (ROOT / "Assets/FlowGet.ico").read_bytes()
    images = {}
    for i in range(struct.unpack_from("<H", ico, 4)[0]):
        width, size, offset = struct.unpack_from("<B7xII", ico, 6 + i * 16)
        images[width or 256] = ico[offset:offset + size]
    images[128] = (ROOT / "Assets/logo.png").read_bytes()
    body = bytearray()
    for kind, dimension in [(b"icp4", 16), (b"icp5", 32), (b"icp6", 64),
                            (b"ic07", 128), (b"ic08", 256),
                            (b"ic11", 32), (b"ic12", 64), (b"ic13", 256)]:
        png = images[dimension]
        require(png.startswith(b"\x89PNG") and struct.unpack_from(">II", png, 16) == (dimension, dimension),
                f"Missing {dimension}px PNG for the macOS icon")
        body += struct.pack(">4sI", kind, len(png) + 8) + png
    return struct.pack(">4sI", b"icns", len(body) + 8) + body


def extension(resources):
    src = ROOT / "Chrome"
    dest = resources / "Chrome"
    dest.mkdir()
    manifest = json.loads((src / "manifest.json").read_text("utf-8-sig"))
    digest = hashlib.sha256(base64.b64decode(manifest["key"])).hexdigest()
    identifier = "".join(chr(97 + int(char, 16)) for char in digest[:32])
    require(identifier == CHROME_ID and VERSION == manifest["version"], "Chrome ID/version mismatch")
    for name in ("manifest.json", "popup.html", "popup.css", "popup.js", "media.js", "bridge.js",
                 "worker.js", "watch.js", *manifest["icons"].values()):
        if Path(name).name != name:
            raise ValueError("Chrome resources must be files")
        shutil.copyfile(src / name, dest / name)


def check_architecture(path, rid):
    """Check thin and universal Mach-O files, even on Windows."""
    with path.open("rb") as f:
        header = f.read(8)
        if header[:4] == b"\xcf\xfa\xed\xfe":
            cpus = {int.from_bytes(header[4:], "little")}
        elif header[:4] in (b"\xca\xfe\xba\xbe", b"\xca\xfe\xba\xbf"):
            count = int.from_bytes(header[4:], "big")
            require(0 < count <= 16, "Invalid universal Mach-O")
            size = 20 if header[3] == 0xBE else 32
            cpus = {int.from_bytes(f.read(size)[:4], "big") for _ in range(count)}
        else:
            raise RuntimeError(f"Expected Mach-O at {path}")
        require(CPU[rid] in cpus, f"Missing {rid} code in {path}")


def assemble(stage, rid, args):
    app = stage / APP
    contents = app / "Contents"
    macos = contents / "MacOS"
    resources = contents / "Resources"
    resources.mkdir(parents=True)
    cmd = [args.dotnet, "publish", PROJECT, "-c", "Release", "-r", rid, "--self-contained", "true",
           "-p:DebugType=None", "-p:DebugSymbols=false", "-p:PublishSingleFile=true", "-o", macos]
    if args.no_restore:
        cmd += ["--no-restore"]
    subprocess.run(cmd, cwd=ROOT, check=True)
    # macOS validates every nested executable under Contents/MacOS. Managed
    # libraries must reside in the host bundle rather than beside the host.
    for name in (HOST, "libAvaloniaNative.dylib", "libHarfBuzzSharp.dylib", "libSkiaSharp.dylib"):
        require((macos / name).is_file(), f"Missing self-contained component {name}")
    require(not any(macos.rglob("*.dll")), "Unexpected loose managed assembly in Contents/MacOS")
    nested = sorted(path for path in macos.rglob("*") if path.is_file() and
                    (path.suffix == ".dylib" or path.name == "createdump"))
    for binary in [macos / HOST, *nested]:
        check_architecture(binary, rid)
        binary.chmod(0o755)
    info = {
        "CFBundleDevelopmentRegion": "zh_CN", "CFBundleDisplayName": "轻舟下载",
        "CFBundleName": HOST, "CFBundleExecutable": HOST, "CFBundleIdentifier": "com.flowget.desktop",
        "CFBundleIconFile": "FlowGet.icns", "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundlePackageType": "APPL", "CFBundleVersion": VERSION, "CFBundleShortVersionString": VERSION,
        "LSMinimumSystemVersion": "14.0", "LSApplicationCategoryType": "public.app-category.utilities",
        "NSHighResolutionCapable": True, "NSPrincipalClass": "NSApplication",
        "NSDownloadsFolderUsageDescription": "轻舟下载需要将你选择的文件保存到下载文件夹。",
    }
    (contents / "Info.plist").write_bytes(plistlib.dumps(info))
    (resources / "FlowGet.icns").write_bytes(icon())
    extension(resources)
    shutil.copyfile(ROOT / "Mac/README.md", stage / "安装说明.txt")
    if DARWIN:
        for target in [*nested, app]:
            subprocess.run(["/usr/bin/codesign", "--force", "--sign", "-", "--timestamp=none", target], check=True)
        verify_signature(app)
    else:
        print("Cross-build only. Ad hoc signing and launch tests require macOS.")


def verify_signature(app):
    subprocess.run(["/usr/bin/codesign", "--verify", "--deep", "--strict", "--verbose=2", app], check=True)


def zip_app(stage, target):
    with zipfile.ZipFile(target, "w") as archive:
        for path in sorted(stage.rglob("*")):
            if not path.is_file():
                continue
            require(not path.is_symlink(), f"Unexpected symlink {path}")
            relative = path.relative_to(stage).as_posix()
            item = zipfile.ZipInfo(relative, date_time=(2000, 1, 1, 0, 0, 0))
            item.create_system = 3
            code = relative.endswith(("/MacOS/FlowGet", "/MacOS/createdump", ".dylib"))
            item.external_attr = (stat.S_IFREG | (0o755 if code else 0o644)) << 16
            item.compress_type = zipfile.ZIP_DEFLATED
            with path.open("rb") as stream, archive.open(item, "w") as member:
                shutil.copyfileobj(stream, member)
    with zipfile.ZipFile(target) as archive:
        require(archive.testzip() is None, "Invalid ZIP checksum")
        for item in archive.infolist():
            if item.filename.endswith(("/MacOS/FlowGet", "/MacOS/createdump", ".dylib")):
                require((item.external_attr >> 16) & 0o111 == 0o111, "Executable mode missing")


def smoke(archive, work):
    """Run the extracted archive on its native architecture using isolated storage."""
    extracted = work / "unpacked"
    subprocess.run(["/usr/bin/ditto", "-x", "-k", archive, extracted], check=True)
    app = extracted / APP
    verify_signature(app)
    executable = app / "Contents/MacOS" / HOST
    home = work / "home"
    home.mkdir(mode=0o700)
    env = dict(os.environ, HOME=str(home), FLOWGET_TEST_ID=uuid.uuid4().hex)
    subprocess.run([executable, "--self-test"], check=True, env=env, timeout=60)
    body = b'{"type":"ping"}'
    ping = subprocess.run([executable, f"chrome-extension://{CHROME_ID}/"],
                          input=struct.pack("<I", len(body)) + body, capture_output=True,
                          check=True, env=env, timeout=20).stdout
    require(len(ping) > 4 and int.from_bytes(ping[:4], "little") == len(ping) - 4 and
            json.loads(ping[4:]).get("ok") is True, "Native messaging ping failed")
    print("Chrome native messaging ping passed")
    subprocess.run([executable, "--ui-test"], check=True, env=env, timeout=60)
    verify_signature(app)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--rid", choices=CPU, help="Only build this architecture")
    parser.add_argument("--output", type=Path, default=ROOT / "artifacts/mac")
    parser.add_argument("--no-restore", action="store_true")
    parser.add_argument("--test", action="store_true", help="Run native macOS tests on the unpacked ZIP")
    args = parser.parse_args()
    if args.test:
        native = "osx-arm64" if platform.machine() == "arm64" else "osx-x64"
        if not DARWIN or args.rid not in (None, native):
            parser.error("--test requires a matching native macOS runner")
        args.rid = native
    if Path(args.dotnet).is_file():
        args.dotnet = str(Path(args.dotnet).resolve())
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    for rid in ([args.rid] if args.rid else CPU):
        with tempfile.TemporaryDirectory(dir=output, prefix="build-") as build:
            work = Path(build)
            stage = work / "stage"
            assemble(stage, rid, args)
            archive = work / f"FlowGet-{VERSION}-macOS-{rid.split('-')[1]}.zip"
            zip_app(stage, archive)
            if args.test:
                smoke(archive, work)
            with archive.open("rb") as handle:
                digest = hashlib.file_digest(handle, "sha256").hexdigest()
            dest = output / archive.name
            archive.replace(dest)
            dest.with_suffix(".zip.sha256").write_text(f"{digest}  {dest.name}\n", encoding="utf-8", newline="\n")
            print(digest, dest)


if __name__ == "__main__":
    main()
