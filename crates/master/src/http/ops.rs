//! Administrative request boundary. All mutations and exports require session + CSRF.
use super::{
    App, Error, Form, HeaderMap, Html, Query, Redirect, Result, State, english, header, now, store,
    system,
};
use axum::response::{IntoResponse, Response};
use lm_core::system::Settings;
use lm_web::SystemTab;
use serde::Deserialize;

#[derive(Deserialize)]
pub(super) struct Page {
    tab: Option<String>,
    result: Option<String>,
}

pub(super) async fn page(
    State(s): State<App>,
    h: HeaderMap,
    Query(q): Query<Page>,
) -> Result<Html<String>> {
    let csrf = s.sessions.require(&h)?;
    let tab = match q.tab.as_deref() {
        None | Some("overview") => SystemTab::Overview,
        Some("fleet") => SystemTab::Fleet,
        Some("audit") => SystemTab::Audit,
        Some("security") => SystemTab::Security,
        _ => return Err(Error::Bad),
    };
    let note = match q.result.as_deref() {
        Some("saved") => "设置已保存。",
        Some("updated") => "所选节点已更新。",
        Some("backup") => "备份已通过完整性检查。",
        Some("pruned") => "已按当前保留策略清理过期数据。",
        _ => "",
    };
    let uptime = s.files.started.elapsed().as_secs();
    let data = s.db.call(move |db| system::console(db, uptime)).await?;
    Ok(Html(lm_web::system_page(
        data.settings.brand(english(&h)),
        &data,
        &csrf,
        tab,
        note,
    )))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Preferences {
    csrf: String,
    zh: String,
    en: String,
    history_days: u16,
    audit_days: u16,
    automatic: Option<String>,
    keep: u8,
}
pub(super) async fn settings(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Preferences>,
) -> Result<Redirect> {
    s.sessions.check(&h, &f.csrf)?;
    let automatic = match f.automatic.as_deref() {
        None => false,
        Some("on") => true,
        _ => return Err(Error::Bad),
    };
    let prefs = Settings {
        zh: f.zh.trim().into(),
        en: f.en.trim().into(),
        history_days: f.history_days,
        audit_days: f.audit_days,
        automatic,
        keep: f.keep,
    };
    s.db.call(move |db| system::save(db, &prefs)).await?;
    Ok(Redirect::to("/admin/system?result=saved"))
}

pub(super) async fn bulk(
    State(s): State<App>,
    h: HeaderMap,
    Form(fields): Form<Vec<(String, String)>>,
) -> Result<Redirect> {
    let mut args = std::collections::HashMap::new();
    let mut ids = Vec::new();
    for (k, v) in fields {
        if k == "id" {
            ids.push(v.parse::<i64>().map_err(|_| Error::Bad)?);
        } else if !matches!(k.as_str(), "csrf" | "action" | "group" | "position")
            || args.insert(k, v).is_some()
        {
            return Err(Error::Bad);
        }
    }
    let value = |k: &str| args.get(k).map(String::as_str).ok_or(Error::Bad);
    s.sessions.check(&h, value("csrf")?)?;
    let change = match value("action")? {
        "group" => system::Edit::Group(value("group")?.trim().into()),
        "position" => system::Edit::Position(value("position")?.parse().map_err(|_| Error::Bad)?),
        "pause" => system::Edit::Maintenance(true),
        "resume" => system::Edit::Maintenance(false),
        _ => return Err(Error::Bad),
    };
    s.db.call(move |db| system::bulk(db, &ids, change)).await?;
    Ok(Redirect::to("/admin/system?tab=fleet&result=updated"))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Submit {
    csrf: String,
    confirm: Option<String>,
}

pub(super) async fn export(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Submit>,
) -> Result<Response> {
    s.sessions.check(&h, &f.csrf)?;
    let data =
        s.db.call(|db| {
            let t = now();
            let fleet = system::assets(db, t)?;
            system::audit(db, "导出节点清单", &format!("{} 个节点", fleet.len()))?;
            Ok(serde_json::json!({"schema":1,"exported_at":t,"nodes":fleet}))
        })
        .await?;
    Ok((
        [(
            header::CONTENT_DISPOSITION,
            "attachment; filename=lightning-nodes.json",
        )],
        axum::Json(data),
    )
        .into_response())
}

pub(super) async fn backup(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Submit>,
) -> Result<Redirect> {
    s.sessions.check(&h, &f.csrf)?;
    // Complete the job even if the client leaves while SQLite is copying.
    tokio::spawn(async move { s.files.run(s.db, false).await })
        .await
        .map_err(|_| Error::Server)??;
    Ok(Redirect::to("/admin/system?result=backup"))
}

pub(super) async fn prune(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Submit>,
) -> Result<Redirect> {
    s.sessions.check(&h, &f.csrf)?;
    if f.confirm.as_deref() != Some("on") {
        return Err(Error::Bad);
    }
    s.db.call(|db| {
        system::change(db, "清理过期数据", "按当前策略", |tx| {
            store::prune(tx, now())
        })
    })
    .await?;
    Ok(Redirect::to("/admin/system?result=pruned"))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Key {
    csrf: String,
    current: String,
    next: String,
    repeat: String,
}
pub(super) async fn key(
    State(s): State<App>,
    h: HeaderMap,
    Form(f): Form<Key>,
) -> Result<Response> {
    s.sessions.check(&h, &f.csrf)?;
    if f.next != f.repeat {
        return Err(Error::Bad);
    }
    let sessions = s.sessions.clone();
    let files = s.files.clone();
    s.db.call(move |db| {
        sessions.check(&h, &f.csrf)?;
        // A failed verifier write rolls back both the guard marker and success log.
        // Once renamed, the sidecar takes precedence even after a process crash.
        let tx = db.transaction()?;
        let changed = sessions.rotate(&f.current, &f.next, |digest| {
            tx.execute("INSERT OR IGNORE INTO admin_guard VALUES(1)", [])?;
            system::audit(&tx, "轮换管理员密钥", "管理中心")?;
            files.persist(digest).map_err(|_| Error::Server)
        });
        if let Err(error) = changed {
            tx.rollback()?;
            if !matches!(error, Error::Busy) {
                system::audit(db, "管理员密钥轮换失败", "管理中心")?;
            }
            return Err(error);
        }
        tx.commit()?;
        Ok(())
    })
    .await?;
    Ok((
        [(header::SET_COOKIE, s.cookie("", 0))],
        Redirect::to("/login"),
    )
        .into_response())
}
