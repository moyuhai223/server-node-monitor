use super::{badge, date, icon, identity, layout, meter, no_matches, size, state, toolbar};
use lm_core::{Config, Event, Node, Placement, percent};
use maud::{Markup, html};
use std::collections::BTreeMap;
use time::OffsetDateTime;

pub(super) fn csrf(token: &str) -> Markup {
    html! { input type="hidden" name="csrf" value=(token); }
}

pub fn login(brand: &str) -> String {
    let view = html! {
        section.panel.narrow {
            span.bolt { (icon("lock")) }
            h1 { "登录管理中心" } p { "使用主控的管理员密钥登录，而非节点密钥。" }
            form method="post" action="/login" {
                label { "管理密钥" input type="password" name="secret" required autocomplete="current-password"; }
                button { "登录" }
            }
        }
    };
    layout("登录", brand, view, true)
}

pub fn key_page(brand: &str, key: &str, id: i64) -> String {
    let view = html! {
        section.panel.narrow {
            h2 { "节点 #" (id) " 的专属密钥" }
            p { "此密钥只显示一次。请把它存入探针主机上仅服务用户可读的文件，不要添加到命令行参数。" }
            code #key { (key) }
            h3 { "安装 Linux 探针 · " (env!("CARGO_PKG_VERSION")) }
            p { "在探针主机解压已核验的候选套件，进入套件目录，以 root 执行。确认主控地址后再按提示粘贴密钥（不回显）。" }
            pre #agent-command { "sh quick-install.sh agent" }
            button #copy-command type="button" hidden { "复制安装命令" }
            p { "如果命令未包含主控地址，请手动输入 HTTPS 地址。密钥不会写入命令。" }
            a.action href="/admin" { "已保存，返回管理中心" }
        }
    };
    layout("节点密钥", brand, view, true)
}

fn input(name: &str, label: &str, value: impl std::fmt::Display, kind: &str) -> Markup {
    let (min, max) = match name {
        "reset_day" => (Some(1), Some(28)),
        "cpu_limit" => (Some(1), Some(100)),
        "monthly_cents" => (Some(0), Some(1_000_000_000)),
        "quota_gib" => (Some(0), None),
        _ => (None, None),
    };
    html! {label {(label) input name=(name) type=(kind) value=(value) min=[min] max=[max] required[min.is_some() || name=="currency"];}}
}

fn location_fields(mode: Placement) -> Markup {
    let coords = match mode {
        Placement::Manual(c) => Some(c),
        _ => None,
    };
    html! {fieldset.fields.position {
        legend {"地图位置"}
        label {"展示方式"
            select name="map_mode" {
                option value="hidden" selected[mode == Placement::Hidden] {"不在地图展示"}
                option value="auto" selected[mode == Placement::Auto] {"离线 GeoIP"}
                option value="manual" selected[coords.is_some()] {"手动指定"}
            }
        }
        label.coord {"纬度（北正南负）" input type="number" name="latitude" min="-90" max="90" step="any" value=[coords.map(|p|p.latitude)] placeholder="35.7";}
        label.coord {"经度（东正西负）" input type="number" name="longitude" min="-180" max="180" step="any" value=[coords.map(|p|p.longitude)] placeholder="139.7";}
        small {"仅公开节点可上图。坐标取近似值（0.1°），请勿填写精确地址。离线定位仅在公开地区留空时自动补充地名。"}
    }}
}
fn form(c: &Config, id: i64, token: &str) -> Markup {
    html! {
        form method="post" action="/admin/save" {
            (csrf(token)) input type="hidden" name="id" value=(id);
            fieldset.fields {
                legend {"节点信息"}
                label {"公开名称" input name="name" value=(c.name) required;}
                (input("region","公开地区",&c.region,"text"))
                (input("remark","私密备注",&c.remark,"text"))
                (input("vendor","供应商",&c.vendor,"text"))
            }
            (location_fields(c.placement))
            fieldset.fields {
                legend {"费用与提醒"}
                (input("monthly_cents","每月费用（分）",c.monthly_cents,"number"))
                (input("currency","币种（CNY / USD 等）",&c.currency,"text"))
                (input("expires","到期日期 UTC",&c.expires,"date"))
                (input("quota_gib","流量上限 GiB（0 不限）",c.quota_gib,"number"))
                (input("reset_day","账期起始日 1–28",c.reset_day,"number"))
                (input("cpu_limit","CPU 告警阈值 %",c.cpu_limit,"number"))
            }
            div.tools {
                label {input type="checkbox" name="public" checked[c.public]; "公开展示"}
                label {input type="checkbox" name="maintenance" checked[c.maintenance]; "维护静默"}
                button { @if id==0 {"创建并生成密钥"} @else {"保存配置"} }
            }
        }
    }
}

fn controls(n: &Node, token: &str) -> Markup {
    let id = n.view.id;
    html! {
        details.edit { summary { "编辑配置" } (form(&n.config,id,token)) }
        details {
            summary { "密钥与删除" } p { "重置后原密钥立即失效。删除会同时清除该节点的历史记录。" }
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

fn asset(n: &Node, token: &str, now: i64) -> Markup {
    let c = &n.config;
    let expires = c.expiry();
    let due = expires.is_some_and(|v| v <= now + 7 * 86400);
    let overdue = expires.is_some_and(|v| v <= now);
    html! {
        details.asset data-state=(state(&n.view)) data-due=(due) {
            summary {
                (identity(&n.view))
                (badge(&n.view))
                div.vendor {span { @if c.vendor.is_empty() {"—"} @else {(c.vendor)} } small { @if c.public {"公开"} @else {"私有"} }}
                div.traffic { (size(n.traffic)) small { @if c.quota_gib==0 {"不限流量"} @else {"共 " (c.quota_gib) " GiB"} } }
                div.expiry.soon[due].critical[overdue] {
                    @if expires.is_some() { (c.expires) } @else { "未设置" }
                    small { @if overdue {"已到期"} @else if due {"即将到期"} @else {(format!("{:.2} {} / 月",c.monthly_cents as f64 / 100.,c.currency))} }
                }
                span.expand {"管理" (icon("caret"))}
            }
            div.assetbody {
                div.line {b {"节点 #" (n.view.id)} a href=(format!("/admin/node/{}",n.view.id)) {"历史趋势 →"}}
                p.compact-info {
                    @if c.public {"公开"} @else {"私有"}
                    @if !c.vendor.is_empty() {" · " (c.vendor)}
                    " · 本期 " (size(n.traffic)) @if c.quota_gib>0 {" / " (c.quota_gib) " GiB"}
                    @if expires.is_some() { " · 到期 " (c.expires) }
                    " · " (format!("{:.2} {} / 月",c.monthly_cents as f64/100.,c.currency))
                }
                p {"最后上报：" (date(n.view.seen)) @if !c.remark.is_empty() {" · 备注：" (c.remark)} }
                @if let Some(r)=&n.report {
                    p {(r.os) " · " (r.cpu_model) " × " (r.cores)}
                    div.metrics {
                        (meter("CPU",Some(r.cpu_pct))) (meter("内存",Some(r.ram_pct())))
                        (meter("Swap",(r.swap>0).then(||percent(r.swap_used,r.swap))))
                    }
                    details {summary {"网络与磁盘"}
                        p {"来源 " (n.peer) " · " (r.addresses.join(" · "))}
                        @for disk in &r.disks {p {(disk.mount) "　" (size(disk.used)) " / " (size(disk.total))}}
                    }
                }
                p {
                    "地图："
                    @if !c.public {"私有节点，不公开位置"}
                    @else if let Some(pos) = n.view.location {
                        @if c.placement == Placement::Auto {"离线 GeoIP"} @else {"手动指定"}
                        (format!(" · 纬度 {:.1}° · 经度 {:.1}°",pos.latitude,pos.longitude))
                    } @else if c.placement == Placement::Auto {"未定位，请检查数据库、可信代理及最新上报地址，或手动指定"}
                    @else {"未展示"}
                }
                a href=(format!("/admin/notifications?tab=rules&node={}",n.view.id)) { "告警规则与静默时段 →" }
                (controls(n,token))
            }
        }
    }
}

pub fn admin(
    brand: &str,
    nodes: &[Node],
    events: &[Event],
    token: &str,
    geo_ready: bool,
) -> String {
    let now = OffsetDateTime::now_utc().unix_timestamp();
    let mut cost = BTreeMap::<&str, u64>::new();
    for n in nodes {
        *cost.entry(&n.config.currency).or_default() += n.config.monthly_cents;
    }
    let due = nodes
        .iter()
        .filter(|n| n.config.expiry().is_some_and(|t| t <= now + 7 * 86400))
        .count();
    let offline = nodes.iter().filter(|n| state(&n.view) == "offline").count();
    let view = html! {
        div.line.pagehead {
            h1 {"管理中心"}
            div.notice-actions {
                a.notice-link href="/admin/system" {(icon("grid")) "系统管理"}
                a.notice-link href="/admin/analytics" {(icon("pulse")) "运营分析"}
                a.notice-link href="/admin/notifications" {(icon("bell")) "通知中心"}
                form method="post" action="/logout" { (csrf(token)) button.secondary { (icon("exit")) "退出" } }
            }
        }
        section.stats {
            @for (i,t,v) in [("server","全部节点",nodes.len()),("warn","离线节点",offline),("calendar","已到期或 7 日内到期",due)] {
                div.panel.stat {span {(icon(i))} div {small {(t)} strong {(v)}}}
            }
            div.panel.stat.cost {span {(icon("cash"))} div {small {"预计月费"}
                @if cost.is_empty() {strong {"—"}}
                @for (unit,cents) in cost { strong {(format!("{:.2}",cents as f64/100.)) " " small {(unit)}} }
            }}
        }
        section.inventory {
            h2 {"节点管理"}
            details.create {summary {"＋ 添加节点"} div.panel {(form(&Config::default(),0,token))}}
            div.geo-note { (icon("pin")) @if geo_ready {"离线 GeoIP 已配置"} @else {"离线 GeoIP 未启用，可手动指定地图位置"} }
            (toolbar(true))
            div.panel.assets {
                @if nodes.is_empty() {div.empty {h3 {"还没有节点"} p {"添加节点后，为探针保存专属密钥。"}}}
                @else {
                    div.columns { @for name in ["节点 / 地区","状态","供应商 / 可见性","本期流量","到期日 / 月费","操作"] {span {(name)}} }
                    @for n in nodes {(asset(n,token,now))}
                }
                (no_matches())
            }
        }
        section.panel.events {
            h2 {"告警与恢复"}
            @if events.is_empty() {p {"暂无事件"}}
            @for e in events { div.event {small {(date(e.ts))} b {(e.name)} span {(e.message)} } }
        }
    };
    layout("管理中心", brand, view, true)
}

#[cfg(test)]
mod install_tests {
    #[test]
    fn install_command_excludes_key() {
        let secret = "a".repeat(64);
        let html = super::key_page("test", &secret, 7);
        assert_eq!(html.matches(&secret).count(), 1);
        assert!(html.contains(r#"<pre id="agent-command">sh quick-install.sh agent</pre>"#));
    }
}
