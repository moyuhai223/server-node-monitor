use super::*;
use lm_core::{Config, PROTOCOL, Report};
use rusqlite::Connection;

fn fixture() -> (Connection, Config) {
    let db = Connection::open_in_memory().unwrap();
    db.execute_batch(include_str!("schema.sql")).unwrap();
    let c = Config {
        name: "Osaka".into(),
        remark: "DO_NOT_EXPOSE".into(),
        ..Default::default()
    };
    store::create(&db, &c, b"key", now() - 90).unwrap();
    (db, c)
}
fn sample(seq: u64) -> Report {
    Report {
        boot: 1000,
        seq,
        protocol: PROTOCOL,
        cores: 1,
        ram: 8192,
        ram_used: 4096,
        cpu_pct: 50.,
        rx: 100 * seq,
        tx: 10 * seq,
        addresses: vec!["192.0.2.5".to_string()],
        ..Default::default()
    }
}
fn count(db: &Connection, table: &str) -> u32 {
    db.query_row(&format!("SELECT COUNT(*) FROM {table}"), [], |r| r.get(0))
        .unwrap()
}
#[test]
fn reports_are_ordered_and_keys_rotate() {
    let (mut db, _) = fixture();
    let t = now() * 1000;
    assert!(matches!(
        store::receive(&mut db, b"invalid", sample(1), String::new(), t),
        Err(Error::Unauthorized)
    ));
    store::receive(&mut db, b"key", sample(1), String::new(), t).unwrap();
    assert!(matches!(
        store::receive(&mut db, b"key", sample(1), String::new(), t + 2000),
        Err(Error::Conflict)
    ));
    store::receive(&mut db, b"key", sample(2), String::new(), t + 2000).unwrap();
    let n = store::nodes(&db, t / 1000 + 2).unwrap().remove(0);
    assert_eq!((n.traffic, n.view.down, n.view.up), (110, 50, 5));
    assert!(!store::public(&db, t / 1000 + 33, &geo::Locator::default()).unwrap()[0].online);
    store::rotate(&db, 1, b"new").unwrap();
    assert!(store::receive(&mut db, b"key", sample(3), String::new(), t + 4000).is_err());
    store::receive(&mut db, b"new", sample(3), String::new(), t + 4000).unwrap();
    assert_eq!(store::nodes(&db, t / 1000 + 4).unwrap()[0].traffic, 110);
}
#[test]
fn visibility_applies_to_history() {
    let (mut db, mut c) = fixture();
    store::receive(&mut db, b"key", sample(1), "192.0.2.6".into(), now() * 1000).unwrap();
    let json = serde_json::to_string(&store::public(&db, now(), &geo::Locator::default()).unwrap())
        .unwrap();
    assert!(!json.contains("DO_NOT_EXPOSE"));
    assert!(!json.contains("192.0.2"));
    c.public = false;
    store::edit(&db, 1, &c).unwrap();
    assert!(
        store::public(&db, now(), &geo::Locator::default())
            .unwrap()
            .is_empty()
    );
    assert!(matches!(
        store::history(&db, 1, 1, false),
        Err(Error::Missing)
    ));
    assert_eq!(store::history(&db, 1, 1, true).unwrap().len(), 1);
    db.execute("DELETE FROM nodes", []).unwrap();
    assert_eq!(count(&db, "metrics"), 0);
}
#[test]
fn rollups_are_weighted_and_idempotent() {
    let (mut db, _) = fixture();
    let t = (now() / 3600 - 48) * 3600;
    db.execute(
        "INSERT INTO metrics VALUES (1,?,60,20,40,1,2,1),(1,?,60,160,80,3,4,2)",
        [t, t + 60],
    )
    .unwrap();
    for _ in 0..2 {
        store::compact(&mut db, now()).unwrap()
    }
    let p = store::history(&db, 1, 7, false).unwrap();
    assert_eq!(p.len(), 1);
    assert_eq!(p[0].cpu, 60.0);
    assert_eq!(p[0].rx, 4);
    assert_eq!(p[0].tx, 6);
    store::compact(&mut db, now() + 32 * 86400).unwrap();
    assert_eq!(count(&db, "metrics"), 0);
}
#[test]
fn alerts_debounce_recover_and_queue_in_one_transaction() {
    let (mut db, _) = fixture();
    let t = now();
    for offset in [0, 10] {
        alerts::evaluate(&mut db, t + offset, &["telegram", "hook"]).unwrap();
    }
    assert_eq!(count(&db, "events"), 1);
    assert_eq!(count(&db, "outbox"), 2);
    store::receive(&mut db, b"key", sample(1), String::new(), (t + 11) * 1000).unwrap();
    alerts::evaluate(&mut db, t + 11, &["hook"]).unwrap();
    assert_eq!(count(&db, "events"), 2);
    assert_eq!(count(&db, "outbox"), 3);
    alerts::evaluate(&mut db, t + 45, &["hook"]).unwrap();
    assert_eq!(count(&db, "events"), 2);
}
#[test]
fn maintenance_suppresses_notifications() {
    let (mut db, mut c) = fixture();
    c.maintenance = true;
    store::edit(&db, 1, &c).unwrap();
    alerts::evaluate(&mut db, now(), &["hook"]).unwrap();
    assert_eq!(count(&db, "events"), 0);
}
#[test]
fn protocol_roundtrip() {
    let r = sample(1);
    let bytes = rmp_serde::to_vec(&r).unwrap();
    assert_eq!(rmp_serde::from_slice::<Report>(&bytes).unwrap(), r);
}

#[test]
fn cooldown_does_not_suppress_other_alarm_types() {
    let (mut db, mut c) = fixture();
    let t = now();
    c.quota_gib = 1;
    c.expires = "2020-01-01".into();
    store::edit(&db, 1, &c).unwrap();
    for i in 0..=4 {
        let mut r = sample(i + 1);
        r.cpu_pct = 99.;
        r.rx = 300_000_000 * i;
        store::receive(
            &mut db,
            b"key",
            r,
            String::new(),
            (t + 15 * i as i64) * 1000,
        )
        .unwrap();
        alerts::evaluate(&mut db, t + 15 * i as i64, &["hook"]).unwrap();
    }
    let messages: Vec<_> = store::events(&db)
        .unwrap()
        .into_iter()
        .map(|e| e.message)
        .collect();
    assert_eq!(messages.len(), 3);
    for kind in ["流量", "CPU", "到期"] {
        assert!(messages.iter().any(|s| s.contains(kind)));
    }
}

#[tokio::test]
async fn actual_http_report_and_public_snapshot() {
    use std::net::SocketAddr;
    let db = store::Store::open(std::path::Path::new(":memory:")).unwrap();
    let key = auth::generate();
    let digest = auth::hash(&key);
    db.call(move |db| {
        store::create(
            db,
            &Config {
                name: "Alpha".into(),
                remark: "never-publish".into(),
                ..Config::default()
            },
            &digest,
            now(),
        )
    })
    .await
    .unwrap();
    let app = http::router(
        db,
        geo::Locator::default(),
        auth::hash(&auth::generate()),
        snapshots::Service::new(std::path::Path::new(":memory:")),
        vec![],
        true,
    );
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    let task = tokio::spawn(async move {
        axum::serve(
            listener,
            app.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .await
        .unwrap();
    });
    let client = reqwest::Client::builder()
        .timeout(std::time::Duration::from_secs(8))
        .no_proxy()
        .build()
        .unwrap();
    let url = format!("{base}{}", lm_core::REPORT_PATH);
    let payload = rmp_serde::to_vec(&sample(1)).unwrap();
    for (token, code) in [("invalid", 401), (key.as_str(), 204), (key.as_str(), 409)] {
        let res = client
            .post(&url)
            .header("content-type", "application/msgpack")
            .bearer_auth(token)
            .body(payload.clone())
            .send()
            .await
            .unwrap();
        assert_eq!(res.status().as_u16(), code);
    }
    let duplicate = client
        .post(&url)
        .header("content-type", "application/msgpack")
        .header("authorization", format!("Bearer {key}"))
        .header("authorization", format!("Bearer {key}"))
        .body(payload)
        .send()
        .await
        .unwrap();
    assert_eq!(duplicate.status().as_u16(), 401);
    for (site, expected) in [
        ("cross-site", 403),
        ("same-site", 403),
        ("same-origin", 401),
    ] {
        let res = client
            .post(format!("{base}/login"))
            .header("sec-fetch-site", site)
            .header("content-type", "application/x-www-form-urlencoded")
            .body("secret=invalid")
            .send()
            .await
            .unwrap();
        assert_eq!(res.status().as_u16(), expected);
        assert_eq!(res.headers()["cache-control"], "no-store");
        assert_eq!(res.headers()["cross-origin-opener-policy"], "same-origin");
        assert_eq!(res.headers()["cross-origin-resource-policy"], "same-origin");
        assert!(
            res.headers()["permissions-policy"]
                .to_str()
                .unwrap()
                .contains("geolocation=()")
        );
    }
    let too_big = client
        .post(&url)
        .bearer_auth(&key)
        .body(vec![0; lm_core::MAX_REPORT + 1])
        .send()
        .await
        .unwrap();
    assert_eq!(too_big.status().as_u16(), 413);
    let res = client
        .get(format!("{base}/api/v2/nodes"))
        .send()
        .await
        .unwrap();
    assert_eq!(res.headers()["cache-control"], "no-store");
    let data = res.text().await.unwrap();
    assert!(data.contains("Alpha"));
    assert!(!data.contains("never-publish"));
    assert!(!data.contains("192.0.2.5"));
    task.abort();
}

#[test]
fn refuses_foreign_database_without_altering_it() {
    let path = std::env::temp_dir().join(format!("lm-test-{}.db", auth::generate()));
    let connection = Connection::open(&path).unwrap();
    connection
        .execute_batch("CREATE TABLE unrelated(x); INSERT INTO unrelated VALUES (42);")
        .unwrap();
    drop(connection);
    let before = std::fs::read(&path).unwrap();
    assert!(store::Store::open(&path).is_err());
    assert_eq!(before, std::fs::read(&path).unwrap());
    std::fs::remove_file(path).unwrap();
}

#[test]
fn location_is_explicit_coarse_and_revocable() {
    use lm_core::{Coordinates, Placement};
    let (db, mut c) = fixture();
    let read = || store::public(&db, now(), &geo::Locator::default()).unwrap();
    db.execute(
        "UPDATE nodes SET config=json_remove(config,'$.placement')",
        [],
    )
    .unwrap();
    assert!(!serde_json::to_string(&read()).unwrap().contains("location"));
    c.placement = Placement::Manual(Coordinates::approximate(34.6937, 135.5023).unwrap());
    store::edit(&db, 1, &c).unwrap();
    let pos = read()[0].location.unwrap();
    assert_eq!((pos.latitude, pos.longitude), (34.7, 135.5));
    c.public = false;
    store::edit(&db, 1, &c).unwrap();
    assert!(read().is_empty());
    c.public = true;
    for placement in [Placement::Auto, Placement::Hidden] {
        c.placement = placement;
        store::edit(&db, 1, &c).unwrap();
        assert!(read()[0].location.is_none());
    }
}

mod quality_tests {
    use super::*;
    use lm_core::quality::{
        Kind,
        Outcome::{self, *},
        Reading,
    };
    fn read(label: &str, o: Outcome) -> Reading {
        Reading {
            label: label.into(),
            kind: Kind::Icmp,
            outcome: o,
        }
    }
    fn send(db: &mut Connection, t: i64, seq: u64, outcome: Outcome) {
        let mut r = sample(seq);
        r.routes = Some(vec![read("ISP A", outcome)]);
        store::receive(db, b"key", r, String::new(), t * 1000).unwrap();
    }
    #[test]
    fn quality_does_not_recount_old_samples_or_measurement_errors() {
        let (mut db, mut c) = fixture();
        let t = (now() / 60 - 1) * 60;
        for (i, v) in [
            Reply(10_000),
            Reply(30_000),
            Miss,
            Unavailable,
            Reply(50_000),
        ]
        .into_iter()
        .enumerate()
        {
            send(&mut db, t + i as i64, i as u64 + 1, v);
        }
        store::receive(&mut db, b"key", sample(6), String::new(), (t + 5) * 1000).unwrap();
        let result = quality::history(&db, 1, 1, false).unwrap();
        let p = &result[0].points[0];
        assert_eq!(
            (p.sent, p.failed, p.unavailable, p.jitter_pairs),
            (4, 1, 1, 1)
        );
        assert_eq!(
            (p.latency_ms, p.jitter_ms, p.failure_pct),
            (Some(30.), Some(20.), Some(25.))
        );
        assert_eq!(result[0].latest, None);
        assert!(matches!(
            quality::history(&db, 1, 2, false),
            Err(Error::Bad)
        ));
        c.public = false;
        store::edit(&db, 1, &c).unwrap();
        assert!(matches!(
            quality::history(&db, 1, 1, false),
            Err(Error::Missing)
        ));
        assert_eq!(quality::history(&db, 1, 1, true).unwrap().len(), 1);
        db.execute("DELETE FROM nodes", []).unwrap();
        assert_eq!(count(&db, "route_samples"), 0);
        assert_eq!(count(&db, "route_state"), 0);
    }
    #[test]
    fn quality_rollups_weighted_gaps_and_expiry() {
        let (mut db, _) = fixture();
        let t = (now() / 3600 - 48) * 3600;
        for (i, (d, o)) in [
            (0, Reply(10_000)),
            (15, Reply(20_000)),
            (60, Reply(90_000)),
            (70, Miss),
            (300, Unavailable),
        ]
        .into_iter()
        .enumerate()
        {
            send(&mut db, t + d, i as u64 + 1, o);
        }
        for _ in 0..2 {
            store::compact(&mut db, now()).unwrap();
        }
        let history = quality::history(&db, 1, 7, false).unwrap();
        let p = &history[0].points[0];
        assert_eq!(history[0].points.len(), 1);
        assert_eq!(p.latency_ms, Some(40.));
        assert_eq!(p.jitter_ms, Some(40.));
        assert_eq!(p.failure_pct, Some(25.));
        assert_eq!(p.unavailable, 1);
        store::compact(&mut db, now() + 9 * 86400).unwrap();
        assert_eq!(
            quality::history(&db, 1, 30, false).unwrap()[0].totals(),
            (4, 1, 1)
        );
        store::compact(&mut db, now() + 33 * 86400).unwrap();
        assert_eq!(count(&db, "route_samples"), 0);
    }
    #[test]
    fn quality_streaks_alert_once_then_recover_without_fake_zeros() {
        let (mut db, _) = fixture();
        let t = now();
        for (i, o) in [
            Miss,
            Miss,
            Unavailable,
            Miss,
            Miss,
            Miss,
            Miss,
            Reply(10_000),
            Reply(11_000),
            Reply(12_000),
        ]
        .into_iter()
        .enumerate()
        {
            let when = t + i as i64 * 30;
            send(&mut db, when, i as u64 + 1, o);
            for _ in 0..2 {
                alerts::evaluate(&mut db, when, &["hook"]).unwrap();
            }
            assert_eq!(
                count(&db, "outbox"),
                if i < 5 {
                    0
                } else if i < 9 {
                    1
                } else {
                    2
                }
            );
        }
        let e = store::events(&db).unwrap();
        assert!(e.iter().all(|x| x.message.contains("ICMP · ISP A")));
        assert!(e.iter().any(|x| x.message.contains("恢复")));
    }
    #[test]
    fn quality_edit_switch_and_removal_is_transactional() {
        let (mut db, _) = fixture();
        let t = now() - 10;
        send(&mut db, t, 1, Miss);
        let mut r = sample(2);
        let mut tcp = read("ISP A", Reply(42));
        tcp.kind = Kind::Tcp;
        r.routes = Some(vec![tcp.clone(), tcp.clone()]);
        assert!(matches!(
            store::receive(&mut db, b"key", r.clone(), String::new(), (t + 1) * 1000),
            Err(Error::Bad)
        ));
        r.routes = Some(vec![tcp, read("ISP B", Unavailable)]);
        let wire = rmp_serde::to_vec(&r).unwrap();
        assert_eq!(rmp_serde::from_slice::<Report>(&wire).unwrap(), r);
        store::receive(&mut db, b"key", r.clone(), String::new(), (t + 1) * 1000).unwrap();
        assert!(matches!(
            store::receive(&mut db, b"key", r.clone(), String::new(), (t + 2) * 1000),
            Err(Error::Conflict)
        ));
        let h = quality::history(&db, 1, 1, false).unwrap();
        assert_eq!(h.len(), 2);
        assert_eq!(h[0].totals(), (1, 0, 0));
        assert_eq!(h[1].points[0].failure_pct, None);
        r.seq = 3;
        r.routes = Some(vec![]);
        store::receive(&mut db, b"key", r, String::new(), (t + 3) * 1000).unwrap();
        assert_eq!(count(&db, "route_samples"), 0);
    }
    #[test]
    fn latency_jitter_gaps_and_maintenance() {
        let (mut db, mut c) = fixture();
        let t = now();
        for (i, (d, v)) in [
            (0, 310000),
            (30, 350000),
            (140, 305000),
            (170, 10000),
            (200, 129000),
        ]
        .into_iter()
        .enumerate()
        {
            send(&mut db, t + d, i as u64 + 1, Reply(v));
            assert_eq!(
                quality::alerts(&db, 1, t + d).unwrap().len(),
                usize::from(i == 4)
            );
        }
        c.maintenance = true;
        store::edit(&db, 1, &c).unwrap();
        send(&mut db, t + 230, 6, Miss);
        assert!(quality::alerts(&db, 1, t + 230).unwrap().is_empty());
    }
}

#[cfg(test)]
mod policy_tests {
    use super::*;
    use lm_core::{
        notifications::{CHANNELS, Rules},
        quality::{Kind, Outcome, Reading},
    };
    #[test]
    fn independent_rules_and_channel_scoping() {
        let (mut db, c) = fixture();
        let t = now();
        store::create(&db, &c, b"other", t - 90).unwrap();
        let rules = Rules {
            offline_seconds: 180,
            telegram: false,
            ..Rules::default()
        };
        notifications::save(&mut db, 1, 75, &rules).unwrap();
        alerts::evaluate(&mut db, t, &CHANNELS).unwrap();
        let view = notifications::center(&db, &CHANNELS, t).unwrap();
        assert_eq!(view.active.len(), 1);
        assert_eq!(view.pending, 2);
        assert_eq!((view.nodes[0].cpu_limit, view.nodes[1].cpu_limit), (75, 90));
        assert_eq!(notifications::rules(&db, 2).unwrap(), Rules::default());
        let invalid = Rules {
            jitter_ms: 0,
            ..rules.clone()
        };
        assert!(notifications::save(&mut db, 1, 55, &invalid).is_err());
        assert_eq!(store::nodes(&db, t).unwrap()[0].config.cpu_limit, 75);
        assert_eq!(notifications::rules(&db, 1).unwrap(), rules);
        alerts::evaluate(&mut db, t + 91, &CHANNELS).unwrap();
        assert_eq!(count(&db, "outbox"), 3);
        db.execute("DELETE FROM nodes WHERE id=1", []).unwrap();
        assert_eq!(count(&db, "alert_rules"), 0);
    }
    #[test]
    fn route_threshold_reset_and_no_early_cpu_recovery() {
        let (mut db, _) = fixture();
        let t = now();
        let mut r = Rules {
            cpu_seconds: 10,
            latency_ms: 50,
            ..Rules::default()
        };
        notifications::save(&mut db, 1, 40, &r).unwrap();
        for i in 0..5 {
            if i == 2 {
                r.latency_ms = 60;
                notifications::save(&mut db, 1, 40, &r).unwrap();
            }
            let mut v = sample(i + 1);
            v.routes = Some(vec![Reading {
                label: "Local".into(),
                kind: Kind::Tcp,
                outcome: Outcome::Reply(70_000),
            }]);
            let when = t + i as i64 * 10;
            store::receive(&mut db, b"key", v, String::new(), when * 1000).unwrap();
            alerts::evaluate(&mut db, when, &CHANNELS).unwrap();
            assert_eq!(count(&db, "events"), u32::from(i >= 1) + u32::from(i == 4));
        }
        alerts::evaluate(&mut db, t + 100, &CHANNELS).unwrap();
        assert!(
            notifications::center(&db, &CHANNELS, t + 100)
                .unwrap()
                .recovered
                .is_empty()
        );
        notifications::save(&mut db, 1, 60, &r).unwrap();
        assert_eq!(store::nodes(&db, t + 100).unwrap()[0].hot_since, None);
    }
    #[test]
    fn quiet_suppresses_only_outbound_and_persists_duration() {
        let (mut db, _) = fixture();
        let t = now() / 86400 * 86400 + 86400 + 3600;
        let policy = Rules {
            quiet: Some((1380, 360)),
            ..Rules::default()
        };
        notifications::save(&mut db, 1, 90, &policy).unwrap();
        alerts::evaluate(&mut db, t, &CHANNELS).unwrap();
        store::receive(&mut db, b"key", sample(1), String::new(), (t + 18) * 1000).unwrap();
        alerts::evaluate(&mut db, t + 18, &CHANNELS).unwrap();
        let view = notifications::center(&db, &CHANNELS, t + 18).unwrap();
        assert_eq!(
            (count(&db, "events"), view.pending, view.recovered_today),
            (2, 0, 1)
        );
        let record = &view.recovered[0];
        assert!(record.silent);
        assert_eq!(record.ended, Some(record.started + 18));
    }
    #[test]
    fn thresholds_can_be_customized_without_false_recovery() {
        let (db, mut c) = fixture();
        let t = now();
        c.quota_gib = 1;
        c.expires = time::OffsetDateTime::from_unix_timestamp(t + 10 * 86400)
            .unwrap()
            .date()
            .to_string();
        store::edit(&db, 1, &c).unwrap();
        let mut n = store::nodes(&db, t).unwrap().remove(0);
        n.traffic = 536_870_912;
        let r = Rules {
            traffic_pct: 50,
            expiry_days: 12,
            offline_seconds: 120,
            ..Rules::default()
        };
        let checks = r.conditions(&n, t);
        assert_eq!(checks[0].1, None);
        for i in [2, 3] {
            assert_eq!(checks[i].1, Some(true));
            assert_eq!(Rules::default().conditions(&n, t)[i].1, Some(false));
        }
        assert_eq!(r.conditions(&n, t + 31)[0].1, Some(true));
        n.traffic -= 1;
        assert_eq!(r.conditions(&n, t)[2].1, Some(false));
    }
}

mod operations {
    use super::*;
    use crate::analytics::{availability, dashboard, observe, record};
    use lm_core::analytics::{DAY, Time, Traffic, boundary, midnight};

    #[test]
    fn one_outage_across_midnight_with_exact_timeout_and_recovery() {
        let (db, _) = fixture();
        let t = midnight(now());
        let first = t - 45;
        for offset in [-45, -25, -5, 10] {
            observe(&db, 1, t + offset, first, false).unwrap();
        }
        observe(&db, 1, t + 15, t + 15, false).unwrap();
        observe(&db, 1, t + 25, t + 15, false).unwrap();
        let data = availability(&db, 1, t + 25).unwrap();
        assert_eq!(
            data.days[28],
            Time {
                online: 30,
                offline: 15,
                outages: 1,
                maintenance: 0
            }
        );
        assert_eq!(
            data.days[29],
            Time {
                online: 10,
                offline: 15,
                outages: 0,
                maintenance: 0
            }
        );
        assert_eq!(data.last(30).outages, 1);
    }

    #[test]
    fn maintenance_missing_heartbeats_and_monitor_gaps_are_not_outages() {
        let (db, _) = fixture();
        let t = midnight(now()) + 60;
        observe(&db, 1, t, 0, false).unwrap();
        assert_eq!(count(&db, "observation"), 0);
        for (offset, seen, pause) in [
            (1, 1, false),
            (11, 1, true),
            (31, 1, true),
            (41, 41, false),
            (51, 41, false),
            (120, 120, false),
        ] {
            observe(&db, 1, t + offset, t + seen, pause).unwrap();
        }
        assert_eq!(
            availability(&db, 1, t + 120).unwrap().last(7),
            Time {
                online: 10,
                maintenance: 40,
                ..Default::default()
            }
        );
    }

    #[test]
    fn rotation_clears_only_cursor_and_deletion_cascades() {
        let (mut db, _) = fixture();
        let t = now();
        store::receive(&mut db, b"key", sample(1), String::new(), t * 1000).unwrap();
        alerts::evaluate(&mut db, t + 10, &[]).unwrap();
        store::rotate(&db, 1, b"new").unwrap();
        assert_eq!(count(&db, "observation"), 0);
        assert_eq!(availability(&db, 1, t + 10).unwrap().last(7).online, 10);
        store::receive(&mut db, b"new", sample(2), String::new(), (t + 20) * 1000).unwrap();
        db.execute("DELETE FROM nodes", []).unwrap();
        for table in ["observation", "availability", "daily_traffic"] {
            assert_eq!(count(&db, table), 0);
        }
    }

    #[test]
    fn failed_report_rolls_back_traffic_and_availability() {
        let (mut db, _) = fixture();
        let t = now() * 1000;
        store::receive(&mut db, b"key", sample(1), String::new(), t).unwrap();
        db.execute_batch(
            "CREATE TRIGGER reject BEFORE INSERT ON metrics BEGIN SELECT RAISE(ABORT,'test'); END;",
        )
        .unwrap();
        assert!(store::receive(&mut db, b"key", sample(2), String::new(), t + 5000).is_err());
        let data = dashboard(&db, None, t / 1000 + 5).unwrap().unwrap();
        assert_eq!(data.ranking[0].traffic.bytes(), 0);
        assert_eq!(data.bill.used, 0);
        assert_eq!(data.availability.last(7), Time::default());
    }

    #[test]
    fn calendar_month_and_day_totals_are_distinct_from_custom_bills() {
        let (mut db, mut c) = fixture();
        c.reset_day = 15;
        store::edit(&db, 1, &c).unwrap();
        let jan = boundary(2027 * 12, 1);
        for (seq, at) in [(1, jan - 20), (2, jan - 10), (3, jan + 5), (4, jan + 10)] {
            store::receive(&mut db, b"key", sample(seq), String::new(), at * 1000).unwrap();
        }
        let a = dashboard(&db, None, jan + 10).unwrap().unwrap();
        assert_eq!(a.daily.len(), 2);
        assert_eq!(a.monthly[0].1, Traffic { rx: 100, tx: 10 });
        assert_eq!(a.monthly[1], (jan, Traffic { rx: 200, tx: 20 }));
        assert_eq!(a.bill.used, 330);
        let reset = jan + 14 * DAY;
        assert_eq!(dashboard(&db, None, reset).unwrap().unwrap().bill.used, 0);
        store::receive(&mut db, b"key", sample(5), String::new(), reset * 1000).unwrap();
        assert_eq!(dashboard(&db, None, reset).unwrap().unwrap().bill.used, 110);
    }

    #[test]
    fn editing_reset_day_recalculates_before_next_heartbeat() {
        let (db, mut c) = fixture();
        let t = now();
        c.reset_day = 15;
        let start = boundary(lm_core::cycle(t, 15), 15);
        record(&db, 1, start - 1, 1000, 100).unwrap();
        record(&db, 1, start, 60, 40).unwrap();
        store::edit(&db, 1, &c).unwrap();
        assert_eq!(store::nodes(&db, t).unwrap()[0].traffic, 100);
        assert_eq!(dashboard(&db, None, t).unwrap().unwrap().bill.used, 100);
    }

    #[test]
    fn ranking_uses_same_30_days_and_ties_are_stable() {
        let (db, c) = fixture();
        let t = now();
        store::create(&db, &c, b"two", t).unwrap();
        store::create(&db, &c, b"three", t).unwrap();
        record(&db, 1, t - 30 * DAY, 9999, 0).unwrap();
        record(&db, 2, t - 29 * DAY, 1, 2).unwrap();
        record(&db, 3, t, 2, 1).unwrap();
        let data = dashboard(&db, Some(1), t).unwrap().unwrap();
        assert_eq!(
            data.ranking.iter().map(|r| r.id).collect::<Vec<_>>(),
            [2, 3, 1]
        );
        assert_eq!(data.selected, 2);
        assert!(data.daily.is_empty());
        assert!(matches!(dashboard(&db, Some(100), t), Err(Error::Missing)));
    }

    #[test]
    fn backfill_runs_once_and_compaction_retains_twelve_calendar_months() {
        let (mut db, _) = fixture();
        let t = midnight(now());
        db.execute("INSERT INTO metrics VALUES(1,?,60,10,20,100,80,1)", [t])
            .unwrap();
        for _ in 0..2 {
            db.execute_batch(include_str!("schema.sql")).unwrap();
        }
        let oldest = boundary(lm_core::cycle(t, 1) - 11, 1);
        record(&db, 1, oldest - 1, 1, 1).unwrap();
        record(&db, 1, oldest, 10, 1).unwrap();
        db.execute(
            "INSERT INTO availability VALUES(1,?,30,0,0,0)",
            [t - 30 * DAY],
        )
        .unwrap();
        store::compact(&mut db, t).unwrap();
        assert_eq!(count(&db, "availability"), 0);
        assert_eq!(count(&db, "daily_traffic"), 2);
        let a = dashboard(&db, None, t).unwrap().unwrap();
        assert_eq!(a.daily[0].1.bytes(), 180);
        assert_eq!(a.monthly[0].0, oldest);
    }
}

mod system_tests {
    use super::*;
    use crate::system::{self, Edit};
    use lm_core::{analytics::DAY, system::Settings};

    #[test]
    fn selection_errors_roll_back_every_edit_and_audit() {
        let (mut db, _) = fixture();
        for ids in [
            vec![],
            vec![1, 1],
            vec![1, 100],
            vec![-1],
            (1..=201).collect(),
        ] {
            assert!(system::bulk(&mut db, &ids, Edit::Group("fleet".into())).is_err());
        }
        assert!(system::bulk(&mut db, &[1], Edit::Position(10_001)).is_err());
        assert!(system::bulk(&mut db, &[1], Edit::Group("x".repeat(25))).is_err());
        assert_eq!(count(&db, "node_layout"), 0);
        assert_eq!(count(&db, "audit_log"), 0);
    }
    #[test]
    fn fleet_order_is_stable_but_groups_and_versions_are_private() {
        let (mut db, c) = fixture();
        store::create(&db, &c, b"another", now()).unwrap();
        let mut r = sample(1);
        r.agent_version = "1.4.2-test".into();
        store::receive(&mut db, b"key", r, String::new(), now() * 1000).unwrap();
        system::bulk(&mut db, &[2], Edit::Position(-4)).unwrap();
        system::bulk(&mut db, &[2, 1], Edit::Group("DO_NOT_EXPOSE".into())).unwrap();
        system::bulk(&mut db, &[2, 1], Edit::Maintenance(true)).unwrap();
        let items = system::assets(&db, now()).unwrap();
        assert_eq!(items[0].id, 2);
        assert!(items[1].mismatch());
        assert!(
            items
                .iter()
                .all(|a| a.group == "DO_NOT_EXPOSE" && a.maintenance)
        );
        let public = store::public(&db, now(), &geo::Locator::default()).unwrap();
        assert_eq!(public[0].id, 2);
        let raw = serde_json::to_string(&public).unwrap();
        assert!(!raw.contains("DO_NOT_EXPOSE") && !raw.contains("1.4.2-test"));
        db.execute("DELETE FROM nodes WHERE id=2", []).unwrap();
        assert_eq!(count(&db, "node_layout"), 1);
        assert_eq!(count(&db, "audit_log"), 3);
    }
    #[test]
    fn retention_respects_exact_boundaries_and_pending_delivery() {
        let (mut db, _) = fixture();
        let t = now();
        system::save(
            &mut db,
            &Settings {
                history_days: 7,
                audit_days: 30,
                ..Default::default()
            },
        )
        .unwrap();
        for offset in [0, 1] {
            db.execute(
                "INSERT INTO metrics VALUES(1,?,60,20,40,1,2,1)",
                [t - 7 * DAY - offset],
            )
            .unwrap();
            db.execute(
                "INSERT INTO audit_log(ts,action,subject) VALUES(?,'event','test')",
                [t - 30 * DAY - offset],
            )
            .unwrap();
            db.execute(
                "INSERT INTO events(ts,name,message) VALUES(?,'n','m')",
                [t - 40 * DAY],
            )
            .unwrap();
        }
        db.execute(
            "INSERT INTO outbox(event,channel,due) VALUES(1,'hook',0)",
            [],
        )
        .unwrap();
        store::prune(&db, t).unwrap();
        assert_eq!(count(&db, "metrics"), 1);
        assert_eq!(count(&db, "audit_log"), 2);
        assert_eq!(count(&db, "events"), 1);
        assert_eq!(count(&db, "outbox"), 1);
    }
    #[test]
    fn invalid_settings_do_not_replace_existing_values() {
        let (mut db, _) = fixture();
        let mut prefs = Settings {
            en: "Original".into(),
            ..Default::default()
        };
        system::save(&mut db, &prefs).unwrap();
        prefs.en = "Invalid".into();
        prefs.keep = 31;
        assert!(system::save(&mut db, &prefs).is_err());
        assert_eq!(system::settings(&db).unwrap().en, "Original");
        assert_eq!(count(&db, "audit_log"), 1);
    }
    #[test]
    fn report_version_is_bounded_and_absence_means_unknown() {
        let mut r = sample(1);
        let mut v = serde_json::to_value(&r).unwrap();
        v.as_object_mut().unwrap().remove("agent_version");
        assert_eq!(
            serde_json::from_value::<lm_core::Report>(v)
                .unwrap()
                .agent_version,
            ""
        );
        for bad in ["<bad>".to_string(), "a".repeat(49)] {
            r.agent_version = bad;
            assert!(!r.valid());
        }
    }
    #[test]
    fn audit_failure_rolls_back_the_config_change() {
        let (mut db, _) = fixture();
        db.execute_batch(
            "CREATE TRIGGER fail BEFORE INSERT ON audit_log BEGIN SELECT RAISE(ABORT,'test'); END;",
        )
        .unwrap();
        assert!(system::bulk(&mut db, &[1], Edit::Maintenance(true)).is_err());
        assert!(!system::assets(&db, now()).unwrap()[0].maintenance);
    }
}

#[test]
fn detail_reads_only_the_selected_node_and_enforces_visibility() {
    let (db, mut cfg) = fixture();
    let id = store::create(&db, &cfg, b"another", now()).unwrap();
    db.execute("UPDATE nodes SET report='malformed' WHERE id=?", [id])
        .unwrap();
    let n = store::node(&db, 1, now(), false).unwrap();
    assert_eq!(n.view.name, "Osaka");
    assert!(matches!(
        store::node(&db, 999, now(), true),
        Err(Error::Missing)
    ));
    cfg.public = false;
    store::edit(&db, 1, &cfg).unwrap();
    assert!(matches!(
        store::node(&db, 1, now(), false),
        Err(Error::Missing)
    ));
    assert_eq!(store::node(&db, 1, now(), true).unwrap().view.name, "Osaka");
}
