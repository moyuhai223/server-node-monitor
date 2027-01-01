use lm_core::{Disk, PROTOCOL, Report};
use std::{collections::BTreeSet, net::IpAddr};
use sysinfo::{Disks, Networks, System};

pub struct Sampler {
    system: System,
    nets: Networks,
    disks: Disks,
    interface: Option<String>,
    boot: u64,
}
impl Sampler {
    pub fn new(interface: Option<String>) -> Self {
        let mut system = System::new();
        system.refresh_cpu_all();
        Self {
            system,
            nets: Networks::new_with_refreshed_list(),
            disks: Disks::new_with_refreshed_list(),
            interface,
            boot: System::boot_time().max(1),
        }
    }
    pub fn read(&mut self, seq: u64) -> Report {
        self.system.refresh_cpu_all();
        self.system.refresh_memory();
        self.nets.refresh(true);
        self.disks.refresh(true);
        let s = &self.system;
        let mut ips = BTreeSet::new();
        let (mut rx, mut tx) = (0u64, 0u64);
        for (name, n) in &self.nets {
            if self.interface.as_ref().is_some_and(|v| v != name)
                || name == "lo"
                || name.starts_with("Loopback")
            {
                continue;
            }
            rx = rx.saturating_add(n.total_received());
            tx = tx.saturating_add(n.total_transmitted());
            for addr in n.ip_networks().iter().map(|n| n.addr) {
                if !addr.is_unspecified()
                    && !addr.is_loopback()
                    && !addr.is_multicast()
                    && !match addr {
                        IpAddr::V4(v) => v.is_link_local(),
                        IpAddr::V6(v) => v.is_unicast_link_local(),
                    }
                {
                    ips.insert(addr.to_string());
                }
            }
        }
        let disks = self
            .disks
            .iter()
            .filter(|d| d.total_space() > 0)
            .take(64)
            .map(|d| Disk {
                mount: d.mount_point().to_string_lossy().chars().take(64).collect(),
                total: d.total_space(),
                used: d.total_space().saturating_sub(d.available_space()),
            })
            .collect();
        Report {
            protocol: PROTOCOL,
            seq,
            boot: self.boot,
            os: System::long_os_version()
                .unwrap_or_default()
                .chars()
                .take(40)
                .collect(),
            cpu_model: s
                .cpus()
                .first()
                .map(|c| c.brand().chars().take(64).collect())
                .unwrap_or_default(),
            cores: s.cpus().len() as u32,
            cpu_pct: s.global_cpu_usage().clamp(0., 100.),
            ram: s.total_memory(),
            ram_used: s.used_memory(),
            swap: s.total_swap(),
            swap_used: s.used_swap(),
            disks,
            rx,
            tx,
            uptime: System::uptime(),
            addresses: ips.into_iter().take(64).collect(),
            probe_ms: None,
            routes: None,
            agent_version: env!("CARGO_PKG_VERSION").into(),
        }
    }
}
