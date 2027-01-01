use super::*;
use crate::Error;
use lm_core::notifications::{CHANNELS, Rules};

fn database() -> Connection {
    let db = Connection::open_in_memory().unwrap();
    db.execute_batch(include_str!("../schema.sql")).unwrap();
    db
}
#[test]
fn observed_attempts_survive_success_and_stop_at_three() {
    let mut db = database();
    let t = now();
    notify::enqueue_test(&mut db, "hook", t).unwrap();
    assert!(matches!(
        notify::enqueue_test(&mut db, "hook", t + 59),
        Err(Error::Busy)
    ));
    for (i, dt) in [0, 10, 70].into_iter().enumerate() {
        assert!(next_job(&db, t + dt - 1).unwrap().is_none());
        let job = next_job(&db, t + dt).unwrap().unwrap();
        assert_eq!(job.tries, i as u32);
        finish(&mut db, &job, DeliveryResult::Http(503), t + dt).unwrap();
        finish(&mut db, &job, DeliveryResult::Http(503), t + dt).unwrap();
    }
    assert!(next_job(&db, t + 500).unwrap().is_none());
    let c = notify::center(&db, &CHANNELS, t + 70).unwrap();
    assert_eq!((c.pending, c.failed, c.deliveries.len()), (0, 1, 3));
    assert!(c.deliveries.iter().all(|d| d.detail == "HTTP 503"));
    notify::enqueue_test(&mut db, "hook", t + 80).unwrap();
    let job = next_job(&db, t + 80).unwrap().unwrap();
    finish(&mut db, &job, DeliveryResult::Network("请求超时"), t + 80).unwrap();
    let job = next_job(&db, t + 90).unwrap().unwrap();
    finish(&mut db, &job, DeliveryResult::Http(204), t + 90).unwrap();
    let c = notify::center(&db, &CHANNELS, t + 90).unwrap();
    assert_eq!(c.deliveries.len(), 5);
    assert_eq!(c.deliveries[0].status, "sent");
    assert_eq!(c.deliveries[0].attempt, 2);
    store::compact(&mut db, t + 32 * 86400).unwrap();
    let c = notify::center(&db, &CHANNELS, t + 32 * 86400).unwrap();
    assert!(c.deliveries.is_empty() && c.failed == 0);
}
#[test]
fn controls_block_pending_jobs_and_allow_only_known_channels() {
    let mut db = database();
    let t = now();
    assert!(notify::toggle(&db, "other", true).is_err());
    notify::enqueue_test(&mut db, "hook", t).unwrap();
    notify::toggle(&db, "hook", false).unwrap();
    assert!(notify::enqueue_test(&mut db, "hook", t + 60).is_err());
    let job = next_job(&db, t).unwrap().unwrap();
    assert_eq!(job.blocked, Some("渠道已暂停"));
    finish(
        &mut db,
        &job,
        DeliveryResult::Skipped(job.blocked.unwrap()),
        t,
    )
    .unwrap();
    assert!(next_job(&db, t + 500).unwrap().is_none());
    assert_eq!(
        notify::center(&db, &CHANNELS, t).unwrap().deliveries[0].status,
        "skipped"
    );
    notify::toggle(&db, "hook", true).unwrap();
    assert!(matches!(
        notify::enqueue_test(&mut db, "hook", t + 1),
        Err(Error::Busy)
    ));
}
#[test]
fn recheck_policy_before_retry_and_retain_incident_when_silent() {
    let mut db = database();
    let t = now() / 86400 * 86400 + 3600;
    let config = lm_core::Config {
        name: "test".into(),
        ..Default::default()
    };
    store::create(&db, &config, b"key", t - 60).unwrap();
    let mut rules = Rules {
        telegram: false,
        ..Default::default()
    };
    notify::save(&mut db, 1, 90, &rules).unwrap();
    evaluate(&mut db, t, &CHANNELS).unwrap();
    let job = next_job(&db, t).unwrap().unwrap();
    assert_eq!(job.channel, "hook");
    assert!(job.blocked.is_none());
    finish(&mut db, &job, DeliveryResult::Http(502), t).unwrap();
    rules.quiet = Some((1380, 360));
    notify::save(&mut db, 1, 90, &rules).unwrap();
    assert_eq!(
        next_job(&db, t + 10).unwrap().unwrap().blocked,
        Some("静默时段")
    );
    db.execute("UPDATE nodes SET seen=?", [t + 120]).unwrap();
    evaluate(&mut db, t + 120, &CHANNELS).unwrap();
    let c = notify::center(&db, &CHANNELS, t + 120).unwrap();
    assert_eq!(c.pending, 1);
    assert!(c.active.is_empty());
    assert!(c.recovered[0].silent);
    assert_eq!(c.recovered[0].ended.unwrap() - c.recovered[0].started, 120);
    db.execute("DELETE FROM nodes", []).unwrap();
    assert_eq!(
        next_job(&db, t + 120).unwrap().unwrap().blocked,
        Some("节点已删除")
    );
}
#[tokio::test]
async fn local_receivers_check_payload_and_no_redirect() {
    use axum::{Json, Router, http::StatusCode, response::Redirect, routing::post};
    use serde_json::Value;
    let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    let app = Router::new()
        .route(
            "/hook",
            post(|Json(v): Json<Value>| async move {
                if v["id"].is_number() && v["text"].as_str().unwrap().contains("测试通知") {
                    StatusCode::NO_CONTENT
                } else {
                    StatusCode::BAD_REQUEST
                }
            }),
        )
        .route(
            "/message",
            post(|Json(v): Json<Value>| async move {
                if v["chat_id"] == "local" && v["text"].as_str().unwrap().contains("测试通知") {
                    StatusCode::OK
                } else {
                    StatusCode::BAD_REQUEST
                }
            }),
        )
        .route("/move", post(|| async { Redirect::temporary("/hook") }));
    let server = tokio::spawn(async move { axum::serve(listener, app).await.unwrap() });
    let mut c = Channels {
        client: Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .unwrap(),
        hook: Some(Url::parse(&format!("{base}/hook")).unwrap()),
        telegram: Some((
            Url::parse(&format!("{base}/message")).unwrap(),
            "local".into(),
        )),
    };
    let db = store::Store::open(std::path::Path::new(":memory:")).unwrap();
    db.call(|db| {
        for channel in CHANNELS {
            notify::enqueue_test(db, channel, now())?;
        }
        Ok(())
    })
    .await
    .unwrap();
    deliver(&db, &c).await.unwrap();
    let view = db
        .call(|db| notify::center(db, &CHANNELS, now()))
        .await
        .unwrap();
    assert_eq!((view.pending, view.deliveries.len()), (0, 2));
    assert!(view.deliveries.iter().all(|d| d.status == "sent"));
    c.hook = Some(Url::parse(&format!("{base}/move")).unwrap());
    assert!(matches!(
        c.send(8, "hook", "测试通知").await,
        DeliveryResult::Http(307)
    ));
    server.abort();
}
