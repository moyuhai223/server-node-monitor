//! Server-side views. Dynamic values pass through Maud's HTML escaping.
use chrono::DateTime;
use lm_core::{Point, PublicNode};
use maud::{DOCTYPE, Markup, html};
mod admin;
pub use admin::*;
pub const CSS: &str = include_str!("style.css");
pub const LIVE: &str = r#"const panel = document.getElementById('live');
const stream = new EventSource('/events');
stream.onmessage = e => { if (!document.hidden) panel.innerHTML = e.data; };
stream.onerror = () => document.getElementById('status').textContent = '连接中断 · 正在重连';
document.addEventListener('visibilitychange', () => { if (!document.hidden) location.reload(); });"#;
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
fn layout(title: &str, brand: &str, body: Markup, live: bool) -> String {
    html! {
        (DOCTYPE)
        html lang="zh-CN" {
            head {
                meta charset="utf-8";
                meta name="viewport" content="width=device-width,initial-scale=1";
                title { (title) " · " (brand) }
                link rel="stylesheet" href="/app.css";
                @if live { script src="/live.js" defer {} }
            }
            body {
                header { nav {
                    a.brand href="/" { span.bolt { "ϟ" } (brand) }
                    div.links { a href="/" { "实时看板" } a href="/admin" { "管理中心" } }
                }}
                main { (body) }
                footer {
                    "Powered by "
                    a href="https://github.com/moyuhai223/server-node-monitor"
                      target="_blank" rel="noopener noreferrer" { "Lightning Monitor" }
                    " " small { "v" (env!("CARGO_PKG_VERSION")) }
                }
            }
        }
    }
    .into_string()
}

fn meter(label: &str, v: f32) -> Markup {
    html! {
        div.gauge {
            div.line { span { (label) } b { (format!("{v:.1}%")) } }
            meter min="0" max="100" value=(v) low="75" high="90" optimum="0" aria-label=(label) { (v) }
        }
    }
}

fn badge(n: &PublicNode) -> Markup {
    html! {
        @if n.maintenance { span.tag.wait { "维护中" } }
        @else if n.online { span.tag { "在线" } }
        @else { span.tag.off { "离线" } }
    }
}

fn metrics(n: &PublicNode) -> Markup {
    html! {
        div.line { h3 { (n.name) } (badge(n)) }
        div.meta {
            @if !n.region.is_empty() { (n.region) " · " }
            @if n.seen > 0 { (format!("运行 {} 天 {} 时",n.uptime/86400,n.uptime/3600%24)) }
            @else { "等待首次连接" }
        }
        div.metrics { (meter("CPU",n.cpu)) (meter("内存",n.memory)) (meter("磁盘",n.disk)) }
        div.rates {
            span { "↓ " (size(n.down)) "/s" }
            span { "↑ " (size(n.up)) "/s" }
            @if let Some(ms) = n.probe_ms {
                span { @if ms==60000 { "超时" } @else { (ms) " ms" } }
            }
        }
    }
}

pub fn grid(nodes: &[PublicNode], now: i64) -> Markup {
    let up = nodes.iter().filter(|n| n.online && !n.maintenance).count();
    let wait = nodes.iter().filter(|n| n.maintenance).count();
    let time = DateTime::from_timestamp(now, 0).unwrap_or_default();
    html! {
        section.intro {
            div { div.eyebrow { "NETWORK OVERVIEW" } h1 { "节点概览" } }
            span #status { "● 实时更新 · " (time.format("%H:%M:%S UTC")) }
        }
        div.stats {
            span { "节点 " b { (nodes.len()) } } span { "在线 " b { (up) } }
            span { "离线 " b { (nodes.len()-up-wait) } } span { "维护 " b { (wait) } }
        }
        div.grid {
            @for n in nodes { a.card href=(format!("/node/{}",n.id)) { (metrics(n)) } }
        }
        @if nodes.is_empty() {
            div.box.empty { h3 { "暂无公开节点" } p { "在管理中心添加节点，再启动探针。" } }
        }
    }
}

pub fn dashboard(brand: &str, content: &Markup) -> String {
    layout("节点概览", brand, html! { div #live { (content) } }, true)
}

pub fn detail(brand: &str, n: &PublicNode, p: &[Point], days: i64, private: bool) -> String {
    let base = if private { "/admin/node" } else { "/node" };
    let line = |cpu: bool| {
        p.iter()
            .map(|pt| {
                let x =
                    960. * (pt.ts - p[0].ts) as f64 / (p[p.len() - 1].ts - p[0].ts).max(1) as f64;
                let y = 215. - 2. * if cpu { pt.cpu } else { pt.memory };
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
            section.box { (metrics(n)) }
            section.box {
                div.line {
                    h2 { "历史趋势" }
                    div.links {
                        @for d in [1,7,30] {
                            a.selected[d==days] href=(format!("{base}/{}?days={d}",n.id)) { (d) " 天" }
                        }
                    }
                }
                @if p.is_empty() { p { "暂无历史数据" } }
                @else {
                    p { "CPU · 蓝色　内存 · 绿色　0–100%" }
                    svg viewBox="0 0 960 230" role="img" aria-label="CPU 和内存使用率" {
                        polyline points=(line(true)) stroke="#4279ed" {}
                        polyline points=(line(false)) stroke="#00a788" {}
                        @if p.len()==1 {
                            circle cx="2" cy=(215.-p[0].cpu*2.) r="4" fill="#4279ed" {}
                            circle cx="2" cy=(215.-p[0].memory*2.) r="4" fill="#00a788" {}
                        }
                    }
                    div.line { small { (date(p[0].ts)) } small { (date(p[p.len()-1].ts)) } }
                    p {
                        "累计接收 " (size(p.iter().fold(0u64,|a,v|a.saturating_add(v.rx))))
                        " · 累计发送 " (size(p.iter().fold(0u64,|a,v|a.saturating_add(v.tx))))
                    }
                }
            }
        },
        false,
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
        let s = dashboard("闪电监控", &grid(&[], 0));
        assert!(s.contains(">Lightning Monitor</a>"));
        assert!(!s.contains(">GitHub<"));
        assert!(s.contains(env!("CARGO_PKG_VERSION")));
    }
}
