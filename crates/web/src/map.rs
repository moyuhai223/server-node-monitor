//! Static land geometry is embedded once. Live frames carry only the public pins and list.
use super::{badge, icon, state};
use lm_core::PublicNode;
use maud::{Markup, PreEscaped, html};

pub fn panel(nodes: &[PublicNode]) -> Markup {
    let count = nodes.iter().filter(|n| n.location.is_some()).count();
    html! {
        (PreEscaped(include_str!("world.svg")))
        details.panel #atlas open hidden[count == 0] {
            summary {
                (icon("pin")) "节点分布" small #geo-count { (count) " 个节点" }
                span.fold { (icon("caret")) }
            }
            (data(nodes))
        }
    }
}

pub fn data(nodes: &[PublicNode]) -> Markup {
    let places = nodes
        .iter()
        .filter_map(|node| node.location.map(|point| (node, point)));
    html! {
        div #geo-data {
            div.ocean {
                svg.world viewBox="-48 -48 3696 1896" aria-label="世界节点分布，展示近似位置" {
                    use.land href="#land" {}
                    @for (n,c) in places.clone() {
                        @let x = ((180. + c.longitude) * 10.).round() as i32;
                        @let y = ((90. - c.latitude) * 10.).round() as i32;
                        a.pin href=(format!("/node/{}",n.id)) data-geo=(n.id) data-kind=(state(n)) aria-label=(n.name) {
                            title {(n.name) " · " (n.region)}
                            circle.halo cx=(x) cy=(y) r="48" {}
                            circle.dot cx=(x) cy=(y) r="23" {}
                        }
                    }
                }
            }
            div.places aria-label="地图中的节点" {
                @for (n,_) in places {
                    a.place data-geo=(n.id) href=(format!("/node/{}",n.id)) {
                        div { b {(n.name)} small { @if n.region.is_empty() {"未设地区"} @else {(n.region)} } }
                        (badge(n))
                    }
                }
                p #geo-empty hidden {"当前筛选结果中暂无已定位节点"}
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use lm_core::Coordinates;
    #[test]
    fn geography_is_static_but_pins_are_live() {
        let node = PublicNode {
            id: 8,
            name: "<Tokyo>".into(),
            location: Coordinates::approximate(35.7, 139.7),
            ..Default::default()
        };
        let nodes = [node];
        let home = panel(&nodes).into_string();
        let live = data(&nodes).into_string();
        assert!(home.contains("id=\"land\"") && !live.contains("<defs"));
        assert!(live.contains("cx=\"3197\" cy=\"543\"") && !live.contains("<Tokyo>"));
        assert!(live.contains("&lt;Tokyo&gt;") && live.contains("/node/8"));
        assert!(!data(&[]).into_string().contains("data-geo="));
        assert!(panel(&[]).into_string().contains("open hidden"));
    }
}
