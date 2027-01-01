//! Server-rendered, escaped views. Only static, bundled SVG assets are raw HTML.
use chrono::DateTime;
use lm_core::{Point, PublicNode};
use maud::{DOCTYPE, Markup, PreEscaped, html};
mod admin;
mod map;
mod notifications;
mod quality;
pub use admin::*;
pub use notifications::{NotificationTab, notification_center};
pub const CSS: &str = include_str!("style.css");
pub const LIVE: &str = include_str!("live.js");

fn size(bytes: u64) -> String {
    let mut v = bytes as f64;
    for unit in ["B", "KiB", "MiB", "GiB", "TiB"] {
        if v < 1024. || unit == "TiB" {
            return format!("{v:.1} {unit}");
        }
        v /= 1024.;
    }
    String::new()
}
fn date(t: i64) -> String {
    if t == 0 {
        return "尚未上报".into();
    }
    DateTime::from_timestamp(t, 0)
        .unwrap_or_default()
        .format("%m-%d %H:%M UTC")
        .to_string()
}
fn icon(name: &str) -> Markup {
    html! {svg.icon viewBox="0 0 24 24" aria-hidden="true" { use href=(format!("#i-{name}")) {} }}
}
fn layout(title: &str, brand: &str, body: Markup, management: bool) -> String {
    html! {
        (DOCTYPE)
        html lang="zh-CN" {
            head {
                meta charset="utf-8";
                meta name="viewport" content="width=device-width,initial-scale=1";
                title {(title) " · " (brand)}
                link rel="stylesheet" href="/app.css";
                script src="/live.js" {}
            }
            body {
                (PreEscaped(include_str!("symbols.svg")))
                header { nav {
                    a.brand href="/" { span.bolt { (icon("bolt")) } (brand) }
                    div.navlinks {
                        a.active[!management] href="/" { (icon("pulse")) "实时看板" }
                        a.active[management] href="/admin" { (icon("server")) "管理中心" }
                    }
                    div.segment.theme.js-only aria-label="配色模式" role="group" {
                        @for (v,i,t) in [("light","sun","浅色"),("dark","moon","深色"),("auto","screen","跟随系统")] {
                            button type="button" data-mode=(v) title=(t) aria-label=(t) { (icon(i)) }
                        }
                    }
                }}
                main {(body)}
                footer {"Powered by "
                    a href="https://github.com/moyuhai223/server-node-monitor" target="_blank" rel="noopener noreferrer" { "Lightning Monitor" }
                    " " small { "v" (env!("CARGO_PKG_VERSION")) }
                }
            }
        }
    }.into_string()
}

// Abstract signal artwork. Not a chart and never generated from node locations.
fn wave() -> Markup {
    html! {
        svg.wave viewBox="0 0 600 200" preserveAspectRatio="none" aria-hidden="true" {
            defs {
                linearGradient id="energy" x1="0" x2="1" y1="0" y2="0" {
                    stop offset="0" stop-color="#627eff" stop-opacity="0" {}
                    stop offset=".36" stop-color="#8299ff" {}
                    stop offset=".7" stop-color="#83ffff" {}
                    stop offset="1" stop-color="#8aafff" {}
                }
            }
            g fill="none" stroke="url(#energy)" stroke-width="0.95" {
                @for i in 0..33 {
                    path opacity=(format!("{:.2}",0.14+0.5*f64::from(i)/32.)) d=(format!("M0 {} C170 {} 210 {} 340 {} S490 {} 620 {}",122+i*4,196-i*6,15+i*7,83+i*2,230-i*8,28+i*3)) {}
                }
                @for i in 0..18 {
                    path opacity=".27" d=(format!("M0 190 Q195 {} 330 {} T620 {}",-44+i*8,103+i*4,24-i*4)) {}
                }
            }
        }
    }
}
fn state(n: &PublicNode) -> &'static str {
    if n.maintenance {
        "maintenance"
    } else if n.online {
        "online"
    } else {
        "offline"
    }
}
fn badge(n: &PublicNode) -> Markup {
    let label = if n.maintenance {
        "维护中"
    } else if n.online {
        "在线"
    } else {
        "离线"
    };
    html! {span.tag data-kind=(state(n)) { (label) }}
}
fn meter(label: &str, value: Option<f32>) -> Markup {
    html! {div.gauge {
        span {(label)}
        @if let Some(v)=value {
            meter min="0" max="100" value=(v) aria-label=(label) {(v)}
            b.critical[v>=90.] {(format!("{v:.1}%"))}
        } @else {span.track {} b {"—"}}
    }}
}
fn identity(n: &PublicNode) -> Markup {
    html! {div.identity {
        span.server {(icon("server"))}
        div { h3 {(n.name)} small {(icon("pin")) @if n.region.is_empty() {"未设地区"} @else {(n.region)} } }
    }}
}
fn metrics(n: &PublicNode) -> Markup {
    let fresh = n.online && !n.maintenance;
    html! {
        div.cardhead {
            (identity(n))
            div.condition {
                (badge(n))
                @if fresh {
                    div.uptime title="运行时长" {(icon("clock"))
                        @if n.uptime>=86400 { (n.uptime/86400) " 天 " (n.uptime/3600%24) " 时" }
                        @else {(n.uptime/3600) " 时 " (n.uptime/60%60) " 分"}
                    }
                }
            }
        }
        div.metrics {
            (meter("CPU",fresh.then_some(n.cpu)))
            (meter("内存",fresh.then_some(n.memory)))
            (meter("磁盘",fresh.then_some(n.disk)))
        }
        div.rates {
            @if fresh {
                span.down title="下载" {(icon("down")) (size(n.down)) "/s"}
                span.up title="上传" {(icon("up")) (size(n.up)) "/s"}
                @if let Some(ms)=n.probe_ms {
                    span.probe title="TCP 延迟" {(icon("pulse")) @if ms==60000 {"超时"} @else {(ms) " ms"}}
                }
            } @else if n.maintenance {"维护期间暂停展示指标"}
            @else if n.seen>0 {"上次上报 " (date(n.seen))}
            @else {"等待首次连接"}
        }

    }
}
fn toolbar(admin: bool) -> Markup {
    html! { div.toolbar.js-only {
        div.filters role="group" aria-label="筛选节点" {
            @for (v,t) in [("all","全部"),("online","在线"),("offline","离线"),("maintenance","维护")] {
                button type="button" data-filter=(v) aria-pressed=(v=="all") {(t)}
            }
            @if admin {button type="button" data-filter="due" aria-pressed="false" {"到期提醒"}}
        }
        div.find {
            label.search { (icon("search")) input #query type="search" aria-label="搜索节点" autocomplete="off" placeholder=(if admin {"搜索节点、地区或供应商"}else{"搜索节点或地区"}); }
            @if !admin {
                div.segment id="view-switch" role="group" aria-label="视图切换" {
                    @for (v,t) in [("grid","卡片视图"),("list","列表视图")] {
                        button type="button" data-view=(v) title=(t) aria-label=(t) {(icon(v))}
                    }
                }
            }
        }
    } }
}
fn no_matches() -> Markup {
    html! {section.panel.empty #no-results hidden {h3 {"没有匹配的节点"} button.secondary #reset type="button" {"清除筛选"}}}
}
fn overview(nodes: &[PublicNode], now: i64) -> Markup {
    let active = nodes.iter().filter(|n| state(n) == "online");
    let up = active.clone().count();
    let wait = nodes.iter().filter(|n| n.maintenance).count();
    let (rx, tx) = active.fold((0u64, 0u64), |(r, t), n| {
        (r.saturating_add(n.down), t.saturating_add(n.up))
    });
    let time = DateTime::from_timestamp(now, 0).unwrap_or_default();
    html! {
        div #summary {
            div.heading {h1 {"节点概览"} span #status { (time.format("%H:%M:%S UTC")) }}
            div.numbers {
                @for (k,t,v) in [("online","在线",up),("offline","离线",nodes.len()-up-wait),("maintenance","维护",wait)] {
                    div.count {span data-kind=(k) {(t)} strong {(v)}}
                }
                @for (k,t,v) in [("down","总下载",rx),("up","总上传",tx)] {
                    @let text=size(v);
                    @let (num,unit)=text.split_once(' ').unwrap_or(("0","B"));
                    div.speed {span {(icon(k)) (t)} strong {(num) small {(unit) "/s"}}}
                }
            }
        }
    }
}
fn cards(nodes: &[PublicNode]) -> Markup {
    html! {div #cards {
        @for n in nodes {
            a.card.panel data-node=(n.id) data-state=(state(n)) href=(format!("/node/{}",n.id)) { (metrics(n)) }
        }
        @if nodes.is_empty() {section.panel.empty {h3 {"暂无公开节点"} p {"在管理中心添加节点并启动探针。"} a href="/admin" {"前往管理中心 →"}}}
    }}
}
/// Only dynamic fragments travel over SSE. The controls, focus and artwork stay local.
pub fn grid(nodes: &[PublicNode], now: i64) -> Markup {
    html! {(overview(nodes,now)) (map::data(nodes)) (cards(nodes))}
}
pub fn dashboard(brand: &str, nodes: &[PublicNode], now: i64) -> String {
    layout(
        "节点概览",
        brand,
        html! {
            section.hero {(wave()) (overview(nodes,now))}
            (map::panel(nodes))
            (toolbar(false)) (cards(nodes)) (no_matches())
        },
        false,
    )
}

pub fn detail(
    brand: &str,
    n: &PublicNode,
    p: &[Point],
    routes: &[lm_core::quality::RouteHistory],
    days: i64,
    private: bool,
) -> String {
    let base = if private { "/admin/node" } else { "/node" };
    let line = |cpu: bool| {
        p.iter()
            .map(|pt| {
                let x =
                    960. * (pt.ts - p[0].ts) as f64 / (p[p.len() - 1].ts - p[0].ts).max(1) as f64;
                let y = 200. - 2. * if cpu { pt.cpu } else { pt.memory };
                format!("{x:.1},{y:.1}")
            })
            .collect::<Vec<_>>()
            .join(" ")
    };
    layout(
        &n.name,
        brand,
        html! {
            a href=(if private {"/admin"} else {"/"}) { "← 返回" }
            section.panel.detail { (metrics(n)) }
            section.panel.history {
                div.line {
                    h2 { @if routes.is_empty() { "历史趋势" } @else { "网络质量" } }
                    div.links {
                        @for d in [1,7,30] {
                            a.selected[d==days] href=(format!("{base}/{}?days={d}",n.id)) { (d) " 天" }
                        }
                    }
                }
                @if !routes.is_empty() { (quality::panel(routes,days)) }
                @if !routes.is_empty() { h2.resources { "资源趋势" } }
                @if p.is_empty() { p { "暂无历史数据" } }
                @else {
                    div.legend {span {"CPU 使用率"} span {"内存使用率"}}
                    div.plot {
                    div.axis aria-hidden="true" { @for label in ["100%","75%","50%","25%","0%"] {small {(label)}} }
                    svg.chart viewBox="0 0 960 200" preserveAspectRatio="none" role="img" aria-label="CPU 和内存使用率" {
                        polyline points=(line(true)) stroke="#4279ed" {}
                        polyline points=(line(false)) stroke="#00a788" {}
                        @if p.len()==1 {
                            circle cx="2" cy=(200.-p[0].cpu*2.) r="4" fill="#4279ed" {}
                            circle cx="2" cy=(200.-p[0].memory*2.) r="4" fill="#00a788" {}
                        }
                    }
                    }
                    div.line.scale { small { (date(p[0].ts)) } small { (date(p[p.len()-1].ts)) } }
                    p {
                        "累计接收 " (size(p.iter().fold(0u64,|a,v|a.saturating_add(v.rx))))
                        " · 累计发送 " (size(p.iter().fold(0u64,|a,v|a.saturating_add(v.tx))))
                    }
                }
            }
        },
        private,
    )
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn safe_label() {
        let n = PublicNode {
            name: "<img src=x onerror=bad>".into(),
            ..Default::default()
        };
        let out = grid(&[n], 1234).into_string();
        assert!(!out.contains("<img"));
        assert!(out.contains("&lt;img"));
    }
    #[test]
    fn direct_brand() {
        let s = dashboard("闪电监控", &[], 0);
        assert!(s.contains(">Lightning Monitor</a>"));
        assert!(!s.contains(">GitHub<"));
        assert!(s.contains(env!("CARGO_PKG_VERSION")));
    }

    #[test]
    fn maintenance_excludes_live_metrics_and_traffic() {
        let mut n = PublicNode {
            online: true,
            maintenance: true,
            down: 4096,
            probe_ms: Some(13),
            ..Default::default()
        };
        let page = grid(std::slice::from_ref(&n), 1).into_string();
        assert!(page.contains("data-state=\"maintenance\""));
        assert!(!page.contains("<meter") && !page.contains("13 ms") && !page.contains("KiB"));
        n.maintenance = false;
        let page = grid(&[n], 1).into_string();
        assert!(page.contains("<meter") && page.contains("13 ms") && page.contains("4.0 KiB/s"));
    }
    #[test]
    fn offline_is_not_reported_as_zero_load() {
        let n = PublicNode {
            seen: 1,
            cpu: 49.,
            ..Default::default()
        };
        let out = cards(&[n]).into_string();
        assert!(out.contains("上次上报") && !out.contains("<meter"));
        assert!(
            cards(&[PublicNode::default()])
                .into_string()
                .contains("等待首次连接")
        );
    }
    #[test]
    fn snapshots_never_replace_controls() {
        let page = dashboard("闪电监控", &[], 1);
        let event = grid(&[], 1).into_string();
        for s in [&page, &event] {
            assert!(s.contains("暂无公开节点") && s.contains("id=\"cards\""));
        }
        assert!(page.contains("id=\"query\""));
        assert!(
            !event.contains("<input") && !event.contains("<script") && !event.contains("<defs")
        );
    }
    #[test]
    fn single_history_sample_and_private_return_path() {
        let n = PublicNode {
            id: 7,
            ..Default::default()
        };
        let point = Point {
            ts: 1,
            cpu: 100.,
            memory: 0.,
            rx: 0,
            tx: 0,
        };
        let out = detail("test", &n, &[point], &[], 1, true);
        assert!(out.contains("/admin/node/7?days=7") && out.contains("<circle"));
        assert!(!out.contains("NaN"));
    }
    #[test]
    fn admin_filters_and_confirmation_fields() {
        let n = lm_core::Node {
            view: PublicNode::default(),
            config: lm_core::Config {
                remark: "<script>bad()</script>".into(),
                expires: "2000-01-01".into(),
                ..Default::default()
            },
            report: None,
            traffic: 0,
            peer: String::new(),
            created: 0,
            hot_since: None,
        };
        let out = admin("test", &[n], &[], "token", false);
        assert!(
            out.contains("data-due=\"true\"")
                && out.contains("已到期")
                && !out.contains("<script>bad")
        );
        assert_eq!(out.matches("name=\"map_mode\"").count(), 2);
        assert_eq!(out.matches("name=\"csrf\"").count(), 5);
        assert_eq!(out.matches("name=\"confirm\" required").count(), 2);
    }
}
