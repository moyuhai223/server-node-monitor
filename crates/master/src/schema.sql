PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
CREATE TABLE IF NOT EXISTS nodes (
 id INTEGER PRIMARY KEY AUTOINCREMENT,
 config TEXT NOT NULL,
 key_hash BLOB UNIQUE NOT NULL,
 created INTEGER NOT NULL,
 seen INTEGER NOT NULL DEFAULT 0,
 seen_ms INTEGER NOT NULL DEFAULT 0,
 report TEXT,
 peer TEXT NOT NULL DEFAULT '',
 down INTEGER NOT NULL DEFAULT 0,
 up INTEGER NOT NULL DEFAULT 0,
 cycle INTEGER NOT NULL DEFAULT 0,
 traffic INTEGER NOT NULL DEFAULT 0,
 hot_since INTEGER
);
CREATE TABLE IF NOT EXISTS metrics (
 node INTEGER NOT NULL REFERENCES nodes ON DELETE CASCADE,
 ts INTEGER NOT NULL, span INTEGER NOT NULL,
 cpu REAL NOT NULL, memory REAL NOT NULL,
 rx INTEGER NOT NULL, tx INTEGER NOT NULL, samples INTEGER NOT NULL,
 PRIMARY KEY(node,span,ts)
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS metrics_expiry ON metrics(span,ts);
-- Counters enter exactly one day at report time. Seed once from retained v2
-- metrics, never from host uptime or from absence of heartbeats.
CREATE TABLE IF NOT EXISTS daily_traffic (
 node INTEGER NOT NULL REFERENCES nodes ON DELETE CASCADE,
 day INTEGER NOT NULL, first_at INTEGER NOT NULL, rx INTEGER NOT NULL, tx INTEGER NOT NULL,
 PRIMARY KEY(node,day)
) WITHOUT ROWID;
INSERT OR IGNORE INTO daily_traffic
 SELECT node,ts/86400*86400,min(ts),cast(total(rx) AS INTEGER),cast(total(tx) AS INTEGER)
 FROM metrics WHERE NOT EXISTS (SELECT 1 FROM daily_traffic) GROUP BY node,ts/86400;
CREATE TABLE IF NOT EXISTS availability (
 node INTEGER NOT NULL REFERENCES nodes ON DELETE CASCADE,
 day INTEGER NOT NULL, online INTEGER NOT NULL, offline INTEGER NOT NULL,
 maintenance INTEGER NOT NULL, outages INTEGER NOT NULL,
 PRIMARY KEY(node,day)
) WITHOUT ROWID;
-- Never bridge a master restart, database restore or agent key rotation.
CREATE TEMP TABLE IF NOT EXISTS observation (
 node INTEGER PRIMARY KEY, at INTEGER NOT NULL, valid_until INTEGER NOT NULL
);
CREATE TEMP TRIGGER IF NOT EXISTS forget_deleted AFTER DELETE ON main.nodes
 BEGIN DELETE FROM observation WHERE node=OLD.id; END;
CREATE TEMP TRIGGER IF NOT EXISTS forget_rotated AFTER UPDATE OF key_hash ON main.nodes
 BEGIN DELETE FROM observation WHERE node=OLD.id; END;
-- Destination addresses never enter the quality tables. Each label has exactly one active protocol.
CREATE TABLE IF NOT EXISTS route_state (
 node INTEGER NOT NULL REFERENCES nodes ON DELETE CASCADE,
 label TEXT NOT NULL, kind TEXT NOT NULL CHECK(kind IN ('ICMP','TCP')),
 last_at INTEGER NOT NULL, latency INTEGER, unavailable INTEGER NOT NULL, streak INTEGER NOT NULL,
 PRIMARY KEY(node,label)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS route_samples (
 node INTEGER NOT NULL, label TEXT NOT NULL, span INTEGER NOT NULL, ts INTEGER NOT NULL,
 sent INTEGER NOT NULL, failed INTEGER NOT NULL, unavailable INTEGER NOT NULL,
 latency INTEGER NOT NULL, jitter INTEGER NOT NULL, pairs INTEGER NOT NULL,
 PRIMARY KEY(node,label,span,ts),
 FOREIGN KEY(node,label) REFERENCES route_state(node,label) ON DELETE CASCADE
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS route_expiry ON route_samples(span,ts);
CREATE TABLE IF NOT EXISTS alarm (
 node INTEGER NOT NULL REFERENCES nodes ON DELETE CASCADE,
 kind TEXT NOT NULL, active INTEGER NOT NULL, notified INTEGER NOT NULL,
 PRIMARY KEY(node,kind)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS events (
 id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, name TEXT NOT NULL, message TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS outbox (
 event INTEGER NOT NULL REFERENCES events ON DELETE CASCADE,
 channel TEXT NOT NULL, tries INTEGER NOT NULL DEFAULT 0, due INTEGER NOT NULL,
 PRIMARY KEY(event,channel)
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS due ON outbox(due);
-- Channel endpoints and credentials remain in the process environment only.
CREATE TABLE IF NOT EXISTS channel_prefs (
 channel TEXT PRIMARY KEY CHECK(channel IN ('hook','telegram')),
 enabled INTEGER NOT NULL DEFAULT 1, tested INTEGER NOT NULL DEFAULT 0
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS alert_rules (
 node INTEGER PRIMARY KEY REFERENCES nodes ON DELETE CASCADE, data TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS event_info (
 event INTEGER PRIMARY KEY REFERENCES events ON DELETE CASCADE,
 node INTEGER, kind TEXT NOT NULL, started INTEGER NOT NULL,
 phase TEXT NOT NULL CHECK(phase IN ('alert','recovery','test')), silent INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS incident_history ON event_info(phase,event);
CREATE TABLE IF NOT EXISTS delivery_log (
 event INTEGER NOT NULL REFERENCES events ON DELETE CASCADE,
 channel TEXT NOT NULL, attempt INTEGER NOT NULL, ts INTEGER NOT NULL,
 status TEXT NOT NULL, detail TEXT NOT NULL,
 PRIMARY KEY(event,channel,attempt)
) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS delivery_recent ON delivery_log(ts DESC);
UPDATE OR IGNORE alarm SET kind='流量达到阈值' WHERE kind='流量超过 80%';
-- Only preferences and operational metadata. Admin credentials live outside SQLite.
-- Marker only: never put the admin verifier in the database or in a snapshot.
CREATE TABLE IF NOT EXISTS admin_guard (id INTEGER PRIMARY KEY CHECK(id=1));
CREATE TABLE IF NOT EXISTS system_settings (
 id INTEGER PRIMARY KEY CHECK(id=1), data TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS node_layout (
 node INTEGER PRIMARY KEY REFERENCES nodes ON DELETE CASCADE,
 label TEXT NOT NULL DEFAULT '', position INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS audit_log (
 id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, action TEXT NOT NULL, subject TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS audit_expiry ON audit_log(ts);
CREATE TABLE IF NOT EXISTS backup_index (
 name TEXT PRIMARY KEY, ts INTEGER NOT NULL, bytes INTEGER NOT NULL, automatic INTEGER NOT NULL
) WITHOUT ROWID;
PRAGMA user_version = 1;
