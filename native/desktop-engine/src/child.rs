use anyhow::{Context, Result, bail};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
};
use tokio::{
    io::{AsyncBufReadExt, AsyncWriteExt, BufReader},
    process::{Child, ChildStdin, Command},
    sync::{Mutex, mpsc, oneshot},
};

pub struct RpcChild {
    input: Mutex<Option<ChildStdin>>,
    child: Mutex<Child>,
    next: AtomicU64,
    pending: Arc<Mutex<HashMap<u64, oneshot::Sender<Value>>>>,
    signal: bool,
}
impl RpcChild {
    pub async fn start(
        mut cmd: Command,
        signal: bool,
    ) -> Result<(Arc<Self>, mpsc::UnboundedReceiver<Value>)> {
        use std::process::Stdio;
        cmd.stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .kill_on_drop(true);
        let mut child = cmd.spawn()?;
        let input = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let pending = Arc::new(Mutex::new(HashMap::<u64, oneshot::Sender<Value>>::new()));
        let p = pending.clone();
        let (tx, rx) = mpsc::unbounded_channel();
        tokio::spawn(async move {
            let mut lines = BufReader::new(output).lines();
            while let Ok(Some(line)) = lines.next_line().await {
                let Ok(v) = serde_json::from_str::<Value>(&line) else {
                    continue;
                };
                if let Some(id) = v["id"].as_u64() {
                    if let Some(waiter) = p.lock().await.remove(&id) {
                        let _ = waiter.send(v);
                        continue;
                    }
                }
                let _ = tx.send(v);
            }
            p.lock().await.clear();
            let _ = tx.send(json!({"t":"disconnected","error":"The messaging helper stopped"}));
        });
        Ok((
            Arc::new(Self {
                input: Mutex::new(Some(input)),
                child: Mutex::new(child),
                next: AtomicU64::new(1),
                pending,
                signal,
            }),
            rx,
        ))
    }
    pub async fn call(&self, name: &str, args: Value) -> Result<Value> {
        let id = self.next.fetch_add(1, Ordering::Relaxed);
        let (tx, rx) = oneshot::channel();
        self.pending.lock().await.insert(id, tx);
        let mut payload = if self.signal {
            json!({"jsonrpc":"2.0","id":id,"method":name,"params":args})
        } else {
            let mut p = args;
            p["id"] = json!(id);
            p["cmd"] = json!(name);
            p
        };
        if !payload.is_object() {
            payload = json!({"id":id,"cmd":name})
        }
        let sent = async {
            let mut guard = self.input.lock().await;
            let input = guard.as_mut().context("The messaging helper stopped")?;
            input.write_all(format!("{payload}\n").as_bytes()).await?;
            input.flush().await?;
            Ok::<_, anyhow::Error>(())
        }
        .await;
        if let Err(error) = sent {
            self.pending.lock().await.remove(&id);
            return Err(error);
        }
        let answer = match tokio::time::timeout(std::time::Duration::from_secs(900), rx).await {
            Ok(Ok(v)) => v,
            _ => {
                self.pending.lock().await.remove(&id);
                bail!("Messaging request timed out or the helper stopped")
            }
        };
        if self.signal {
            if !answer["error"].is_null() {
                bail!(
                    "{}",
                    answer["error"]["message"]
                        .as_str()
                        .unwrap_or("Signal request failed")
                )
            }
            Ok(answer["result"].clone())
        } else {
            if answer["ok"] != true {
                bail!(
                    "{}",
                    answer["error"]
                        .as_str()
                        .unwrap_or("WhatsApp request failed")
                )
            }
            Ok(answer["data"].clone())
        }
    }
    pub async fn stop(&self) {
        drop(self.input.lock().await.take());
        let mut child = self.child.lock().await;
        if tokio::time::timeout(std::time::Duration::from_secs(5), child.wait())
            .await
            .is_err()
        {
            let _ = child.kill().await;
        }
    }
}
