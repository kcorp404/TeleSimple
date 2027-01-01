use crate::Out;
use anyhow::{Context, Result};
use libloading::Library;
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    ffi::{CStr, CString, c_char},
    path::Path,
    sync::{Arc, Mutex},
};

type Create = unsafe extern "C" fn() -> i32;
type Send = unsafe extern "C" fn(i32, *const c_char);
type Receive = unsafe extern "C" fn(f64) -> *const c_char;
type Execute = unsafe extern "C" fn(*const c_char) -> *const c_char;
pub struct Td {
    _library: Library,
    create: Create,
    send: Send,
    execute: Execute,
    accounts: Arc<Mutex<HashMap<i32, String>>>,
}
impl Td {
    pub fn load(path: &Path, out: Out) -> Result<Arc<Self>> {
        unsafe {
            let lib = Library::new(path).context("Could not load the bundled Telegram library")?;
            let create = *lib.get::<Create>(b"td_create_client_id\0")?;
            let send = *lib.get::<Send>(b"td_send\0")?;
            let receive = *lib.get::<Receive>(b"td_receive\0")?;
            let execute = *lib.get::<Execute>(b"td_execute\0")?;
            let td = Arc::new(Self {
                _library: lib,
                create,
                send,
                execute,
                accounts: Arc::new(Mutex::new(HashMap::new())),
            });
            td.execute(json!({"@type":"setLogVerbosityLevel","new_verbosity_level":0}))?;
            let keep = td.clone();
            std::thread::spawn(move || {
                loop {
                    let p = receive(0.5);
                    if p.is_null() {
                        continue;
                    }
                    if let Ok(v) = serde_json::from_slice::<Value>(CStr::from_ptr(p).to_bytes()) {
                        let account = keep
                            .accounts
                            .lock()
                            .unwrap()
                            .get(&(v["@client_id"].as_i64().unwrap_or(0) as i32))
                            .cloned();
                        if let Some(account) = account {
                            if let Some(id) = v["@extra"]
                                .as_str()
                                .and_then(|s| s.strip_prefix("request:"))
                                .and_then(|s| s.parse::<u64>().ok())
                            {
                                let _ =
                                    out.send(json!({"id":id,"ok":v["@type"]!="error","result":v}));
                            } else {
                                let _ =
                                    out.send(json!({"event":"update","account":account,"data":v}));
                            }
                        }
                    }
                }
            });
            Ok(td)
        }
    }
    pub fn start(&self, account: &str) -> i32 {
        let id = unsafe { (self.create)() };
        self.accounts.lock().unwrap().insert(id, account.into());
        self.send(id, json!({"@type":"getAuthorizationState"}), 0);
        id
    }
    pub fn send(&self, client: i32, mut data: Value, id: u64) {
        if id > 0 {
            data["@extra"] = json!(format!("request:{id}"));
        }
        if let Ok(text) = CString::new(data.to_string()) {
            unsafe { (self.send)(client, text.as_ptr()) }
        }
    }
    pub fn execute(&self, data: Value) -> Result<Value> {
        let text = CString::new(data.to_string())?;
        unsafe {
            let p = (self.execute)(text.as_ptr());
            if p.is_null() {
                return Ok(Value::Null);
            }
            let result: Value = serde_json::from_slice(CStr::from_ptr(p).to_bytes())?;
            if crate::s(&result, "@type") == "error" {
                anyhow::bail!("{}", crate::s(&result, "message"))
            }
            Ok(result)
        }
    }
}
