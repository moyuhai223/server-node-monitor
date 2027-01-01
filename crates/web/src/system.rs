use crate::{admin::csrf, date, icon, layout, size};
use lm_core::system::{Console, LogEntry};
use maud::{Markup, html};

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum SystemTab {
    Overview,
    Fleet,
    Audit,
    Security,
}

pub fn system_page(brand: &str, data: &Console, token: &str, tab: SystemTab, note: &str) -> String {
    use SystemTab::*;
    let page = html! {
        div.system {
            div.line.pagehead {h1 {"系统管理"} a href="/admin" {"← 返回管理中心"}}
            div.nc-tabs.sys-tabs {
                @for (item,label,url) in [(Overview,"运行概览","/admin/system"),(Fleet,"节点管理","/admin/system?tab=fleet"),(Audit,"操作审计","/admin/system?tab=audit"),(Security,"登录安全","/admin/system?tab=security")] {
                    a.selected[tab==item] href=(url) {(label)}
                }
            }
            @if !note.is_empty(){p.nc-flash role="status" {(note)}}
            @match tab {
                Overview => {(overview(data,token))}
                Fleet => {(fleet(data,token))}
                Audit => {section.panel.sys-panel {
                    div.line {h2 {"操作审计"}small {"最近 80 条 · 保留 " (data.settings.audit_days) " 天"}}
                    (audit(&data.recent))
                }}
                Security => {(security(token))}
            }
        }
    };
    layout("系统管理", brand, page, true)
}

fn overview(d: &Console, token: &str) -> Markup {
    let count = d
        .assets
        .iter()
        .filter(|a| a.online && !a.maintenance)
        .count();
    let mismatches = d.assets.iter().filter(|a| a.mismatch()).count();
    let uptime = if d.uptime < 60 {
        format!("{} 秒", d.uptime)
    } else if d.uptime < 86400 {
        format!("{} 时 {} 分", d.uptime / 3600, d.uptime / 60 % 60)
    } else {
        format!("{} 天 {} 时", d.uptime / 86400, d.uptime / 3600 % 24)
    };
    let prefs = &d.settings;
    html! {
        section.stats {
            @for (i,label,value) in [("clock","主控运行时长",uptime),("server","在线 / 全部节点",format!("{count} / {}",d.assets.len())),("grid","数据库逻辑大小",size(d.database_bytes)),("bell","待投递通知",d.queued.to_string())] {
                div.panel.stat {span {(icon(i))}div {small {(label)} strong {(value)}}}
            }
        }
        div.sys-grid {
            section.panel.sys-panel {
                div.line { h2 {"站点与数据"} span.nc-tag.good {"主控 v" (env!("CARGO_PKG_VERSION"))} }
                form.prefs method="post" action="/admin/system/settings" {
                    (csrf(token))
                    div.sys-fields {
                        label {"中文站点名" input name="zh" maxlength="32" value=(prefs.zh) placeholder="闪电监控";}
                        label {"英文站点名" input name="en" maxlength="32" value=(prefs.en) placeholder="Lightning Monitor";}
                        label {"监控与事件保留天数" input type="number" name="history_days" min="7" max="365" value=(prefs.history_days) required;}
                        label {"审计保留天数" input type="number" name="audit_days" min="30" max="365" value=(prefs.audit_days) required;}
                        label.auto-backup {input type="checkbox" name="automatic" checked[prefs.automatic]; "每日自动备份"}
                        label {"保留最近几份备份" input type="number" name="keep" min="1" max="30" value=(prefs.keep) required;}
                    }
                    small.method {"监控数据每小时清理。可用性保留 30 天，流量按自然月保留 12 个月。"}
                    div.tools { button {"保存设置"} }
                }
            }
            section.panel.sys-panel {
                div.line {h2 {"数据库备份"} span.nc-tag.good[prefs.automatic] {@if prefs.automatic {"自动备份已开启"} @else {"自动备份已关闭"}}}
                p {"备份存放在主控本机。每天按 UTC 日期检查，新副本校验成功后才轮换旧备份。"}
                @if let Some(last)=d.backups.first() {
                    div.backup-info {
                        span {(icon("checkmark")) "最近一次备份已校验"}
                        strong {(date(last.ts))}
                        small { (size(last.bytes)) " · " @if last.automatic {"自动备份"} @else {"手动备份"} }
                    }
                    details.backup-list {summary {"查看备份记录（" (d.backups.len()) "）"}
                        @for b in &d.backups {div {small {(date(b.ts)) " · " (size(b.bytes))} code {(b.name)}}}
                    }
                } @else {div.backup-info {strong {"暂无备份记录"} small {"可立即备份，或开启每日自动备份。"}}}
                form.tools method="post" action="/admin/system/backup" {
                    (csrf(token)) small {"两次备份至少间隔 60 秒"} button.secondary {"立即备份"}
                }
            }
        }
        div.panel.version-line {
            div {(icon("server")) strong {"探针版本"} span {"与主控不同：" (mismatches) " 个 · 未上报版本：" (d.assets.iter().filter(|n|n.agent_version.is_empty()).count()) " 个"}}
            a href="/admin/system?tab=fleet" {"管理节点 →"}
        }
        section.panel.sys-panel.recent {
            div.line {h2 {"最近操作"} a href="/admin/system?tab=audit" {"查看操作审计 →"}}
            (audit(&d.recent[..d.recent.len().min(4)]))
        }
        details.panel.prune {
            summary {"清理过期数据"}
            p {"只清理已超过当前保留期的历史与审计，不会删除节点或待投递通知。此操作无法撤销，请先备份。"}
            form.tools action="/admin/system/prune" method="post" {
                (csrf(token)) label {input type="checkbox" name="confirm" required;"确认按已保存的策略清理"} button.danger {"立即清理"}
            }
        }
    }
}

fn audit(rows: &[LogEntry]) -> Markup {
    html! {
        div.audit-log {
            @if rows.is_empty(){p {"暂无操作记录"}}
            @for row in rows {
                div {small {(date(row.ts))} b {(row.action)} span {(row.subject)}}
            }
        }
    }
}

fn fleet(d: &Console, token: &str) -> Markup {
    let groups = d
        .assets
        .iter()
        .map(|n| n.group.as_str())
        .filter(|s| !s.is_empty())
        .collect::<std::collections::BTreeSet<_>>();
    html! {
        section.panel.sys-panel {
            div.line {
                h2 {"节点管理"}
                form method="post" action="/admin/system/export" {(csrf(token)) button.secondary {(icon("down")) "导出全部节点 · JSON"}}
            }
            p {"按排序值从小到大展示，同值按编号排列。分组和探针版本仅管理员可见。"}
            @if d.assets.is_empty() {a href="/admin" {"去添加节点 →"}}
            @else {
                div.fleet-filter.js-only {
                    label { input type="checkbox" id="fleet-all"; "全选当前分组" }
                    select id="fleet-group" aria-label="按分组筛选" {
                        option value="" {"全部分组"}
                        option value="none" {"未分组"}
                        @for g in groups {option value=(format!("g:{g}")) {(g)}}
                    }
                    small id="selected-count" aria-live="polite" {"已选 0 个"}
                }
                form.fleet method="post" action="/admin/system/bulk" {
                    (csrf(token))
                    div.fleet-head {@for text in ["节点 / 地区","分组","排序值","状态","探针版本","与主控对比"] {small {(text)}}}
                    @for n in &d.assets {
                        label.fleet-row data-group=(n.group) {
                            input type="checkbox" name="id" value=(n.id);
                            span { strong {(n.name)} small {"#" (n.id) " · " (n.region)} }
                            span {@if n.group.is_empty(){"未分组"} @else {(n.group)}}
                            span.order {i {"排序 "} (n.position)}
                            span {@if n.maintenance {"维护"} @else if n.online {"在线"} @else {"离线"}}
                            span.version {@if n.agent_version.is_empty(){"—"} @else {"v" (n.agent_version)}}
                            span.nc-tag.paused[n.mismatch()].good[!n.mismatch() && !n.agent_version.is_empty()] {
                                @if n.agent_version.is_empty(){"未知"} @else if n.mismatch(){"版本不同"} @else {"一致"}
                            }
                        }
                    }
                    div.bulk-bar {
                        label {"批量操作" select name="action" {
                            @for (v,t) in [("group","设置分组"),("position","设置排序值"),("pause","进入维护"),("resume","结束维护")] {option value=(v) {(t)}}
                        }}
                        label {"分组名" input name="group" maxlength="24" placeholder="留空移出分组";}
                        label {"排序值" input type="number" name="position" min="-10000" max="10000" value="0";}
                        button {"应用到所选节点"}
                    }
                    small.method {"每次最多 200 个节点。导出包含私有节点，不含 IP 字段、密钥、备注或供应商信息。"}
                }
            }
        }
    }
}

fn security(token: &str) -> Markup {
    html! {div.sys-grid {
        section.panel.sys-panel {
            h2 {"轮换管理员密钥"}
            p {"请在可信设备运行 lightning-master keygen 生成新密钥，先在密码管理器中保存，再提交。"}
            form.security method="post" action="/admin/system/key" {
                (csrf(token))
                @for (name,title) in [("current","当前密钥"),("next","新密钥"),("repeat","再次输入新密钥")] {
                    label {(title) input type="password" name=(name) autocomplete=(if name=="current" {"current-password"} else {"new-password"}) required pattern="[a-fA-F0-9]{64}" maxlength="64";}
                }
                div.tools {button {"更新密钥并退出全部会话"}}
            }
        }
        section.panel.sys-panel {
            h2 {"登录策略"}
            p {"使用 64 位十六进制密钥。会话最长 8 小时，连续 60 秒内最多允许 20 次验证失败。"}
            p {"更新后旧密钥和所有现有会话立即失效，探针密钥不变。验证文件独立于数据库，备份恢复时需单独保管。"}
            a href="/admin/system?tab=audit" {"检查登录记录 →"}
        }
    }}
}
