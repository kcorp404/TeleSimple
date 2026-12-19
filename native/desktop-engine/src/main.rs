mod cache;
#[cfg(target_os = "macos")]
mod calls;
mod child;
mod linked;
mod model;
mod signal;
mod td;
mod vault;

use anyhow::{Context, Result, bail};
use base64::{Engine as _, engine::general_purpose::STANDARD as B64};
use child::RpcChild;
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{Arc, Mutex, OnceLock},
    time::{SystemTime, UNIX_EPOCH},
};
use tokio::{
    io::{AsyncBufReadExt, AsyncWriteExt, BufReader},
    sync::mpsc,
};
pub type Out = mpsc::UnboundedSender<Value>;
pub fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v[k].as_str().unwrap_or("")
}
pub fn n(v: &Value, k: &str) -> i64 {
    v[k].as_i64()
        .or_else(|| v[k].as_u64().map(|n| n.min(i64::MAX as u64) as i64))
        .or_else(|| v[k].as_str().and_then(|s| s.parse().ok()))
        .unwrap_or(0)
}
pub fn b(v: &Value, k: &str) -> bool {
    v[k].as_bool().unwrap_or(false)
}
fn result_with_type(mut result: Value, t: &str) -> Value {
    result["t"] = json!(t);
    result
}
pub fn now() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as i64
}

#[derive(Clone)]
enum Session {
    Telegram(i32),
    Linked(Arc<RpcChild>, String),
}
pub struct Engine {
    root: PathBuf,
    td_path: PathBuf,
    wa_path: PathBuf,
    out: Out,
    vault: Mutex<vault::Vault>,
    sessions: tokio::sync::Mutex<HashMap<String, Session>>,
    gates: tokio::sync::Mutex<HashMap<String, Arc<tokio::sync::Mutex<()>>>>,
    td: OnceLock<Arc<td::Td>>,
    #[cfg(target_os = "macos")]
    calls: Mutex<Option<calls::Calls>>,
}
impl Engine {
    #[cfg(test)]
    fn fixture() -> Arc<Self> {
        let mut random = [0u8; 8];
        getrandom::fill(&mut random).unwrap();
        let root =
            std::env::temp_dir().join(format!("telesimple-test-{}", u64::from_le_bytes(random)));
        let (out, _) = mpsc::unbounded_channel();
        let mut vault = vault::Vault::new(&root).unwrap();
        vault.unlock(&[9u8; 32]).unwrap();
        Arc::new(Self {
            root,
            td_path: PathBuf::new(),
            wa_path: PathBuf::new(),
            out,
            vault: Mutex::new(vault),
            sessions: tokio::sync::Mutex::new(HashMap::new()),
            gates: tokio::sync::Mutex::new(HashMap::new()),
            td: OnceLock::new(),
            #[cfg(target_os = "macos")]
            calls: Mutex::new(None),
        })
    }
    fn telegram(&self) -> Result<Arc<td::Td>> {
        if let Some(td) = self.td.get() {
            return Ok(td.clone());
        }
        let td = td::Td::load(&self.td_path, self.out.clone())?;
        let _ = self.td.set(td.clone());
        Ok(td)
    }
    async fn gate(&self, key: String) -> tokio::sync::OwnedMutexGuard<()> {
        let gate = self
            .gates
            .lock()
            .await
            .entry(key)
            .or_insert_with(|| Arc::new(tokio::sync::Mutex::new(())))
            .clone();
        gate.lock_owned().await
    }
    fn emit(&self, account: &str, data: Value) {
        let _ = self
            .out
            .send(json!({"event":"update","account":account,"data":data}));
    }
    fn progress(&self, text: &str) {
        let _ = self.out.send(json!({"event":"progress","text":text}));
    }
    fn snapshot(&self) -> Value {
        let v = self.vault.lock().unwrap();
        json!({"accounts":v.state.accounts.values().collect::<Vec<_>>(),"settings":v.state.settings})
    }
    async fn start(self: &Arc<Self>, account: &str) -> Result<Value> {
        let _gate = self.gate(format!("account:{account}")).await;
        if self.sessions.lock().await.contains_key(account) {
            return Ok(json!({"@type":"ok"}));
        }
        let info = self
            .vault
            .lock()
            .unwrap()
            .state
            .accounts
            .get(account)
            .cloned()
            .context("Unknown account")?;
        let folder = self.root.join("accounts").join(account);
        std::fs::create_dir_all(&folder)?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&folder, std::fs::Permissions::from_mode(0o700))?;
        }
        if s(&info, "platform") == "telegram" {
            let client = self.telegram()?.start(account);
            self.sessions
                .lock()
                .await
                .insert(account.into(), Session::Telegram(client));
        } else {
            let platform = s(&info, "platform").to_string();
            let (rpc, events) = if platform == "signal" {
                signal::start(self.clone(), account, &folder).await?
            } else {
                let mut command = tokio::process::Command::new(&self.wa_path);
                command.arg("--db").arg(folder.join("whatsapp.db"));
                RpcChild::start(command, false).await?
            };
            self.sessions.lock().await.insert(
                account.into(),
                Session::Linked(rpc.clone(), platform.clone()),
            );
            self.replay(account);
            let engine = self.clone();
            let a = account.to_string();
            tokio::spawn(async move {
                let mut events = events;
                while let Some(event) = events.recv().await {
                    if platform == "signal" {
                        signal::receive(&engine, &a, &rpc, event).await;
                    } else {
                        let connected = s(&event, "t") == "connected";
                        engine.apply_linked(&a, event);
                        if connected {
                            let r = rpc.clone();
                            let e = engine.clone();
                            let account = a.clone();
                            tokio::spawn(async move {
                                let _ = r.call("sync_chat_state", json!({"snapshot":true})).await;
                                if let Ok(result) = r.call("groups", json!({})).await {
                                    e.apply_linked(&account, result_with_type(result, "groups"));
                                }
                            });
                        }
                    }
                }
                if engine
                    .sessions
                    .lock()
                    .await
                    .get(&a)
                    .is_some_and(|s| matches!(s,Session::Linked(r,_) if Arc::ptr_eq(r,&rpc)))
                {
                    let _ = engine
                        .out
                        .send(json!({"event":"helperStopped","account":a}));
                }
            });
        }
        Ok(json!({"@type":"ok"}))
    }
    async fn stop(&self, account: &str) {
        let _gate = self.gate(format!("account:{account}")).await;
        let session = self.sessions.lock().await.remove(account);
        if let Some(session) = session {
            match session {
                Session::Telegram(c) => {
                    if let Some(td) = self.td.get() {
                        td.send(c, json!({"@type":"close"}), 0)
                    }
                }
                Session::Linked(c, _) => c.stop().await,
            }
        }
        let _ = self.vault.lock().unwrap().save();
    }
    async fn request(self: &Arc<Self>, request: Value) -> Result<Option<Value>> {
        let account = s(&request, "account");
        let args = &request["args"];
        match s(&request, "method") {
            #[cfg(target_os = "macos")]
            "calls" => {
                let mut c = self.calls.lock().unwrap();
                if c.is_none() {
                    *c = Some(calls::Calls::new(self.out.clone())?)
                }
                Ok(Some(c.as_mut().unwrap().request(s(args, "command"), args)?))
            }
            "initialize" => {
                let key = B64.decode(s(args, "key"))?;
                self.vault.lock().unwrap().unlock(&key)?;
                Ok(Some(self.snapshot()))
            }
            "state" => Ok(Some(self.snapshot())),
            "settings" => {
                let mut v = self.vault.lock().unwrap();
                v.state.settings = args.clone();
                v.dirty = true;
                v.save()?;
                Ok(Some(json!({"@type":"ok"})))
            }
            "account.update" => {
                let mut v = self.vault.lock().unwrap();
                let entry = v
                    .state
                    .accounts
                    .get_mut(account)
                    .context("Unknown account")?;
                for field in ["name", "me"] {
                    if args[field].is_string() {
                        entry[field] = args[field].clone()
                    }
                }
                v.dirty = true;
                v.save()?;
                Ok(Some(json!({"@type":"ok"})))
            }
            "account.add" => {
                if self.vault.lock().unwrap().state.accounts.len() >= 4 {
                    bail!("TeleSimple supports up to four accounts")
                }
                let mut nonce = [0u8; 4];
                getrandom::fill(&mut nonce)
                    .map_err(|_| anyhow::anyhow!("Secure random generator unavailable"))?;
                let id = format!("{}-{:08x}", now(), u32::from_le_bytes(nonce));
                let mut value = args.clone();
                value["id"] = json!(id);
                if !["telegram", "whatsapp", "signal"].contains(&s(&value, "platform")) {
                    bail!("Choose Telegram, WhatsApp or Signal")
                }
                let mut v = self.vault.lock().unwrap();
                if v.state.accounts.len() >= 4 {
                    bail!("TeleSimple supports up to four accounts")
                }
                v.state.accounts.insert(id.clone(), value.clone());
                v.dirty = true;
                v.save()?;
                Ok(Some(value))
            }
            "account.start" => Ok(Some(self.start(account).await?)),
            "account.stop" => {
                self.stop(account).await;
                Ok(Some(json!({"@type":"ok"})))
            }
            "account.remove" => {
                self.stop(account).await;
                let mut v = self.vault.lock().unwrap();
                if !v.state.accounts.contains_key(account)
                    || !account
                        .bytes()
                        .all(|c| c.is_ascii_alphanumeric() || c == b'-')
                {
                    bail!("Unknown account")
                }
                v.state.accounts.remove(account);
                v.state.chats.remove(account);
                v.state.messages.remove(account);
                v.state.profiles.remove(account);
                v.state.aliases.remove(account);
                v.state.pending.remove(account);
                v.dirty = true;
                v.save()?;
                let folder = self.root.join("accounts").join(account);
                let parent = self.root.join("accounts");
                if folder.exists() {
                    let resolved = folder.canonicalize()?;
                    if !resolved.starts_with(parent.canonicalize()?) {
                        bail!("Account directory is outside application data")
                    };
                    std::fs::remove_dir_all(resolved)?;
                }
                Ok(Some(json!({"@type":"ok"})))
            }
            "td.execute" => Ok(Some(self.telegram()?.execute(args.clone())?)),
            "td" => {
                let _send = if [
                    "sendMessage",
                    "sendMessageAlbum",
                    "forwardMessages",
                    "resendMessages",
                ]
                .contains(&s(args, "@type"))
                {
                    Some(
                        self.gate(format!("send:{account}:{}", n(args, "chat_id")))
                            .await,
                    )
                } else {
                    None
                };
                let session = self
                    .sessions
                    .lock()
                    .await
                    .get(account)
                    .cloned()
                    .context("Start the account first")?;
                match session {
                    Session::Telegram(client) => {
                        self.telegram()?.send(
                            client,
                            args.clone(),
                            request["id"].as_u64().unwrap_or(0),
                        );
                        Ok(None)
                    }
                    Session::Linked(child, platform) => Ok(Some(
                        self.linked_request(account, &child, &platform, args.clone())
                            .await?,
                    )),
                }
            }
            "sync" => {
                let session = self.sessions.lock().await.get(account).cloned();
                if let Some(Session::Linked(child, p)) = session {
                    if p == "whatsapp" {
                        child
                            .call("sync_chat_state", json!({"snapshot":true}))
                            .await?;
                    } else {
                        child.call("sendSyncRequest", json!({})).await?;
                    }
                } else {
                    bail!("Connect a linked account before syncing chat settings")
                }
                Ok(Some(json!({"@type":"ok"})))
            }
            "media.convert" => {
                let input = PathBuf::from(s(args, "path"));
                if !input.is_file() {
                    bail!("The media file is missing")
                }
                let ffmpeg = self.wa_path.parent().unwrap().join(if cfg!(windows) {
                    "ffmpeg.exe"
                } else {
                    "ffmpeg"
                });
                let voice = b(args, "voice");
                let video = b(args, "video");
                let output = self.root.join("temp").join(format!(
                    "media-{}.{}",
                    now(),
                    if voice {
                        "ogg"
                    } else if video {
                        "mp4"
                    } else {
                        "wav"
                    }
                ));
                std::fs::create_dir_all(output.parent().unwrap())?;
                let mut c = tokio::process::Command::new(ffmpeg);
                c.args(["-nostdin", "-y", "-v", "error", "-i"]).arg(&input);
                if video {
                    c.args([
                        "-c:v",
                        "h264_videotoolbox",
                        "-allow_sw",
                        "1",
                        "-c:a",
                        "aac",
                        "-pix_fmt",
                        "yuv420p",
                        "-movflags",
                        "+faststart",
                    ]);
                } else if voice {
                    c.args(["-ac", "1", "-ar", "48000", "-c:a", "libopus", "-b:a", "32k"]);
                } else {
                    c.args(["-ac", "2", "-ar", "48000", "-c:a", "pcm_s16le"]);
                }
                let result = c.arg(&output).output().await?;
                if !result.status.success() {
                    bail!("Media conversion failed")
                };
                Ok(Some(json!({"path":output})))
            }
            "media.tgs" => {
                use std::io::Read;
                let data = std::fs::read(s(args, "path"))?;
                let mut out = Vec::new();
                flate2::read::GzDecoder::new(data.as_slice())
                    .take(16 * 1024 * 1024)
                    .read_to_end(&mut out)?;
                Ok(Some(serde_json::from_slice(&out)?))
            }
            "shutdown" => {
                let accounts = self
                    .sessions
                    .lock()
                    .await
                    .keys()
                    .cloned()
                    .collect::<Vec<_>>();
                for a in accounts {
                    self.stop(&a).await
                }
                Ok(Some(json!({"@type":"ok"})))
            }
            method => bail!("Unknown engine method: {method}"),
        }
    }
}

#[tokio::main]
async fn main() -> Result<()> {
    let args = std::env::args().collect::<Vec<_>>();
    if args.iter().any(|s| s == "--version") {
        println!("TeleSimple Rust engine 0.10.0");
        return Ok(());
    }
    let option = |key: &str| {
        args.windows(2)
            .find(|a| a[0] == key)
            .map(|a| PathBuf::from(&a[1]))
    };
    let root = option("--root").context("--root is required")?;
    let (tx, mut rx) = mpsc::unbounded_channel::<Value>();
    let engine = Arc::new(Engine {
        vault: Mutex::new(vault::Vault::new(&root)?),
        root,
        td_path: option("--tdlib").unwrap_or_else(|| "libtdjson.dylib".into()),
        wa_path: option("--wa").unwrap_or_else(|| "telesimple-wa".into()),
        out: tx.clone(),
        sessions: tokio::sync::Mutex::new(HashMap::new()),
        gates: tokio::sync::Mutex::new(HashMap::new()),
        td: OnceLock::new(),
        #[cfg(target_os = "macos")]
        calls: Mutex::new(None),
    });
    let output = tokio::spawn(async move {
        let mut out = tokio::io::stdout();
        while let Some(value) = rx.recv().await {
            if out
                .write_all(format!("{value}\n").as_bytes())
                .await
                .is_err()
            {
                break;
            }
            let _ = out.flush().await;
        }
    });
    let saver = engine.clone();
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(std::time::Duration::from_secs(1)).await;
            saver.expire();
            let _ = saver.vault.lock().unwrap().save();
        }
    });
    let _ = tx.send(json!({"event":"ready","version":"0.10.0","protocol":1}));
    let mut lines = BufReader::new(tokio::io::stdin()).lines();
    while let Ok(Some(line)) = lines.next_line().await {
        let Ok(request) = serde_json::from_str::<Value>(&line) else {
            continue;
        };
        let id = request["id"].clone();
        let e = engine.clone();
        let out = tx.clone();
        tokio::spawn(async move {
            match e.request(request).await {
                Ok(Some(value)) => {
                    let _ = out.send(json!({"id":id,"ok":true,"result":value}));
                }
                Ok(None) => {}
                Err(error) => {
                    let _ = out.send(json!({"id":id,"ok":false,"error":error.to_string()}));
                }
            }
        });
    }
    let accounts = engine
        .sessions
        .lock()
        .await
        .keys()
        .cloned()
        .collect::<Vec<_>>();
    for account in accounts {
        engine.stop(&account).await;
    }
    let _ = engine.vault.lock().unwrap().save();
    output.abort();
    Ok(())
}
