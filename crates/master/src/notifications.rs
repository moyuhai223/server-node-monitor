//! Notification policy, audit trail and read model. No addresses or tokens in SQLite.
use crate::{Error, Result, store};
use lm_core::{
    Config,
    notifications::{CHANNELS, Center, ChannelView, Delivery, Incident, PolicyView, Rules},
};
use rusqlite::{Connection, OptionalExtension, Transaction, params};

pub fn rules(db: &Connection, node: i64) -> Result<Rules> {
    let json: Option<String> = db
        .prepare_cached("SELECT data FROM alert_rules WHERE node=?")?
        .query_row([node], |r| r.get(0))
        .optional()?;
    decode(json)
}
fn decode(json: Option<String>) -> Result<Rules> {
    let r: Rules = json
        .map(|v| serde_json::from_str(&v))
        .transpose()?
        .unwrap_or_default();
    if !r.valid() {
        return Err(Error::Server);
    }
    Ok(r)
}
pub fn save(db: &mut Connection, id: i64, cpu: u8, policy: &Rules) -> Result<()> {
    if id <= 0 || !policy.valid() || !(1..=100).contains(&cpu) {
        return Err(Error::Bad);
    }
    let tx = db.transaction()?;
    let raw: String = tx
        .query_row("SELECT config FROM nodes WHERE id=?", [id], |row| {
            row.get(0)
        })
        .optional()?
        .ok_or(Error::Missing)?;
    let mut config: Config = serde_json::from_str(&raw)?;
    if config.cpu_limit != cpu {
        config.cpu_limit = cpu;
        store::edit(&tx, id, &config)?;
    }
    let old = rules(&tx, id)?;
    if (old.latency_ms, old.jitter_ms) != (policy.latency_ms, policy.jitter_ms) {
        tx.execute("UPDATE route_state SET streak=0 WHERE node=?", [id])?;
    }
    tx.execute("INSERT INTO alert_rules(node,data) VALUES(?,?) ON CONFLICT(node) DO UPDATE SET data=excluded.data",params![id,serde_json::to_string(policy)?])?;
    crate::system::audit(&tx, "修改告警规则", &format!("节点 #{id}"))?;
    tx.commit()?;
    Ok(())
}
fn preference(db: &Connection, channel: &str) -> Result<(bool, i64)> {
    if !CHANNELS.contains(&channel) {
        return Err(Error::Bad);
    }
    Ok(db
        .prepare_cached("SELECT enabled,tested FROM channel_prefs WHERE channel=?")?
        .query_row([channel], |r| Ok((r.get(0)?, r.get(1)?)))
        .optional()?
        .unwrap_or((true, 0)))
}
pub fn enabled(db: &Connection, channel: &str) -> Result<bool> {
    Ok(preference(db, channel)?.0)
}
pub fn toggle(db: &Connection, channel: &str, on: bool) -> Result<()> {
    if !CHANNELS.contains(&channel) {
        return Err(Error::Bad);
    }
    db.execute("INSERT INTO channel_prefs(channel,enabled) VALUES(?,?) ON CONFLICT(channel) DO UPDATE SET enabled=excluded.enabled",params![channel,on])?;
    Ok(())
}
pub fn enqueue_test(db: &mut Connection, channel: &str, t: i64) -> Result<()> {
    let tx = db.transaction()?;
    let (on, tested) = preference(&tx, channel)?;
    if !on {
        return Err(Error::Bad);
    }
    if tested > 0 && t - tested < 60 {
        return Err(Error::Busy);
    }
    tx.execute("INSERT INTO channel_prefs(channel,tested) VALUES(?,?) ON CONFLICT(channel) DO UPDATE SET tested=excluded.tested",params![channel,t])?;
    tx.execute("INSERT INTO events(ts,name,message) VALUES(?,'Lightning Monitor','测试通知 · 渠道连通性检查')",[t])?;
    let id = tx.last_insert_rowid();
    tx.execute(
        "INSERT INTO event_info VALUES(?,NULL,'测试通知',?,'test',0)",
        params![id, t],
    )?;
    tx.execute(
        "INSERT INTO outbox(event,channel,due) VALUES(?,?,?)",
        params![id, channel, t],
    )?;
    crate::system::audit(&tx, "测试通知渠道", channel)?;
    tx.commit()?;
    Ok(())
}

pub fn log_incident(
    tx: &Transaction<'_>,
    id: i64,
    node: i64,
    kind: &str,
    started: i64,
    active: bool,
    silent: bool,
) -> Result<()> {
    tx.execute(
        "INSERT INTO event_info VALUES(?,?,?,?,?,?)",
        params![
            id,
            node,
            kind,
            started,
            if active { "alert" } else { "recovery" },
            silent
        ],
    )?;
    Ok(())
}

/// Re-check at dispatch too: an old retry must not bypass a new quiet period or node removal.
pub fn blocked(
    db: &Connection,
    node: Option<i64>,
    channel: &str,
    t: i64,
) -> Result<Option<&'static str>> {
    if !enabled(db, channel)? {
        return Ok(Some("渠道已暂停"));
    }
    if let Some(id) = node {
        let raw: Option<String> = db
            .query_row("SELECT config FROM nodes WHERE id=?", [id], |r| r.get(0))
            .optional()?;
        let Some(raw) = raw else {
            return Ok(Some("节点已删除"));
        };
        if serde_json::from_str::<Config>(&raw)?.maintenance {
            return Ok(Some("维护中"));
        }
        let r = rules(db, id)?;
        if !r.allows(channel) {
            return Ok(Some("节点已停用该渠道"));
        }
        if r.silent(t) {
            return Ok(Some("静默时段"));
        }
    }
    Ok(None)
}

pub fn center(db: &Connection, available: &[&str], t: i64) -> Result<Center> {
    let mut view = Center::default();
    for key in CHANNELS {
        let (enabled, tested) = preference(db, key)?;
        view.channels.push(ChannelView {
            key,
            configured: available.contains(&key),
            enabled,
            next_test: tested + 60,
        });
    }
    let mut q=db.prepare("SELECT n.id,n.config,p.data FROM nodes n LEFT JOIN alert_rules p ON p.node=n.id ORDER BY n.id")?;
    let mut rows = q.query([])?;
    while let Some(row) = rows.next()? {
        let config: Config = serde_json::from_str(&row.get::<_, String>(1)?)?;
        let data: Option<String> = row.get(2)?;
        view.nodes.push(PolicyView {
            node: row.get(0)?,
            name: config.name,
            cpu_limit: config.cpu_limit,
            custom: data.is_some(),
            rules: decode(data)?,
        });
    }
    let mut q=db.prepare("SELECT n.config,a.kind,a.notified,p.data FROM alarm a JOIN nodes n ON a.node=n.id LEFT JOIN alert_rules p ON p.node=n.id WHERE a.active=1 ORDER BY a.notified DESC")?;
    let mut rows = q.query([])?;
    while let Some(row) = rows.next()? {
        let config: Config = serde_json::from_str(&row.get::<_, String>(0)?)?;
        let silent = config.maintenance || decode(row.get(3)?)?.silent(t);
        view.active.push(Incident {
            name: config.name,
            kind: row.get(1)?,
            started: row.get(2)?,
            ended: None,
            silent,
        });
    }
    let mut q=db.prepare("SELECT e.name,i.kind,i.started,e.ts,i.silent FROM event_info i JOIN events e ON e.id=i.event WHERE i.phase='recovery' ORDER BY i.event DESC LIMIT 60")?;
    view.recovered = q
        .query_map([], |row| {
            Ok(Incident {
                name: row.get(0)?,
                kind: row.get(1)?,
                started: row.get(2)?,
                ended: row.get(3)?,
                silent: row.get(4)?,
            })
        })?
        .collect::<rusqlite::Result<_>>()?;
    view.recovered_today=db.query_row("SELECT count(*) FROM event_info i JOIN events e ON e.id=i.event WHERE i.phase='recovery' AND e.ts>=?",[t-86400],|r|r.get(0))?;
    view.pending = db.query_row("SELECT count(*) FROM outbox WHERE tries<3", [], |r| {
        r.get(0)
    })?;
    view.failed = db.query_row("SELECT count(*) FROM outbox WHERE tries>=3", [], |r| {
        r.get(0)
    })?;
    // The pending row and each completed attempt have independent timestamps.
    let mut q=db.prepare("SELECT d.event,e.name,e.message,d.channel,d.attempt,d.ts,d.status,d.detail
       FROM (SELECT event,channel,tries+1 AS attempt,due AS ts,'pending' AS status,'' AS detail FROM outbox WHERE tries<3
       UNION ALL SELECT event,channel,attempt,ts,status,detail FROM delivery_log) d
       JOIN events e ON e.id=d.event ORDER BY d.ts DESC,d.event DESC,d.attempt DESC LIMIT 100")?;
    view.deliveries = q
        .query_map([], |r| {
            Ok(Delivery {
                event: r.get(0)?,
                name: r.get(1)?,
                message: r.get(2)?,
                channel: r.get(3)?,
                attempt: r.get(4)?,
                ts: r.get(5)?,
                status: r.get(6)?,
                detail: r.get(7)?,
            })
        })?
        .collect::<rusqlite::Result<_>>()?;
    Ok(view)
}
