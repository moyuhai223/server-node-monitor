"""Sign or verify the exact Lightning Monitor candidate set (Python 3.11+, OpenSSL)."""
import argparse
import hashlib
from pathlib import Path
import subprocess
import sys
import tomllib

VERSION = "2.0.0-rc.1"
PLATFORMS = ("linux-amd64.tar.gz", "linux-arm64.tar.gz", "windows-x64.zip")
PUBLIC = Path(__file__).with_name("release.pub")


def openssl(*args):
    return subprocess.run(["openssl", *args], stdout=subprocess.PIPE, check=True).stdout


def check_pin():
    root = PUBLIC.parent
    manifest = root.parent / "Cargo.toml"
    if root.name == "deploy" and manifest.is_file():
        with manifest.open("rb") as stream:
            if tomllib.load(stream)["workspace"]["package"]["version"] != VERSION:
                raise ValueError("workspace version mismatch")
    pin = PUBLIC.read_text(encoding="ascii").strip()
    script = (root / "quick-install.sh").read_text(encoding="utf-8")
    if f"<<'PUBLIC_KEY'\n{pin}\nPUBLIC_KEY\n" not in script or f"version={VERSION}\n" not in script:
        raise ValueError("installer key or version mismatch")
    print("Public key SHA256 (PEM):", hashlib.sha256(PUBLIC.read_bytes()).hexdigest())


def check_record(archive):
    checksum = archive.with_name(archive.name + ".sha256")
    signature = checksum.with_name(checksum.name + ".sig")
    if any(p.is_symlink() for p in (archive, checksum, signature)):
        raise ValueError("release files must not be symlinks")
    with archive.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if checksum.read_bytes() != f"{digest}  {archive.name}\n".encode("ascii"):
        raise ValueError(f"wrong digest or filename: {archive.name}")
    return checksum, signature


def process(directory, key=None):
    check_pin()
    if key is not None:
        if key.resolve().is_relative_to(directory.resolve()):
            raise ValueError("private key must be outside the distribution directory")
        derived = openssl("pkey", "-in", key, "-pubout", "-outform", "DER")
        if derived != openssl("pkey", "-pubin", "-in", PUBLIC, "-outform", "DER"):
            raise ValueError("signing key does not match the installer pin")
    records = [check_record(directory / f"lightning-monitor-{VERSION}-{suffix}")
               for suffix in PLATFORMS]
    if key is not None and any(sig.exists() for _, sig in records):
        raise FileExistsError("refusing to overwrite an existing signature")
    for checksum, signature in records:
        if key is not None:
            signed = openssl("dgst", "-sha256", "-sign", key, checksum)
            with signature.open("xb") as stream:
                stream.write(signed)
        openssl("dgst", "-sha256", "-verify", PUBLIC, "-signature", signature, checksum)
        print("Verified:", checksum.name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("sign", "verify"))
    parser.add_argument("directory", type=Path)
    parser.add_argument("--key", type=Path, help="private key file; sign only")
    args = parser.parse_args()
    if (args.action == "sign") != (args.key is not None):
        parser.error("only sign requires --key")
    try:
        process(args.directory, args.key)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"Release rejected: {error}")


if __name__ == "__main__":
    main()
