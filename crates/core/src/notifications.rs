//! Alert policy and non-secret projections for the authenticated center.
use super::Node;
use serde::{Deserialize, Serialize};

pub const CHANNELS: [&str; 2] = ["hook", "telegram"];
#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq)]
pub struct Rules {
    pub offline_seconds: u32,
    pub cpu_seconds: u32,
    pub traffic_pct: u8,
    pub expiry_days: u8,
    pub latency_ms: u32,
    pub jitter_ms: u32,
    /// UTC minutes of day. Start inclusive, end exclusive.
    pub quiet: Option<(u16, u16)>,
    pub hook: bool,
    pub telegram: bool,
}
impl Default for Rules {
    fn default() -> Self {
        Self {
            offline_seconds: 30,
            cpu_seconds: 60,
            traffic_pct: 80,
            expiry_days: 7,
            latency_ms: 300,
            jitter_ms: 100,
            quiet: None,
            hook: true,
            telegram: true,
        }
    }
}
impl Rules {
    pub fn valid(&self) -> bool {
        (30..=3600).contains(&self.offline_seconds)
            && (10..=3600).contains(&self.cpu_seconds)
            && (1..=100).contains(&self.traffic_pct)
            && self.expiry_days <= 90
            && (1..=3000).contains(&self.latency_ms)
            && (1..=3000).contains(&self.jitter_ms)
            && self
                .quiet
                .is_none_or(|(a, b)| a < 1440 && b < 1440 && a != b)
    }
    pub fn silent(&self, t: i64) -> bool {
        let m = (t.rem_euclid(86400) / 60) as u16;
        self.quiet.is_some_and(|(a, b)| {
            if a < b {
                (a..b).contains(&m)
            } else {
                m >= a || m < b
            }
        })
    }
    pub fn allows(&self, channel: &str) -> bool {
        match channel {
            "hook" => self.hook,
            "telegram" => self.telegram,
            _ => false,
        }
    }
    pub fn conditions(&self, n: &Node, t: i64) -> [(&'static str, Option<bool>); 4] {
        let c = &n.config;
        let last = n.created.max(n.view.seen);
        let high = n
            .hot_since
            .is_some_and(|since| t - since >= i64::from(self.cpu_seconds));
        let limit = u128::from(c.quota_gib) * 1_073_741_824 * u128::from(self.traffic_pct);
        // A longer alert delay or a newly rotated key does not prove recovery.
        let offline = if n.view.online {
            Some(false)
        } else if t - last > i64::from(self.offline_seconds) {
            Some(true)
        } else {
            None
        };
        [
            ("离线", offline),
            ("CPU 持续高负载", n.view.online.then_some(high)),
            (
                "流量达到阈值",
                Some(limit > 0 && u128::from(n.traffic) * 100 >= limit),
            ),
            (
                "即将到期或已过期",
                Some(
                    c.expiry()
                        .is_some_and(|ts| ts <= t + i64::from(self.expiry_days) * 86400),
                ),
            ),
        ]
    }
}

pub fn minute(s: &str) -> Option<u16> {
    let (h, m) = s.split_once(':')?;
    if h.len() != 2 || m.len() != 2 || !h.bytes().chain(m.bytes()).all(|b| b.is_ascii_digit()) {
        return None;
    }
    let h = h.parse::<u16>().ok()?;
    let m = m.parse::<u16>().ok()?;
    (h < 24 && m < 60).then_some(h * 60 + m)
}

pub struct PolicyView {
    pub node: i64,
    pub name: String,
    pub cpu_limit: u8,
    pub rules: Rules,
    pub custom: bool,
}
pub struct ChannelView {
    pub key: &'static str,
    pub configured: bool,
    pub enabled: bool,
    pub next_test: i64,
}
pub struct Incident {
    pub name: String,
    pub kind: String,
    pub started: i64,
    pub ended: Option<i64>,
    pub silent: bool,
}
pub struct Delivery {
    pub event: i64,
    pub name: String,
    pub message: String,
    pub channel: String,
    pub attempt: u32,
    pub ts: i64,
    pub status: String,
    pub detail: String,
}
#[derive(Default)]
pub struct Center {
    pub channels: Vec<ChannelView>,
    pub nodes: Vec<PolicyView>,
    pub active: Vec<Incident>,
    pub recovered: Vec<Incident>,
    pub deliveries: Vec<Delivery>,
    pub pending: u32,
    pub failed: u32,
    pub recovered_today: u32,
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_time_and_overnight_boundaries() {
        for x in ["7:00", "24:00", "+1:04", "10:60", "13:11:30", "12:3", ""] {
            assert_eq!(minute(x), None);
        }
        let mut r = Rules {
            quiet: Some((minute("23:30").unwrap(), minute("06:00").unwrap())),
            ..Rules::default()
        };
        assert!(
            r.valid() && r.silent(23 * 3600 + 1800) && r.silent(86400) && r.silent(6 * 3600 - 1)
        );
        assert!(!r.silent(6 * 3600) && !r.silent(23 * 3600 + 1799));
        r.quiet = Some((30, 120));
        assert!(r.silent(1800) && !r.silent(7200));
        r.quiet = Some((0, 0));
        assert!(!r.valid());
    }
    #[test]
    fn thresholds_and_channels_are_bounded() {
        let r = Rules::default();
        assert!(r.valid() && !r.allows("arbitrary"));
        for bad in [
            Rules {
                traffic_pct: 0,
                ..r.clone()
            },
            Rules {
                latency_ms: 3001,
                ..r.clone()
            },
            Rules {
                offline_seconds: 29,
                ..r.clone()
            },
            Rules {
                expiry_days: 91,
                ..r.clone()
            },
            Rules {
                cpu_seconds: 0,
                ..r.clone()
            },
            Rules { jitter_ms: 0, ..r },
        ] {
            assert!(!bad.valid());
        }
    }
}
