//! Administrative views deliberately exclude credentials, raw reports and network addresses.
use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct Settings {
    pub zh: String,
    pub en: String,
    pub history_days: u16,
    pub audit_days: u16,
    pub automatic: bool,
    pub keep: u8,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            zh: String::new(),
            en: String::new(),
            history_days: 30,
            audit_days: 90,
            automatic: false,
            keep: 7,
        }
    }
}
impl Settings {
    pub fn valid(&self) -> bool {
        [&self.zh, &self.en]
            .iter()
            .all(|s| s.chars().count() <= 32 && !s.chars().any(char::is_control))
            && (7..=365).contains(&self.history_days)
            && (30..=365).contains(&self.audit_days)
            && (1..=30).contains(&self.keep)
    }
    pub fn brand(&self, english: bool) -> &str {
        match english {
            true if !self.en.is_empty() => &self.en,
            false if !self.zh.is_empty() => &self.zh,
            true => "Lightning Monitor",
            false => "闪电监控",
        }
    }
}

/// Explicit allowlist shared by the administrative fleet table and JSON export.
#[derive(Debug, Serialize)]
pub struct Asset {
    pub id: i64,
    pub name: String,
    pub region: String,
    pub group: String,
    pub position: i64,
    pub public: bool,
    pub maintenance: bool,
    pub online: bool,
    pub seen: i64,
    pub agent_version: String,
    pub traffic_bytes: u64,
}
impl Asset {
    pub fn mismatch(&self) -> bool {
        !self.agent_version.is_empty() && self.agent_version != env!("CARGO_PKG_VERSION")
    }
}
#[derive(Debug)]
pub struct LogEntry {
    pub ts: i64,
    pub action: String,
    pub subject: String,
}
#[derive(Debug)]
pub struct Snapshot {
    pub ts: i64,
    pub bytes: u64,
    pub automatic: bool,
    pub name: String,
}
#[derive(Debug)]
pub struct Console {
    pub settings: Settings,
    pub assets: Vec<Asset>,
    pub recent: Vec<LogEntry>,
    pub backups: Vec<Snapshot>,
    pub database_bytes: u64,
    pub queued: u64,
    pub uptime: u64,
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn independent_names_and_safe_limits() {
        let mut prefs = Settings::default();
        assert!(prefs.valid());
        assert_eq!(prefs.brand(true), "Lightning Monitor");
        prefs.zh = "机房".into();
        assert_eq!(prefs.brand(false), "机房");
        assert_eq!(prefs.brand(true), "Lightning Monitor");
        prefs.en = "x".repeat(33);
        assert!(!prefs.valid());
        prefs.en = "Lab".into();
        prefs.keep = 0;
        assert!(!prefs.valid());
        prefs.keep = 30;
        prefs.history_days = 366;
        assert!(!prefs.valid());
        prefs.history_days = 7;
        prefs.audit_days = 29;
        assert!(!prefs.valid());
    }
}
