//! Fixed, operator-configured destinations, one attempt per line per 30 seconds.
//! No network inventory, name resolution, command shell or remotely supplied targets.
use anyhow::{Context, Result, ensure};
use lm_core::quality::{Kind, MAX_ROUTES, Outcome, Reading, valid_label};
use serde::Deserialize;
use std::{
    net::{IpAddr, SocketAddr},
    time::Duration,
};
use tokio::{
    process::Command,
    sync::watch,
    time::{Instant, timeout},
};

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Config {
    label: String,
    kind: Kind,
    target: String,
}
#[derive(Clone, Copy)]
enum Endpoint {
    Icmp(IpAddr),
    Tcp(SocketAddr),
}
#[derive(Clone)]
pub struct Route {
    label: String,
    endpoint: Endpoint,
}

pub fn configured() -> Result<Vec<Route>> {
    match std::env::var("LM_ROUTES") {
        Ok(v) => parse(&v),
        Err(std::env::VarError::NotPresent) => Ok(vec![]),
        Err(_) => anyhow::bail!("LM_ROUTES must be UTF-8"),
    }
}
fn parse(text: &str) -> Result<Vec<Route>> {
    ensure!(text.len() <= 4096, "LM_ROUTES too long");
    let config: Vec<Config> =
        serde_json::from_str(text).map_err(|_| anyhow::anyhow!("invalid LM_ROUTES JSON"))?;
    ensure!(config.len() <= MAX_ROUTES, "at most {MAX_ROUTES} routes");
    let mut routes = Vec::<Route>::new();
    for c in config {
        ensure!(
            valid_label(&c.label) && !routes.iter().any(|r| r.label == c.label),
            "invalid or duplicate route label"
        );
        let (endpoint, ip) = match c.kind {
            Kind::Icmp => {
                let ip = c
                    .target
                    .parse::<IpAddr>()
                    .context("ICMP requires an IP literal")?
                    .to_canonical();
                (Endpoint::Icmp(ip), ip)
            }
            Kind::Tcp => {
                let socket = c
                    .target
                    .parse::<SocketAddr>()
                    .context("TCP requires IP:port")?;
                ensure!(socket.port() != 0, "invalid TCP port");
                (Endpoint::Tcp(socket), socket.ip().to_canonical())
            }
        };
        ensure!(
            !ip.is_unspecified()
                && !ip.is_multicast()
                && !matches!(ip,IpAddr::V4(v) if v.is_broadcast()),
            "unicast addresses only"
        );
        routes.push(Route {
            label: c.label,
            endpoint,
        });
    }
    Ok(routes)
}

// Keep only the latest measurement across long HTTP retries. A batch must
// never be replayed on successive system-only samples.
pub struct Sampler {
    rx: watch::Receiver<Option<(Instant, Vec<Reading>)>>,
    consumed: Option<Instant>,
}
impl Sampler {
    pub async fn take(&mut self, once: bool, retrying: bool) -> Result<Option<Vec<Reading>>> {
        if once {
            self.rx.changed().await.context("route sampler stopped")?;
        }
        let guard = self.rx.borrow();
        let Some((at, batch)) = guard.as_ref() else {
            return Ok(None);
        };
        // An empty snapshot clears old public aliases. Retry this idempotent
        // change after a failed POST, but never count measurements twice.
        let retry_clear = retrying && batch.is_empty();
        if (self.consumed == Some(*at) && !retry_clear)
            || (!batch.is_empty() && at.elapsed() > Duration::from_secs(35))
        {
            return Ok(None);
        }
        self.consumed = Some(*at);
        Ok(Some(batch.clone()))
    }
}
pub fn start(routes: Vec<Route>, once: bool) -> Sampler {
    let (tx, rx) = watch::channel(None);
    tokio::spawn(async move {
        loop {
            let mut jobs = tokio::task::JoinSet::new();
            for route in routes.iter().cloned() {
                jobs.spawn(measure(route));
            }
            let mut batch = Vec::new();
            while let Some(result) = jobs.join_next().await {
                let Ok(reading) = result else {
                    tracing::warn!("route sampler stopped");
                    return;
                };
                batch.push(reading);
            }
            batch.sort_by(|a, b| a.label.cmp(&b.label));
            if tx.send(Some((Instant::now(), batch))).is_err() || once || routes.is_empty() {
                break;
            }
            tokio::time::sleep(Duration::from_secs(30)).await;
        }
    });
    Sampler { rx, consumed: None }
}
async fn measure(route: Route) -> Reading {
    let (kind, outcome) = match route.endpoint {
        Endpoint::Tcp(addr) => {
            let start = Instant::now();
            let result =
                match timeout(Duration::from_secs(2), tokio::net::TcpStream::connect(addr)).await {
                    Ok(Ok(_)) => Outcome::Reply(start.elapsed().as_micros().min(2_000_000) as u32),
                    Ok(Err(e))
                        if matches!(
                            e.kind(),
                            std::io::ErrorKind::PermissionDenied
                                | std::io::ErrorKind::AddrNotAvailable
                                | std::io::ErrorKind::OutOfMemory
                        ) =>
                    {
                        Outcome::Unavailable
                    }
                    _ => Outcome::Miss,
                };
            (Kind::Tcp, result)
        }
        Endpoint::Icmp(ip) => (Kind::Icmp, ping(ip).await),
    };
    Reading {
        label: route.label,
        kind,
        outcome,
    }
}

#[cfg(windows)]
fn ping_command(_: IpAddr) -> Option<Command> {
    let system = std::path::PathBuf::from(std::env::var_os("SystemRoot")?);
    if !system.is_absolute() {
        return None;
    }
    let mut cmd = Command::new(system.join("System32").join("PING.EXE"));
    cmd.args(["-n", "1", "-w", "2000"])
        .creation_flags(0x08000000)
        .env_clear()
        .env("SystemRoot", system);
    Some(cmd)
}
#[cfg(not(windows))]
fn ping_command(ip: IpAddr) -> Option<Command> {
    let path = ["/usr/bin/ping", "/bin/ping"]
        .into_iter()
        .find(|p| std::path::Path::new(p).is_file())?;
    let mut cmd = Command::new(path);
    cmd.env_clear().env("LC_ALL", "C").args([
        if ip.is_ipv4() { "-4" } else { "-6" },
        "-n",
        "-c",
        "1",
        "-W",
        "2",
    ]);
    Some(cmd)
}
async fn ping(ip: IpAddr) -> Outcome {
    let Some(mut command) = ping_command(ip) else {
        return Outcome::Unavailable;
    };
    command
        .arg(ip.to_string())
        .kill_on_drop(true)
        .stdin(std::process::Stdio::null());
    let Ok(Ok(output)) = timeout(Duration::from_secs(3), command.output()).await else {
        return Outcome::Unavailable;
    };
    let text = String::from_utf8_lossy(&output.stdout);
    if output.status.success() {
        return parse_time(&text).map_or(Outcome::Unavailable, Outcome::Reply);
    }
    if output.status.code() == Some(1)
        && output.stderr.is_empty()
        && (text.contains("100%") || text.contains("100.0%"))
    {
        Outcome::Miss
    } else {
        Outcome::Unavailable
    }
}

// Match only the reply line, not Windows' zero-valued summary or Unix rtt statistics.
fn parse_time(text: &str) -> Option<u32> {
    for line in text.lines() {
        let Some((head, _)) = line.split_once("ms") else {
            continue;
        };
        if head.contains("min/avg")
            || line.matches("ms").count() != 1
            || head.contains(" packets transmitted")
        {
            continue;
        }
        let Some((prefix, value)) = head.trim_end().rsplit_once(['=', '<']) else {
            continue;
        };
        if prefix.ends_with("time ") || prefix.contains("loss,") {
            continue;
        }
        let Ok(ms) = value.trim().replace(',', ".").parse::<f64>() else {
            continue;
        };
        if (0.0..=3000.).contains(&ms) {
            return Some(if head.contains('<') {
                0
            } else {
                (ms * 1000.).round() as u32
            });
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_explicit_endpoints_and_unique_public_labels() {
        let item = r#"{"label":"入口 A","kind":"tcp","target":"127.0.0.1:443"}"#;
        assert_eq!(parse(&format!("[{item}]")).unwrap().len(), 1);
        assert!(parse(&format!("[{item},{item}]")).is_err());
        for target in [
            "-n 5",
            "127.0.0.1/24",
            "192.0.2.1; echo",
            "0.0.0.0",
            "224.0.0.1",
            "::",
            "::ffff:255.255.255.255",
        ] {
            assert!(
                parse(&format!(
                    r#"[{{"label":"a","kind":"icmp","target":"{target}"}}]"#
                ))
                .is_err()
            );
        }
        assert!(parse(r#"[{"label":"v6","kind":"tcp","target":"[::1]:8080"}]"#).is_ok());
    }
    #[tokio::test(flavor = "current_thread")]
    async fn retry_clears_removed_aliases_without_replaying_readings() {
        let mut empty = start(vec![], true);
        assert_eq!(empty.take(true, false).await.unwrap(), Some(vec![]));
        assert_eq!(empty.take(false, true).await.unwrap(), Some(vec![]));
        assert_eq!(empty.take(false, false).await.unwrap(), None);

        let sample = Reading {
            label: "Example".into(),
            kind: Kind::Tcp,
            outcome: Outcome::Miss,
        };
        let (tx, rx) = watch::channel(Some((Instant::now(), vec![sample.clone()])));
        let mut sampler = Sampler { rx, consumed: None };
        assert!(sampler.take(false, false).await.unwrap().is_some());
        assert_eq!(sampler.take(false, true).await.unwrap(), None);
        tx.send(Some((
            Instant::now() - Duration::from_secs(36),
            vec![sample],
        )))
        .unwrap();
        assert_eq!(sampler.take(false, true).await.unwrap(), None);
    }
    #[test]
    fn parse_reply_only() {
        for (line, us) in [
            ("64 bytes from ::1: icmp_seq=1 ttl=64 time=0.042 ms", 42),
            ("Reply from ::1: time<1ms", 0),
            ("来自 ::1 的回复: 时间=31ms", 31000),
            ("64 bytes from 127.0.0.1: seq=0 ttl=64 time=0.125 ms", 125),
        ] {
            assert_eq!(parse_time(line), Some(us));
        }
        for line in [
            "Request timed out.",
            "Minimum = 0ms, Maximum = 0ms, Average = 0ms",
            "1 packets transmitted, 0 received, 100% packet loss, time 0ms",
        ] {
            assert_eq!(parse_time(line), None);
        }
    }
}
