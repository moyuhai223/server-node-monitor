"""Offline fixture test. Never sign CI outputs with a publishing key."""
import hashlib
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

import release


def test():
    release.check_pin()
    switch = release.PUBLIC.with_name("switch-v2.sh")
    source = switch.read_text(encoding="utf-8")
    if (release.PUBLIC.read_text(encoding="ascii").strip() not in source
            or f"version={release.VERSION}\n" not in source):
        raise ValueError("switch script trust anchor or version mismatch")
    subprocess.run(["sh", "-n", switch], check=True)
    for script in (switch, release.PUBLIC.with_name("quick-install.sh"),
                   release.PUBLIC.with_name("install.sh")):
        help_text = subprocess.check_output(["sh", script, "--help"])
        for text in ("127.0.0.1:9999", "主控地址", "https://monitor.example.com", "节点密钥",
                     "64 个十六进制字符", "管理员密钥"):
            if text.encode("utf-8") not in help_text:
                raise ValueError(f"missing {text!r} in {script.name} help")
    for args in (("all", "--apply"), ("master", "--apply", "65536")):
        p = subprocess.run(["sh", switch, *args], capture_output=True)
        if not p.returncode:
            raise RuntimeError("unexpected switch arguments accepted")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        dist = root / "dist"
        dist.mkdir()
        private = root / "fixture.key"
        public = root / "release.pub"
        cli = root / "release.py"
        shutil.copyfile(release.__file__, cli)
        release.openssl("genpkey", "-algorithm", "EC", "-pkeyopt", "ec_paramgen_curve:P-256",
                        "-out", private)
        release.openssl("pkey", "-in", private, "-pubout", "-out", public)
        script = release.PUBLIC.with_name("quick-install.sh").read_text(encoding="utf-8")
        script = script.replace(release.PUBLIC.read_text(encoding="ascii").strip(),
                                public.read_text(encoding="ascii").strip())
        (root / "quick-install.sh").write_text(script, encoding="utf-8", newline="\n")

        def check(label, *args, valid=False):
            p = subprocess.run([sys.executable, cli, *args], cwd=root, capture_output=True)
            if (p.returncode == 0) != valid or (not valid and b"Release rejected:" not in p.stderr):
                raise RuntimeError(label, p.stderr)
            print(label, "exit", p.returncode)

        packages = []
        for platform in release.PLATFORMS:
            archive = dist / f"lightning-monitor-{release.VERSION}-{platform}"
            data = platform.encode("ascii")
            archive.write_bytes(data)
            checksum = dist / (archive.name + ".sha256")
            checksum.write_bytes(f"{hashlib.sha256(data).hexdigest()}  {archive.name}\n".encode())
            packages.append((archive, checksum, dist / (checksum.name + ".sig")))
        check("unsigned", "verify", dist)
        check("sign", "sign", dist, "--key", private, valid=True)
        check("verify", "verify", dist, valid=True)
        check("overwrite", "sign", dist, "--key", private)
        archive, checksum, sig = packages[0]
        for label, path, bad in (
            ("archive", archive, b"changed"), ("checksum", checksum, b"changed"),
            ("signature", sig, b"changed"), ("swapped signature", sig, packages[1][2].read_bytes()),
            ("wrong signer", public, release.PUBLIC.read_bytes()),
        ):
            saved = path.read_bytes()
            path.write_bytes(bad)
            check(label, "verify", dist)
            path.write_bytes(saved)
        archive.write_bytes(b"substitute")
        checksum.write_bytes(f"{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n".encode())
        check("archive plus matching digest", "verify", dist)


if __name__ == "__main__":
    test()
