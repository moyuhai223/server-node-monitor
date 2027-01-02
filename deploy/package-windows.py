"""Package a native Windows x64 build from the workspace root. Python >= 3.11."""
from pathlib import Path
import hashlib
import struct
import sys
import tomllib
import zipfile


def package(binary_dir: Path, output: Path) -> None:
    config = tomllib.loads(Path("Cargo.toml").read_text(encoding="utf-8"))
    version = config["workspace"]["package"]["version"]
    files = {name: Path(name) for name in (
        "LICENSE", "README.md", "README.en.md", "CHANGELOG.md", "docs/linux.md",
        "docs/release.md", "deploy/release.py", "deploy/release.pub",
        "deploy/quick-install.sh", "deploy/uninstall-v1.ps1", "deploy/uninstall-v1.sh",
        "docs/architecture.md", "docs/security.md", "deploy/Caddyfile", "deploy/nginx.conf",
    )}
    for app in ("lightning-master.exe", "lightning-agent.exe"):
        path = binary_dir / app
        with path.open("rb") as stream:
            if stream.read(2) != b"MZ":
                raise ValueError(f"Not a Windows executable: {app}")
            stream.seek(60)
            stream.seek(struct.unpack("<I", stream.read(4))[0])
            if stream.read(6) != b"PE\0\0\x64\x86":
                raise ValueError(f"Not a Windows x64 binary: {app}")
        files[app] = path
    output.mkdir(parents=True, exist_ok=True)
    archive = output / f"lightning-monitor-{version}-windows-x64.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for name, path in files.items():
            z.write(path, name)
    with zipfile.ZipFile(archive) as z:
        if z.testzip() or set(z.namelist()) != set(files):
            raise ValueError("Archive verification failed")
    checksum = hashlib.sha256(archive.read_bytes()).hexdigest()
    line = f"{checksum}  {archive.name}\n"
    archive.with_suffix(".zip.sha256").write_text(line, encoding="ascii", newline="\n")
    print(line, end="")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: python deploy/package-windows.py BIN_DIR OUT_DIR")
    package(Path(sys.argv[1]), Path(sys.argv[2]))
