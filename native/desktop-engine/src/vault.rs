use aes_gcm::{Aes256Gcm, KeyInit, aead::Aead};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    collections::BTreeMap,
    path::{Path, PathBuf},
};

#[derive(Default, Serialize, Deserialize)]
pub struct State {
    pub accounts: BTreeMap<String, Value>,
    pub settings: Value,
    pub chats: BTreeMap<String, BTreeMap<String, Value>>,
    pub messages: BTreeMap<String, BTreeMap<String, Vec<Value>>>,
    pub aliases: BTreeMap<String, BTreeMap<String, String>>,
    pub profiles: BTreeMap<String, Value>,
    #[serde(default)]
    pub pending: BTreeMap<String, BTreeMap<String, Vec<Value>>>,
}

pub struct Vault {
    path: PathBuf,
    key: Option<[u8; 32]>,
    pub state: State,
    pub dirty: bool,
}
impl Vault {
    pub fn new(root: &Path) -> Result<Self> {
        std::fs::create_dir_all(root)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(root, std::fs::Permissions::from_mode(0o700))?;
        }
        Ok(Self {
            path: root.join("state.enc"),
            key: None,
            state: State::default(),
            dirty: false,
        })
    }
    pub fn unlock(&mut self, key: &[u8]) -> Result<()> {
        let key: [u8; 32] = key.try_into().context("Invalid local encryption key")?;
        if self.path.exists() {
            let data = std::fs::read(&self.path)?;
            if data.len() < 16 || &data[..4] != b"TSR1" {
                bail!("Unrecognized local database; kept unchanged")
            }
            let plain = Aes256Gcm::new_from_slice(&key)
                .unwrap()
                .decrypt((&data[4..16]).into(), &data[16..])
                .map_err(|_| {
                    anyhow::anyhow!("The local database could not be unlocked; no data was changed")
                })?;
            self.state = serde_json::from_slice(&plain)?;
        }
        self.key = Some(key);
        Ok(())
    }
    pub fn save(&mut self) -> Result<()> {
        if !self.dirty {
            return Ok(());
        }
        let key = self.key.context("Unlock the database first")?;
        let mut nonce = [0u8; 12];
        getrandom::fill(&mut nonce)
            .map_err(|_| anyhow::anyhow!("Secure random generator unavailable"))?;
        let plain = serde_json::to_vec(&self.state)?;
        let encrypted = Aes256Gcm::new_from_slice(&key)
            .unwrap()
            .encrypt((&nonce).into(), plain.as_slice())
            .map_err(|_| anyhow::anyhow!("Database encryption failed"))?;
        let mut out = b"TSR1".to_vec();
        out.extend(nonce);
        out.extend(encrypted);
        let temp = self.path.with_extension("tmp");
        std::fs::write(&temp, out)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&temp, std::fs::Permissions::from_mode(0o600))?;
        }
        // Windows tests need replacement; macOS rename atomically replaces the prior snapshot.
        #[cfg(windows)]
        if self.path.exists() {
            std::fs::remove_file(&self.path)?;
        }
        std::fs::rename(temp, &self.path)?;
        self.dirty = false;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn encrypted_state_is_authenticated_and_survives_restart() {
        let root = std::env::temp_dir().join(format!("ts-vault-{}", getrandom_id()));
        let mut v = Vault::new(&root).unwrap();
        v.unlock(&[7; 32]).unwrap();
        v.state.settings = serde_json::json!({"text":"private history"});
        v.dirty = true;
        v.save().unwrap();
        assert!(
            !String::from_utf8_lossy(&std::fs::read(root.join("state.enc")).unwrap())
                .contains("private history")
        );
        let mut copy = Vault::new(&root).unwrap();
        assert!(copy.unlock(&[8; 32]).is_err());
        copy.unlock(&[7; 32]).unwrap();
        assert_eq!(copy.state.settings["text"], "private history");
        std::fs::remove_dir_all(root).unwrap();
    }
    fn getrandom_id() -> u64 {
        let mut b = [0; 8];
        getrandom::fill(&mut b).unwrap();
        u64::from_le_bytes(b)
    }
}
