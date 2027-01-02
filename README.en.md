# Lightning Monitor · 2.0.0-beta.1

[简体中文](README.md) · [Changelog](CHANGELOG.md) · [Linux](docs/linux.md) · [Security checklist](docs/security.md)

Lightning Monitor has two native Rust programs: a single-instance **Master** with SQLite and a server-rendered dashboard, and a read-only **Agent** that sends MessagePack samples. This is a test build. Start with a new directory and new keys. Do not use 1.x databases, agents or installers. The administrative interface is primarily in Chinese.

## One-command Linux install

Run as **root** on a systemd host (amd64 or arm64) with `curl`, `tar`, `gzip`, `sha256sum`, `useradd` and either `unzip` or Python 3. No Rust toolchain is needed. Free the old port first. The installer does not remove 1.x or overwrite a 2.x configuration.

Master (loopback port 5080; optionally append a port after `master`):

```sh
curl -fsSL https://raw.githubusercontent.com/moyuhai223/server-node-monitor/rewrite/rust-v2/deploy/quick-install.sh | sh -s -- master
```

Agent (run in an SSH terminal; enter the HTTPS origin and node key at the prompts):

```sh
curl -fsSL https://raw.githubusercontent.com/moyuhai223/server-node-monitor/rewrite/rust-v2/deploy/quick-install.sh | sh -s -- agent
```

Use `verify` instead of a role to download and check without installing. Review [the script](deploy/quick-install.sh) first. This beta retrieves a [pinned GitHub Actions build](https://github.com/moyuhai223/server-node-monitor/actions/runs/53165781868) via nightly.link and verifies embedded SHA-256 digests. The CI artifacts are scheduled to expire on 2027-04-01 UTC. See [offline installation](docs/linux.md).

## Get the beta

**Use the [v2.0.0-beta.1 tag](https://github.com/moyuhai223/server-node-monitor/tree/v2.0.0-beta.1), not the 1.x code on `main`.** Run matching master and agent versions.

- **Prebuilt binaries:** sign in to GitHub and open the successful [Native Rust run](https://github.com/moyuhai223/server-node-monitor/actions/workflows/native.yml) for the beta tag. Under **Artifacts**, select `lightning-linux-amd64`, `lightning-linux-arm64` or `lightning-windows-x64`. Unzip the outer archive, verify the inner package against its `.sha256` file, then extract it.
- **Linux servers:** follow the [installation guide](docs/linux.md), verify the package and run `./install.sh setup`. Choose `master` or `agent`. For remote access use a local HTTPS proxy, keep port 5080 private and leave `LM_LOCAL_HTTP` unset.
- **From source:** start in the tagged source directory and follow the build steps below. Prebuilt packages do not require Rust.

## Retiring a 1.x installation (optional)

Back up the old database and configuration first. Stopping the old master interrupts reporting. These standalone scripts were added **after** the original `v2.0.0-beta.1` tag; copy the appropriate file to the old host. Run from its directory:

- **Linux / systemd:** as root, preview with `sh uninstall-v1.sh`. Run `sh uninstall-v1.sh master --apply` for the master, replacing `master` with `agent` or `all` as needed. [The script](deploy/uninstall-v1.sh) stops and disables matching `snm-master` / `snm-agent` services and removes their units and executables only. Check nonstandard units or overrides manually.
- **Windows agent:** preview [the script](deploy/uninstall-v1.ps1) in elevated PowerShell with `.\uninstall-v1.ps1`. Run `.\uninstall-v1.ps1 -Apply` to remove the matching `SNM Agent` scheduled task and executable.

Both scripts preserve data, backups, configuration, keys and unrelated files. Revoke retired agent keys on the old master and review reverse proxy settings before reusing its port. Neither script migrates data or removes 2.x.

## Local evaluation

Use an unpacked binary bundle, or build from source using stable Rust, a linker and a C compiler for the bundled SQLite library. From the workspace root run `cargo build --release --workspace --locked`, then enter `target/release`. No frontend build is required.

On Linux, in a private directory:

```sh
umask 077
[ -f master.key ] || ./lightning-master keygen > master.key
LM_ADMIN_FILE=master.key LM_LOCAL_HTTP=1 ./lightning-master
```

On Windows, restrict the directory to your account and run PowerShell:

```powershell
if (!(Test-Path -LiteralPath .\master.key)) {
    .\lightning-master.exe keygen | Set-Content -Encoding ascii .\master.key
}
$env:LM_ADMIN_FILE = (Resolve-Path .\master.key).Path
$env:LM_LOCAL_HTTP = '1'
.\lightning-master.exe
```

Open `http://127.0.0.1:5080/admin` locally. Sign in with the contents of `master.key`. Add a node, check its visibility and save its **one-time node key** to `agent.key` without a BOM. Never send the administrator key to an agent. In another terminal, from the same directory:

```sh
LM_SERVER=http://127.0.0.1:5080 LM_KEY_FILE=agent.key ./lightning-agent --once
```

```powershell
$env:LM_SERVER = 'http://127.0.0.1:5080'
$env:LM_KEY_FILE = (Resolve-Path .\agent.key).Path
.\lightning-agent.exe --once
```

Remove `--once` for continuous reporting. Confirm that the node is online in the console. Public nodes appear on `/`, in `/api/v2/nodes` and in the `/events` stream. Review public names, regions, route labels and approximate locations before enabling visibility.

### Smoke checks

On the master host, using the default port, check the following:

| Check | Expected result |
| --- | --- |
| `http://127.0.0.1:5080/healthz` | `ok` |
| `http://127.0.0.1:5080/api/v2/version` | `{"version":"2.0.0-beta.1"}` |
| `/admin` | With continuous reporting, the node stays online and its last report advances. |
| `/` | A private node disappears from a signed-out dashboard but remains visible to the administrator. |

## Native Linux deployment

Select `linux-amd64` or `linux-arm64`. Verify the archive against a digest from a trusted channel before extraction. Run `./install.sh verify` inside the extracted package, then `./install.sh setup` on each host. Choose `master` for a loopback port (default 5080) or `agent` for an HTTPS origin and a hidden node-key prompt. The installer needs systemd, `useradd` and coreutils. It does not install a proxy or change firewall rules.

Use a dedicated HTTPS origin with the [Nginx](deploy/nginx.conf) or [Caddy](deploy/Caddyfile) template. Replace the hostname, port and certificate paths as appropriate. Validate the configuration before reload. Keep `LM_LOCAL_HTTP` unset outside isolated local tests. Do not buffer `/events` or cache responses. Only enable `LM_TRUST_PROXY=1` behind a trusted local proxy that replaces `X-Real-IP`. Check `/healthz`, `/api/v2/version`, a live heartbeat and the SSE stream.

- Keys: `/etc/lightning/{master,agent}.key`. Store per-role settings in root-owned `/etc/lightning/{master,agent}.env` with mode `0600`. Use separate hosts or service accounts. `LM_INTERVAL` accepts 1–15 seconds. `LM_INTERFACE` selects the accounting interface. Only configure authorized targets locally.
- Back up configuration, keys and the database separately. Run `lightning-master backup NEW_PATH` with the correct `LM_DB` as the service account. Stop the service before switching to a fresh database restored with `LM_DB=NEW_PATH lightning-master restore SNAPSHOT`. After admin rotation, always copy the **latest** `<LM_DB>.admin` verifier alongside the restored database under its new name before startup. It is not in the snapshot. Never restore an older verifier.
- From a verified bundle, `./install.sh upgrade master` replaces the binary only; `rollback master` restores the previous binary, not the database. Require compatible schemas and unchanged units. `uninstall master` retains the account, configuration, keys, verifier, database and snapshots. Review retained files before `reinstall master`. Replace `master` with `agent` for the agent. Revoke decommissioned node keys in the console.

## Development

Run `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets --locked -- -D warnings`, `cargo test --workspace --locked` and `cargo audit --deny warnings` (requires cargo-audit). The native workflow builds test artifacts, not a public release. Windows packaging uses Python 3.11+ and `python deploy/package-windows.py target/release dist`.

[MIT license](LICENSE)
