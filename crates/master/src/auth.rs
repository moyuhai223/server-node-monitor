use super::{Error, Result, now};
use axum::http::HeaderMap;
use sha2::{Digest, Sha256};
use std::{collections::HashMap, sync::Mutex};
use subtle::ConstantTimeEq;

pub fn generate() -> String {
    let bytes = rand::random::<[u8; 32]>();
    bytes.iter().map(|v| format!("{v:02x}")).collect()
}
pub fn is_key(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|b| b.is_ascii_hexdigit())
}
pub fn hash(key: &str) -> [u8; 32] {
    Sha256::digest(key.as_bytes()).into()
}
pub struct Sessions {
    inner: Mutex<Inner>,
}
#[derive(Default)]
struct Inner {
    admin: [u8; 32],
    sessions: HashMap<[u8; 32], (String, i64)>,
    attempts: Vec<i64>,
}
impl Sessions {
    pub fn new(admin: [u8; 32]) -> Self {
        Self {
            inner: Mutex::new(Inner {
                admin,
                ..Default::default()
            }),
        }
    }
    fn verify(s: &mut Inner, password: &str, t: i64) -> Result<()> {
        s.attempts.retain(|i| *i > t - 60);
        if s.attempts.len() >= 20 {
            return Err(Error::Busy);
        }
        if !bool::from(s.admin.ct_eq(&hash(password))) {
            s.attempts.push(t);
            return Err(Error::Unauthorized);
        }
        Ok(())
    }
    /// Persist before publishing the change. A failed write leaves all sessions intact.
    pub fn rotate(
        &self,
        current: &str,
        next: &str,
        persist: impl FnOnce([u8; 32]) -> Result<()>,
    ) -> Result<()> {
        let mut s = self.inner.lock().map_err(|_| Error::Server)?;
        Self::verify(&mut s, current, now())?;
        if !is_key(next) || next == current {
            return Err(Error::Bad);
        }
        let digest = hash(next);
        persist(digest)?;
        s.admin = digest;
        s.sessions.clear();
        s.attempts.clear();
        Ok(())
    }
    pub fn login(&self, password: &str) -> Result<String> {
        let t = now();
        let mut s = self.inner.lock().map_err(|_| Error::Server)?;
        Self::verify(&mut s, password, t)?;
        s.sessions.retain(|_, v| v.1 > t);
        if s.sessions.len() >= 64 {
            return Err(Error::Busy);
        }
        let token = generate();
        s.sessions.insert(hash(&token), (generate(), t + 8 * 3600));
        Ok(token)
    }
    fn session(headers: &HeaderMap) -> Result<[u8; 32]> {
        // HTTP/2 clients may split Cookie fields. Never pick the first of two credentials.
        let mut token = None;
        for value in headers.get_all("cookie") {
            let cookies = value.to_str().map_err(|_| Error::Unauthorized)?;
            for part in cookies.split(';') {
                if let Some(value) = part.trim().strip_prefix("lm_session=") {
                    if token.is_some() || !is_key(value) {
                        return Err(Error::Unauthorized);
                    }
                    token = Some(value);
                }
            }
        }
        token.map(hash).ok_or(Error::Unauthorized)
    }
    pub fn require(&self, h: &HeaderMap) -> Result<String> {
        let key = Self::session(h)?;
        let s = self.inner.lock().map_err(|_| Error::Server)?;
        s.sessions
            .get(&key)
            .filter(|v| v.1 > now())
            .map(|v| v.0.clone())
            .ok_or(Error::Unauthorized)
    }
    pub fn check(&self, h: &HeaderMap, csrf: &str) -> Result<()> {
        let expected = self.require(h)?;
        if bool::from(expected.as_bytes().ct_eq(csrf.as_bytes())) {
            Ok(())
        } else {
            Err(Error::Unauthorized)
        }
    }
    pub fn logout(&self, h: &HeaderMap) -> Result<()> {
        self.inner
            .lock()
            .map_err(|_| Error::Server)?
            .sessions
            .remove(&Self::session(h)?);
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sessions_are_revocable() {
        let a = Sessions::new(hash("test"));
        let mut h = HeaderMap::new();
        assert!(a.login("wrong").is_err());
        let k = a.login("test").unwrap();
        h.insert("cookie", format!("lm_session={k}").parse().unwrap());
        assert!(a.check(&h, "bad").is_err());
        let csrf = a.require(&h).unwrap();
        a.check(&h, &csrf).unwrap();
        a.logout(&h).unwrap();
        assert!(a.require(&h).is_err());
    }

    #[test]
    fn split_cookie_fields_are_allowed_but_duplicate_sessions_are_not() {
        let sessions = Sessions::new(hash("test"));
        let key = sessions.login("test").unwrap();
        let cookie = format!("lm_session={key}");
        let mut h = HeaderMap::new();
        h.append("cookie", "theme=dark".parse().unwrap());
        h.append("cookie", cookie.parse().unwrap());
        assert!(sessions.require(&h).is_ok());
        h.append("cookie", cookie.parse().unwrap());
        assert!(sessions.require(&h).is_err());
        h.insert("cookie", format!("{cookie}; {cookie}").parse().unwrap());
        assert!(sessions.require(&h).is_err());
    }
    #[test]
    fn rotation_fails_closed_and_revokes_every_session() {
        let old = generate();
        let next = generate();
        let sessions = Sessions::new(hash(&old));
        let a = sessions.login(&old).unwrap();
        let b = sessions.login(&old).unwrap();
        let headers = |token: &str| {
            let mut h = HeaderMap::new();
            h.insert("cookie", format!("lm_session={token}").parse().unwrap());
            h
        };
        assert!(sessions.rotate("invalid", &next, |_| panic!()).is_err());
        assert!(sessions.rotate(&old, "short", |_| panic!()).is_err());
        assert!(sessions.rotate(&old, &old, |_| panic!()).is_err());
        assert!(
            sessions
                .rotate(&old, &next, |_| Err(Error::Server))
                .is_err()
        );
        assert!(sessions.require(&headers(&a)).is_ok());
        sessions
            .rotate(&old, &next, |d| {
                assert_eq!(d, hash(&next));
                Ok(())
            })
            .unwrap();
        for key in [a, b] {
            assert!(sessions.require(&headers(&key)).is_err());
        }
        assert!(sessions.login(&old).is_err());
        assert!(sessions.login(&next).is_ok());
    }
    #[test]
    fn login_and_rotation_share_the_failure_limit() {
        let key = generate();
        let sessions = Sessions::new(hash(&key));
        for _ in 0..20 {
            assert!(matches!(
                sessions.login("invalid"),
                Err(Error::Unauthorized)
            ));
        }
        assert!(matches!(
            sessions.rotate(&key, &generate(), |_| panic!()),
            Err(Error::Busy)
        ));
    }
}
