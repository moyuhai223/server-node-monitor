# Lightning Monitor · 2.0.0-rc.2

[简体中文](README.md) · [Changelog](CHANGELOG.md) · [Linux](docs/linux.md) · [Security checklist](docs/security.md)

Lightning Monitor has two native Rust programs: a single-instance **Master** with SQLite and a server-rendered dashboard, and a read-only **Agent** that sends MessagePack samples. This is a test build. Start with a new directory and new keys. Do not use 1.x databases, agents or installers. The administrative interface is primarily in Chinese.

## v2.0.0-rc.2 candidate kit

[Download the GitHub prerelease](https://github.com/moyuhai223/server-node-monitor/releases/tag/v2.0.0-rc.2). This is not a stable build. Match both roles, authenticate the outer ZIP digest independently before extracting it into a private directory, and follow the [signature checks](docs/release.md). Unsigned CI outputs and 1.x downloads are not this release.

**Default master address: `127.0.0.1:9999`.** An explicit `LM_LISTEN` still takes precedence. If you relied on the previous default, update the proxy upstream, health checks and any local agents when upgrading. The master's `--check-config` shows the effective address without binding it.

## Replace a Linux 1.x installation

For standard systemd amd64/arm64 deployments only. **Back up the database, keys and configuration independently. Expect downtime. No data or credentials are imported.** In a private directory as root, download and verify the separate switch script. Stop on verification failure.

```sh
curl -fLsS --proto '=https' --proto-redir '=https' https://github.com/moyuhai223/server-node-monitor/releases/download/v2.0.0-rc.2/switch-v2.sh -o switch-v2.sh &&
  echo '7119b7b836fabdc48c4fd0ea3c52a92f2262a5be5eac6af9e3fb31a6d395e384  switch-v2.sh' | sha256sum -c -
```

```sh
sh switch-v2.sh master --apply  # on the old master; optionally append a port
sh switch-v2.sh agent --apply   # on an old agent after creating its new node
```

Omit `--apply` for a read-only preview. Choose just the matching role. Replace the master first, check HTTPS and create fresh node keys. The script verifies the signed archive, backs up the old binary and unit under `/var/backups/`, and removes them only after health/version checks or a real heartbeat. It attempts to restart a previously active old service on check failure. Existing v2 and customized units are refused. For offline use, run the included `switch-v2.sh` from the verified kit directory.

## Fresh Linux setup

Run from the extracted kit directory on amd64 or arm64. Verify as an ordinary user. Run only the required role as root on a systemd host with OpenSSL, tar, gzip, GNU coreutils, cmp and useradd. Existing configurations are not overwritten.

```sh
sh quick-install.sh verify
sh quick-install.sh master       # default: 127.0.0.1:9999; optionally append a port
sh quick-install.sh agent        # agent host: interactive key entry
```

Set up HTTPS on the master. Creating or rotating a node generates an agent command for the current HTTPS origin. Check the origin before pasting the command; the key is prompted separately. Use `sh quick-install.sh commands` for examples. See [Linux operations](docs/linux.md) for upgrading or rolling back.

## Configuration preflight

With the runtime environment set, append `--check-config` to either executable. This checks local key format, addresses, optional settings and the database path where applicable. It does not create the database, listen or send data. Test file permissions, networking, port availability and authentication separately.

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

Open `http://127.0.0.1:9999/admin` locally. Sign in with the contents of `master.key`. Add a node, check its visibility and save its **one-time node key** to `agent.key` without a BOM. Never send the administrator key to an agent. In another terminal, from the same directory:

```sh
LM_SERVER=http://127.0.0.1:9999 LM_KEY_FILE=agent.key ./lightning-agent --once
```

```powershell
$env:LM_SERVER = 'http://127.0.0.1:9999'
$env:LM_KEY_FILE = (Resolve-Path .\agent.key).Path
.\lightning-agent.exe --once
```

Remove `--once` for continuous reporting. Confirm that the node is online in the console. Public nodes appear on `/`, in `/api/v2/nodes` and in the `/events` stream. Review public names, regions, route labels and approximate locations before enabling visibility.

### Smoke checks

On the master host, using the default port, check the following:

| Check | Expected result |
| --- | --- |
| `http://127.0.0.1:9999/healthz` | `ok` |
| `http://127.0.0.1:9999/api/v2/version` | `{"version":"2.0.0-rc.2"}` |
| `/admin` | With continuous reporting, the node stays online and its last report advances. |
| `/` | A private node disappears from a signed-out dashboard but remains visible to the administrator. |

## Native Linux deployment

Select `linux-amd64` or `linux-arm64`. Verify the archive against a digest from a trusted channel before extraction. Run `./install.sh verify` inside the extracted package, then `./install.sh setup` on each host. Choose `master` for a loopback port (default 9999) or `agent` for an HTTPS origin and a hidden node-key prompt. The installer needs systemd, `useradd` and coreutils. It does not install a proxy or change firewall rules.

Use a dedicated HTTPS origin with the [Nginx](deploy/nginx.conf) or [Caddy](deploy/Caddyfile) template. Replace the hostname, port and certificate paths as appropriate. Validate the configuration before reload. Keep `LM_LOCAL_HTTP` unset outside isolated local tests. Do not buffer `/events` or cache responses. Only enable `LM_TRUST_PROXY=1` behind a trusted local proxy that replaces `X-Real-IP`. Check `/healthz`, `/api/v2/version`, a live heartbeat and the SSE stream.

- Keys: `/etc/lightning/{master,agent}.key`. Store per-role settings in root-owned `/etc/lightning/{master,agent}.env` with mode `0600`. Use separate hosts or service accounts. `LM_INTERVAL` accepts 1–15 seconds. `LM_INTERFACE` selects the accounting interface. Only configure authorized targets locally.
- Back up configuration, keys and the database separately. Run `lightning-master backup NEW_PATH` with the correct `LM_DB` as the service account. Stop the service before switching to a fresh database restored with `LM_DB=NEW_PATH lightning-master restore SNAPSHOT`. After admin rotation, always copy the **latest** `<LM_DB>.admin` verifier alongside the restored database under its new name before startup. It is not in the snapshot. Never restore an older verifier.
- From a verified bundle, `./install.sh upgrade master` replaces the binary only; `rollback master` restores the previous binary, not the database. Require compatible schemas and unchanged units. `uninstall master` retains the account, configuration, keys, verifier, database and snapshots. Review retained files before `reinstall master`. Replace `master` with `agent` for the agent. Revoke decommissioned node keys in the console.

## Development

Run `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets --locked -- -D warnings`, `cargo test --workspace --locked` and `cargo audit --deny warnings` (requires cargo-audit). The native workflow builds test artifacts, not a public release. Windows packaging uses Python 3.11+ and `python deploy/package-windows.py target/release dist`.

[MIT license](LICENSE)
