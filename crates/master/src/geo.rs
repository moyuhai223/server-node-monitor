//! Local-only City lookups. Never send source IPs to the browser or a network service.
use anyhow::{Context, ensure};
use lm_core::{Coordinates, Node, Placement};
use maxminddb::{Reader, geoip2};
use std::{net::IpAddr, path::Path, sync::Arc};

#[derive(Clone, Default)]
pub struct Locator(Option<Arc<Reader<Vec<u8>>>>);

impl Locator {
    pub fn open(path: Option<&Path>) -> anyhow::Result<Self> {
        let Some(path) = path else {
            return Ok(Self::default());
        };
        let db = Reader::open_readfile(path).context("cannot read LM_GEOIP_DB")?;
        ensure!(
            matches!(
                db.metadata().database_type.as_str(),
                "GeoIP2-City" | "GeoLite2-City"
            ),
            "LM_GEOIP_DB must be a GeoLite2-City or GeoIP2-City MMDB"
        );
        db.verify().context("invalid LM_GEOIP_DB")?;
        Ok(Self(Some(Arc::new(db))))
    }
    pub fn ready(&self) -> bool {
        self.0.is_some()
    }

    // Resolve against the most recent authenticated report. No second location store
    // that could survive address changes, hiding a node, or removing the database.
    pub fn apply(&self, node: &mut Node) {
        let view = &mut node.view;
        view.location = None;
        view.region.clone_from(&node.config.region);
        if !node.config.public {
            return;
        }
        match node.config.placement {
            Placement::Hidden => (),
            Placement::Manual(c) => {
                view.location = Coordinates::approximate(c.latitude, c.longitude)
            }
            Placement::Auto => {
                let Some((position, label)) = self.lookup(&node.peer) else {
                    return;
                };
                view.location = Some(position);
                if view.region.trim().is_empty() {
                    view.region = label;
                }
            }
        }
    }

    fn lookup(&self, peer: &str) -> Option<(Coordinates, String)> {
        let db = self.0.as_ref()?;
        let ip = external(peer)?;
        let city = db.lookup(ip).ok()?.decode::<geoip2::City>().ok()??;
        let position = Coordinates::approximate(city.location.latitude?, city.location.longitude?)?;
        let mut names = [city.country.names, city.city.names]
            .iter()
            .filter_map(|n| n.simplified_chinese.or(n.english))
            .filter(|s| !s.is_empty() && s.len() <= 96 && !s.contains(char::is_control))
            .collect::<Vec<_>>();
        names.dedup();
        Some((position, names.join(" · ")))
    }
}

fn external(peer: &str) -> Option<IpAddr> {
    let addr = peer.parse::<IpAddr>().ok()?.to_canonical();
    match addr {
        IpAddr::V4(v) => {
            let [a, b, c, _] = v.octets();
            if v.is_private()
                || v.is_loopback()
                || v.is_link_local()
                || v.is_documentation()
                || a == 0
                || a >= 224
                || matches!(
                    (a, b, c),
                    (100, 64..=127, _) | (198, 18..=19, _) | (192, 0, 0)
                )
            {
                return None;
            }
        }
        IpAddr::V6(v) => {
            let [a, b, ..] = v.segments();
            if !(0x2000..=0x3fff).contains(&a)
                || matches!((a, b), (0x2001, 0xdb8) | (0x3fff, 0..=0xfff))
            {
                return None;
            }
        }
    }
    Some(addr)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exclude_internal_and_mapped_peers() {
        for addr in [
            "",
            "::",
            "::1",
            "fc00::1",
            "fe80::2",
            "::ffff:192.168.0.5",
            "127.0.0.1",
            "100.64.1.5",
            "10.0.0.9",
            "2001:db8::1",
            "224.0.0.1",
            "1.1.1.1, 8.8.8.8",
        ] {
            assert_eq!(external(addr), None);
        }
        assert_eq!(
            external("::ffff:81.2.69.160"),
            Some("81.2.69.160".parse().unwrap())
        );
        assert!(external("2001:218::1").is_some());
        assert!(Locator::open(None).unwrap().lookup("81.2.69.160").is_none());
    }
}
