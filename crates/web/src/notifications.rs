//! Authenticated SSR views. This module never receives destination URLs or credentials.
use super::{admin::csrf, icon, layout};
use lm_core::notifications::{Center, ChannelView, Incident, PolicyView};
use maud::{Markup, html};

fn date(t: i64) -> String {
    chrono::DateTime::from_timestamp(t, 0)
        .unwrap_or_default()
        .format("%m-%d %H:%M:%S UTC")
        .to_string()
}

#[derive(Clone, Copy, PartialEq)]
pub enum NotificationTab {
    Overview,
    Rules(Option<i64>),
    Delivery,
}
fn channel_name(key: &str) -> &'static str {
    match key {
        "hook" => "Webhook",
        "telegram" => "Telegram",
        _ => "未知渠道",
    }
}
fn duration(seconds: i64) -> String {
    let s = seconds.max(0);
    match s {
        0..60 => format!("{s} 秒"),
        60..3600 => format!("{} 分 {} 秒", s / 60, s % 60),
        3600..86400 => format!("{} 小时 {} 分", s / 3600, s % 3600 / 60),
        _ => format!("{} 天 {} 小时", s / 86400, s % 86400 / 3600),
    }
}
fn clock(m: u16) -> String {
    format!("{:02}:{:02}", m / 60, m % 60)
}
fn channel(c: &ChannelView, token: &str, t: i64) -> Markup {
    let hook = c.key == "hook";
    let online = c.configured && c.enabled;
    html! {
        section.panel.channel data-channel=(c.key) {
            div.line {
                div.nc-title {span.nc-icon.telegram[!hook] {(icon(if hook{"hook"}else{"plane"}))} h3 {(channel_name(c.key))}}
                span.nc-tag.good[online].paused[c.configured && !c.enabled] {@if !c.configured {"未配置"} @else if c.enabled {"已启用"} @else {"已暂停"}}
            }
            p {@if hook {"将事件编号和告警内容发送至 HTTPS 接收端。"} @else {"通过机器人将通知发送到指定会话。"}}
            @if c.configured {
                div.nc-buttons {
                    form method="post" action="/admin/notifications/test" {
                        (csrf(token)) input type="hidden" name="channel" value=(c.key);
                        button disabled[!online || c.next_test>t] data-retest[online && c.next_test>t] { @if online && c.next_test>t { span {(c.next_test-t)} "秒后刷新重测" } @else { "发送测试" } }
                    }
                    form method="post" action="/admin/notifications/channel" {
                        (csrf(token)) input type="hidden" name="channel" value=(c.key);
                        button.secondary name="enabled" value=(if c.enabled{"0"}else{"1"}) {@if c.enabled {"暂停通知"} @else {"启用通知"}}
                    }
                }
            } @else {
                small.setup {"在主控设置 " b {@if hook {"LM_WEBHOOK"} @else {"LM_TG_TOKEN、LM_TG_CHAT"}} " 后重启。"}
            }
        }
    }
}
fn incident(row: &Incident, t: i64) -> Markup {
    let active = row.ended.is_none();
    html! {
        div.nc-row {
            div.nc-who {span.nc-tag.bad[active].good[!active] {@if active {"告警中"} @else {"已恢复"}} b {(row.name)}}
            div {(row.kind) @if row.silent { small.quiet {" · 静默"}}}
            div.nc-time {small {"触发 " (date(row.started))} @if let Some(end)=row.ended {small {"恢复 " (date(end))}}}
            strong {(duration(row.ended.unwrap_or(t)-row.started))}
        }
    }
}
fn overview(view: &Center, token: &str, t: i64) -> Markup {
    html! {
        section.stats {
            @for (i,label,v) in [("bell","待投递",view.pending),("warn","正在告警",view.active.len() as u32),("pulse","重试耗尽",view.failed),("checkmark","24 小时内恢复",view.recovered_today)]{
                div.panel.stat.cost[i=="checkmark"] {span {(icon(i))} div {small {(label)} strong {(v)}}}
            }
        }
        div.line.nc-section {h2 {"通知渠道"} small {"每个渠道每分钟可测试一次"}}
        div.nc-channels {@for c in &view.channels {(channel(c,token,t))}}
        div.line.nc-section {h2 {"告警与恢复"} small {"时间采用 UTC"}}
        section.panel.nc-list {
            div.nc-row.nc-head {span {"状态 / 节点"} span {"告警类型"} span {"事件时间"} span {"持续时长"}}
            @if view.active.is_empty() && view.recovered.is_empty() {p {"暂无告警或恢复记录。"}}
            @for row in view.active.iter().chain(&view.recovered){(incident(row,t))}
        }
        small.nc-foot {"显示当前告警和最近 60 条恢复记录。静默期间保留事件，不发送通知。"}
    }
}
fn rules(nodes: &[PolicyView], id: Option<i64>, token: &str, t: i64) -> Markup {
    let Some(node) = nodes
        .iter()
        .find(|n| Some(n.node) == id)
        .or_else(|| nodes.first())
    else {
        return html! {section.panel.nc-edit {p {"还没有可配置的节点。"} a href="/admin" {"返回管理中心添加节点 →"}}};
    };
    let r = &node.rules;
    html! {
        div.nc-rules {
            section.panel.nc-nodes {
                h2 {"选择节点"}
                @for n in nodes {
                    a.selected[n.node==node.node] href=(format!("/admin/notifications?tab=rules&node={}",n.node)) {
                        b {(n.name)} small {@if n.custom {"自定义"} @else {"默认"}}
                    }
                }
            }
            form.panel.nc-edit action="/admin/notifications/rules" method="post" {
                (csrf(token)) input type="hidden" name="node" value=(node.node);
                div.line {h2 {(node.name)} small {"节点 #" (node.node)}}
                p {"以下设置只作用于当前节点。CPU 阈值与节点配置同步。"}
                fieldset.fields {
                    legend {"告警阈值"}
                    @for (key,name,value,min,max) in [
                        ("offline_seconds","离线超过（秒）",r.offline_seconds,30,3600),
                        ("cpu_limit","CPU 使用率（%）",u32::from(node.cpu_limit),1,100),
                        ("cpu_seconds","CPU 持续时间（秒）",r.cpu_seconds,10,3600),
                        ("traffic_pct","流量用量（%）",u32::from(r.traffic_pct),1,100),
                        ("expiry_days","到期前提醒（天）",u32::from(r.expiry_days),0,90),
                        ("latency_ms","线路延迟（ms）",r.latency_ms,1,3000),
                        ("jitter_ms","线路抖动（ms）",r.jitter_ms,1,3000)] {
                        label {(name) input type="number" required name=(key) value=(value) min=(min) max=(max);}
                    }
                }
                small {"线路连续异常 3 次触发，连续正常 3 次恢复。未设配额或到期日时，对应提醒不生效。"}
                fieldset.fields.nc-window {
                    legend {"每日静默 · UTC" @if r.silent(t) {span.quiet {"　静默中"}}}
                    label {"开始时间" input type="time" name="quiet_start" value=(r.quiet.map(|(a,_)|clock(a)).unwrap_or_default());}
                    label {"结束时间" input type="time" name="quiet_end" value=(r.quiet.map(|(_,b)|clock(b)).unwrap_or_default());}
                }
                small {"可跨午夜，开始和结束不能相同。两项均留空即关闭静默，静默期间的通知不补发。"}
                div.tools {
                    b {"接收渠道"}
                    label {input type="checkbox" name="hook" checked[r.hook]; "Webhook"}
                    label {input type="checkbox" name="telegram" checked[r.telegram]; "Telegram"}
                    button {"保存规则"}
                }
                small.nc-foot {"只向已启用的渠道发送。全部取消勾选时，仅记录本地事件。"}
            }
        }
    }
}
fn delivery(view: &Center) -> Markup {
    html! {
        div.line.nc-section {h2 {"投递记录"} a href="/admin/notifications?tab=delivery" {"刷新记录"}}
        section.panel.nc-list {
            div.nc-row.nc-head {span {"状态 / 渠道"} span {"事件"} span {"处理时间 / 预计重试"} span {"结果"}}
            @if view.deliveries.is_empty() {p {"暂无投递记录。启用渠道后，可以发送测试通知。"}}
            @for d in &view.deliveries {
                @let status=d.status.as_str();
                div.nc-row data-delivery=(status) {
                    div.nc-who {span.nc-tag.good[status=="sent"].paused[status=="pending"].bad[status=="failed"] {
                        @match status {"sent"=>{"已送达"},"pending"=>{ @if d.attempt>1 {"待重试"} @else {"待投递"} },"failed"=>{ @if d.attempt>=3 {"已停止"} @else {"失败"} },_=>{"已跳过"}}
                    } b {(channel_name(&d.channel))}}
                    div {b {"#" (d.event) " · " (d.name)} small {(d.message)}}
                    div.nc-time {(date(d.ts)) small {"第 " (d.attempt) " / 3 次"}}
                    strong {@if status=="pending" {"等待处理"} @else {(d.detail)}}
                }
            }
        }
        small.nc-foot {"最近 100 条记录。失败后分别等待 10 秒、60 秒，最多尝试 3 次。已送达表示接收端返回 HTTP 2xx。"}
    }
}
pub fn notification_center(
    brand: &str,
    view: &Center,
    token: &str,
    tab: NotificationTab,
    note: &str,
    t: i64,
) -> String {
    let body = html! {
        div.notice-center {
            div.line.pagehead {h1 {"告警与通知"} a href="/admin" {"← 管理中心"}}
            div.nc-tabs {
                a.selected[tab==NotificationTab::Overview] href="/admin/notifications" {"通知概览"}
                a.selected[matches!(tab,NotificationTab::Rules(_))] href="/admin/notifications?tab=rules" {"节点规则"}
                a.selected[tab==NotificationTab::Delivery] href="/admin/notifications?tab=delivery" {"投递记录"}
            }
            @if !note.is_empty() {p.nc-flash role="status" {(note)}}
            @match tab {NotificationTab::Overview=>{(overview(view,token,t))},NotificationTab::Rules(id)=>{(rules(&view.nodes,id,token,t))},NotificationTab::Delivery=>{(delivery(view))}}
        }
    };
    layout("告警与通知", brand, body, true)
}
