//! Public route aliases and measurements only. A destination is never a wire field.
use serde::{Deserialize, Serialize};

pub const MAX_ROUTES: usize = 8;
pub const MAX_AGE: i64 = 90;
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Kind {
    Icmp,
    Tcp,
}
impl Kind {
    pub fn name(self) -> &'static str {
        match self {
            Self::Icmp => "ICMP",
            Self::Tcp => "TCP",
        }
    }
}
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Outcome {
    /// Elapsed microseconds, including zero for a sub-resolution local reply.
    Reply(u32),
    Miss,
    /// Local capability or measurement error. Never count this as network loss.
    Unavailable,
}
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Reading {
    pub label: String,
    pub kind: Kind,
    pub outcome: Outcome,
}

pub fn valid_label(s: &str) -> bool {
    !s.is_empty()
        && s.len() <= 64
        && s.trim() == s
        && s.chars().count() <= 24
        && s.chars().all(|c| c.is_alphanumeric() || " -_".contains(c))
}
pub fn valid_batch(batch: &[Reading]) -> bool {
    batch.len() <= MAX_ROUTES
        && batch.iter().enumerate().all(|(i, r)| {
            valid_label(&r.label)
                && !matches!(r.outcome,Outcome::Reply(v) if v>3_000_000)
                && !batch[..i].iter().any(|p| p.label == r.label)
        })
}

#[derive(Debug, Serialize)]
pub struct QualityPoint {
    pub ts: i64,
    pub sent: u64,
    pub failed: u64,
    pub unavailable: u64,
    pub latency_ms: Option<f64>,
    pub jitter_pairs: u64,
    pub jitter_ms: Option<f64>,
    pub failure_pct: Option<f64>,
}
#[derive(Debug, Serialize)]
pub struct RouteHistory {
    pub label: String,
    pub kind: Kind,
    pub last_at: i64,
    pub latest: Option<Outcome>,
    pub points: Vec<QualityPoint>,
}
impl RouteHistory {
    pub fn totals(&self) -> (u64, u64, u64) {
        self.points.iter().fold((0, 0, 0), |(n, f, u), p| {
            (n + p.sent, f + p.failed, u + p.unavailable)
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_addresses_duplicates_and_outliers() {
        for bad in [
            "",
            " ",
            "bad:port",
            "node.example",
            "https://foo",
            "127.0.0.1",
            "a\nb",
            "<x>",
            "abcdefghijklmnopqrstuvwxyz",
        ] {
            assert!(!valid_label(bad));
        }
        let mut r = Reading {
            label: "出口 A-1".into(),
            kind: Kind::Tcp,
            outcome: Outcome::Reply(0),
        };
        assert!(valid_batch(std::slice::from_ref(&r)));
        assert!(!valid_batch(&[r.clone(), r.clone()]));
        r.outcome = Outcome::Reply(3_000_001);
        assert!(!valid_batch(&[r]));
    }
}
