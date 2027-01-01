//! Durable daily totals and a connection-local observation cursor. The heartbeat
//! and the ten-second evaluator share the same serialized transaction boundary.
use crate::{Error, Result};
use lm_core::{
    OFFLINE_SECS,
    analytics::{Analysis, Availability, Bill, DAY, Rank, Time, Traffic, boundary, midnight},
    cycle,
};
use rusqlite::{Connection, OptionalExtension, params};

pub fn record(db: &Connection, id: i64, t: i64, rx: u64, tx: u64) -> Result<()> {
    db.prepare_cached(
        "INSERT INTO daily_traffic VALUES(?,?,?,?,?) ON CONFLICT(node,day) DO UPDATE SET
        rx=CAST(rx+excluded.rx AS INTEGER), tx=CAST(tx+excluded.tx AS INTEGER)",
    )?
    .execute(params![id, midnight(t), t, rx, tx])?;
    Ok(())
}

pub fn observe(db: &Connection, id: i64, t: i64, seen: i64, maintenance: bool) -> Result<()> {
    if seen == 0 {
        return Ok(());
    }
    let previous = db
        .prepare_cached("SELECT at,valid_until FROM observation WHERE node=?")?
        .query_row([id], |row| {
            Ok((row.get::<_, i64>(0)?, row.get::<_, i64>(1)?))
        })
        .optional()?;
    if let Some((at, until)) = previous {
        if t < at {
            return Ok(());
        }
        // A gap in the monitor itself is not evidence of node downtime. A
        // maintenance boundary conservatively excludes the touching interval.
        if t - at <= OFFLINE_SECS {
            let mut pos = at;
            while pos < t {
                let day = midnight(pos);
                let stop = t.min(day + DAY);
                let paused = if until == 0 || maintenance {
                    stop - pos
                } else {
                    0
                };
                let online = if paused > 0 {
                    0
                } else {
                    until.clamp(pos, stop) - pos
                };
                let offline = stop - pos - online - paused;
                let outage = offline > 0 && pos <= until;
                db.prepare_cached(
                    "INSERT INTO availability VALUES(?,?,?,?,?,?) ON CONFLICT(node,day) DO UPDATE SET
                     online=online+excluded.online,offline=offline+excluded.offline,
                     maintenance=maintenance+excluded.maintenance,outages=outages+excluded.outages",
                )?.execute(params![id, day, online, offline, paused, outage])?;
                pos = stop;
            }
        }
    }
    let until = if maintenance { 0 } else { seen + OFFLINE_SECS };
    db.prepare_cached("INSERT OR REPLACE INTO observation VALUES(?,?,?)")?
        .execute(params![id, t, until])?;
    Ok(())
}

/// Caller must establish node visibility before reading this projection.
pub fn availability(db: &Connection, id: i64, t: i64) -> Result<Availability> {
    let start = midnight(t) - 29 * DAY;
    let mut result = Availability {
        at: t,
        ..Default::default()
    };
    let mut stmt = db.prepare(
        "SELECT day,online,offline,maintenance,outages FROM availability
         WHERE node=? AND day BETWEEN ? AND ?",
    )?;
    let mut rows = stmt.query(params![id, start, midnight(t)])?;
    while let Some(r) = rows.next()? {
        let i = ((r.get::<_, i64>(0)? - start) / DAY) as usize;
        result.days[i] = Time {
            online: r.get(1)?,
            offline: r.get(2)?,
            maintenance: r.get(3)?,
            outages: r.get(4)?,
        };
    }
    Ok(result)
}

/// Avoid loading private reports and all twelve months for every ranked node.
pub fn dashboard(db: &Connection, requested: Option<i64>, t: i64) -> Result<Option<Analysis>> {
    let today = midnight(t);
    let start = today - 29 * DAY;
    let mut stmt = db.prepare(
        "SELECT n.id,json_extract(n.config,'$.name'),
                CAST(total(d.rx) AS INTEGER),CAST(total(d.tx) AS INTEGER)
         FROM nodes n LEFT JOIN daily_traffic d ON d.node=n.id AND d.day BETWEEN ? AND ?
         GROUP BY n.id",
    )?;
    let mut ranking = stmt
        .query_map([start, today], |r| {
            Ok(Rank {
                id: r.get(0)?,
                name: r.get(1)?,
                traffic: Traffic {
                    rx: r.get(2)?,
                    tx: r.get(3)?,
                },
            })
        })?
        .collect::<rusqlite::Result<Vec<_>>>()?;
    ranking.sort_by_key(|n| (std::cmp::Reverse(n.traffic.bytes()), n.id));
    let selected = match requested {
        Some(id) => ranking
            .iter()
            .position(|n| n.id == id)
            .ok_or(Error::Missing)?,
        None if ranking.is_empty() => return Ok(None),
        None => 0,
    };
    let id = ranking[selected].id;
    let (day, gib, seen, period, used): (u32, u32, i64, i32, u64) = db.query_row(
        "SELECT json_extract(config,'$.reset_day'),json_extract(config,'$.quota_gib'),
                seen,cycle,traffic FROM nodes WHERE id=?",
        [id],
        |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
    )?;
    let current = cycle(t, day);
    let bill_start = boundary(current, day);
    let first_month = cycle(t, 1) - 11;
    let mut first = None;
    let mut monthly = std::collections::BTreeMap::<i64, Traffic>::new();
    let mut daily = Vec::new();
    let mut stmt = db.prepare(
        "SELECT day,first_at,rx,tx FROM daily_traffic
         WHERE node=? AND day BETWEEN ? AND ? ORDER BY day",
    )?;
    let mut rows = stmt.query(params![id, boundary(first_month, 1), today])?;
    while let Some(row) = rows.next()? {
        let ts = row.get(0)?;
        let data = Traffic {
            rx: row.get(2)?,
            tx: row.get(3)?,
        };
        if ts >= bill_start && first.is_none() {
            first = Some(row.get(1)?);
        }
        if ts >= start {
            daily.push((ts, data));
        }
        monthly
            .entry(boundary(cycle(ts, 1), 1))
            .or_default()
            .add_sample(data);
    }
    let bill = Bill::new(
        t,
        day,
        if period == current { used } else { 0 },
        gib,
        first,
        seen,
    );
    Ok(Some(Analysis {
        ranking,
        selected,
        bill,
        availability: availability(db, id, t)?,
        daily,
        monthly: monthly.into_iter().collect(),
    }))
}
