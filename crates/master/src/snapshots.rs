//! The server, not a form or query parameter, chooses every local file path.
use crate::{Error, Result, auth, copy_verified, now, store::Store, system};
use lm_core::analytics::midnight;
use rusqlite::params;
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::sync::Mutex;

#[derive(Clone)]
pub struct Service {
    db: PathBuf,
    root: PathBuf,
    verifier: PathBuf,
    running: Arc<Mutex<()>>,
    pub started: Instant,
}

fn sibling(path: &Path, suffix: &str) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(suffix);
    name.into()
}

fn regular(path: &Path) -> io::Result<bool> {
    match fs::symlink_metadata(path) {
        Ok(info) if info.file_type().is_file() => Ok(true),
        Ok(_) => Err(io::Error::other("not a regular file")),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e),
    }
}

impl Service {
    pub fn new(path: &Path) -> Self {
        Self {
            db: path.to_owned(),
            root: sibling(path, ".backups"),
            verifier: sibling(path, ".admin"),
            running: Arc::default(),
            started: Instant::now(),
        }
    }
    /// Deliberately excluded from every SQLite snapshot. Never silently accept
    /// the bootstrap key if the verifier is present but unreadable or invalid.
    pub fn credential(&self, bootstrap: &str, required: bool) -> anyhow::Result<[u8; 32]> {
        if !regular(&self.verifier)? {
            anyhow::ensure!(
                !required,
                "missing rotated admin verifier; restore the .admin file beside LM_DB"
            );
            return Ok(auth::hash(bootstrap));
        }
        anyhow::ensure!(
            fs::metadata(&self.verifier)?.len() == 43,
            "invalid admin verifier length"
        );
        let data = fs::read(&self.verifier)?;
        let bytes = data
            .strip_prefix(b"LM-ADMIN-1:")
            .ok_or_else(|| anyhow::anyhow!("invalid admin verifier"))?;
        Ok(bytes.try_into()?)
    }
    pub fn persist(&self, digest: [u8; 32]) -> io::Result<()> {
        regular(&self.verifier)?;
        let tmp = sibling(&self.verifier, &format!(".{}.tmp", auth::generate()));
        let mut options = fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        let mut file = options.open(&tmp)?;
        let result = (|| {
            file.write_all(b"LM-ADMIN-1:")?;
            file.write_all(&digest)?;
            file.sync_all()?;
            drop(file);
            fs::rename(&tmp, &self.verifier)
        })();
        if result.is_err() {
            let _ = fs::remove_file(&tmp);
        }
        result
    }
    fn directory(&self) -> io::Result<()> {
        let mut builder = fs::DirBuilder::new();
        builder.recursive(false);
        #[cfg(unix)]
        {
            use std::os::unix::fs::DirBuilderExt;
            builder.mode(0o700);
        }
        match builder.create(&self.root) {
            Ok(()) => Ok(()),
            Err(e)
                if e.kind() == io::ErrorKind::AlreadyExists
                    && fs::symlink_metadata(&self.root)?.file_type().is_dir() =>
            {
                Ok(())
            }
            Err(e) => Err(e),
        }
    }
    fn capture(&self, name: &str) -> anyhow::Result<u64> {
        self.directory()?;
        let path = self.root.join(name);
        copy_verified(&self.db, &path)?;
        Ok(fs::metadata(path)?.len())
    }
    fn retire(&self, name: &str) -> anyhow::Result<()> {
        // An index restored from a database is data, not a trusted path.
        let nonce = name.strip_prefix("lm-").and_then(|s| s.strip_suffix(".db"));
        anyhow::ensure!(
            nonce.is_some_and(|s| s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit()))
        );
        self.directory()?;
        let path = self.root.join(name);
        if regular(&path)? {
            drop(crate::check_db(&path)?);
            fs::remove_file(path)?;
        }
        Ok(())
    }
    pub fn schedule(&self, db: Store) {
        let service = self.clone();
        tokio::spawn(async move {
            loop {
                let outcome = service.run(db.clone(), true).await;
                let retry = matches!(outcome, Err(Error::Server));
                tokio::time::sleep(Duration::from_secs(if retry { 900 } else { 60 })).await;
            }
        });
    }
    pub async fn run(&self, db: Store, automatic: bool) -> Result<()> {
        let _guard = self.running.try_lock().map_err(|_| Error::Busy)?;
        let t = now();
        let (prefs, last) = db
            .call(|db| {
                Ok((
                    system::settings(db)?,
                    db.query_row("SELECT COALESCE(max(ts),0) FROM backup_index", [], |r| {
                        r.get::<_, i64>(0)
                    })?,
                ))
            })
            .await?;
        if automatic && (!prefs.automatic || last >= midnight(t)) {
            return Ok(());
        }
        if t - last < 60 {
            return Err(Error::Busy);
        }
        let subject = if automatic {
            "自动备份"
        } else {
            "手动备份"
        };
        let result = self.snapshot(&db, t, automatic, prefs.keep, subject).await;
        if result.is_err() {
            tracing::warn!("managed snapshot or retention failed");
            let _ = db
                .call(move |db| system::audit(db, "备份或轮换失败", subject))
                .await;
        }
        result
    }
    async fn snapshot(
        &self,
        db: &Store,
        t: i64,
        automatic: bool,
        keep: u8,
        subject: &'static str,
    ) -> Result<()> {
        let service = self.clone();
        // Use the online backup API on an independent read connection, never
        // hold the heartbeat writer while copying or checking a snapshot.
        let (name, bytes) = tokio::task::spawn_blocking(move || {
            let name = format!("lm-{}.db", &auth::generate()[..32]);
            let bytes = service.capture(&name).map_err(|_| Error::Server)?;
            Ok::<_, Error>((name, bytes))
        })
        .await
        .map_err(|_| Error::Server)??;
        let obsolete = db
            .call(move |db| {
                system::change(db, "完成备份", subject, |tx| {
                    tx.execute(
                        "INSERT INTO backup_index VALUES(?,?,?,?)",
                        params![name, t, bytes, automatic],
                    )?;
                    let mut q = tx.prepare(
                        "SELECT name FROM backup_index ORDER BY ts DESC LIMIT -1 OFFSET ?",
                    )?;
                    Ok(q.query_map([keep], |r| r.get::<_, String>(0))?
                        .collect::<rusqlite::Result<Vec<_>>>()?)
                })
            })
            .await?;
        // Only a newly verified and indexed snapshot permits retirement.
        for name in obsolete {
            let service = self.clone();
            let key = name.clone();
            tokio::task::spawn_blocking(move || service.retire(&key))
                .await
                .map_err(|_| Error::Server)?
                .map_err(|_| Error::Server)?;
            db.call(move |db| {
                db.execute("DELETE FROM backup_index WHERE name=?", [name])?;
                Ok(())
            })
            .await?;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn path() -> PathBuf {
        std::env::temp_dir().join(format!("lm-{}", auth::generate()))
    }

    #[test]
    fn verifier_survives_restart_and_malformed_files_never_fall_back() {
        let service = Service::new(&path());
        let current = auth::generate();
        let next = auth::generate();
        assert_eq!(
            service.credential(&current, false).unwrap(),
            auth::hash(&current)
        );
        assert!(service.credential(&current, true).is_err());
        service.persist(auth::hash(&next)).unwrap();
        assert_eq!(
            service.credential(&current, true).unwrap(),
            auth::hash(&next)
        );
        service.persist(auth::hash(&current)).unwrap();
        assert_eq!(
            service.credential(&next, true).unwrap(),
            auth::hash(&current)
        );
        fs::write(&service.verifier, b"invalid").unwrap();
        assert!(service.credential(&current, false).is_err());
        fs::remove_file(service.verifier).unwrap();
    }
    #[test]
    fn retire_rejects_unmanaged_files_before_accessing_disk() {
        let service = Service::new(&path());
        for n in [
            "",
            "daily.db",
            "../lm-00000000000000000000000000000000.db",
            "lm-0000000000000000000000000000/abc.db",
        ] {
            assert!(service.retire(n).is_err());
        }
        assert!(!service.root.exists());
    }
    #[tokio::test]
    async fn backup_lock_and_disabled_scheduler_create_no_snapshots() {
        let db = Store::open(Path::new(":memory:")).unwrap();
        let service = Service::new(&path());
        service.run(db.clone(), true).await.unwrap();
        let _guard = service.running.lock().await;
        assert!(matches!(service.run(db, false).await, Err(Error::Busy)));
        assert!(!service.root.exists());
    }

    #[tokio::test]
    async fn failed_capture_keeps_previous_index_and_snapshot() {
        let db = Store::open(Path::new(":memory:")).unwrap();
        // A missing source must not cause retirement, even with a one-file limit.
        let service = Service::new(&path());
        service.directory().unwrap();
        let previous = service.root.join("lm-00000000000000000000000000000000.db");
        fs::write(&previous, b"preserved").unwrap();
        db.call(|db| {
            system::save(
                db,
                &lm_core::system::Settings {
                    keep: 1,
                    ..Default::default()
                },
            )?;
            db.execute(
                "INSERT INTO backup_index VALUES('lm-00000000000000000000000000000000.db',1,9,0)",
                [],
            )?;
            Ok(())
        })
        .await
        .unwrap();
        assert!(matches!(
            service.run(db.clone(), false).await,
            Err(Error::Server)
        ));
        let view = db.call(|db| system::console(db, 0)).await.unwrap();
        assert_eq!(view.backups.len(), 1);
        assert_eq!(view.backups[0].ts, 1);
        assert_eq!(view.recent[0].action, "备份或轮换失败");
        assert_eq!(fs::read(&previous).unwrap(), b"preserved");
        fs::remove_file(previous).unwrap();
        fs::remove_dir(service.root).unwrap();
    }
}
