//! System preferences, bounded audit events and atomic fleet edits.
use crate::{Error, Result, now, store};
use lm_core::system::{Asset, Console, LogEntry, Settings, Snapshot};
use rusqlite::{Connection, OptionalExtension, params};

pub fn settings(db: &Connection) -> Result<Settings> {
    let raw: Option<String> = db
        .query_row("SELECT data FROM system_settings WHERE id=1", [], |r| {
            r.get(0)
        })
        .optional()?;
    let prefs: Settings = raw
        .map(|s| serde_json::from_str(&s))
        .transpose()?
        .unwrap_or_default();
    if !prefs.valid() {
        return Err(Error::Server);
    }
    Ok(prefs)
}

/// Subjects are server-generated labels, never request bodies, tokens or node remarks.
pub fn audit(db: &Connection, action: &'static str, subject: &str) -> Result<()> {
    db.execute(
        "INSERT INTO audit_log(ts,action,subject) VALUES(?,?,?)",
        params![now(), action, subject],
    )?;
    Ok(())
}

pub fn change<T>(
    db: &mut Connection,
    action: &'static str,
    target: &str,
    work: impl FnOnce(&Connection) -> Result<T>,
) -> Result<T> {
    let tx = db.transaction()?;
    let value = work(&tx)?;
    audit(&tx, action, target)?;
    tx.commit()?;
    Ok(value)
}

pub fn save(db: &mut Connection, prefs: &Settings) -> Result<()> {
    if !prefs.valid() {
        return Err(Error::Bad);
    }
    change(db, "保存系统设置", "站点与保留策略", |tx| {
        tx.execute(
            "INSERT OR REPLACE INTO system_settings VALUES(1,?)",
            [serde_json::to_string(prefs)?],
        )?;
        Ok(())
    })
}

pub fn assets(db: &Connection, t: i64) -> Result<Vec<Asset>> {
    let mut stmt = db.prepare("SELECT node,label,position FROM node_layout")?;
    let mut layouts = stmt
        .query_map([], |r| {
            Ok((
                r.get::<_, i64>(0)?,
                (r.get::<_, String>(1)?, r.get::<_, i64>(2)?),
            ))
        })?
        .collect::<rusqlite::Result<std::collections::HashMap<_, _>>>()?;
    Ok(store::nodes(db, t)?
        .into_iter()
        .map(|n| {
            let (group, position) = layouts.remove(&n.view.id).unwrap_or_default();
            Asset {
                id: n.view.id,
                name: n.view.name,
                region: n.view.region,
                group,
                position,
                public: n.config.public,
                maintenance: n.config.maintenance,
                online: n.view.online,
                seen: n.view.seen,
                agent_version: n.report.map(|r| r.agent_version).unwrap_or_default(),
                traffic_bytes: n.traffic,
            }
        })
        .collect())
}

pub enum Edit {
    Group(String),
    Position(i64),
    Maintenance(bool),
}

pub fn bulk(db: &mut Connection, ids: &[i64], update: Edit) -> Result<()> {
    let mut unique = std::collections::HashSet::new();
    if ids.is_empty() || ids.len() > 200 || ids.iter().any(|id| *id <= 0 || !unique.insert(*id)) {
        return Err(Error::Bad);
    }
    let action = match &update {
        Edit::Group(label)
            if label.chars().count() <= 24 && !label.chars().any(char::is_control) =>
        {
            "设置节点分组"
        }
        Edit::Position(p) if (-10000..=10000).contains(p) => "设置展示顺序",
        Edit::Maintenance(true) => "进入维护",
        Edit::Maintenance(false) => "结束维护",
        _ => return Err(Error::Bad),
    };
    let subject = format!(
        "节点 #{}",
        ids.iter()
            .map(i64::to_string)
            .collect::<Vec<_>>()
            .join(", #")
    );
    change(db, action, &subject, |tx| {
        for &id in ids {
            let raw: String = tx
                .query_row("SELECT config FROM nodes WHERE id=?", [id], |r| r.get(0))
                .optional()?
                .ok_or(Error::Missing)?;
            match &update {
                Edit::Group(label) => {
                    tx.execute(
                        "INSERT INTO node_layout(node,label) VALUES(?,?)
                         ON CONFLICT(node) DO UPDATE SET label=excluded.label",
                        params![id, label],
                    )?;
                }
                Edit::Position(p) => {
                    tx.execute(
                        "INSERT INTO node_layout(node,position) VALUES(?,?)
                         ON CONFLICT(node) DO UPDATE SET position=excluded.position",
                        params![id, p],
                    )?;
                }
                Edit::Maintenance(on) => {
                    let mut config: lm_core::Config = serde_json::from_str(&raw)?;
                    config.maintenance = *on;
                    store::edit(tx, id, &config)?;
                }
            }
        }
        Ok(())
    })
}

pub fn console(db: &Connection, uptime: u64) -> Result<Console> {
    let mut stmt =
        db.prepare("SELECT ts,action,subject FROM audit_log ORDER BY id DESC LIMIT 80")?;
    let recent = stmt
        .query_map([], |r| {
            Ok(LogEntry {
                ts: r.get(0)?,
                action: r.get(1)?,
                subject: r.get(2)?,
            })
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    let mut stmt =
        db.prepare("SELECT ts,bytes,automatic,name FROM backup_index ORDER BY ts DESC LIMIT 30")?;
    let backups = stmt
        .query_map([], |r| {
            Ok(Snapshot {
                ts: r.get(0)?,
                bytes: r.get(1)?,
                automatic: r.get(2)?,
                name: r.get(3)?,
            })
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    let database_bytes = db.query_row(
        "SELECT page_count*page_size FROM pragma_page_count,pragma_page_size",
        [],
        |r| r.get(0),
    )?;
    let queued = db.query_row("SELECT count(*) FROM outbox WHERE tries<3", [], |r| {
        r.get(0)
    })?;
    Ok(Console {
        settings: settings(db)?,
        assets: assets(db, now())?,
        recent,
        backups,
        database_bytes,
        queued,
        uptime,
    })
}
