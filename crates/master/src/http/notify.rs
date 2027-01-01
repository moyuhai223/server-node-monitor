//! Only channel names cross the HTTP boundary. Secrets and destination URLs are not form fields.
use super::{App, Error, Form, HeaderMap, Html, Query, Redirect, Result, State, brand, now};
use crate::notifications;
use lm_core::notifications::{Rules, minute};
use lm_web::NotificationTab;
use serde::Deserialize;

#[derive(Deserialize)]
pub(super) struct Page {
    tab: Option<String>,
    node: Option<i64>,
    result: Option<String>,
}
pub(super) async fn page(
    State(s): State<App>,
    headers: HeaderMap,
    Query(q): Query<Page>,
) -> Result<Html<String>> {
    let csrf = s.sessions.require(&headers)?;
    let t = now();
    let channels = s.channels;
    let center =
        s.db.call(move |db| notifications::center(db, &channels, t))
            .await?;
    let tab = match q.tab.as_deref() {
        None | Some("overview") => NotificationTab::Overview,
        Some("rules") => {
            if let Some(node) = q.node
                && !center.nodes.iter().any(|n| n.node == node)
            {
                return Err(Error::Missing);
            }
            NotificationTab::Rules(q.node)
        }
        Some("delivery") => NotificationTab::Delivery,
        _ => return Err(Error::Bad),
    };
    let note = match q.result.as_deref() {
        Some("queued") => "测试通知已加入队列，刷新可查看投递结果。",
        Some("saved") => "本节点的告警规则已保存。",
        Some("updated") => "渠道状态已更新。",
        _ => "",
    };
    Ok(Html(lm_web::notification_center(
        &brand(&s.db, &headers).await?,
        &center,
        &csrf,
        tab,
        note,
        t,
    )))
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct PolicyForm {
    csrf: String,
    node: i64,
    cpu_limit: u8,
    offline_seconds: u32,
    cpu_seconds: u32,
    traffic_pct: u8,
    expiry_days: u8,
    latency_ms: u32,
    jitter_ms: u32,
    quiet_start: String,
    quiet_end: String,
    hook: Option<String>,
    telegram: Option<String>,
}
fn selected(value: Option<&str>) -> Result<bool> {
    match value {
        None => Ok(false),
        Some("on") => Ok(true),
        _ => Err(Error::Bad),
    }
}
pub(super) async fn save(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<PolicyForm>,
) -> Result<Redirect> {
    s.sessions.check(&h, &f.csrf)?;
    let quiet = match (f.quiet_start.as_str(), f.quiet_end.as_str()) {
        ("", "") => None,
        (a, b) => Some((minute(a).ok_or(Error::Bad)?, minute(b).ok_or(Error::Bad)?)),
    };
    let rules = Rules {
        offline_seconds: f.offline_seconds,
        cpu_seconds: f.cpu_seconds,
        traffic_pct: f.traffic_pct,
        expiry_days: f.expiry_days,
        latency_ms: f.latency_ms,
        jitter_ms: f.jitter_ms,
        quiet,
        hook: selected(f.hook.as_deref())?,
        telegram: selected(f.telegram.as_deref())?,
    };
    let node = f.node;
    s.db.call(move |db| notifications::save(db, node, f.cpu_limit, &rules))
        .await?;
    Ok(Redirect::to(&format!(
        "/admin/notifications?tab=rules&node={node}&result=saved"
    )))
}
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct ChannelForm {
    csrf: String,
    channel: String,
    enabled: Option<u8>,
}
fn check(s: &App, h: &HeaderMap, f: &ChannelForm) -> Result<()> {
    s.sessions.check(h, &f.csrf)?;
    if !s.channels.contains(&f.channel.as_str()) {
        return Err(Error::Bad);
    }
    Ok(())
}
pub(super) async fn toggle(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<ChannelForm>,
) -> Result<Redirect> {
    check(&s, &h, &f)?;
    let on = match f.enabled {
        Some(0) => false,
        Some(1) => true,
        _ => return Err(Error::Bad),
    };
    s.db.call(move |db| {
        crate::system::change(
            db,
            if on { "启用渠道" } else { "暂停渠道" },
            &f.channel,
            |db| notifications::toggle(db, &f.channel, on),
        )
    })
    .await?;
    Ok(Redirect::to("/admin/notifications?result=updated"))
}
pub(super) async fn test(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<ChannelForm>,
) -> Result<Redirect> {
    check(&s, &h, &f)?;
    if f.enabled.is_some() {
        return Err(Error::Bad);
    }
    s.db.call(move |db| notifications::enqueue_test(db, &f.channel, now()))
        .await?;
    Ok(Redirect::to(
        "/admin/notifications?tab=delivery&result=queued",
    ))
}
