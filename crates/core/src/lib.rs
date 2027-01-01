//! Wire contract and deterministic rules. No IO, database or UI dependencies.
pub mod analytics;
pub mod notifications;
pub mod quality;
pub mod system;
use serde::{Deserialize, Serialize};
use time::{Date, OffsetDateTime, macros::format_description};

pub const PROTOCOL: u8 = 2;
pub const REPORT_PATH: &str = "/api/v2/report";
pub const OFFLINE_SECS: i64 = 30;
pub const MAX_REPORT: usize = 32768;

#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
pub struct Disk {
    pub mount: String,
    pub total: u64,
    pub used: u64,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize, PartialEq)]
pub struct Report {
    pub protocol: u8,
    pub boot: u64,
    pub seq: u64,
    pub os: String,
    pub cpu_model: String,
    pub cores: u32,
    pub cpu_pct: f32,
    pub ram: u64,
    pub ram_used: u64,
    pub swap: u64,
    pub swap_used: u64,
    pub disks: Vec<Disk>,
    pub rx: u64,
    pub tx: u64,
    pub uptime: u64,
    pub addresses: Vec<String>,
    pub probe_ms: Option<u32>,
    /// None: no new batch. Some([]): monitoring explicitly disabled.
    #[serde(default)]
    pub routes: Option<Vec<quality::Reading>>,
    /// Diagnostic information supplied by the agent, never a trust decision.
    #[serde(default)]
    pub agent_version: String,
}
impl Report {
    pub fn valid(&self) -> bool {
        self.protocol == PROTOCOL
            && self.agent_version.len() <= 48
            && self
                .agent_version
                .bytes()
                .all(|v| v.is_ascii_alphanumeric() || b".-+".contains(&v))
            && self.routes.as_deref().is_none_or(quality::valid_batch)
            && self.seq > 0
            && self.boot > 0
            && self.cores > 0
            && self.cores <= 65536
            && (0.0..=100.0).contains(&self.cpu_pct)
            && self.ram > 0
            && self.ram_used <= self.ram
            && self.swap_used <= self.swap
            && self.disks.len() <= 64
            && self.addresses.len() <= 64
            && self
                .addresses
                .iter()
                .all(|s| s.parse::<std::net::IpAddr>().is_ok())
            && self
                .disks
                .iter()
                .all(|d| d.mount.len() <= 256 && d.used <= d.total && d.total <= i64::MAX as u64)
            && self.os.len() <= 160
            && self.cpu_model.len() <= 256
            && self.probe_ms.is_none_or(|v| v <= 60000)
            && [
                self.ram,
                self.swap,
                self.rx,
                self.tx,
                self.seq,
                self.boot,
                self.uptime,
            ]
            .iter()
            .all(|v| *v <= i64::MAX as u64)
    }
    pub fn ram_pct(&self) -> f32 {
        percent(self.ram_used, self.ram)
    }
    pub fn disk_pct(&self) -> f32 {
        self.disks
            .iter()
            .map(|d| percent(d.used, d.total))
            .fold(0.0, f32::max)
    }
}
pub fn percent(used: u64, total: u64) -> f32 {
    if total == 0 {
        0.0
    } else {
        (used as f64 * 100.0 / total as f64).min(100.0) as f32
    }
}

/// Counters can reset when an interface is recreated. Never subtract across boots.
pub fn counters(old: &Report, new: &Report) -> (u64, u64) {
    let diff = |a, b| {
        if new.boot != old.boot || new.uptime < old.uptime || b < a {
            b
        } else {
            b - a
        }
    };
    (diff(old.rx, new.rx), diff(old.tx, new.tx))
}
/// Billing boundaries are UTC, reset days are restricted to 1..=28.
pub fn cycle(now: i64, day: u32) -> i32 {
    let d = OffsetDateTime::from_unix_timestamp(now).unwrap_or(OffsetDateTime::UNIX_EPOCH);
    d.year() * 12 + d.month() as i32 - 1 - i32::from(u32::from(d.day()) < day)
}
/// Only approximate locations cross the public projection boundary.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct Coordinates {
    pub latitude: f64,
    pub longitude: f64,
}
impl Coordinates {
    pub fn approximate(latitude: f64, longitude: f64) -> Option<Self> {
        if !(-90.0..=90.0).contains(&latitude) || !(-180.0..=180.0).contains(&longitude) {
            return None;
        }
        let round = |n: f64| (n * 10.).round() / 10.;
        Some(Self {
            latitude: round(latitude),
            longitude: round(longitude),
        })
    }
}

/// No publication without explicit per-node consent, including on existing databases.
#[derive(Clone, Copy, Default, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Placement {
    #[default]
    Hidden,
    Auto,
    Manual(Coordinates),
}

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
pub struct Config {
    #[serde(default)]
    pub placement: Placement,
    pub name: String,
    pub region: String,
    pub remark: String,
    pub vendor: String,
    pub monthly_cents: u64,
    pub currency: String,
    pub expires: String,
    pub quota_gib: u32,
    pub reset_day: u32,
    pub cpu_limit: u8,
    pub public: bool,
    pub maintenance: bool,
}
impl Default for Config {
    fn default() -> Self {
        Self {
            placement: Placement::Hidden,
            name: String::new(),
            region: String::new(),
            remark: String::new(),
            vendor: String::new(),
            monthly_cents: 0,
            currency: "CNY".into(),
            expires: String::new(),
            quota_gib: 0,
            reset_day: 1,
            cpu_limit: 90,
            public: true,
            maintenance: false,
        }
    }
}
impl Config {
    pub fn valid(&self) -> bool {
        !self.name.trim().is_empty()
            && self.name.len() <= 96
            && self.region.len() <= 48
            && match self.placement {
                Placement::Manual(c) => {
                    Coordinates::approximate(c.latitude, c.longitude) == Some(c)
                }
                _ => true,
            }
            && self.remark.len() <= 512
            && self.vendor.len() <= 100
            && self.monthly_cents <= 1_000_000_000
            && self.currency.len() == 3
            && self.currency.bytes().all(|v| v.is_ascii_uppercase())
            && (1..=28).contains(&self.reset_day)
            && (1..=100).contains(&self.cpu_limit)
            && (self.expires.is_empty() || self.expiry().is_some())
    }
    pub fn expiry(&self) -> Option<i64> {
        Some(
            Date::parse(&self.expires, format_description!("[year]-[month]-[day]"))
                .ok()?
                .midnight()
                .assume_utc()
                .unix_timestamp(),
        )
    }
}
/// Public fields are allowlisted; never serialize a private node into a public response.
#[derive(Clone, Debug, Serialize, Deserialize, Default)]
pub struct PublicNode {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub location: Option<Coordinates>,
    pub id: i64,
    pub name: String,
    pub region: String,
    pub online: bool,
    pub maintenance: bool,
    pub seen: i64,
    pub cpu: f32,
    pub memory: f32,
    pub disk: f32,
    pub down: u64,
    pub up: u64,
    pub uptime: u64,
    pub probe_ms: Option<u32>,
}
#[derive(Debug, Clone)]
pub struct Node {
    pub view: PublicNode,
    pub config: Config,
    pub report: Option<Report>,
    pub traffic: u64,
    pub peer: String,
    pub created: i64,
    pub hot_since: Option<i64>,
}
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Point {
    pub ts: i64,
    pub cpu: f64,
    pub memory: f64,
    pub rx: u64,
    pub tx: u64,
}
#[derive(Debug, Clone)]
pub struct Event {
    pub ts: i64,
    pub name: String,
    pub message: String,
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn counter_reset() {
        let old = Report {
            boot: 1,
            rx: 50,
            tx: 10,
            ..Default::default()
        };
        let mut new = Report {
            boot: 1,
            rx: 4,
            tx: 12,
            ..Default::default()
        };
        assert_eq!(counters(&old, &new), (4, 2));
        new.boot = 2;
        assert_eq!(counters(&old, &new), (4, 12));
    }
    #[test]
    fn cycle_boundary() {
        assert_eq!(cycle(1735689600, 1), cycle(1735689599, 1) + 1);
        assert_eq!(cycle(1735689600, 2), cycle(1735689599, 2));
    }
    #[test]
    fn reject_bad_metrics() {
        let mut r = Report {
            protocol: PROTOCOL,
            seq: 1,
            boot: 1,
            cores: 4,
            ram: 8,
            ..Default::default()
        };
        assert!(r.valid());
        r.cpu_pct = f32::NAN;
        assert!(!r.valid());
        r.cpu_pct = 5.;
        r.ram_used = 10;
        assert!(!r.valid());
    }
    #[test]
    fn coordinates_are_coarse_and_bounded() {
        let pos = Coordinates::approximate(35.6762, -122.4194).unwrap();
        assert_eq!((pos.latitude, pos.longitude), (35.7, -122.4));
        assert!(Coordinates::approximate(-90., 180.).is_some());
        for (a, b) in [
            (90.01, 0.),
            (0., -180.01),
            (f64::NAN, 1.),
            (0., f64::INFINITY),
        ] {
            assert!(Coordinates::approximate(a, b).is_none());
        }
    }
    #[test]
    fn expiry_is_midnight_utc_and_observes_leap_years() {
        let mut c = Config {
            expires: "2024-02-29".into(),
            ..Default::default()
        };
        assert_eq!(c.expiry(), Some(1_709_164_800));
        for bad in ["2023-02-29", "2024-13-01", "2024-02-29T12:00", "2024-2-9"] {
            c.expires = bad.into();
            assert_eq!(c.expiry(), None);
        }
    }
    #[test]
    fn check_config() {
        let mut c = Config {
            name: "节点".into(),
            ..Default::default()
        };
        assert!(c.valid());
        c.reset_day = 31;
        assert!(!c.valid());
        c.reset_day = 1;
        c.expires = "2027-02-29".into();
        assert!(!c.valid());
    }
}
