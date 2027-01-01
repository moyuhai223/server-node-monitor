#[cfg(test)]
mod tests;
use crate::notifications as notify;
use crate::{Result, now, store};
use reqwest::{Client, Url};
use rusqlite::{Connection, OptionalExtension, params};
use std::{env, time::Duration};

/// Notification destinations are local deployment settings, never supplied by a node or browser.
pub struct Channels {
    client: Client,
    hook: Option<Url>,
    telegram: Option<(Url, String)>,
}
impl Channels {
    pub fn load() -> anyhow::Result<Self> {
        let hook = env::var("LM_WEBHOOK")
            .ok()
            .map(|s| Url::parse(&s))
            .transpose()?;
        if let Some(url) = &hook {
            anyhow::ensure!(
                url.scheme() == "https"
                    && url.host().is_some()
                    && url.username().is_empty()
                    && url.password().is_none(),
                "LM_WEBHOOK requires HTTPS"
            );
        }
        let telegram = match (env::var("LM_TG_TOKEN"), env::var("LM_TG_CHAT")) {
            (Ok(token), Ok(chat)) => {
                anyhow::ensure!(
                    !chat.is_empty()
                        && !token.is_empty()
                        && token
                            .bytes()
                            .all(|b| b.is_ascii_alphanumeric() || b":_-".contains(&b)),
                    "invalid Telegram config"
                );
                Some((
                    Url::parse(&format!("https://api.telegram.org/bot{token}/sendMessage"))?,
                    chat,
                ))
            }
            (Err(_), Err(_)) => None,
            _ => anyhow::bail!("configure both LM_TG_TOKEN and LM_TG_CHAT"),
        };
        let client = Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(6))
            .redirect(reqwest::redirect::Policy::none())
            .build()?;
        Ok(Self {
            client,
            hook,
            telegram,
        })
    }
    pub fn enabled(&self) -> Vec<&'static str> {
        let mut list = vec![];
        if self.hook.is_some() {
            list.push("hook")
        }
        if self.telegram.is_some() {
            list.push("telegram")
        }
        list
    }
    async fn send(&self, id: i64, channel: &str, text: &str) -> DeliveryResult {
        let request = match channel {
            "hook" => self.hook.as_ref().map(|url| {
                self.client
                    .post(url.clone())
                    .json(&serde_json::json!({"id":id,"text":text}))
            }),
            "telegram" => self.telegram.as_ref().map(|(url, chat)| {
                self.client
                    .post(url.clone())
                    .json(&serde_json::json!({"chat_id":chat,"text":text}))
            }),
            _ => None,
        };
        let Some(r) = request else {
            return DeliveryResult::Skipped("未配置渠道");
        };
        match r.send().await {
            Ok(response) => DeliveryResult::Http(response.status().as_u16()),
            Err(e) if e.is_timeout() => DeliveryResult::Network("请求超时"),
            Err(_) => DeliveryResult::Network("连接或传输失败"),
        }
    }
}
pub fn evaluate(db: &mut Connection, t: i64, channels: &[&str]) -> Result<()> {
    let tx = db.transaction()?;
    let prior = {
        let mut rows = tx.prepare("SELECT node,kind,active,notified FROM alarm")?;
        rows.query_map([], |row| {
            Ok((
                (row.get::<_, i64>(0)?, row.get::<_, String>(1)?),
                (row.get::<_, bool>(2)?, row.get::<_, i64>(3)?),
            ))
        })?
        .collect::<rusqlite::Result<std::collections::HashMap<_, _>>>()?
    };
    for n in store::nodes(&tx, t)? {
        crate::analytics::observe(&tx, n.view.id, t, n.view.seen, n.config.maintenance)?;
        if n.config.maintenance {
            continue;
        }
        let id = n.view.id;
        let rules = notify::rules(&tx, id)?;
        let lines = if n.view.online {
            crate::quality::alerts(&tx, id, t)?
        } else {
            vec![]
        };
        for (kind, active) in rules.conditions(&n, t).into_iter().chain(
            lines
                .iter()
                .map(|(name, state)| (name.as_str(), Some(*state))),
        ) {
            let Some(active) = active else {
                continue;
            };
            let (was, notified) = prior
                .get(&(id, kind.to_owned()))
                .copied()
                .unwrap_or_default();
            if active == was {
                continue;
            }
            if active && notified > 0 && t - notified < 1800 {
                continue;
            }
            let msg = if active {
                format!("告警 · {kind}")
            } else {
                format!("恢复 · {kind} · 持续 {} 秒", (t - notified).max(0))
            };
            tx.execute(
                "INSERT OR REPLACE INTO alarm VALUES(?,?,?,?)",
                params![id, kind, active, if active { t } else { notified }],
            )?;
            tx.execute(
                "INSERT INTO events(ts,name,message) VALUES(?,?,?)",
                params![t, n.view.name, msg],
            )?;
            let event = tx.last_insert_rowid();
            let silent = rules.silent(t);
            notify::log_incident(
                &tx,
                event,
                id,
                kind,
                if active { t } else { notified },
                active,
                silent,
            )?;
            for channel in channels {
                if silent || !rules.allows(channel) || !notify::enabled(&tx, channel)? {
                    continue;
                }
                tx.execute(
                    "INSERT INTO outbox(event,channel,due) VALUES(?,?,?)",
                    params![event, channel, t],
                )?;
            }
        }
    }
    tx.commit()?;
    Ok(())
}
// Only persist a status code or a fixed diagnostic. Error strings may contain URLs and tokens.
#[derive(Debug)]
enum DeliveryResult {
    Http(u16),
    Network(&'static str),
    Skipped(&'static str),
}
struct Job {
    event: i64,
    channel: String,
    tries: u32,
    text: String,
    blocked: Option<&'static str>,
}
fn next_job(db: &Connection, t: i64) -> Result<Option<Job>> {
    let row = db
        .query_row(
            "SELECT o.event,o.channel,o.tries,e.name,e.message,i.node FROM outbox o
         JOIN events e ON o.event=e.id LEFT JOIN event_info i ON i.event=e.id
         WHERE o.due<=? AND o.tries<3 ORDER BY o.due,o.event LIMIT 1",
            [t],
            |r| {
                Ok((
                    r.get(0)?,
                    r.get::<_, String>(1)?,
                    r.get(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, String>(4)?,
                    r.get::<_, Option<i64>>(5)?,
                ))
            },
        )
        .optional()?;
    let Some((event, channel, tries, name, message, node)) = row else {
        return Ok(None);
    };
    let blocked = notify::blocked(db, node, &channel, t)?;
    Ok(Some(Job {
        event,
        channel,
        tries,
        text: format!("{name}: {message}"),
        blocked,
    }))
}
fn finish(db: &mut Connection, job: &Job, result: DeliveryResult, t: i64) -> Result<()> {
    let tx = db.transaction()?;
    let (status, detail) = match result {
        DeliveryResult::Http(code) => (
            if (200..300).contains(&code) {
                "sent"
            } else {
                "failed"
            },
            format!("HTTP {code}"),
        ),
        DeliveryResult::Network(reason) => ("failed", reason.to_owned()),
        DeliveryResult::Skipped(reason) => ("skipped", reason.to_owned()),
    };
    let key = params![job.event, job.channel, job.tries];
    let changed = if status == "failed" {
        tx.execute(
            "UPDATE outbox SET tries=tries+1,due=? WHERE event=? AND channel=? AND tries=?",
            params![
                t + if job.tries == 0 { 10 } else { 60 },
                job.event,
                job.channel,
                job.tries
            ],
        )?
    } else {
        tx.execute(
            "DELETE FROM outbox WHERE event=? AND channel=? AND tries=?",
            key,
        )?
    };
    if changed == 1 {
        tx.execute(
            "INSERT INTO delivery_log(event,channel,attempt,ts,status,detail) VALUES(?,?,?,?,?,?)",
            params![job.event, job.channel, job.tries + 1, t, status, detail],
        )?;
    }
    tx.commit()?;
    Ok(())
}
async fn deliver(db: &store::Store, c: &Channels) -> Result<()> {
    for _ in 0..16 {
        let Some(job) = db.call(|db| next_job(db, now())).await? else {
            break;
        };
        let result = match job.blocked {
            Some(reason) => DeliveryResult::Skipped(reason),
            None => c.send(job.event, &job.channel, &job.text).await,
        };
        db.call(move |db| finish(db, &job, result, now())).await?;
    }
    Ok(())
}
pub fn start(store: store::Store, channels: Channels) {
    let db = store.clone();
    let targets = channels.enabled();
    tokio::spawn(async move {
        let mut compact_at = 0;
        loop {
            let t = now();
            let active = targets.clone();
            let clean = t >= compact_at;
            if let Err(e) = db
                .call(move |db| {
                    evaluate(db, t, &active)?;
                    if clean {
                        store::compact(db, t)?
                    }
                    Ok(())
                })
                .await
            {
                tracing::error!(?e, "maintenance failed")
            } else if clean {
                compact_at = t + 3600;
            }
            tokio::time::sleep(Duration::from_secs(10)).await;
        }
    });
    tokio::spawn(async move {
        loop {
            if let Err(e) = deliver(&store, &channels).await {
                tracing::warn!(?e, "outbox blocked")
            };
            tokio::time::sleep(Duration::from_secs(5)).await;
        }
    });
}
