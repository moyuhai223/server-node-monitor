//! Read-only agent. Destinations and optional TCP health check come only from the local operator.
mod routes;
mod sampler;
use anyhow::{Context, Result, bail, ensure};
use lm_core::{MAX_REPORT, REPORT_PATH};
use reqwest::{Client, Url, redirect::Policy};
use std::{
    env,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tokio::time::{Instant, sleep, timeout};
use tracing::{info, warn};

fn endpoint(base: &str) -> Result<Url> {
    let mut u = Url::parse(base).context("invalid LM_SERVER")?;
    ensure!(
        u.username().is_empty()
            && u.password().is_none()
            && u.query().is_none()
            && u.fragment().is_none()
            && u.path() == "/",
        "LM_SERVER must be an origin"
    );
    let local = matches!(u.host_str(), Some("127.0.0.1" | "[::1]"));
    ensure!(
        u.scheme() == "https" || (u.scheme() == "http" && local),
        "HTTPS is required outside loopback"
    );
    u.set_path(REPORT_PATH);
    Ok(u)
}
fn secret() -> Result<String> {
    let raw = match env::var("LM_KEY_FILE") {
        Ok(f) => std::fs::read_to_string(f)?,
        Err(_) => env::var("LM_AGENT_KEY").context("set LM_KEY_FILE or LM_AGENT_KEY")?,
    };
    let key = raw.trim();
    ensure!(
        key.len() == 64 && key.bytes().all(|v| v.is_ascii_hexdigit()),
        "invalid node key format"
    );
    Ok(key.into())
}
async fn probe(target: &str) -> u32 {
    let start = Instant::now();
    match timeout(
        Duration::from_secs(2),
        tokio::net::TcpStream::connect(target),
    )
    .await
    {
        Ok(Ok(_)) => start.elapsed().as_millis().min(59999) as u32,
        _ => 60000,
    }
}
#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<()> {
    tracing_subscriber::fmt()
        .with_writer(std::io::stderr)
        .init();
    let mode = env::args().nth(1).unwrap_or_default();
    match mode.as_str() {
        "--version" => {
            println!("lightning-agent {}", env!("CARGO_PKG_VERSION"));
            return Ok(());
        }
        "--help" => {
            println!(
                "lightning-agent [--sample|--once|--version]\nLM_SERVER, LM_KEY_FILE or LM_AGENT_KEY; optional LM_INTERVAL, LM_INTERFACE, LM_PROXY, LM_TCP_TARGET, LM_ROUTES"
            );
            return Ok(());
        }
        "" | "--sample" | "--once" => {}
        _ => bail!("unknown option; use --help"),
    }
    let mut sampler = sampler::Sampler::new(env::var("LM_INTERFACE").ok());
    sleep(Duration::from_millis(350)).await;
    if mode == "--sample" {
        println!("{}", serde_json::to_string_pretty(&sampler.read(1))?);
        return Ok(());
    }
    let url = endpoint(&env::var("LM_SERVER").context("set LM_SERVER")?)?;
    let key = secret()?;
    let interval = env::var("LM_INTERVAL")
        .unwrap_or_else(|_| "2".to_string())
        .parse::<u64>()?;
    ensure!(
        (1..=15).contains(&interval),
        "LM_INTERVAL must be 1..15 seconds"
    );
    let mut builder = Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(8))
        .redirect(Policy::none());
    if let Ok(p) = env::var("LM_PROXY") {
        builder =
            builder.proxy(reqwest::Proxy::all(p).map_err(|_| anyhow::anyhow!("invalid proxy"))?);
    }
    let client = builder.build()?;
    let mut retry = 1;
    let target = env::var("LM_TCP_TARGET").ok();
    let targets = routes::configured()?;
    let mut batches = routes::start(targets, mode == "--once");
    let mut tick = 0;
    let mut latency = None;
    let mut seq = u64::try_from(SystemTime::now().duration_since(UNIX_EPOCH)?.as_millis())?;
    loop {
        let started = Instant::now();
        seq = seq
            .saturating_add(1)
            .max(SystemTime::now().duration_since(UNIX_EPOCH)?.as_millis() as u64);
        let mut report = sampler.read(seq);
        if let Some(t) = target.as_deref()
            && tick % 10 == 0
        {
            latency = Some(probe(t).await);
        }
        tick += 1;
        report.probe_ms = latency;
        report.routes = batches.take(mode == "--once", retry > 1).await?;
        ensure!(report.valid(), "invalid OS sample");
        let body = rmp_serde::to_vec(&report)?;
        ensure!(body.len() <= MAX_REPORT, "sample too large");
        let res = client
            .post(url.clone())
            .bearer_auth(&key)
            .header("content-type", "application/msgpack")
            .body(body)
            .send()
            .await;
        let delay = match res {
            Ok(r) if r.status().is_success() => {
                if tick == 1 || retry > 1 {
                    info!("sample accepted");
                }
                if mode == "--once" {
                    return Ok(());
                }
                retry = 1;
                Duration::from_secs(interval).saturating_sub(started.elapsed())
            }
            Ok(r) if r.status().is_client_error() && r.status().as_u16() != 429 => {
                bail!("report rejected ({})", r.status())
            }
            _ => {
                if mode == "--once" {
                    bail!("report failed")
                }
                warn!(retry, "report failed; reconnecting");
                let d = Duration::from_secs(retry);
                retry = (retry * 2).min(60);
                d
            }
        };
        tokio::select! {_=sleep(delay)=>{},_=tokio::signal::ctrl_c()=>break}
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn tls_policy() {
        assert!(endpoint("http://127.0.0.1:9090").is_ok());
        assert!(endpoint("http://example.com").is_err());
        assert!(endpoint("https://example.com?token=x").is_err());
        assert!(endpoint("https://example.com").is_ok());
    }
}
