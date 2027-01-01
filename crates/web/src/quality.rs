//! SSR charts use elapsed time, never interpolate across missing buckets.
use super::{date, icon};
use lm_core::quality::{Kind, Outcome, QualityPoint, RouteHistory};
use maud::{Markup, html};
use std::fmt::Write;

fn ms(v: f64) -> String {
    if v < 1. {
        "<1 ms".into()
    } else {
        format!("{v:.1} ms")
    }
}
fn current(kind: Kind, outcome: Option<Outcome>) -> String {
    match outcome {
        Some(Outcome::Reply(us)) => ms(f64::from(us) / 1000.),
        Some(Outcome::Miss) if kind == Kind::Icmp => "未应答".into(),
        Some(Outcome::Miss) => "连接失败".into(),
        Some(Outcome::Unavailable) => "无法检测".into(),
        None => "暂无新数据".into(),
    }
}
fn trend(
    points: &[QualityPoint],
    span: i64,
    ceiling: f64,
    metric: fn(&QualityPoint) -> Option<f64>,
) -> String {
    let mut d = String::new();
    let mut prev = None;
    for point in points {
        let Some(value) = metric(point) else {
            prev = None;
            continue;
        };
        let x = position(points, point.ts);
        let y = 160. - 160. * value / ceiling;
        let connect = prev == Some(point.ts - span);
        let _ = write!(d, "{}{x:.1},{y:.2}", if connect { 'L' } else { 'M' });
        if !connect {
            d.push_str("h0.1");
        }
        prev = Some(point.ts);
    }
    d
}
fn position(points: &[QualityPoint], ts: i64) -> f64 {
    if points.len() < 2 {
        return 480.;
    }
    let origin = points[0].ts;
    960. * (ts - origin) as f64 / (points[points.len() - 1].ts - origin).max(1) as f64
}
fn graph(points: &[QualityPoint], span: i64, loss: &str) -> Markup {
    let (Some(first), Some(last)) = (points.first(), points.last()) else {
        return html! {p {"所选范围没有检测数据"}};
    };
    let peak = points
        .iter()
        .flat_map(|p| [p.latency_ms, p.jitter_ms])
        .flatten()
        .fold(0., f64::max);
    let step = if peak <= 5. {
        1.
    } else if peak <= 100. {
        5.
    } else {
        25.
    };
    let ceiling = (peak / (step * 4.)).ceil().max(1.) * step * 4.;
    let latency = trend(points, span, ceiling, |p| p.latency_ms);
    let jitter = trend(points, span, ceiling, |p| p.jitter_ms);
    html! {
        div.legend.quality-key {span {"延迟 (ms)"} span {"抖动 (ms)"} span {(loss) " (%)"}}
        div.qplot {
            div.axis aria-hidden="true" {@for i in (0..=4).rev() {small {(format!("{:.0}",ceiling*i as f64/4.))}}}
            svg.qtrend viewBox="0 0 960 160" preserveAspectRatio="none" role="img" aria-label="延迟与抖动趋势" {
                path d=(latency) stroke="#4279ed" {}
                path d=(jitter) stroke="#00a788" {}
            }
            div.axis aria-hidden="true" {small {"100%"} small {"0%"}}
            svg.qfail viewBox="0 0 960 100" preserveAspectRatio="none" role="img" aria-label=(loss) {
                @for p in points {
                    @if let Some(v)=p.failure_pct.filter(|v|*v>0.) {
                        @let x=position(points,p.ts);
                        line x1=(x) x2=(x) y1="100" y2=(100.-v) {title {(date(p.ts)) " · " (loss) (format!(" {v:.2}%"))}}
                    }
                }
            }
        }
        div.line.scale {small {(date(first.ts))} small {(date(last.ts))}}
    }
}

pub fn panel(routes: &[RouteHistory], days: i64) -> Markup {
    let (span, unit) = match days {
        7 => (3600, "小时"),
        30 => (86400, "天"),
        _ => (60, "分钟"),
    };
    html! {
        div.quality {
            @for (idx,r) in routes.iter().enumerate(){
                @let (sent,failed,unavailable)=r.totals();
                @let pairs=r.points.iter().map(|p|p.jitter_pairs).sum::<u64>();
                @let jit=r.points.iter().map(|p|p.jitter_ms.unwrap_or(0.)*p.jitter_pairs as f64).sum::<f64>();
                @let latency=r.points.iter().map(|p|p.latency_ms.unwrap_or(0.)*(p.sent-p.failed) as f64).sum::<f64>();
                @let loss=if r.kind==Kind::Icmp {"丢包率"} else {"连接失败率"};
                details.route name="route" open[idx==0] {
                    summary {
                        div.route-name {span.protocol {(r.kind.name())} strong {(r.label)}}
                        div { small {"最近延迟"} b.critical[r.latest==Some(Outcome::Miss)] {(current(r.kind,r.latest))} }
                        div {small {"平均延迟"} b {@if sent>failed {(ms(latency/(sent-failed) as f64))} @else {"—"}}}
                        div {small {"平均抖动"} b {@if pairs>0 {(ms(jit/pairs as f64))} @else {"—"}}}
                        div {small {(loss)} b.critical[failed>0] {@if sent>0 {(format!("{:.2}%",100.*failed as f64/sent as f64))} @else {"—"}}}
                        (icon("caret"))
                    }
                    div.route-body {
                        div.line.qmeta {small {"检测 " (sent) " 次 · " @if r.kind==Kind::Icmp {"未应答 "} @else {"连接失败 "} (failed) " 次" @if unavailable>0 {" · 未计入 " (unavailable) " 次"}} small {"最后检测 " (date(r.last_at))}}
                        (graph(&r.points,span,loss))
                    }
                }
            }
        }
        small.qnote {"按" (unit) "汇总。抖动为相邻成功检测的延迟差绝对值；无法检测不计入失败率。"}
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn point(ts: i64) -> QualityPoint {
        QualityPoint {
            ts,
            sent: 1,
            failed: 0,
            unavailable: 0,
            latency_ms: Some(15.),
            jitter_ms: None,
            jitter_pairs: 0,
            failure_pct: Some(0.),
        }
    }
    #[test]
    fn gaps_break_lines_and_sparse_graphs_are_finite() {
        let points = [point(60), point(120), point(300)];
        let line = trend(&points, 60, 20., |p| p.latency_ms);
        assert_eq!(line.matches('M').count(), 2);
        assert_eq!(line.matches('L').count(), 1);
        assert!(
            !graph(&[point(60)], 60, "丢包率")
                .into_string()
                .contains("NaN")
        );
        assert!(
            graph(&[], 60, "丢包率")
                .into_string()
                .contains("没有检测数据")
        );
    }
    #[test]
    fn tcp_failures_are_not_reported_as_packet_loss() {
        let r = RouteHistory {
            label: "test".into(),
            kind: Kind::Tcp,
            last_at: 1,
            latest: Some(Outcome::Miss),
            points: vec![QualityPoint {
                failed: 1,
                latency_ms: None,
                failure_pct: Some(100.),
                ..point(60)
            }],
        };
        let s = panel(&[r], 1).into_string();
        assert!(!s.contains("丢包"));
        assert!(s.contains("连接失败率") && s.contains("100.00%"));
    }
}
