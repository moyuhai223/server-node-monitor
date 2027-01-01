use crate::fmt;
use crate::{date, layout, size};
use lm_core::{
    Point,
    analytics::{Analysis, Availability, DAY, Forecast, Time, Traffic, midnight},
};
use maud::{Markup, html};
use time::macros::format_description;

fn duration(s: i64) -> String {
    if s < 60 {
        format!("{s} 秒")
    } else if s < 3600 {
        format!("{} 分 {} 秒", s / 60, s % 60)
    } else {
        format!("{} 小时 {} 分", s / 3600, s / 60 % 60)
    }
}
fn pct(time: Time) -> String {
    time.percent().map_or_else(
        || "—".into(),
        |v| {
            if time.offline > 0 && v >= 99.995 {
                ">99.99%".into()
            } else {
                format!("{v:.2}%")
            }
        },
    )
}
fn status(time: Time) -> (&'static str, &'static str) {
    if time.offline > 0 {
        ("down", "有离线")
    } else if time.maintenance > 0 {
        ("pause", "有维护")
    } else if time.online > 0 {
        ("up", "在线")
    } else {
        ("unknown", "无观测")
    }
}

pub(super) fn uptime(data: &Availability) -> Markup {
    let today = midnight(data.at);
    let total = data.last(30);
    html! {
        section.panel.uptime-panel {
            div.line {h2 {"节点可用性"} small {"近 30 个自然日 · UTC"}}
            div.uptime-values {
                @for days in [7,30] {
                    div {small {(days) " 日在线率"} strong {(pct(data.last(days)))}}
                }
                div {small {"离线次数"} strong {(total.outages) " 次"}}
                div {small {"累计离线"} strong {(duration(total.offline))}}
            }
            div.day-strip aria-label="每日可用性，从左到右由远到近" {
                @for (i,&time) in data.days.iter().enumerate() {
                    @let day=fmt(today-(29-i as i64)*DAY,format_description!("[month]-[day]"));
                    @let (state,label)=status(time);
                    span data-health=(state) title=(format!("{day} · {label} · 在线率 {} · 离线 {} · 维护 {}", pct(time),duration(time.offline),duration(time.maintenance))) {}
                }
            }
            div.line.strip-labels {
                small {(fmt(today-29*DAY,format_description!("[month]-[day]")))}
                div.health-key { @for (state,label) in [("up","在线"),("down","有离线"),("pause","有维护"),("unknown","无观测")] {small {i data-health=(state) {} (label)}} }
                small {"今天"}
            }
            details.health-info {
                summary {"有效观测 " (duration(total.online+total.offline)) " · 维护 " (duration(total.maintenance)) " · 每日明细"}
                p {"在线率 = 在线时长 ÷（在线 + 离线时长），不含维护和无观测时段。超过 30 秒未收到心跳判为离线。仅统计窗口内新发生的离线，跨日不重复计次。"}
                div.table-scroll {table {thead {tr {@for label in ["日期","在线率","离线时长","离线次数","维护时长"] {th {(label)}}}}
                    tbody {@for (i,&time) in data.days.iter().rev().enumerate() {
                        tr {td {(fmt(today-i as i64*DAY,format_description!("[month]-[day]")))} td {(pct(time))}
                            @if time==Time::default() {td colspan="3" {"无观测"}}
                            @else {td {(duration(time.offline))} td {(time.outages)} td {(duration(time.maintenance))}}
                        }
                    }}
                }}
            }
        }
    }
}

fn bill(data: &Analysis) -> Markup {
    let node = &data.ranking[data.selected];
    let b = &data.bill;
    let estimate = match b.forecast {
        Forecast::Unlimited => "不限流量".into(),
        Forecast::Exhausted => "额度已用完".into(),
        Forecast::Insufficient => "数据不足".into(),
        Forecast::WithinBudget => "本期预计够用".into(),
        Forecast::Until(t) => fmt(t, format_description!("[month]-[day] [hour]:[minute]")),
    };
    html! {
        section.panel.bill {
            div.line { h2 {(node.name)} a href=(format!("/admin/node/{}",node.id)) {"查看节点 →"} }
            small {"本期 " (fmt(b.start,format_description!("[year]-[month]-[day]"))) " 至 " (fmt(b.end-1,format_description!("[year]-[month]-[day]"))) " · 每月 " (fmt(b.start,format_description!("[day]"))) " 日重置"}
            div.bill-values {
                div {small {"本期已用"} strong {(size(b.used))}}
                div {small {"剩余流量"} strong {@if b.limit==0 {"不限"} @else {(size(b.limit.saturating_sub(b.used)))}}}
                div {small {"预计耗尽 · UTC"} strong.risk[matches!(b.forecast,Forecast::Exhausted|Forecast::Until(_))] {(estimate)}}
            }
            @if b.limit>0 {
                progress max=(b.limit) value=(b.used.min(b.limit)) aria-label="账期已用比例" {}
                div.line { small {"已用 " (format!("{:.1}%",b.used as f64*100./b.limit as f64))} small {"配额 " (size(b.limit))} }
            }
            small.method {"按账期内已采集的日均流量估算，本期首次记录未满 24 小时或节点离线时不预测。"}
        }
    }
}

fn ranking(data: &Analysis) -> Markup {
    let top = data.ranking[0].traffic.bytes().max(1);
    html! {
        section.panel.ranking {
            div.line {h2 {"流量排行"} small {"近 30 日 · " (data.ranking.len()) " 个节点"}}
            div.rank-list {
                @for (i,n) in data.ranking.iter().enumerate() {
                    a.rank-row.selected[i==data.selected] href=(format!("/admin/analytics?node={}",n.id)) aria-current=[(i==data.selected).then_some("page")] {
                        span {(format!("{:02}",i+1))} b {(n.name)} strong {(size(n.traffic.bytes()))}
                        progress max=(top) value=(n.traffic.bytes()) aria-label="相对首位的流量" {}
                    }
                }
            }
            small {"按下载与上传总量排序，选择节点查看明细。"}
        }
    }
}

fn volume(rows: &[(i64, Traffic)], monthly: bool) -> Markup {
    let pattern = if monthly {
        format_description!("[year]-[month]")
    } else {
        format_description!("[month]-[day]")
    };
    let mut sum = Traffic::default();
    for (_, v) in rows {
        sum.add_sample(*v);
    }
    let peak = rows.iter().map(|r| r.1.bytes()).max().unwrap_or(0).max(1) as f64;
    html! {
        section.panel.volume {
            div.line {h2 {@if monthly {"每月流量"} @else {"每日流量"}} small {@if monthly {"近 12 个自然月"} @else {"近 30 个自然日"}}}
            @if rows.is_empty() {p {"还没有流量记录"}}
            @else {
                div.legend {span {"下载 " (size(sum.rx))} span {"上传 " (size(sum.tx))}}
                div.volume-chart {
                    @for &(ts,v) in rows {
                        @let rx=120.*v.rx as f64/peak;
                        @let tx=120.*v.tx as f64/peak;
                        div title=(format!("{} · 下载 {} · 上传 {}",fmt(ts,pattern),size(v.rx),size(v.tx))) {
                            svg viewBox="0 0 10 120" preserveAspectRatio="none" aria-hidden="true" {
                                rect x="0" y=(120.-rx) width="10" height=(rx) fill="#477ff0" {}
                                rect x="0" y=((120.-rx-tx).max(0.)) width="10" height=(tx) fill="#10b398" {}
                            }
                        }
                    }
                }
                div.line {small {(fmt(rows[0].0,pattern))} @if rows.len()>1 {small {(fmt(rows[rows.len()-1].0,pattern))}}}
                details {summary {"收发明细 · " (rows.len()) " 条"}
                    div.table-scroll { table {thead {tr {@for label in ["日期","下载","上传","合计"] {th {(label)}}}}
                        tbody {@for &(ts,v) in rows.iter().rev() {tr {td {(fmt(ts,pattern))} td {(size(v.rx))} td {(size(v.tx))} td {(size(v.bytes()))}}}}
                    }}
                }
            }
        }
    }
}

pub fn analytics_page(brand: &str, data: Option<&Analysis>) -> String {
    layout(
        "运营分析",
        brand,
        html! {
            div.analytics {
                div.line.pagehead {h1 {"运营分析"} a href="/admin" {"← 返回管理中心"}}
                @if let Some(data)=data {
                    div.analysis-grid {
                        (ranking(data)) (bill(data)) (uptime(&data.availability))
                    }
                    div.volumes { (volume(&data.daily,false)) (volume(&data.monthly,true)) }
                    small.method {"时间均为 UTC，按收到上报的日期记账。图表仅列出有记录的日期，流量以网卡计数差值为准。"}
                } @else { section.panel.bill {h2 {"暂无节点"} p {"请先在管理中心添加节点并连接探针。"}} }
            }
        },
        true,
    )
}

/// Break a series at missing buckets. A zero-length line with round caps also
/// shows isolated observations without interpolating through a blind spot.
fn series(p: &[Point], span: i64, max: f64, values: impl Fn(&Point) -> f64, color: &str) -> Markup {
    use std::fmt::Write;
    let mut d = String::new();
    let width = (p[p.len() - 1].ts - p[0].ts).max(1) as f64;
    for (i, pt) in p.iter().enumerate() {
        let x = 960. * (pt.ts - p[0].ts) as f64 / width;
        let y = 200. - 200. * values(pt) / max;
        if i == 0 || pt.ts - p[i - 1].ts > span {
            write!(d, "M{x:.1} {y:.1}h0").unwrap();
        } else {
            write!(d, "L{x:.1} {y:.1}").unwrap();
        }
    }
    html! { path d=(d) stroke=(color) {} @if p.len()==1 {circle cx="2" cy=(200.-200.*values(&p[0])/max) r="4" fill=(color) {}} }
}

pub(super) fn trends(p: &[Point], days: i64, now: i64) -> Markup {
    if p.is_empty() {
        return html! {p {"暂无历史数据"}};
    }
    let (span, label) = match days {
        1 => (60, "分钟"),
        7 => (3600, "小时"),
        _ => (DAY, "天"),
    };
    let seconds = |v: &Point| (now - v.ts).clamp(1, span);
    let rx = |v: &Point| v.rx as f64 / seconds(v) as f64;
    let tx = |v: &Point| v.tx as f64 / seconds(v) as f64;
    let peak = p.iter().map(|v| rx(v).max(tx(v))).fold(1_f64, f64::max);
    let cpu = p.iter().map(|v| v.cpu).fold(0_f64, f64::max);
    let ram = p.iter().map(|v| v.memory).fold(0_f64, f64::max);
    let mut sum = Traffic::default();
    for pt in p {
        sum.add_sample(Traffic {
            rx: pt.rx,
            tx: pt.tx,
        });
    }
    html! {
        div.legend {span {"CPU 峰值 " (format!("{cpu:.1}%"))} span {"内存峰值 " (format!("{ram:.1}%"))}}
        div.plot {
            div.axis aria-hidden="true" {@for s in ["100%","75%","50%","25%","0%"] {small {(s)}}}
            svg.chart viewBox="0 0 960 200" preserveAspectRatio="none" role="img" aria-label="CPU 和内存使用率" {
                (series(p,span,100.,|v|v.cpu,"#4279ed")) (series(p,span,100.,|v|v.memory,"#00a788"))
            }
        }
        div.line.scale {small {(date(p[0].ts))} small {(date(p[p.len()-1].ts))}}
        h2.resources {"网络速率"}
        div.legend {span {"累计下载 " (size(sum.rx))} span {"累计上传 " (size(sum.tx))}}
        div.plot.net-plot {
            div.axis aria-hidden="true" {@for f in [1.,0.75,0.5,0.25,0.] {small {(size((peak*f) as u64)) "/s"}}}
            svg.speed-plot viewBox="0 0 960 200" preserveAspectRatio="none" role="img" aria-label="下载与上传平均速率" {
                (series(p,span,peak,rx,"#4279ed")) (series(p,span,peak,tx,"#00a788"))
            }
        }
        div.line.scale {small {(date(p[0].ts))} small {(date(p[p.len()-1].ts))}}
        small.method {"按" (label) "汇总，峰值取各时段平均值的最大值。速率按收发增量除以时段秒数估算，缺少采样时曲线断开。"}
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gaps_in_sampling_do_not_draw_continuous_lines() {
        let sample = |ts| Point {
            ts,
            cpu: 25.,
            memory: 45.,
            rx: 61_440,
            tx: 0,
        };
        let p = [sample(60), sample(120), sample(300)];
        let chart = trends(&p, 1, 360).into_string();
        assert_eq!(chart.matches("h0").count(), 8);
        assert!(chart.contains("1.0 KiB/s"));
        assert!(!chart.contains("NaN"));
    }

    #[test]
    fn unknown_and_short_outages_never_display_perfect_uptime() {
        assert_eq!(pct(Time::default()), "—");
        let t = Time {
            online: DAY,
            offline: 1,
            ..Default::default()
        };
        assert_eq!(pct(t), ">99.99%");
        assert_eq!(status(t).0, "down");
    }
}
