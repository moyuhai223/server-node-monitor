mod notify;
mod ops;
use crate::{Error, Result, auth, geo::Locator, now, snapshots, store, system};
use axum::{
    Form, Json, Router,
    body::Bytes,
    extract::{ConnectInfo, DefaultBodyLimit, Path, Query, Request, State},
    http::{HeaderMap, HeaderValue, header},
    middleware::{self, Next},
    response::{
        Html, Redirect, Sse,
        sse::{Event, KeepAlive},
    },
    routing::{get, post},
};
use axum::{
    http::StatusCode,
    response::{IntoResponse, Response},
};
use chrono::Utc;
use lm_core::{Config, Coordinates, MAX_REPORT, Placement, REPORT_PATH};
use serde::Deserialize;
use std::{convert::Infallible, time::Duration};
use std::{net::SocketAddr, sync::Arc};
use tokio::sync::watch;
use tokio_stream::{StreamExt, wrappers::WatchStream};

#[derive(Clone)]
struct App {
    db: store::Store,
    files: snapshots::Service,
    locator: Locator,
    channels: Vec<&'static str>,
    sessions: Arc<auth::Sessions>,
    secure: bool,
    trust_proxy: bool,
    live: watch::Receiver<String>,
}
impl App {
    fn cookie(&self, key: &str, age: i32) -> String {
        format!(
            "lm_session={key}; Path=/; HttpOnly; SameSite=Strict; Max-Age={age}{}",
            if self.secure { "; Secure" } else { "" }
        )
    }
}
pub fn router(
    db: store::Store,
    locator: Locator,
    admin: [u8; 32],
    files: snapshots::Service,
    channels: Vec<&'static str>,
    secure: bool,
) -> Router {
    let trust_proxy = std::env::var("LM_TRUST_PROXY").as_deref() == Ok("1");
    // The master only listens on loopback. Disabling proxy trust also disables
    // resolution of previously stored forwarded addresses, not just new reports.
    let locator = if trust_proxy {
        locator
    } else {
        Locator::default()
    };
    let (send, live) = watch::channel(String::new());
    let source = db.clone();
    let cities = locator.clone();
    tokio::spawn(async move {
        loop {
            if send.is_closed() {
                break;
            }
            if send.receiver_count() > 1 {
                let geo = cities.clone();
                match source.call(move |db| store::public(db, now(), &geo)).await {
                    Ok(items) => {
                        send.send_replace(lm_web::grid(&items, now()).into_string());
                    }
                    Err(_) => tracing::warn!("snapshot not available"),
                }
            }
            tokio::time::sleep(Duration::from_secs(2)).await;
        }
    });
    let app = App {
        db,
        files,
        locator,
        channels,
        sessions: Arc::new(auth::Sessions::new(admin)),
        secure,
        trust_proxy,
        live,
    };
    Router::new()
        .route("/", get(home))
        .route("/events", get(events))
        .route("/node/{id}", get(detail))
        .route(
            "/app.css",
            get(|| async {
                (
                    [(header::CONTENT_TYPE, "text/css; charset=utf-8")],
                    lm_web::CSS,
                )
            }),
        )
        .route(
            "/live.js",
            get(|| async {
                (
                    [(header::CONTENT_TYPE, "text/javascript; charset=utf-8")],
                    lm_web::LIVE,
                )
            }),
        )
        .route("/healthz", get(|| async { "ok" }))
        .route(
            "/api/v2/version",
            get(|| async { Json(serde_json::json!({"version":env!("CARGO_PKG_VERSION")})) }),
        )
        .route("/api/v2/nodes", get(public))
        .route("/api/v2/nodes/{id}/history", get(history))
        .route("/api/v2/nodes/{id}/quality", get(quality))
        .route(REPORT_PATH, post(report))
        .route("/login", get(login_page).post(login))
        .route("/logout", post(logout))
        .route("/admin", get(admin_page))
        .route("/admin/analytics", get(analytics))
        .route("/admin/system", get(ops::page))
        .route("/admin/system/settings", post(ops::settings))
        .route("/admin/system/bulk", post(ops::bulk))
        .route("/admin/system/export", post(ops::export))
        .route("/admin/system/backup", post(ops::backup))
        .route("/admin/system/prune", post(ops::prune))
        .route("/admin/system/key", post(ops::key))
        .route("/admin/notifications", get(notify::page))
        .route("/admin/notifications/rules", post(notify::save))
        .route("/admin/notifications/channel", post(notify::toggle))
        .route("/admin/notifications/test", post(notify::test))
        .route("/admin/node/{id}", get(admin_detail))
        .route("/admin/save", post(save))
        .route("/admin/delete", post(delete))
        .route("/admin/rotate", post(rotate))
        .layer(DefaultBodyLimit::max(MAX_REPORT))
        .layer(middleware::from_fn(protect))
        .with_state(app)
}
async fn protect(req: Request, next: Next) -> Response {
    let mut response = next.run(req).await;
    let h = response.headers_mut();
    for (name, value) in [
        ("cache-control", "no-store"),
        ("referrer-policy", "no-referrer"),
        ("x-content-type-options", "nosniff"),
        ("x-frame-options", "DENY"),
        (
            "content-security-policy",
            "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'",
        ),
    ] {
        h.insert(name, HeaderValue::from_static(value));
    }
    response
}
fn english(h: &HeaderMap) -> bool {
    h.get("accept-language")
        .and_then(|v| v.to_str().ok())
        .is_some_and(|s| !s.to_ascii_lowercase().starts_with("zh"))
}
async fn brand(db: &store::Store, h: &HeaderMap) -> Result<String> {
    let en = english(h);
    db.call(move |db| Ok(system::settings(db)?.brand(en).to_owned()))
        .await
}
async fn login_page(State(s): State<App>, h: HeaderMap) -> Result<Html<String>> {
    Ok(Html(lm_web::login(&brand(&s.db, &h).await?)))
}
async fn home(State(s): State<App>, h: HeaderMap) -> Result<Html<String>> {
    let nodes =
        s.db.call(move |db| store::public(db, now(), &s.locator))
            .await?;
    Ok(Html(lm_web::dashboard(
        &brand(&s.db, &h).await?,
        &nodes,
        now(),
    )))
}
async fn public(State(s): State<App>) -> Result<Json<Vec<lm_core::PublicNode>>> {
    Ok(Json(
        s.db.call(move |db| store::public(db, now(), &s.locator))
            .await?,
    ))
}
async fn events(State(s): State<App>) -> Response {
    // Do not replay a frame cached before a visibility change to a new connection.
    let mut fresh = s.live;
    fresh.borrow_and_update();
    let stream = WatchStream::from_changes(fresh)
        .map(|content| Ok::<_, Infallible>(Event::default().data(content)));
    let mut res = Sse::new(stream)
        .keep_alive(KeepAlive::default())
        .into_response();
    res.headers_mut()
        .insert("x-accel-buffering", HeaderValue::from_static("no"));
    res
}
#[derive(Deserialize)]
struct Range {
    days: Option<i64>,
}
async fn history(
    State(s): State<App>,
    Path(id): Path<i64>,
    Query(q): Query<Range>,
) -> Result<Json<Vec<lm_core::Point>>> {
    Ok(Json(
        s.db.call(move |db| store::history(db, id, q.days.unwrap_or(1), false))
            .await?,
    ))
}
async fn quality(
    State(s): State<App>,
    Path(id): Path<i64>,
    Query(q): Query<Range>,
) -> Result<Json<Vec<lm_core::quality::RouteHistory>>> {
    Ok(Json(
        s.db.call(move |db| crate::quality::history(db, id, q.days.unwrap_or(1), false))
            .await?,
    ))
}
async fn detail(
    State(s): State<App>,
    Path(id): Path<i64>,
    Query(q): Query<Range>,
    h: HeaderMap,
) -> Result<Html<String>> {
    node_page(s, id, q, h, false).await
}
async fn admin_detail(
    State(s): State<App>,
    Path(id): Path<i64>,
    Query(q): Query<Range>,
    h: HeaderMap,
) -> Result<Html<String>> {
    s.sessions.require(&h)?;
    node_page(s, id, q, h, true).await
}
#[derive(Deserialize)]
struct Selection {
    node: Option<i64>,
}
async fn analytics(
    State(s): State<App>,
    h: HeaderMap,
    Query(q): Query<Selection>,
) -> Result<Html<String>> {
    s.sessions.require(&h)?;
    let data =
        s.db.call(move |db| crate::analytics::dashboard(db, q.node, now()))
            .await?;
    Ok(Html(lm_web::analytics_page(
        &brand(&s.db, &h).await?,
        data.as_ref(),
    )))
}
async fn node_page(s: App, id: i64, q: Range, h: HeaderMap, private: bool) -> Result<Html<String>> {
    let days = q.days.unwrap_or(1);
    let (node, p, routes, availability) =
        s.db.call(move |db| {
            let p = store::history(db, id, days, private)?;
            let mut n = store::nodes(db, now())?
                .into_iter()
                .find(|n| n.view.id == id)
                .ok_or(Error::Missing)?;
            s.locator.apply(&mut n);
            Ok((
                n.view,
                p,
                crate::quality::history(db, id, days, private)?,
                crate::analytics::availability(db, id, now())?,
            ))
        })
        .await?;
    Ok(Html(lm_web::detail(
        &brand(&s.db, &h).await?,
        &node,
        &p,
        &routes,
        &availability,
        days,
        private,
    )))
}
async fn report(
    State(s): State<App>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    h: HeaderMap,
    body: Bytes,
) -> Result<StatusCode> {
    let token = h
        .get(header::AUTHORIZATION)
        .and_then(|v| v.to_str().ok())
        .and_then(|s| s.strip_prefix("Bearer "))
        .filter(|s| s.len() == 64)
        .ok_or(Error::Unauthorized)?;
    if h.get(header::CONTENT_TYPE).and_then(|v| v.to_str().ok()) != Some("application/msgpack") {
        return Err(Error::Bad);
    }
    let key = auth::hash(token);
    let sample = rmp_serde::from_slice(&body).map_err(|_| Error::Bad)?;
    let ms = Utc::now().timestamp_millis();
    let source = if s.trust_proxy && peer.ip().is_loopback() {
        let mut values = h.get_all("x-real-ip").iter();
        values
            .next()
            .filter(|_| values.next().is_none())
            .and_then(|v| v.to_str().ok())
            .and_then(|v| v.parse::<std::net::IpAddr>().ok())
            .unwrap_or(peer.ip())
    } else {
        peer.ip()
    };
    s.db.call(move |db| store::receive(db, &key, sample, source.to_string(), ms))
        .await?;
    Ok(StatusCode::NO_CONTENT)
}
#[derive(Deserialize)]
struct Login {
    secret: String,
}
async fn login(State(s): State<App>, Form(f): Form<Login>) -> Result<impl IntoResponse> {
    let login = s.sessions.login(f.secret.trim());
    if !matches!(login, Err(Error::Busy)) {
        let action = if login.is_ok() {
            "登录成功"
        } else {
            "登录失败"
        };
        s.db.call(move |db| system::audit(db, action, "管理中心"))
            .await?;
    }
    let key = login?;
    Ok((
        [(header::SET_COOKIE, s.cookie(&key, 28800))],
        Redirect::to("/admin"),
    ))
}
#[derive(Deserialize)]
struct Action {
    csrf: String,
    id: Option<i64>,
    confirm: Option<String>,
}
async fn logout(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Action>,
) -> Result<impl IntoResponse> {
    s.sessions.check(&h, &f.csrf)?;
    s.sessions.logout(&h)?;
    s.db.call(|db| system::audit(db, "退出登录", "管理中心"))
        .await?;
    Ok(([(header::SET_COOKIE, s.cookie("", 0))], Redirect::to("/")))
}
async fn admin_page(State(s): State<App>, h: HeaderMap) -> Result<Response> {
    let Ok(csrf) = s.sessions.require(&h) else {
        return Ok(Redirect::to("/login").into_response());
    };
    let (mut n, e) =
        s.db.call(|db| Ok((store::nodes(db, now())?, store::events(db)?)))
            .await?;
    for node in &mut n {
        s.locator.apply(node);
    }
    Ok(Html(lm_web::admin(
        &brand(&s.db, &h).await?,
        &n,
        &e,
        &csrf,
        s.locator.ready(),
    ))
    .into_response())
}
#[derive(Deserialize)]
struct Save {
    csrf: String,
    id: i64,
    name: String,
    region: String,
    #[serde(default)]
    map_mode: String,
    #[serde(default)]
    latitude: String,
    #[serde(default)]
    longitude: String,
    remark: String,
    vendor: String,
    monthly_cents: u64,
    currency: String,
    expires: String,
    quota_gib: u32,
    reset_day: u32,
    cpu_limit: u8,
    public: Option<String>,
    maintenance: Option<String>,
}
async fn save(State(s): State<App>, h: HeaderMap, Form(f): Form<Save>) -> Result<Response> {
    s.sessions.check(&h, &f.csrf)?;
    let id = f.id;
    let placement = match f.map_mode.as_str() {
        "" | "hidden" => Placement::Hidden,
        "auto" => Placement::Auto,
        "manual" => {
            let number = |s: &str| s.trim().parse::<f64>().map_err(|_| Error::Bad);
            Placement::Manual(
                Coordinates::approximate(number(&f.latitude)?, number(&f.longitude)?)
                    .ok_or(Error::Bad)?,
            )
        }
        _ => return Err(Error::Bad),
    };
    let c = Config {
        placement,
        name: f.name.trim().into(),
        region: f.region,
        remark: f.remark,
        vendor: f.vendor,
        monthly_cents: f.monthly_cents,
        currency: f.currency.to_ascii_uppercase(),
        expires: f.expires,
        quota_gib: f.quota_gib,
        reset_day: f.reset_day,
        cpu_limit: f.cpu_limit,
        public: f.public.is_some(),
        maintenance: f.maintenance.is_some(),
    };
    if id == 0 {
        let k = auth::generate();
        let hash = auth::hash(&k);
        let nid =
            s.db.call(move |db| {
                let tx = db.transaction()?;
                let id = store::create(&tx, &c, &hash, now())?;
                system::audit(&tx, "创建节点", &format!("节点 #{id}"))?;
                tx.commit()?;
                Ok(id)
            })
            .await?;
        return Ok(Html(lm_web::key_page(&brand(&s.db, &h).await?, &k, nid)).into_response());
    }
    s.db.call(move |db| {
        system::change(db, "编辑节点", &format!("节点 #{id}"), |db| {
            store::edit(db, id, &c)
        })
    })
    .await?;
    Ok(Redirect::to("/admin").into_response())
}
fn confirmed(s: &App, h: &HeaderMap, f: Action) -> Result<i64> {
    s.sessions.check(h, &f.csrf)?;
    f.id.filter(|id| *id > 0 && f.confirm.as_deref() == Some("on"))
        .ok_or(Error::Bad)
}
async fn delete(State(s): State<App>, h: HeaderMap, Form(f): Form<Action>) -> Result<Redirect> {
    let id = confirmed(&s, &h, f)?;
    s.db.call(move |db| {
        system::change(db, "删除节点", &format!("节点 #{id}"), |tx| {
            if tx.execute("DELETE FROM nodes WHERE id=?", [id])? == 0 {
                return Err(Error::Missing);
            }
            Ok(())
        })
    })
    .await?;
    Ok(Redirect::to("/admin"))
}
async fn rotate(State(s): State<App>, h: HeaderMap, Form(f): Form<Action>) -> Result<Html<String>> {
    let id = confirmed(&s, &h, f)?;
    let key = auth::generate();
    let digest = auth::hash(&key);
    s.db.call(move |db| {
        system::change(db, "轮换探针密钥", &format!("节点 #{id}"), |db| {
            store::rotate(db, id, &digest)
        })
    })
    .await?;
    Ok(Html(lm_web::key_page(&brand(&s.db, &h).await?, &key, id)))
}
