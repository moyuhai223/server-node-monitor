use super::{Error, Result, now};
use axum::http::HeaderMap;
use sha2::{Digest, Sha256};
use std::{collections::HashMap, sync::Mutex};
use subtle::ConstantTimeEq;

pub fn generate() -> String {
    let bytes = rand::random::<[u8; 32]>();
    bytes.iter().map(|v| format!("{v:02x}")).collect()
}
pub fn hash(key: &str) -> [u8; 32] {
    Sha256::digest(key.as_bytes()).into()
}
pub struct Sessions {
    admin: [u8; 32],
    inner: Mutex<Inner>,
}
#[derive(Default)]
struct Inner {
    sessions: HashMap<[u8; 32], (String, i64)>,
    attempts: Vec<i64>,
}
impl Sessions {
    pub fn new(key: &str) -> Self {
        Self {
            admin: hash(key),
            inner: Mutex::new(Inner::default()),
        }
    }
    pub fn login(&self, password: &str) -> Result<String> {
        let t = now();
        let mut s = self.inner.lock().map_err(|_| Error::Server)?;
        s.attempts.retain(|i| *i > t - 60);
        if s.attempts.len() >= 20 {
            return Err(Error::Busy);
        }
        if !bool::from(self.admin.ct_eq(&hash(password))) {
            s.attempts.push(t);
            return Err(Error::Unauthorized);
        }
        s.sessions.retain(|_, v| v.1 > t);
        if s.sessions.len() >= 64 {
            return Err(Error::Busy);
        }
        let token = generate();
        s.sessions.insert(hash(&token), (generate(), t + 8 * 3600));
        Ok(token)
    }
    fn session(headers: &HeaderMap) -> Result<[u8; 32]> {
        let token = headers
            .get("cookie")
            .and_then(|h| h.to_str().ok())
            .and_then(|s| {
                s.split(';')
                    .find_map(|part| part.trim().strip_prefix("lm_session="))
            })
            .ok_or(Error::Unauthorized)?;
        Ok(hash(token))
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
        let a = Sessions::new("test");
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
}
