use crate::{Result, now, store};
use lm_core::alerts;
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
            .timeout(Duration::from_secs(6))
            .redirect(reqwest::redirect::Policy::none())
            .build()?;
        Ok(Self {
            client,
            hook,
            telegram,
        })
    }
    fn enabled(&self) -> Vec<&'static str> {
        let mut list = vec![];
        if self.hook.is_some() {
            list.push("hook")
        }
        if self.telegram.is_some() {
            list.push("telegram")
        }
        list
    }
    async fn send(&self, id: i64, channel: &str, text: &str) -> bool {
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
        if let Some(r) = request {
            r.send()
                .await
                .is_ok_and(|response| response.status().is_success())
        } else {
            false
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
        if n.config.maintenance {
            continue;
        }
        let id = n.view.id;
        let high = n.hot_since.is_some_and(|start| t - start >= 60);
        let lines = if n.view.online {
            crate::quality::alerts(&tx, id, t)?
        } else {
            vec![]
        };
        for (kind, active) in alerts(&n, t, high)
            .into_iter()
            .chain(lines.iter().map(|(name, state)| (name.as_str(), *state)))
        {
            if kind == "离线" && t - n.created <= lm_core::OFFLINE_SECS {
                continue;
            }
            let (was, notified) = prior
                .get(&(id, kind.to_owned()))
                .copied()
                .unwrap_or_default();
            if active == was {
                continue;
            }
            if active && t - notified < 1800 {
                continue;
            }
            let msg = format!("{} · {kind}", if active { "告警" } else { "恢复" });
            tx.execute(
                "INSERT OR REPLACE INTO alarm VALUES(?,?,?,?)",
                params![id, kind, active, if active { t } else { notified }],
            )?;
            tx.execute(
                "INSERT INTO events(ts,name,message) VALUES(?,?,?)",
                params![t, n.view.name, msg],
            )?;
            let event = tx.last_insert_rowid();
            for channel in channels {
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
async fn deliver(db: &store::Store, c: &Channels) -> Result<()> {
    for _ in 0..16 {
        let row = db
            .call(|db| {
                Ok(db.query_row(
                "SELECT event,channel,tries,name,message FROM outbox JOIN events ON event=events.id
                 WHERE due<=? AND tries<3 ORDER BY due,event LIMIT 1",
                [now()], |r| Ok((r.get::<_,i64>(0)?,r.get::<_,String>(1)?,r.get::<_,u32>(2)?,
                    r.get::<_,String>(3)?,r.get::<_,String>(4)?)),
            ).optional()?)
            })
            .await?;
        let Some((id, channel, tries, name, message)) = row else {
            break;
        };
        let ok = c.send(id, &channel, &format!("{name}: {message}")).await;
        if !ok {
            tracing::warn!(id, channel, tries, "notification delivery failed");
        }
        db.call(move |db| {
            if ok {
                db.execute(
                    "DELETE FROM outbox WHERE event=? AND channel=?",
                    params![id, channel],
                )?;
            } else {
                db.execute(
                    "UPDATE outbox SET tries=tries+1,due=? WHERE event=? AND channel=?",
                    params![now() + if tries == 0 { 10 } else { 60 }, id, channel],
                )?;
            }
            Ok(())
        })
        .await?;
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
