use super::{badge, date, layout, meter, size};
use chrono::Utc;
use lm_core::{Config, Event, Node, percent};
use maud::{Markup, html};
use std::collections::BTreeMap;

fn csrf(token: &str) -> Markup {
    html! { input type="hidden" name="csrf" value=(token); }
}

pub fn login(brand: &str) -> String {
    let view = html! {
        section.box.narrow {
            div.eyebrow { "OPERATOR ACCESS" }
            h1 { "管理中心" }
            form method="post" action="/login" {
                label { "管理密钥" input type="password" name="secret" required autocomplete="current-password"; }
                button { "登录" }
            }
        }
    };
    layout("登录", brand, view, false)
}

pub fn key_page(brand: &str, key: &str, id: i64) -> String {
    let view = html! {
        section.box.narrow {
            h2 { "节点 #" (id) " 的专属密钥" }
            p { "此密钥只显示一次。请把它存入探针主机上仅服务用户可读的文件，不要添加到命令行参数。" }
            code #key { (key) }
            p { "Linux 示例（将地址替换为你的 HTTPS 站点）" }
            pre { "export LM_SERVER=https://monitor.example.org\nexport LM_KEY_FILE=/etc/lightning/agent.key\nlightning-agent" }
            a.action href="/admin" { "已保存，返回管理中心" }
        }
    };
    layout("节点密钥", brand, view, false)
}

fn input(name: &str, label: &str, value: impl std::fmt::Display, kind: &str) -> Markup {
    html! { label { (label) input name=(name) type=(kind) value=(value); } }
}

fn form(c: &Config, id: i64, token: &str) -> Markup {
    html! {
        form method="post" action="/admin/save" {
            (csrf(token)) input type="hidden" name="id" value=(id);
            div.fields {
                label { "公开名称" input name="name" value=(c.name) required; }
                (input("region","公开地区",&c.region,"text"))
                (input("remark","私密备注",&c.remark,"text"))
                (input("vendor","供应商",&c.vendor,"text"))
                (input("monthly_cents","每月费用（分）",c.monthly_cents,"number"))
                (input("currency","币种（CNY / USD 等）",&c.currency,"text"))
                (input("expires","到期日期 UTC",&c.expires,"date"))
                (input("quota_gib","流量上限 GiB（0 不限）",c.quota_gib,"number"))
                (input("reset_day","账期起始日 1–28",c.reset_day,"number"))
                (input("cpu_limit","CPU 告警阈值 %",c.cpu_limit,"number"))
            }
            div.tools {
                label { input type="checkbox" name="public" checked[c.public]; "大屏公开" }
                label { input type="checkbox" name="maintenance" checked[c.maintenance]; "维护静默" }
                button { @if id==0 { "创建并生成密钥" } @else { "保存配置" } }
            }
        }
    }
}

fn controls(n: &Node, token: &str) -> Markup {
    let id = n.view.id;
    html! {
        details { summary { "编辑配置" } (form(&n.config,id,token)) }
        details {
            summary { "密钥与删除" }
            @for (name,label) in [("rotate","重置密钥"),("delete","删除节点和历史")] {
                form.tools method="post" action=(format!("/admin/{name}")) {
                    (csrf(token)) input type="hidden" name="id" value=(id);
                    label { input type="checkbox" name="confirm" required; "我确认" }
                    button.danger { (label) }
                }
            }
        }
    }
}

fn asset(n: &Node, token: &str) -> Markup {
    let c = &n.config;
    html! {
        section.box {
            div.line { h3 { (n.view.name) " · #" (n.view.id) } (badge(&n.view)) }
            p {
                @if !c.vendor.is_empty() { (c.vendor) " · " }
                @if !c.remark.is_empty() { (c.remark) " · " }
                @if c.public { "公开" } @else { "私有" }
                @if !c.expires.is_empty() { " · 到期 " (c.expires) }
            }
            p {
                "本期流量 " (size(n.traffic)) " / "
                @if c.quota_gib==0 { "不限" } @else { (c.quota_gib) " GiB" }
                "　最后上报 " (date(n.view.seen))
            }
            @if let Some(r)=&n.report {
                p { (r.os) " · " (r.cpu_model) " × " (r.cores) }
                p { "来源 " (n.peer) " · " (r.addresses.join(" · ")) }
                div.metrics {
                    (meter("CPU",r.cpu_pct)) (meter("内存",r.ram_pct()))
                    (meter("Swap",percent(r.swap_used,r.swap)))
                }
                @for disk in &r.disks {
                    small { (disk.mount) "　" (size(disk.used)) " / " (size(disk.total)) "　" }
                }
            }
            p { a href=(format!("/admin/node/{}",n.view.id)) { "历史趋势 →" } }
            (controls(n,token))
        }
    }
}

pub fn admin(brand: &str, nodes: &[Node], events: &[Event], token: &str) -> String {
    let mut cost = BTreeMap::<&str, u64>::new();
    for n in nodes {
        *cost.entry(&n.config.currency).or_default() += n.config.monthly_cents;
    }
    let limit = Utc::now().timestamp() + 7 * 86400;
    let due = nodes
        .iter()
        .filter(|n| n.config.expiry().is_some_and(|t| t <= limit))
        .count();
    let offline = nodes
        .iter()
        .filter(|n| !n.view.online && !n.config.maintenance)
        .count();
    let view = html! {
        div.line {
            h1 { "管理中心" }
            form method="post" action="/logout" { (csrf(token)) button.secondary { "退出" } }
        }
        div.stats {
            span { "全部 " b { (nodes.len()) } } span { "离线 " b { (offline) } }
            span { "7 日内到期 " b { (due) } }
            @for (unit,cents) in cost {
                span { "月费 " b { (format!("{:.2} {unit}",cents as f64/100.)) } }
            }
        }
        details.box { summary { "＋ 添加节点" } (form(&Config::default(),0,token)) }
        @for n in nodes { (asset(n,token)) }
        section.box {
            h2 { "告警与恢复" }
            @if events.is_empty() { p { "暂无事件" } }
            @for e in events { p { small { (date(e.ts)) } " · " (e.name) " · " (e.message) } }
        }
    };
    layout("管理中心", brand, view, false)
}
