use crate::{Error, Result, analytics, now};
use lm_core::analytics::{DAY, boundary, midnight};
use lm_core::{Config, Event, Node, OFFLINE_SECS, Point, PublicNode, Report, counters, cycle};
use rusqlite::{Connection, OptionalExtension, params};
use std::sync::Arc;
use std::{path::Path, time::Duration};
use tokio::sync::Mutex;

/// One SQLite owner. Transactions never escape the blocking thread or cross an await point.
#[derive(Clone)]
pub struct Store(Arc<Mutex<Connection>>);
impl Store {
    pub fn open(path: &Path) -> anyhow::Result<Self> {
        let db = Connection::open(path)?;
        db.set_prepared_statement_cache_capacity(64);
        db.busy_timeout(std::time::Duration::from_secs(3))?;
        let v: i32 = db.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        let app: i32 = db.query_row("PRAGMA application_id", [], |r| r.get(0))?;
        let tables: i32 = db.query_row(
            "SELECT count(*) FROM sqlite_master WHERE type='table'",
            [],
            |r| r.get(0),
        )?;
        anyhow::ensure!(
            (app == 0 && v == 0 && tables == 0) || (app == 0x4c4d3201 && v == 1),
            "not a Lightning v2 database"
        );
        db.execute_batch(include_str!("schema.sql"))?;
        db.pragma_update(None, "application_id", 0x4c4d3201_i32)?;
        Ok(Self(Arc::new(Mutex::new(db))))
    }
    pub async fn call<T, F>(&self, f: F) -> Result<T>
    where
        T: Send + 'static,
        F: FnOnce(&mut Connection) -> Result<T> + Send + 'static,
    {
        // Queue async callers before entering the blocking pool. A slow disk must not
        // occupy every Tokio blocking worker while they all wait for one SQLite handle.
        let mut db = tokio::time::timeout(Duration::from_secs(3), self.0.clone().lock_owned())
            .await
            .map_err(|_| Error::Busy)?;
        tokio::task::spawn_blocking(move || f(&mut db))
            .await
            .map_err(|_| Error::Server)?
    }
}

pub fn create(db: &Connection, c: &Config, key: &[u8], now: i64) -> Result<i64> {
    if !c.valid() {
        return Err(Error::Bad);
    }
    db.execute(
        "INSERT INTO nodes(config,key_hash,created) VALUES(?,?,?)",
        params![serde_json::to_string(c)?, key, now],
    )?;
    Ok(db.last_insert_rowid())
}
pub fn edit(db: &Connection, id: i64, c: &Config) -> Result<()> {
    if !c.valid() {
        return Err(Error::Bad);
    }
    let period = cycle(now(), c.reset_day);
    // The current bill is cached for the dashboard and alert evaluator. A change
    // of reset day must rebuild it even when the month index happens to match.
    if db.execute(
        "UPDATE nodes SET hot_since=CASE WHEN json_extract(config,'$.cpu_limit')=?1 THEN hot_since END,
         traffic=CASE WHEN json_extract(config,'$.reset_day')=?2 THEN traffic ELSE
           (SELECT CAST(TOTAL(rx+tx) AS INTEGER) FROM daily_traffic WHERE node=?3 AND day>=?4 AND day<?5) END,
         cycle=CASE WHEN json_extract(config,'$.reset_day')=?2 THEN cycle ELSE ?6 END,
         config=?7 WHERE id=?3",
        params![
            c.cpu_limit, c.reset_day, id, boundary(period, c.reset_day),
            boundary(period + 1, c.reset_day), period, serde_json::to_string(c)?,
        ],
    )? == 0
    {
        return Err(Error::Missing);
    }
    Ok(())
}
pub fn rotate(db: &Connection, id: i64, key: &[u8]) -> Result<()> {
    let changed = db.execute(
        "UPDATE nodes SET key_hash=?, seen=0, seen_ms=0, report=NULL, peer='',
         down=0, up=0, hot_since=NULL, created=? WHERE id=?",
        params![key, now(), id],
    )?;
    if changed == 0 {
        return Err(Error::Missing);
    }
    Ok(())
}
pub fn receive(db: &mut Connection, key: &[u8], r: Report, peer: String, ms: i64) -> Result<()> {
    if !r.valid() {
        return Err(Error::Bad);
    }
    let tx = db.transaction()?;
    let t = ms / 1000;
    let (id, conf, previous, prev_ms, last_cycle, total, since) = tx
        .prepare_cached(
            "SELECT id,config,report,seen_ms,cycle,traffic,hot_since FROM nodes WHERE key_hash=?",
        )?
        .query_row([key], |row| {
            Ok((
                row.get::<_, i64>(0)?,
                row.get::<_, String>(1)?,
                row.get::<_, Option<String>>(2)?,
                row.get::<_, i64>(3)?,
                row.get::<_, i32>(4)?,
                row.get::<_, u64>(5)?,
                row.get::<_, Option<i64>>(6)?,
            ))
        })
        .optional()?
        .ok_or(Error::Unauthorized)?;
    let c: Config = serde_json::from_str(&conf)?;
    let (rx, up) = if let Some(raw) = previous {
        let old: Report = serde_json::from_str(&raw)?;
        if old.boot == r.boot && r.seq <= old.seq {
            return Err(Error::Conflict);
        }
        if ms - prev_ms < 250 {
            return Err(Error::Busy);
        }
        counters(&old, &r)
    } else {
        (0, 0)
    };
    if let Some(batch) = &r.routes {
        crate::quality::record(&tx, id, batch, t, c.maintenance)?;
    }
    analytics::record(&tx, id, t, rx, up)?;
    analytics::observe(&tx, id, t, t, c.maintenance)?;
    let dt = (ms - prev_ms).max(1) as u64;
    let rate = |v: u64| v.saturating_mul(1000) / dt;
    let period = cycle(t, c.reset_day);
    let traffic = if last_cycle == period { total } else { 0u64 };
    let traffic = traffic
        .saturating_add(rx)
        .saturating_add(up)
        .min(i64::MAX as u64);
    let hot = (r.cpu_pct >= c.cpu_limit as f32).then_some(if ms - prev_ms > OFFLINE_SECS * 1000 {
        t
    } else {
        since.unwrap_or(t)
    });
    tx.prepare_cached(
        "UPDATE nodes SET report=?, seen=?, seen_ms=?, peer=?, down=?, up=?,
         cycle=?, traffic=?, hot_since=? WHERE id=?",
    )?
    .execute(params![
        serde_json::to_string(&r)?,
        t,
        ms,
        peer,
        rate(rx),
        rate(up),
        period,
        traffic,
        hot,
        id
    ])?;
    tx.prepare_cached(
        "INSERT INTO metrics(node,ts,span,cpu,memory,rx,tx,samples) VALUES(?,?,60,?,?,?,?,1)
         ON CONFLICT(node,span,ts) DO UPDATE SET cpu=cpu+excluded.cpu,
         memory=memory+excluded.memory, rx=rx+excluded.rx, tx=tx+excluded.tx, samples=samples+1",
    )?
    .execute(params![id, t / 60 * 60, r.cpu_pct, r.ram_pct(), rx, up])?;
    tx.commit()?;
    Ok(())
}
fn decode_node(row: &rusqlite::Row<'_>, t: i64) -> Result<Node> {
    let c: Config = serde_json::from_str(&row.get::<_, String>(1)?)?;
    let seen: i64 = row.get(2)?;
    let online = seen > 0 && t - seen <= OFFLINE_SECS;
    let report: Option<Report> = row
        .get::<_, Option<String>>(3)?
        .map(|s| serde_json::from_str(&s))
        .transpose()?;
    let empty = Report::default();
    let r = report.as_ref().unwrap_or(&empty);
    let view = PublicNode {
        location: None,
        id: row.get(0)?,
        name: c.name.clone(),
        region: c.region.clone(),
        maintenance: c.maintenance,
        online,
        seen,
        cpu: r.cpu_pct,
        memory: r.ram_pct(),
        disk: r.disk_pct(),
        down: if online { row.get(4)? } else { 0 },
        up: if online { row.get(5)? } else { 0 },
        uptime: r.uptime,
        probe_ms: r.probe_ms,
    };
    let traffic = if row.get::<_, i32>(7)? == cycle(t, c.reset_day) {
        row.get(6)?
    } else {
        0
    };
    Ok(Node {
        view,
        config: c,
        report,
        traffic,
        peer: row.get(8)?,
        created: row.get(9)?,
        hot_since: row.get(10)?,
    })
}

// Keep both projections in the exact order decode_node consumes.
const LIST: &str =
    "SELECT id,config,seen,report,down,up,traffic,cycle,peer,created,hot_since FROM nodes
         ORDER BY COALESCE((SELECT position FROM node_layout WHERE node=nodes.id),0), id";
const SINGLE: &str = "SELECT id,config,seen,report,down,up,traffic,cycle,peer,created,hot_since FROM nodes WHERE id=?";

pub fn node(db: &Connection, id: i64, t: i64, private: bool) -> Result<Node> {
    let mut query = db.prepare_cached(SINGLE)?;
    let mut rows = query.query([id])?;
    let n = decode_node(rows.next()?.ok_or(Error::Missing)?, t)?;
    if !private && !n.config.public {
        return Err(Error::Missing);
    }
    Ok(n)
}

fn project<T>(
    db: &Connection,
    t: i64,
    mut select: impl FnMut(Node) -> Option<T>,
) -> Result<Vec<T>> {
    let mut stmt = db.prepare_cached(LIST)?;
    let mut rows = stmt.query([])?;
    let mut all = Vec::new();
    while let Some(row) = rows.next()? {
        if let Some(item) = select(decode_node(row, t)?) {
            all.push(item);
        }
    }
    Ok(all)
}
pub fn nodes(db: &Connection, t: i64) -> Result<Vec<Node>> {
    project(db, t, Some)
}
pub fn public(db: &Connection, t: i64, locator: &crate::geo::Locator) -> Result<Vec<PublicNode>> {
    project(db, t, |mut node| {
        if !node.config.public {
            return None;
        }
        locator.apply(&mut node);
        Some(node.view)
    })
}
pub fn window(db: &Connection, id: i64, days: i64, private: bool) -> Result<(i64, bool)> {
    let conf: String = db
        .prepare_cached("SELECT config FROM nodes WHERE id=?")?
        .query_row([id], |r| r.get(0))
        .optional()?
        .ok_or(Error::Missing)?;
    let config = serde_json::from_str::<Config>(&conf)?;
    if !private && !config.public {
        return Err(Error::Missing);
    }
    let span = match days {
        1 => 60,
        7 => 3600,
        30 => 86400,
        _ => return Err(Error::Bad),
    };
    Ok((span, config.maintenance))
}
pub fn history(db: &Connection, id: i64, days: i64, private: bool) -> Result<Vec<Point>> {
    let (span, _) = window(db, id, days, private)?;
    let mut stmt = db.prepare_cached(
        "SELECT (ts/?1)*?1 AS bucket, sum(cpu)/sum(samples), sum(memory)/sum(samples),
         sum(rx), sum(tx) FROM metrics WHERE node=?2 AND span IN (60,3600,86400) AND ts>=?3 GROUP BY bucket ORDER BY bucket",
    )?;
    let it = stmt.query_map(params![span, id, now() - days * 86400], |r| {
        Ok(Point {
            ts: r.get(0)?,
            cpu: r.get(1)?,
            memory: r.get(2)?,
            rx: r.get(3)?,
            tx: r.get(4)?,
        })
    })?;
    Ok(it.collect::<rusqlite::Result<_>>()?)
}
/// Only move closed buckets. Rows store sums + counts to preserve weighted averages.
pub fn compact(db: &mut Connection, t: i64) -> Result<()> {
    let tx = db.transaction()?;
    for (src, dest, age) in [(60, 3600, 86400), (3600, 86400, 7 * 86400)] {
        let before = (t - age) / dest * dest;
        crate::quality::compact(&tx, src, dest, before)?;
        tx.execute(
            "INSERT INTO metrics SELECT node,(ts/?1)*?1,?1,SUM(cpu),SUM(memory),
             SUM(rx),SUM(tx),SUM(samples) FROM metrics WHERE span=?2 AND ts<?3 GROUP BY node,ts/?1",
            params![dest, src, before],
        )?;
        tx.execute(
            "DELETE FROM metrics WHERE span=? AND ts<?",
            params![src, before],
        )?;
    }
    prune(&tx, t)?;
    tx.commit()?;
    Ok(())
}

/// Pruning never removes current alarms, queued deliveries, node settings or billing counters.
pub fn prune(tx: &Connection, t: i64) -> Result<()> {
    let limits = crate::system::settings(tx)?;
    tx.execute(
        "DELETE FROM audit_log WHERE ts<?",
        [t - i64::from(limits.audit_days) * DAY],
    )?;
    tx.execute(
        "DELETE FROM availability WHERE day<?",
        [midnight(t) - 29 * DAY],
    )?;
    tx.execute(
        "DELETE FROM daily_traffic WHERE day<?",
        [boundary(cycle(t, 1) - 11, 1)],
    )?;
    for sql in [
        "DELETE FROM metrics WHERE ts<?",
        "DELETE FROM route_samples WHERE ts<?",
        "DELETE FROM events WHERE ts<? AND NOT EXISTS (SELECT 1 FROM outbox WHERE event=events.id AND tries<3)",
    ] {
        tx.execute(sql, [t - i64::from(limits.history_days) * DAY])?;
    }
    Ok(())
}
pub fn events(db: &Connection) -> Result<Vec<Event>> {
    let mut stmt = db.prepare("SELECT ts,name,message FROM events ORDER BY id DESC LIMIT 60")?;
    let it = stmt.query_map([], |r| {
        Ok(Event {
            ts: r.get(0)?,
            name: r.get(1)?,
            message: r.get(2)?,
        })
    })?;
    Ok(it.collect::<rusqlite::Result<_>>()?)
}
