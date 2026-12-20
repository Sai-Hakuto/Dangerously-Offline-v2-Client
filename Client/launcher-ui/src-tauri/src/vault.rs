//! Saved passwords (REWORK-SPEC.md section 6). Production: Windows Credential Manager through `keyring` (generic credential,
//! per Windows user, encrypted by Windows). Key = the sidecar's server key (32 hex of address + e-mail), so the RU and EN
//! profiles of one account share one password. Tests use `MemoryVault`; no real credential is ever written by tests.

use std::collections::HashMap;
use std::sync::Mutex;

pub const SERVICE: &str = "EDO Launcher";

pub trait Vault: Send + Sync {
    fn get(&self, key: &str) -> Result<Option<String>, String>;
    fn set(&self, key: &str, password: &str) -> Result<(), String>;
    fn delete(&self, key: &str) -> Result<(), String>;
}

/// Only server keys (32 lowercase or uppercase hex characters) name a credential.
pub fn check_key(key: &str) -> Result<(), String> {
    if key.len() == 32 && key.chars().all(|c| c.is_ascii_hexdigit()) {
        Ok(())
    } else {
        Err("Invalid server key".into())
    }
}

pub struct CredentialVault;

impl CredentialVault {
    fn entry(key: &str) -> Result<keyring::Entry, String> {
        check_key(key)?;
        keyring::Entry::new(SERVICE, &key.to_ascii_lowercase()).map_err(|_| "The Windows password store is unavailable".to_string())
    }
}

impl Vault for CredentialVault {
    fn get(&self, key: &str) -> Result<Option<String>, String> {
        match Self::entry(key)?.get_password() {
            Ok(password) => Ok(Some(password)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(_) => Err("Could not read the saved password".into()),
        }
    }
    fn set(&self, key: &str, password: &str) -> Result<(), String> {
        if password.is_empty() || password.len() > 1024 {
            return Err("Password not saved: empty or too long".into());
        }
        Self::entry(key)?.set_password(password).map_err(|_| "Could not save the password".to_string())
    }
    fn delete(&self, key: &str) -> Result<(), String> {
        match Self::entry(key)?.delete_credential() {
            Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
            Err(_) => Err("Could not delete the saved password".into()),
        }
    }
}

/// Test-only in-memory vault.
#[derive(Default)]
pub struct MemoryVault(Mutex<HashMap<String, String>>);

impl Vault for MemoryVault {
    fn get(&self, key: &str) -> Result<Option<String>, String> {
        check_key(key)?;
        Ok(self.0.lock().unwrap().get(&key.to_ascii_lowercase()).cloned())
    }
    fn set(&self, key: &str, password: &str) -> Result<(), String> {
        check_key(key)?;
        self.0.lock().unwrap().insert(key.to_ascii_lowercase(), password.to_string());
        Ok(())
    }
    fn delete(&self, key: &str) -> Result<(), String> {
        check_key(key)?;
        self.0.lock().unwrap().remove(&key.to_ascii_lowercase());
        Ok(())
    }
}
