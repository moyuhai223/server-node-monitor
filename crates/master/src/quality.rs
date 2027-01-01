//! Per-route state and weighted quality history. Writes share the report transaction.
use crate::{Result, now, store};
use lm_core::{
    OFFLINE_SECS,
    quality::{Kind, MAX_AGE, Outcome, QualityPoint, Reading, RouteHistory},
};
use rusqlite::{Connection, Transaction, params};

struct State {
    label: String,
    kind: Kind,
    at: i64,
    latency: Option<u32>,
    unavailable: bool,
    streak: i32,
}
impl State {
    fn outcome(&self) -> Outcome {
        if self.unavailable {
            Outcome::Unavailable
        } else {
            self.latency.map_or(Outcome::Miss, Outcome::Reply)
        }
    }
    fn alarm(&self) -> String {
        format!("线路质量异常 · {} · {}", self.kind.name(), self.label)
    }
}
fn states(db: &Connection, id: i64) -> Result<Vec<State>> {
    let mut query=db.prepare_cached("SELECT label,kind,last_at,latency,unavailable,streak FROM route_state WHERE node=? ORDER BY label")?;
    let rows = query.query_map([id], |r| {
        Ok(State {
            label: r.get(0)?,
            kind: if r.get::<_, String>(1)? == "ICMP" {
                Kind::Icmp
            } else {
                Kind::Tcp
            },
            at: r.get(2)?,
            latency: r.get(3)?,
            unavailable: r.get(4)?,
            streak: r.get(5)?,
        })
    })?;
    Ok(rows.collect::<rusqlite::Result<_>>()?)
}

// Three successive bad readings open an incident; three good readings close it.
// Unknown results, a long pause, or maintenance break a streak, never imply recovery.
fn streak(
    previous: i32,
    outcome: Outcome,
    jitter: Option<u32>,
    muted: bool,
    rules: &lm_core::notifications::Rules,
) -> i32 {
    if muted || outcome == Outcome::Unavailable {
        return 0;
    }
    let bad = outcome == Outcome::Miss
        || matches!(outcome,Outcome::Reply(v) if v>=rules.latency_ms*1000)
        || jitter.is_some_and(|v| v >= rules.jitter_ms * 1000);
    if bad {
        previous.clamp(0, 2) + 1
    } else {
        previous.clamp(-2, 0) - 1
    }
}

pub fn record(db: &Transaction<'_>, id: i64, batch: &[Reading], t: i64, muted: bool) -> Result<()> {
    let rules = crate::notifications::rules(db, id)?;
    let old = states(db, id)?;
    // A batch describes the whole local configuration. Remove obsolete aliases,
    // their history and their cooldowns rather than mixing different destinations.
    for s in &old {
        if !batch.iter().any(|r| r.label == s.label && r.kind == s.kind) {
            db.execute(
                "DELETE FROM route_state WHERE node=? AND label=?",
                params![id, s.label],
            )?;
            db.execute(
                "DELETE FROM alarm WHERE node=? AND kind=?",
                params![id, s.alarm()],
            )?;
        }
    }
    for r in batch {
        let previous = old.iter().find(|s| {
            s.label == r.label && s.kind == r.kind && (0..=MAX_AGE).contains(&(t - s.at))
        });
        let latency = if let Outcome::Reply(us) = r.outcome {
            Some(us)
        } else {
            None
        };
        let jitter = latency
            .zip(previous.and_then(|s| s.latency))
            .map(|(a, b)| a.abs_diff(b));
        let run = streak(
            previous.map_or(0, |s| s.streak),
            r.outcome,
            jitter,
            muted,
            &rules,
        );
        let unavailable = r.outcome == Outcome::Unavailable;
        db.execute("INSERT INTO route_state(node,label,kind,last_at,latency,unavailable,streak) VALUES(?,?,?,?,?,?,?)
            ON CONFLICT(node,label) DO UPDATE SET last_at=excluded.last_at,latency=excluded.latency,
            unavailable=excluded.unavailable,streak=excluded.streak",
            params![id,r.label,r.kind.name(),t,latency,unavailable,run])?;
        db.execute("INSERT INTO route_samples VALUES(?,?,60,?,?,?,?,?,?,?)
            ON CONFLICT(node,label,span,ts) DO UPDATE SET sent=sent+excluded.sent,failed=failed+excluded.failed,
            unavailable=unavailable+excluded.unavailable,latency=latency+excluded.latency,
            jitter=jitter+excluded.jitter,pairs=pairs+excluded.pairs",
            params![id,r.label,t/60*60,!unavailable,r.outcome==Outcome::Miss,unavailable,latency.unwrap_or(0),jitter.unwrap_or(0),jitter.is_some()])?;
    }
    Ok(())
}

pub fn alerts(db: &Connection, id: i64, t: i64) -> Result<Vec<(String, bool)>> {
    Ok(states(db, id)?
        .into_iter()
        .filter(|s| s.streak.abs() == 3 && (0..=MAX_AGE).contains(&(t - s.at)))
        .map(|s| (s.alarm(), s.streak > 0))
        .collect())
}

pub fn compact(db: &Transaction<'_>, src: i64, dest: i64, before: i64) -> Result<()> {
    db.execute(
        "INSERT INTO route_samples SELECT node,label,?1,(ts/?1)*?1,
         sum(sent),sum(failed),sum(unavailable),sum(latency),sum(jitter),sum(pairs)
         FROM route_samples WHERE span=?2 AND ts<?3 GROUP BY node,label,ts/?1",
        params![dest, src, before],
    )?;
    db.execute(
        "DELETE FROM route_samples WHERE span=? AND ts<?",
        params![src, before],
    )?;
    Ok(())
}

pub fn history(db: &Connection, id: i64, days: i64, private: bool) -> Result<Vec<RouteHistory>> {
    let (span, maintenance) = store::window(db, id, days, private)?;
    let t = now();
    let seen: i64 = db
        .prepare_cached("SELECT seen FROM nodes WHERE id=?")?
        .query_row([id], |r| r.get(0))?;
    let mut query = db.prepare_cached(
        "SELECT (ts/?1)*?1 AS bucket,sum(sent),sum(failed),sum(unavailable),
        sum(latency),sum(jitter),sum(pairs) FROM route_samples WHERE node=?2 AND label=?3 AND span IN (60,3600,86400) AND ts>=?4
        GROUP BY bucket ORDER BY bucket",
    )?;
    let mean = |sum: f64, count: u64| match count {
        0 => None,
        n => Some(sum / n as f64),
    };
    let mut routes = vec![];
    for s in states(db, id)? {
        let rows = query.query_map(params![span, id, s.label, t - days * 86400], |r| {
            let sent: u64 = r.get(1)?;
            let failed: u64 = r.get(2)?;
            let pairs: u64 = r.get(6)?;
            let latency: f64 = r.get(4)?;
            let jitter: f64 = r.get(5)?;
            Ok(QualityPoint {
                ts: r.get(0)?,
                sent,
                failed,
                unavailable: r.get(3)?,
                latency_ms: mean(latency / 1000., sent - failed),
                jitter_pairs: pairs,
                jitter_ms: mean(jitter / 1000., pairs),
                failure_pct: mean(100. * failed as f64, sent),
            })
        })?;
        let fresh = !maintenance
            && seen > 0
            && (0..=OFFLINE_SECS).contains(&(t - seen))
            && (0..=MAX_AGE).contains(&(t - s.at));
        let latest = fresh.then(|| s.outcome());
        routes.push(RouteHistory {
            label: s.label,
            kind: s.kind,
            last_at: s.at,
            latest,
            points: rows.collect::<rusqlite::Result<_>>()?,
        });
    }
    Ok(routes)
}
