//! Native Lightning Monitor server. HTTP terminates on loopback; expose via a trusted TLS proxy.
mod alerts;
mod analytics;
mod auth;
mod dashboard;
mod geo;
mod http;
mod notifications;
mod quality;
mod snapshots;
mod store;
mod system;
#[cfg(test)]
mod tests;
use anyhow::{Context, bail, ensure};
use axum::{
    http::StatusCode,
    response::{IntoResponse, Response},
};
use std::{
    env,
    net::SocketAddr,
    path::{Path, PathBuf},
};
use time::OffsetDateTime;

#[derive(Debug)]
enum Error {
    Bad,
    Unauthorized,
    Missing,
    Busy,
    Conflict,
    Server,
}
type Result<T> = std::result::Result<T, Error>;
impl From<rusqlite::Error> for Error {
    fn from(e: rusqlite::Error) -> Self {
        tracing::error!(error=%e,"SQLite operation failed");
        Self::Server
    }
}
impl From<serde_json::Error> for Error {
    fn from(_: serde_json::Error) -> Self {
        Self::Server
    }
}
impl IntoResponse for Error {
    fn into_response(self) -> Response {
        match self {
            Self::Bad => (StatusCode::BAD_REQUEST, "参数无效"),
            Self::Unauthorized => (StatusCode::UNAUTHORIZED, "请重新验证身份"),
            Self::Missing => (StatusCode::NOT_FOUND, "找不到此节点"),
            Self::Busy => (StatusCode::TOO_MANY_REQUESTS, "请求过于频繁"),
            Self::Conflict => (StatusCode::CONFLICT, "过期或重复采样"),
            Self::Server => (StatusCode::INTERNAL_SERVER_ERROR, "服务暂不可用"),
        }
        .into_response()
    }
}
fn now() -> i64 {
    OffsetDateTime::now_utc().unix_timestamp()
}
fn admin_secret() -> anyhow::Result<String> {
    let raw = match env::var("LM_ADMIN_FILE") {
        Ok(f) => std::fs::read_to_string(f)?,
        Err(_) => env::var("LM_ADMIN_KEY").context(
            "configure LM_ADMIN_FILE or LM_ADMIN_KEY; run lightning-master keygen first",
        )?,
    };
    let key = raw.trim();
    ensure!(
        auth::is_key(key),
        "invalid key: use lightning-master keygen"
    );
    Ok(key.to_owned())
}
fn check_db(path: &Path) -> anyhow::Result<rusqlite::Connection> {
    let db =
        rusqlite::Connection::open_with_flags(path, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    let (id, v): (i32, i32) = db.query_row(
        "SELECT application_id,user_version FROM pragma_application_id,pragma_user_version",
        [],
        |row| Ok((row.get(0)?, row.get(1)?)),
    )?;
    ensure!(id == 0x4c4d3201 && v == 1, "unsupported file");
    let state: String = db.query_row("PRAGMA integrity_check", [], |r| r.get(0))?;
    ensure!(state == "ok", "integrity check failed");
    Ok(db)
}
fn backup(src: &Path, dest: &Path) -> anyhow::Result<()> {
    copy_verified(src, dest)?;
    println!("verified: {}", dest.display());
    Ok(())
}
fn copy_verified(src: &Path, dest: &Path) -> anyhow::Result<()> {
    let db = check_db(src)?;
    ensure!(!dest.exists(), "destination must be new");
    let mut opts = std::fs::OpenOptions::new();
    opts.create_new(true).write(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        opts.mode(0o600);
    }
    drop(opts.open(dest)?);
    // Only clean up after create_new succeeded. Never remove a pre-existing file.
    let result = (|| -> anyhow::Result<()> {
        db.backup("main", dest, rusqlite::backup::NO_PROGRESS)?;
        check_db(dest)?;
        Ok(())
    })();
    if result.is_err() {
        let _ = std::fs::remove_file(dest);
    }
    result
}
#[tokio::main]
async fn main() -> anyhow::Result<()> {
    tracing_subscriber::fmt()
        .with_writer(std::io::stderr)
        .init();
    let args: Vec<String> = env::args().skip(1).collect();
    let path = PathBuf::from(env::var("LM_DB").unwrap_or_else(|_| "data/lightning.db".into()));
    match args.first().map(String::as_str) {
        Some("keygen") => {
            println!("{}", auth::generate());
            return Ok(());
        }
        Some("--version") => {
            println!("lightning-master {}", env!("CARGO_PKG_VERSION"));
            return Ok(());
        }
        Some("backup") if args.len() == 2 => return backup(&path, Path::new(&args[1])),
        Some("restore") if args.len() == 2 => {
            copy_verified(Path::new(&args[1]), &path)?;
            // Snapshot files belong to the old database directory, not this new installation.
            let db = rusqlite::Connection::open(&path)?;
            if db.table_exists(None, "backup_index")? {
                db.execute("DELETE FROM backup_index", [])?;
            }
            println!("verified: {}", path.display());
            return Ok(());
        }
        Some("--help") => {
            println!(
                "lightning-master [keygen|backup NEW_PATH|restore SNAPSHOT|--check-config|--version]\nLM_DB, LM_LISTEN, optional LM_GEOIP_DB, LM_ADMIN_FILE or LM_ADMIN_KEY; TLS reverse proxy required for remote access"
            );
            return Ok(());
        }
        Some("--check-config") if args.len() == 1 => {}
        None => {}
        _ => bail!("unknown command; see --help"),
    }
    let key = admin_secret()?;
    let addr: SocketAddr = env::var("LM_LISTEN")
        .unwrap_or_else(|_| "127.0.0.1:9999".into())
        .parse()?;
    ensure!(
        addr.ip().is_loopback(),
        "only loopback listeners allowed; configure a TLS reverse proxy"
    );
    for flag in ["LM_LOCAL_HTTP", "LM_TRUST_PROXY"] {
        if let Some(value) = env::var_os(flag) {
            ensure!(
                matches!(value.to_str(), Some("0" | "1")),
                "{flag} must be 0 or 1"
            );
        }
    }
    ensure!(
        path.file_name().is_some() && (!path.try_exists()? || path.is_file()),
        "LM_DB must be a file path"
    );
    if let Some(parent) = path.ancestors().skip(1).find(|p| p.exists()) {
        ensure!(parent.is_dir(), "invalid LM_DB parent directory");
    }
    let geo_path = env::var_os("LM_GEOIP_DB").map(PathBuf::from);
    let locator = geo::Locator::open(geo_path.as_deref())?;
    let channels = alerts::Channels::load()?;
    if !args.is_empty() {
        println!(
            "lightning-master {}: configuration OK (listen {addr})",
            env!("CARGO_PKG_VERSION")
        );
        return Ok(());
    }
    if let Some(dir) = path.parent().filter(|p| !p.as_os_str().is_empty()) {
        let mut builder = std::fs::DirBuilder::new();
        builder.recursive(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::DirBuilderExt;
            builder.mode(0o700);
        }
        builder.create(dir)?;
    }
    let files = snapshots::Service::new(&path);
    let db = store::Store::open(&path)?;
    let required = db
        .call(|db| {
            Ok(
                db.query_row("SELECT EXISTS(SELECT 1 FROM admin_guard)", [], |r| {
                    r.get::<_, bool>(0)
                })?,
            )
        })
        .await
        .map_err(|_| anyhow::anyhow!("cannot read admin state"))?;
    let credential = files.credential(&key, required)?;
    let listener = tokio::net::TcpListener::bind(addr).await?;
    files.schedule(db.clone());
    let app = http::router(
        db.clone(),
        locator,
        credential,
        files,
        channels.enabled(),
        env::var("LM_LOCAL_HTTP").as_deref() != Ok("1"),
    );
    alerts::start(db, channels);
    println!(
        "Lightning Monitor {} http://{}",
        env!("CARGO_PKG_VERSION"),
        listener.local_addr()?
    );
    let (stop, stopped) = tokio::sync::oneshot::channel();
    let server = axum::serve(
        listener,
        app.into_make_service_with_connect_info::<SocketAddr>(),
    )
    .with_graceful_shutdown(async move {
        let _ = stopped.await;
    });
    let mut server = std::pin::pin!(std::future::IntoFuture::into_future(server));
    tokio::select! {
        result = &mut server => result?,
        _ = shutdown() => {
            let _ = stop.send(());
            // Do not let long-lived SSE streams block service shutdown forever.
            if let Ok(result) = tokio::time::timeout(std::time::Duration::from_secs(5),server).await {result?;}
        }
    }
    Ok(())
}
async fn shutdown() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        if let Ok(mut term) = signal(SignalKind::terminate()) {
            tokio::select! {_=term.recv()=>{},_=tokio::signal::ctrl_c()=>{}}
            return;
        }
    }
    let _ = tokio::signal::ctrl_c().await;
}
