//! One public projection per router, never a cache of private Node values.
use crate::{Error, Result, geo::Locator, now, store, system};
use axum::body::Bytes;
use lm_core::{PublicNode, system::Settings};
use rusqlite::Connection;
use std::sync::{Arc, Mutex, OnceLock};

pub struct Snapshot {
    pub at: i64,
    pub nodes: Vec<PublicNode>,
    settings: Settings,
    json: OnceLock<Bytes>,
    pages: [OnceLock<Bytes>; 2],
}
impl Snapshot {
    // Encoding and rendering happen after releasing the SQLite connection.
    pub fn json(&self) -> Result<Bytes> {
        if let Some(data) = self.json.get() {
            return Ok(data.clone());
        }
        let data = Bytes::from(serde_json::to_vec(&self.nodes)?);
        Ok(self.json.get_or_init(|| data).clone())
    }
    pub fn page(&self, english: bool) -> Bytes {
        self.pages[usize::from(english)]
            .get_or_init(|| {
                lm_web::dashboard(self.settings.brand(english), &self.nodes, self.at).into()
            })
            .clone()
    }
}

#[derive(PartialEq, Eq)]
struct Version {
    at: i64,
    writes: u64,
    external: i64,
}

type Cache = Option<(Version, Arc<Snapshot>)>;

#[derive(Clone)]
pub struct Dashboard {
    db: store::Store,
    locator: Locator,
    last: Arc<Mutex<Cache>>,
}
impl Dashboard {
    pub fn new(db: store::Store, locator: Locator) -> Self {
        Self {
            db,
            locator,
            last: Default::default(),
        }
    }
    pub async fn read(&self) -> Result<Arc<Snapshot>> {
        let dashboard = self.clone();
        self.db.call(move |db| dashboard.at(db, now())).await
    }
    // Called only on the serialized connection. Local writes invalidate even
    // within a second. data_version detects commits on other connections.
    // The clock is part of the key because a node can expire without a write.
    fn at(&self, db: &Connection, at: i64) -> Result<Arc<Snapshot>> {
        let version = Version {
            at,
            writes: db.total_changes(),
            external: db
                .prepare_cached("PRAGMA data_version")?
                .query_row([], |r| r.get(0))?,
        };
        let mut last = self.last.lock().map_err(|_| Error::Server)?;
        if let Some((key, snapshot)) = &*last
            && *key == version
        {
            return Ok(snapshot.clone());
        }
        let snapshot = Arc::new(Snapshot {
            at,
            nodes: store::public(db, at, &self.locator)?,
            settings: system::settings(db)?,
            json: OnceLock::new(),
            pages: Default::default(),
        });
        *last = Some((version, snapshot.clone()));
        Ok(snapshot)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use lm_core::{Config, OFFLINE_SECS};
    use std::path::Path;

    #[tokio::test]
    async fn reuse_is_bounded_by_writes_and_clock_not_just_ttl() {
        let store = store::Store::open(Path::new(":memory:")).unwrap();
        let dashboard = Dashboard::new(store.clone(), Locator::default());
        store
            .call(move |db| {
                let mut cfg = Config {
                    name: "public-node".into(),
                    remark: "not-in-snapshot".into(),
                    ..Default::default()
                };
                let id = store::create(db, &cfg, b"key", 10)?;
                db.execute("UPDATE nodes SET seen=10", [])?;
                let first = dashboard.at(db, 10)?;
                let again = dashboard.at(db, 10)?;
                assert!(Arc::ptr_eq(&first, &again));
                assert!(first.nodes[0].online);
                assert_eq!(first.json()?.as_ptr(), again.json()?.as_ptr());
                assert_eq!(first.page(false).as_ptr(), again.page(false).as_ptr());
                assert_ne!(first.page(false), again.page(true));
                assert!(
                    !std::str::from_utf8(&first.json()?)
                        .unwrap()
                        .contains("not-in-snapshot")
                );
                let expired = dashboard.at(db, 11 + OFFLINE_SECS)?;
                assert!(!expired.nodes[0].online);
                cfg.public = false;
                store::edit(db, id, &cfg)?;
                let hidden = dashboard.at(db, 11 + OFFLINE_SECS)?;
                assert_eq!(hidden.json()?, "[]");
                for en in [true, false] {
                    assert!(
                        !std::str::from_utf8(&hidden.page(en))
                            .unwrap()
                            .contains("public-node")
                    );
                }
                Ok(())
            })
            .await
            .unwrap();
    }

    #[tokio::test]
    async fn external_commit_invalidates_even_in_same_second() {
        let path = std::env::temp_dir().join(format!("lm-cache-{}", crate::auth::generate()));
        let owner = store::Store::open(&path).unwrap();
        let dashboard = Dashboard::new(owner.clone(), Locator::default());
        let location = path.clone();
        owner
            .call(move |db| {
                let config = Config {
                    name: "edge".into(),
                    ..Default::default()
                };
                store::create(db, &config, b"key", 1)?;
                assert_eq!(dashboard.at(db, 1)?.nodes.len(), 1);
                let other = Connection::open(location)?;
                other.execute("DELETE FROM nodes", [])?;
                assert!(dashboard.at(db, 1)?.nodes.is_empty());
                Ok(())
            })
            .await
            .unwrap();
        drop(owner);
        std::fs::remove_file(path).unwrap();
    }
}
