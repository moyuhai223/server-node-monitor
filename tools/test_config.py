"""Exercise the same validation used during startup without creating a DB or reporting."""
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile


def test(directory):
    clean = {k: v for k, v in os.environ.items() if not k.startswith("LM_")}
    with tempfile.TemporaryDirectory() as work:
        key = secrets.token_hex(32)
        secret = Path(work) / "local.key"
        secret.write_text(key, encoding="ascii")
        master = dict(LM_ADMIN_FILE=str(secret), LM_DB="new/lightning.db")
        agent = dict(LM_KEY_FILE=str(secret), LM_SERVER="https://monitor.invalid")
        for role, settings, invalid in (
            ("master", master, dict(LM_LISTEN="0.0.0.0:9999", LM_LOCAL_HTTP="yes",
                                    LM_TRUST_PROXY="true", LM_ADMIN_FILE="missing", LM_DB=".",
                                    LM_WEBHOOK="http://example.invalid", LM_GEOIP_DB="bad.mmdb",
                                    LM_TG_CHAT="unpaired")),
            ("agent", agent, dict(LM_INTERVAL="0", LM_KEY_FILE="missing", LM_ROUTES="[{}]",
                                  LM_SERVER="http://example.invalid", LM_TCP_TARGET="foo:0",
                                  LM_INTERFACE="", LM_PROXY="http://[")),
        ):
            exe = directory / ("lightning-" + role + (".exe" if os.name == "nt" else ""))
            for field, value in [(None, None), *invalid.items()]:
                env = {**clean, **settings}
                if field:
                    env[field] = value
                run = subprocess.run([exe, "--check-config"], capture_output=True, timeout=10,
                                     cwd=work, env=env)
                if key.encode() in run.stdout + run.stderr or list(Path(work).iterdir()) != [secret]:
                    raise RuntimeError("secret exposed or unexpected file created")
                if field is None:
                    if run.returncode or b"configuration OK" not in run.stdout:
                        raise RuntimeError(f"valid {role} configuration refused")
                    if role == "master" and b"(listen 127.0.0.1:9999)" not in run.stdout:
                        raise RuntimeError("unexpected default master address")
                elif run.returncode == 0 or not run.stderr:
                    raise RuntimeError(f"expected refusal: {field}")
                print(role, field or "default", "exit", run.returncode)
            if role == "master":
                env = {**clean, **settings, "LM_LISTEN": "127.0.0.1:12456"}
                run = subprocess.run([exe, "--check-config"], capture_output=True, timeout=10,
                                     cwd=work, env=env, check=True)
                if b"(listen 127.0.0.1:12456)" not in run.stdout:
                    raise RuntimeError("explicit LM_LISTEN ignored")
                print(role, "LM_LISTEN override", "exit", run.returncode)


if __name__ == "__main__":
    test(Path(sys.argv[1]).resolve())
