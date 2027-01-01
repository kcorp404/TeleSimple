use crate::{Engine, b, child::RpcChild, n, now, s};
use anyhow::{Context, Result, bail};
use base64::{Engine as _, engine::general_purpose::STANDARD as B64};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    path::{Path, PathBuf},
    sync::Arc,
};
use tokio::sync::mpsc;
fn get(url: &str) -> Result<Vec<u8>> {
    if !url.starts_with("https://") {
        bail!("Runtime downloads require HTTPS")
    }
    Ok(ureq::get(url)
        .header("User-Agent", "TeleSimple/0.10")
        .call()?
        .body_mut()
        .with_config()
        .limit(512 * 1024 * 1024)
        .read_to_vec()?)
}
fn value(url: &str) -> Result<Value> {
    Ok(serde_json::from_slice(&get(url)?)?)
}
fn unpack(url: &str, sha: &str, dir: &Path) -> Result<()> {
    let bytes = get(url)?;
    let actual = format!("{:x}", Sha256::digest(&bytes));
    if sha.trim_start_matches("sha256:") != actual {
        bail!("Runtime download checksum mismatch")
    };
    std::fs::create_dir_all(dir)?;
    tar::Archive::new(flate2::read::GzDecoder::new(bytes.as_slice())).unpack(dir)?;
    Ok(())
}
fn find(root: &Path, name: &str) -> Option<PathBuf> {
    for e in std::fs::read_dir(root).ok()?.flatten() {
        let p = e.path();
        if p.file_name().is_some_and(|n| n == name) {
            return Some(p);
        }
        if p.is_dir() && !e.file_type().ok()?.is_symlink() {
            if let Some(p) = find(&p, name) {
                return Some(p);
            }
        }
    }
    None
}
fn install(root: &Path, engine: &Engine) -> Result<(PathBuf, PathBuf)> {
    std::fs::create_dir_all(root)?;
    let state = root.join("runtime.json");
    let cached = std::fs::read(&state)
        .ok()
        .and_then(|b| serde_json::from_slice::<Value>(&b).ok());
    let valid = cached.as_ref().filter(|s| {
        Path::new(s["java"].as_str().unwrap_or("")).is_file()
            && Path::new(s["lib"].as_str().unwrap_or("")).is_dir()
    });
    if let Some(s) = valid {
        if now() - n(s, "checked") < 86_400_000 {
            return Ok((
                s["java"].as_str().unwrap().into(),
                s["lib"].as_str().unwrap().into(),
            ));
        }
    }
    let attempt = (|| -> Result<(PathBuf, PathBuf)> {
        engine.progress("Checking Signal runtime updates…");
        let release = value("https://api.github.com/repos/AsamK/signal-cli/releases/latest")?;
        let version = s(&release, "tag_name").trim_start_matches('v');
        let name = format!("signal-cli-{version}.tar.gz");
        let asset = release["assets"]
            .as_array()
            .context("Invalid Signal release")?
            .iter()
            .find(|v| s(v, "name") == name)
            .context("Missing universal Signal release")?;
        let cli = root.join(format!("cli-{version}"));
        if !cli.is_dir() {
            engine.progress("Downloading and verifying signal-cli…");
            unpack(s(asset, "browser_download_url"), s(asset, "digest"), &cli)?;
        }
        let java = valid
            .map(|s| PathBuf::from(s["java"].as_str().unwrap()))
            .or_else(|| find(&root.join("java"), "java"));
        let java = if let Some(j) = java {
            j
        } else {
            engine.progress("Downloading and verifying Java 25 for macOS…");
            let arch = if cfg!(target_arch = "aarch64") {
                "aarch64"
            } else {
                "x64"
            };
            let assets = value(&format!(
                "https://api.adoptium.net/v3/assets/latest/25/hotspot?architecture={arch}&image_type=jre&os=mac&vendor=eclipse"
            ))?;
            let pkg = &assets[0]["binary"]["package"];
            let dir = root.join("java");
            unpack(s(pkg, "link"), s(pkg, "checksum"), &dir)?;
            find(&dir, "java").context("Java executable missing")?
        };
        let lib = find(&cli, "lib").context("Signal libraries missing")?;
        std::fs::write(
            &state,
            serde_json::to_vec(&json!({"java":java,"lib":lib,"version":version,"checked":now()}))?,
        )?;
        Ok((java, lib))
    })();
    match attempt {
        Ok(v) => Ok(v),
        Err(e) => {
            if let Some(s) = valid {
                engine.progress("Signal update unavailable; using the installed runtime");
                Ok((
                    s["java"].as_str().unwrap().into(),
                    s["lib"].as_str().unwrap().into(),
                ))
            } else {
                Err(e)
            }
        }
    }
}
pub async fn start(
    engine: Arc<Engine>,
    a: &str,
    folder: &Path,
) -> Result<(Arc<RpcChild>, mpsc::UnboundedReceiver<Value>)> {
    let e = engine.clone();
    let runtime = engine.root.join("signal-runtime");
    let (java, lib) = tokio::task::spawn_blocking(move || install(&runtime, &e)).await??;
    let mut cmd = tokio::process::Command::new(java);
    cmd.args([
        "-Xmx512m",
        "-XX:+UseSerialGC",
        "--enable-native-access=ALL-UNNAMED",
        "-cp",
    ])
    .arg(lib.join("*"))
    .arg("org.asamk.signal.Main")
    .arg("--data-dir")
    .arg(folder)
    .args(["-o", "json"]);
    // Multi-account RPC keeps provisioning and receiving on one private stdio connection.
    cmd.arg("jsonRpc");
    let (rpc, events) = RpcChild::start(cmd, true).await?;
    let number = engine
        .vault
        .lock()
        .unwrap()
        .state
        .accounts
        .get(a)
        .map(|v| s(v, "signal_account").to_string())
        .unwrap_or_default();
    let account = a.to_string();
    let r = rpc.clone();
    tokio::spawn(async move {
        let result=async{
   let mut number=number;
   if number.is_empty(){loop{let link=r.call("startLink",json!({})).await?;let uri=s(&link,"deviceLinkUri");engine.apply_linked(&account,json!({"t":"qr","code":uri}));match r.call("finishLink",json!({"deviceLinkUri":uri,"deviceName":"TeleSimple (Mac)"})).await{Ok(done)=>{number=if s(&done,"number").is_empty(){s(&done,"aci")}else{s(&done,"number")}.into();break},Err(e)=>{engine.progress(&format!("Signal link expired: {e}. Generating a fresh code…"));}}}
    let mut v=engine.vault.lock().unwrap();v.state.accounts.get_mut(&account).context("Account removed")?["signal_account"]=json!(number);v.dirty=true;v.save()?;
   }
   engine.apply_linked(&account,json!({"t":"connected","me":user(&number,""),"name":"Signal"}));
   let _=r.call("subscribeReceive",json!({"account":number})).await;let _=r.call("sendSyncRequest",json!({"account":number})).await;
   let contacts=r.call("listContacts",json!({"account":number,"detailed":true})).await?;
   for c in contacts.as_array().into_iter().flatten(){let jid=user(s(c,"number"),s(c,"uuid"));if !s(c,"uuid").is_empty()&&!s(c,"number").is_empty(){engine.apply_linked(&account,json!({"t":"lid_map","maps":[{"pn":jid,"lid":format!("{}@lid",s(c,"uuid"))}]}))}let name=if s(c,"name").is_empty(){format!("{} {}",s(&c["profile"],"givenName"),s(&c["profile"],"familyName"))}else{s(c,"name").into()};engine.apply_linked(&account,json!({"t":"contact","jid":jid,"full_name":name.trim()}));}
   if let Ok(groups)=call(&engine,&account,&r,"groups",json!({})).await{let mut groups=groups;groups["t"]=json!("groups");engine.apply_linked(&account,groups);}
   Ok::<_,anyhow::Error>(())
  }.await;
        if let Err(e) = result {
            engine.apply_linked(&account, json!({"t":"fatal","error":e.to_string()}));
        }
    });
    Ok((rpc, events))
}
fn user(number: &str, uuid: &str) -> String {
    if !number.is_empty() && number.starts_with('+') {
        format!(
            "{}@s.whatsapp.net",
            number
                .chars()
                .filter(|c| c.is_ascii_digit())
                .collect::<String>()
        )
    } else {
        format!("{}@lid", if uuid.is_empty() { number } else { uuid })
    }
}
fn address(j: &str) -> String {
    if j.ends_with("@s.whatsapp.net") {
        format!("+{}", j.split('@').next().unwrap_or(""))
    } else {
        j.trim_end_matches("@lid").into()
    }
}
fn target(chat: &str, mut args: Value) -> Value {
    if chat.ends_with("@g.us") {
        args["groupId"] = json!(chat.trim_end_matches("@g.us"))
    } else {
        args["recipient"] = json!([address(chat)])
    }
    args
}
fn ts(id: &str) -> i64 {
    id.split(':').next().unwrap_or("").parse().unwrap_or(0)
}
pub async fn call(e: &Engine, a: &str, c: &Arc<RpcChild>, cmd: &str, args: Value) -> Result<Value> {
    let account = e
        .vault
        .lock()
        .unwrap()
        .state
        .accounts
        .get(a)
        .map(|v| s(v, "signal_account").to_string())
        .context("Signal account missing")?;
    let chat = s(&args, "chat");
    let jid = s(&args, "jid");
    let mut params = json!({});
    let method = match cmd {
        "send_text" | "send_media" | "edit" | "forward" => {
            params = target(
                chat,
                json!({"message":if cmd=="send_text"||cmd=="edit"||cmd=="forward"{s(&args,"text")}else{s(&args,"caption")}}),
            );
            if cmd == "send_media" {
                params["attachments"] = json!([s(&args, "path")]);
                params["voiceNote"] = json!(s(&args, "kind") == "voice")
            }
            if cmd == "forward" && s(&args, "blob").starts_with("file:") {
                params["attachments"] = json!([s(&args, "blob").trim_start_matches("file:")]);
            }
            if cmd == "edit" {
                params["editTimestamp"] = json!(ts(s(&args, "target")))
            }
            if !s(&args, "reply_to").is_empty() {
                params["quoteTimestamp"] = json!(ts(s(&args, "reply_to")));
                params["quoteAuthor"] = json!(address(s(&args, "reply_sender")));
                params["quoteMessage"] = args["reply_text"].clone();
            }
            "send"
        }
        "revoke" => {
            params = target(chat, json!({"targetTimestamp":ts(s(&args,"target"))}));
            "remoteDelete"
        }
        "react" => {
            let me = e
                .vault
                .lock()
                .unwrap()
                .state
                .profiles
                .get(a)
                .map(|p| s(p, "jid").to_string())
                .unwrap_or_default();
            params = target(
                chat,
                json!({"emoji":if s(&args,"emoji").is_empty(){s(&args,"old_emoji")}else{s(&args,"emoji")},"targetAuthor":address(if b(&args,"from_me"){&me}else if s(&args,"sender").is_empty(){chat}else{s(&args,"sender")}),"targetTimestamp":ts(s(&args,"target")),"remove":s(&args,"emoji").is_empty()}),
            );
            "sendReaction"
        }
        "mark_read" => {
            params = json!({"recipient":address(if s(&args,"sender").is_empty(){chat}else{s(&args,"sender")}),"targetTimestamps":args["ids"].as_array().into_iter().flatten().filter_map(|id|id.as_str().map(ts)).collect::<Vec<_>>(),"type":"read"});
            "sendReceipt"
        }
        "typing" => {
            params = target(chat, json!({"stop":!b(&args,"on")}));
            "sendTyping"
        }
        "set_name" => {
            params = json!({"givenName":s(&args,"name")});
            "updateProfile"
        }
        "set_about" => {
            params = json!({"about":s(&args,"text")});
            "updateProfile"
        }
        "set_photo" => {
            params = json!({"avatar":s(&args,"path")});
            "updateProfile"
        }
        "groups" | "group_info" => {
            params = json!({"detailed":true});
            if cmd == "group_info" {
                params["groupId"] = json!(jid.trim_end_matches("@g.us"))
            }
            "listGroups"
        }
        "create_group" => {
            params = json!({"name":s(&args,"subject"),"members":args["participants"].as_array().into_iter().flatten().filter_map(|v|v.as_str().map(address)).collect::<Vec<_>>()});
            "updateGroup"
        }
        "set_subject" => {
            params = json!({"groupId":jid.trim_end_matches("@g.us"),"name":s(&args,"subject")});
            "updateGroup"
        }
        "leave_group" => {
            params = json!({"groupId":jid.trim_end_matches("@g.us")});
            "quitGroup"
        }
        "block" | "unblock" => {
            params = target(jid, json!({}));
            cmd
        }
        "blocklist" => {
            params = json!({"blocked":true});
            "listContacts"
        }
        "download" => {
            let source = s(&args, "blob");
            let path = s(&args, "path");
            if let Some(source) = source.strip_prefix("file:") {
                std::fs::copy(source, path)?;
            } else {
                params = target(chat, json!({"id":source,"account":account}));
                let result = c.call("getAttachment", params).await?;
                let data = if result.is_string() {
                    result.as_str().unwrap_or("")
                } else {
                    s(&result, "data")
                };
                std::fs::write(path, B64.decode(data)?)?;
            }
            return Ok(json!({"path":path,"size":std::fs::metadata(path)?.len()}));
        }
        "avatar" => {
            params = if jid.ends_with("@g.us") {
                json!({"groupId":jid.trim_end_matches("@g.us")})
            } else {
                json!({"contact":address(jid)})
            };
            "getAvatar"
        }
        "presence" | "subscribe" | "pin" | "unpin" | "mute" | "unmute" | "archive"
        | "unarchive" | "mark_chat_read" | "delete_chat" | "clear_chat" | "delete_for_me"
        | "reconnect" | "logout" => return Ok(json!({})),
        _ => bail!("{cmd} is not supported by Signal linked devices"),
    };
    if method == "send" {
        if !s(&args, "link_url").is_empty() {
            params["previewUrl"] = args["link_url"].clone();
            params["previewTitle"] = args["link_title"].clone();
        }
        let ft = crate::model::markup(s(&params, "message"));
        params["message"] = ft["text"].clone();
        let styles = ft["entities"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|e| {
                let style = match s(&e["type"], "@type") {
                    "textEntityTypeBold" => "BOLD",
                    "textEntityTypeItalic" => "ITALIC",
                    "textEntityTypeStrikethrough" => "STRIKETHROUGH",
                    "textEntityTypeCode" | "textEntityTypePre" => "MONOSPACE",
                    _ => return None,
                };
                Some(json!({"start":n(e,"offset"),"length":n(e,"length"),"style":style}))
            })
            .collect::<Vec<_>>();
        if !styles.is_empty() {
            params["textStyles"] = json!(styles)
        }
    }
    params["account"] = json!(account);
    let result = c.call(method, params).await?;
    if ["send_text", "send_media", "edit", "forward"].contains(&cmd) {
        return Ok(
            json!({"message_id":n(&result,"timestamp").to_string(),"blob":if cmd=="send_media"{format!("file:{}",s(&args,"path"))}else{String::new()}}),
        );
    }
    if cmd == "create_group" {
        return Ok(
            json!({"jid":format!("{}@g.us",s(&result,"groupId")),"subject":s(&args,"subject")}),
        );
    }
    if cmd == "groups" || cmd == "group_info" {
        let gs=result.as_array().into_iter().flatten().filter(|g|g["isMember"]!=false).map(|g|json!({"jid":format!("{}@g.us",s(g,"id")),"subject":s(g,"name"),"description":s(g,"description"),"participants":g["members"].as_array().into_iter().flatten().map(|m|json!({"jid":if m.is_string(){user(m.as_str().unwrap(),"")}else{user(s(m,"number"),s(m,"uuid"))},"admin":g["admins"].as_array().is_some_and(|a|a.contains(m))})).collect::<Vec<_>>()})).collect::<Vec<_>>();
        return Ok(if cmd == "groups" {
            json!({"groups":gs})
        } else {
            gs.first().cloned().context("Group unavailable")?
        });
    }
    if cmd == "blocklist" {
        return Ok(
            json!({"jids":result.as_array().into_iter().flatten().map(|c|user(s(c,"number"),s(c,"uuid"))).collect::<Vec<_>>()}),
        );
    }
    if cmd == "avatar" {
        std::fs::write(s(&args, "path"), B64.decode(s(&result, "data"))?)?;
        return Ok(json!({"path":s(&args,"path")}));
    }
    Ok(result)
}
pub async fn receive(e: &Arc<Engine>, a: &str, _rpc: &Arc<RpcChild>, event: Value) {
    if s(&event, "t") == "disconnected" {
        e.apply_linked(a, event);
        return;
    }
    let params = if event["params"]["result"].is_object() {
        &event["params"]["result"]
    } else {
        &event["params"]
    };
    let env = &params["envelope"];
    if !env.is_object() {
        return;
    }
    let sender = user(
        s(env, "sourceNumber"),
        if s(env, "sourceUuid").is_empty() {
            s(env, "source")
        } else {
            s(env, "sourceUuid")
        },
    );
    let me = e
        .vault
        .lock()
        .unwrap()
        .state
        .profiles
        .get(a)
        .map(|p| s(p, "jid").to_string())
        .unwrap_or_default();
    let sync = &env["syncMessage"];
    let sent = &sync["sentMessage"];
    let outgoing = sent.is_object();
    let data = if outgoing { sent } else { &env["dataMessage"] };
    let chat = if !s(&data["groupInfo"], "groupId").is_empty() {
        format!("{}@g.us", s(&data["groupInfo"], "groupId"))
    } else if outgoing {
        user(
            s(sent, "destinationNumber"),
            if s(sent, "destinationUuid").is_empty() {
                s(sent, "destination")
            } else {
                s(sent, "destinationUuid")
            },
        )
    } else {
        sender.clone()
    };
    if data.is_object() {
        on_data(
            e,
            a,
            data,
            &chat,
            if outgoing { &me } else { &sender },
            outgoing,
            s(env, "sourceName"),
        );
    }
    let edit = if outgoing {
        &sent["editMessage"]
    } else {
        &env["editMessage"]
    };
    if edit.is_object() {
        e.apply_linked(a,json!({"t":"msg","kind":"edit","chat":chat,"target":n(edit,"targetSentTimestamp").to_string(),"text":s(&edit["dataMessage"],"message"),"ts":n(env,"timestamp")/1000}));
    }
    let receipt = &env["receiptMessage"];
    if receipt.is_object() {
        e.apply_linked(a,json!({"t":"receipt","chat":sender,"sender":sender,"type":if b(receipt,"isRead"){"read"}else{"delivered"},"ids":receipt["timestamps"].as_array().into_iter().flatten().map(|v|v.to_string()).collect::<Vec<_>>()}));
    }
    for read in sync["readMessages"].as_array().into_iter().flatten() {
        let source = user(s(read, "senderNumber"), s(read, "senderUuid"));
        e.apply_linked(a,json!({"t":"receipt","chat":source,"from_me":true,"type":"readself","ids":[n(read,"timestamp").to_string()]}));
    }
    if env["typingMessage"].is_object() {
        e.apply_linked(a,json!({"t":"typing","chat":if s(&env["typingMessage"],"groupId").is_empty(){sender.clone()}else{format!("{}@g.us",s(&env["typingMessage"],"groupId"))},"sender":sender,"state":if s(&env["typingMessage"],"action")=="STARTED"{"composing"}else{"paused"}}));
    }
}
fn on_data(e: &Engine, a: &str, d: &Value, chat: &str, sender: &str, outgoing: bool, name: &str) {
    let stamp = n(d, "timestamp");
    if stamp == 0 {
        return;
    }
    let mut base = json!({"t":"msg","chat":chat,"sender":sender,"from_me":outgoing,"id":stamp.to_string(),"ts":stamp/1000,"push_name":name,"text":s(d,"message"),"kind":"text","expiration":n(d,"expiresInSeconds"),"reply_to":if n(&d["quote"],"id")>0{n(&d["quote"],"id").to_string()}else{String::new()}});
    let entities=d["textStyles"].as_array().into_iter().flatten().filter_map(|v|{let kind=match s(v,"style"){"BOLD"=>"Bold","ITALIC"=>"Italic","STRIKETHROUGH"=>"Strikethrough","MONOSPACE"=>"Code",_=>return None};Some(json!({"@type":"textEntity","offset":n(v,"start"),"length":n(v,"length"),"type":{"@type":format!("textEntityType{kind}")}}))}).collect::<Vec<_>>();
    base["_formatted"] = json!({"@type":"formattedText","text":s(d,"message"),"entities":entities});
    for (field, kind, target) in [
        ("reaction", "reaction", "targetSentTimestamp"),
        ("remoteDelete", "revoke", "targetTimestamp"),
    ] {
        if d[field].is_object() {
            base["kind"] = json!(kind);
            base["target"] = json!(n(&d[field], target).to_string());
            base["emoji"] = json!(if b(&d[field], "isRemove") {
                ""
            } else {
                s(&d[field], "emoji")
            });
            base["timestamp_ms"] = json!(stamp);
            e.apply_linked(a, base);
            return;
        }
    }
    let attachments = d["attachments"].as_array().cloned().unwrap_or_default();
    if attachments.is_empty() {
        if !s(d, "message").is_empty() {
            e.apply_linked(a, base)
        }
        return;
    }
    for (i, att) in attachments.iter().enumerate() {
        let mut m = base.clone();
        if i > 0 {
            m["id"] = json!(format!("{stamp}:{i}"))
        }
        let mime = s(att, "contentType");
        let kind = if b(att, "voiceNote") || b(att, "isVoiceNote") {
            "voice"
        } else if mime.starts_with("image/") {
            if mime == "image/webp" {
                "sticker"
            } else {
                "image"
            }
        } else if mime.starts_with("video/") {
            "video"
        } else if mime.starts_with("audio/") {
            "audio"
        } else {
            "document"
        };
        m["kind"] = json!(kind);
        m["mime"] = json!(mime);
        m["caption"] = json!(s(d, "message"));
        m["file_name"] = att["filename"].clone();
        m["size"] = att["size"].clone();
        let folder = e.root.join("accounts").join(a).join("attachments");
        let path = if !s(att, "file").is_empty() {
            PathBuf::from(s(att, "file"))
        } else {
            folder.join(s(att, "id"))
        };
        if path.is_file() {
            m["_local"] = json!(path);
            m["blob"] = json!(format!("file:{}", path.display()))
        } else {
            m["blob"] = att["id"].clone()
        }
        e.apply_linked(a, m);
    }
}
