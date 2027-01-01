//! Calendar windows and display projections; all boundaries are midnight UTC.
use crate::cycle;
use time::{Date, Month};

pub const DAY: i64 = 86_400;

pub fn midnight(t: i64) -> i64 {
    t.div_euclid(DAY) * DAY
}

/// `period` uses the same zero-based month index as `cycle`.
pub fn boundary(period: i32, reset_day: u32) -> i64 {
    Date::from_calendar_date(
        period.div_euclid(12),
        Month::try_from(period.rem_euclid(12) as u8 + 1).expect("month in 1..=12"),
        reset_day.try_into().expect("validated day"),
    )
    .expect("validated day 1..=28 and supported date")
    .midnight()
    .assume_utc()
    .unix_timestamp()
}

#[derive(Clone, Copy, Default, Debug, PartialEq, Eq)]
pub struct Traffic {
    pub rx: u64,
    pub tx: u64,
}
impl Traffic {
    pub fn bytes(self) -> u64 {
        self.rx.saturating_add(self.tx)
    }
    pub fn add_sample(&mut self, other: Self) {
        self.rx = self.rx.saturating_add(other.rx);
        self.tx = self.tx.saturating_add(other.tx);
    }
}
#[derive(Default, Clone, Copy, Debug, PartialEq, Eq)]
pub struct Time {
    pub online: i64,
    pub offline: i64,
    pub maintenance: i64,
    pub outages: u32,
}
impl Time {
    pub fn percent(self) -> Option<f64> {
        let observed = self.online + self.offline;
        if observed == 0 {
            return None;
        }
        Some(100.0 * self.online as f64 / observed as f64)
    }
}
/// Exactly thirty calendar days, oldest first, today included. Unobserved seconds
/// are deliberately absent from all three durations.
#[derive(Default, Debug)]
pub struct Availability {
    pub at: i64,
    pub days: [Time; 30],
}
impl Availability {
    pub fn last(&self, days: usize) -> Time {
        let mut sum = Time::default();
        for row in self.days.iter().rev().take(days) {
            sum.online += row.online;
            sum.offline += row.offline;
            sum.maintenance += row.maintenance;
            sum.outages += row.outages;
        }
        sum
    }
}

#[derive(Debug, PartialEq, Eq)]
pub enum Forecast {
    Unlimited,
    Exhausted,
    Insufficient,
    WithinBudget,
    Until(i64),
}
#[derive(Debug)]
pub struct Bill {
    pub start: i64,
    pub end: i64,
    pub used: u64,
    pub limit: u64,
    pub forecast: Forecast,
}
impl Bill {
    pub fn new(t: i64, day: u32, used: u64, gib: u32, first: Option<i64>, seen: i64) -> Self {
        let period = cycle(t, day);
        let start = boundary(period, day);
        let end = boundary(period + 1, day);
        let limit = u64::from(gib) << 30;
        let elapsed = t - first.unwrap_or(t).max(start);
        let forecast = if limit == 0 {
            Forecast::Unlimited
        } else if used >= limit {
            Forecast::Exhausted
        } else if elapsed < DAY || used == 0 || seen < t - crate::OFFLINE_SECS {
            Forecast::Insufficient
        } else {
            // u128 avoids overflow for quotas up to u32::MAX GiB.
            let seconds = (u128::from(limit - used) * elapsed as u128).div_ceil(u128::from(used));
            if seconds >= (end - t) as u128 {
                Forecast::WithinBudget
            } else {
                Forecast::Until(t + seconds as i64)
            }
        };
        Self {
            start,
            end,
            used,
            limit,
            forecast,
        }
    }
}

#[derive(Debug)]
pub struct Rank {
    pub id: i64,
    pub name: String,
    pub traffic: Traffic,
}
#[derive(Debug)]
pub struct Analysis {
    pub ranking: Vec<Rank>,
    pub selected: usize,
    pub availability: Availability,
    pub bill: Bill,
    pub daily: Vec<(i64, Traffic)>,
    pub monthly: Vec<(i64, Traffic)>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utc_cycle_handles_leap_day_and_year_rollover() {
        let mar = boundary(2024 * 12 + 2, 1);
        assert_eq!(mar - boundary(2024 * 12 + 1, 1), 29 * DAY);
        let jan = boundary(2027 * 12, 15);
        let bill = Bill::new(jan - 1, 15, 0, 0, None, 0);
        assert_eq!((bill.start, bill.end), (jan - 31 * DAY, jan));
        assert_eq!(Bill::new(jan, 15, 0, 0, None, 0).start, jan);
    }

    #[test]
    fn forecast_requires_a_day_of_history_and_stays_in_cycle() {
        let start = boundary(2027 * 12, 1);
        let t = start + 5 * DAY;
        let estimate = |gib, limit, elapsed, seen| {
            Bill::new(t, 1, gib << 30, limit, Some(t - elapsed), seen).forecast
        };
        assert_eq!(
            estimate(5_u64, 10, 5 * DAY, t),
            Forecast::Until(t + 5 * DAY)
        );
        assert_eq!(estimate(5, 10, DAY - 1, t), Forecast::Insufficient);
        assert_eq!(estimate(5, 10, 5 * DAY, t - 31), Forecast::Insufficient);
        assert_eq!(estimate(5, 31, 5 * DAY, t), Forecast::WithinBudget);
        assert_eq!(estimate(5, 0, 5 * DAY, t), Forecast::Unlimited);
        assert_eq!(estimate(5, 4, 5 * DAY, t), Forecast::Exhausted);
        assert_eq!(estimate(0, 4, 5 * DAY, t), Forecast::Insufficient);
        assert_eq!(
            Bill::new(t, 1, 1, u32::MAX, Some(start), t).forecast,
            Forecast::WithinBudget
        );
    }

    #[test]
    fn online_rate_is_time_weighted_and_excludes_unobserved_days() {
        let mut a = Availability::default();
        assert_eq!(a.last(30).percent(), None);
        a.days[22].offline = 100;
        a.days[23].online = 90;
        a.days[29].maintenance = 100;
        a.days[29].offline = 10;
        assert_eq!(a.last(7).percent(), Some(90.0));
        assert_eq!(a.last(30).percent(), Some(45.0));
    }
}
