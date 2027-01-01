//! The only receivers are live /events streams. Router clones are not subscribers.
use super::{App, Bytes, Dashboard, IntoResponse, Response, State, header};
use axum::body::Body;
use std::{
    convert::Infallible,
    sync::Arc,
    time::{Duration, Instant},
};
use tokio::sync::watch;
use tokio_stream::{StreamExt, wrappers::WatchStream};

#[derive(Clone)]
pub(super) struct Feed(Arc<watch::Sender<(Instant, Bytes)>>);

// Prefix every logical line: even CR/LF in rendered data cannot create an SSE field.
fn encode(html: &str) -> Bytes {
    let mut data = String::with_capacity(html.len() + 8);
    let mut lines = html.split_inclusive(['\r', '\n']).peekable();
    while let Some(line) = lines.next() {
        data.push_str("data: ");
        data.push_str(line.trim_end_matches(['\r', '\n']));
        data.push('\n');
        if line.ends_with('\r') && lines.peek() == Some(&"\n") {
            lines.next();
        }
    }
    if html.is_empty() || html.ends_with(['\r', '\n']) {
        data.push_str("data: \n");
    }
    data.push('\n');
    data.into()
}

pub(super) fn start(dashboard: Dashboard) -> Feed {
    let (sender, _) = watch::channel((Instant::now(), Bytes::new()));
    let sender = Arc::new(sender);
    let weak = Arc::downgrade(&sender);
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(2)).await;
            let Some(send) = weak.upgrade() else { break };
            if send.receiver_count() == 0 {
                // Do not pin a large wire frame for an idle site.
                if !send.borrow().1.is_empty() {
                    send.send_replace((Instant::now(), Bytes::new()));
                }
                continue;
            }
            let started = Instant::now();
            let frame = match dashboard.read().await {
                Ok(data) => encode(&lm_web::grid(&data.nodes, data.at).into_string()),
                Err(_) => {
                    tracing::warn!("snapshot not available");
                    Bytes::from_static(b": waiting\n\n")
                }
            };
            // One immutable wire buffer; slow readers skip intermediate frames.
            let _ = send.send((started, frame));
        }
    });
    Feed(sender)
}

impl Feed {
    fn subscribe(&self) -> impl tokio_stream::Stream<Item = Bytes> + use<> {
        let joined = Instant::now();
        // A new visitor must not receive either a cached frame or a render
        // started before this connection (the node could now be private).
        let data = WatchStream::from_changes(self.0.subscribe())
            .filter(move |(started, frame)| *started > joined && !frame.is_empty())
            .map(|(_, frame)| frame);
        tokio_stream::once(Bytes::from_static(b"retry: 3000\n\n")).chain(data)
    }
}
pub(super) async fn events(State(s): State<App>) -> Response {
    let stream = s.live.subscribe().map(Ok::<_, Infallible>);
    (
        [
            (header::CONTENT_TYPE, "text/event-stream"),
            (header::HeaderName::from_static("x-accel-buffering"), "no"),
        ],
        Body::from_stream(stream),
    )
        .into_response()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lines_cannot_inject_event_fields() {
        assert_eq!(encode("hello"), "data: hello\n\n");
        assert_eq!(
            encode("x\r\nevent: y\r\rdata: z\n"),
            "data: x\ndata: event: y\ndata: \ndata: data: z\ndata: \n\n"
        );
        assert_eq!(encode(""), "data: \n\n");
    }
    #[tokio::test]
    async fn idle_clones_do_not_subscribe_and_readers_share_only_newest_frame() {
        let before = Instant::now() - Duration::from_secs(1);
        let (tx, _) = watch::channel((before, Bytes::from_static(b"cached")));
        let feed = Feed(Arc::new(tx));
        let clone = feed.clone();
        assert_eq!(feed.0.receiver_count(), 0);
        let mut a = feed.subscribe();
        let mut b = clone.subscribe();
        assert_eq!(feed.0.receiver_count(), 2);
        for stream in [&mut a, &mut b] {
            assert_eq!(stream.next().await.unwrap(), "retry: 3000\n\n");
        }
        feed.0.send((before, Bytes::from_static(b"stale"))).unwrap();
        assert!(
            tokio::time::timeout(Duration::from_millis(20), a.next())
                .await
                .is_err()
        );
        let bytes = Bytes::from(String::from("fresh"));
        feed.0
            .send((Instant::now(), Bytes::from_static(b"skipped")))
            .unwrap();
        feed.0.send((Instant::now(), bytes.clone())).unwrap();
        for stream in [&mut a, &mut b] {
            let frame = tokio::time::timeout(Duration::from_secs(1), stream.next())
                .await
                .unwrap()
                .unwrap();
            assert_eq!(frame.as_ptr(), bytes.as_ptr());
        }
        drop((a, b));
        assert_eq!(feed.0.receiver_count(), 0);
    }
}
