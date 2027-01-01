//! Protocol adapters expose the same TDLib-shaped objects as Telegram. The raw network ID is
//! retained separately: edits, reactions, sent echoes and downloads always address that ID.
use crate::{Engine, b, child::RpcChild, model::*, n, now, s, signal};
use anyhow::{Context, Result, bail};
use serde_json::{Value, json};
use std::sync::Arc;
fn array(v: &Value, k: &str) -> Vec<Value> {
    v[k].as_array().cloned().unwrap_or_default()
}
impl Engine {
    fn canonical(&self, a: &str, j: &str) -> String {
        self.vault
            .lock()
            .unwrap()
            .state
            .aliases
            .get(a)
            .and_then(|m| m.get(j))
            .cloned()
            .unwrap_or(j.into())
    }
    fn jid(&self, a: &str, c: i64) -> Result<String> {
        self.vault
            .lock()
            .unwrap()
            .state
            .chats
            .get(a)
            .and_then(|cs| cs.keys().find(|j| chat_id(j) == c))
            .cloned()
            .context("Chat is not loaded")
    }
    fn messages(&self, a: &str, j: &str) -> Vec<Value> {
        self.vault
            .lock()
            .unwrap()
            .state
            .messages
            .get(a)
            .and_then(|m| m.get(j))
            .cloned()
            .unwrap_or_default()
    }
    fn raw_message(&self, a: &str, j: &str, m: i64) -> Result<Value> {
        self.messages(a, j)
            .into_iter()
            .find(|v| n(v, "_id") == m)
            .context("Message is not available locally")
    }
    fn chat_value(&self, a: &str, j: &str) -> Value {
        let v = self.vault.lock().unwrap();
        let c = v
            .state
            .chats
            .get(a)
            .and_then(|cs| cs.get(j))
            .cloned()
            .unwrap_or(json!({}));
        let ms = v
            .state
            .messages
            .get(a)
            .and_then(|m| m.get(j))
            .map(Vec::as_slice)
            .unwrap_or_default();
        chat(j, &c, ms)
    }
    fn publish_chat(&self, a: &str, j: &str) {
        self.emit(
            a,
            json!({"@type":"updateNewChat","chat":self.chat_value(a,j)}),
        );
    }
    pub fn replay(&self, a: &str) {
        let chats = self
            .vault
            .lock()
            .unwrap()
            .state
            .chats
            .get(a)
            .cloned()
            .unwrap_or_default();
        for j in chats.keys() {
            self.publish_chat(a, j)
        }
    }
    fn update_chat(&self, a: &str, j: &str, fields: Value) {
        let mut v = self.vault.lock().unwrap();
        let c = v
            .state
            .chats
            .entry(a.into())
            .or_default()
            .entry(j.into())
            .or_insert(json!({}));
        // Recheck under the write lock. An outbound request can finish after a newer phone action.
        if fields.get("mute_end").is_some() && n(c, "_mute_stamp") > n(&fields, "_mute_stamp") {
            if fields.get("_mute_stamp").is_some() {
                return;
            }
        }
        if let Some(o) = fields.as_object() {
            for (k, value) in o {
                if k == "mute_end" && n(c, "_mute_stamp") > n(&fields, "_mute_stamp") {
                    continue;
                }
                if k == "name" && value.as_str() == Some("") && !s(c, "name").is_empty() {
                    continue;
                }
                c[k] = value.clone()
            }
        }
        v.dirty = true;
        drop(v);
        self.publish_chat(a, j);
    }
    fn update_contact(&self, a: &str, j: &str, name: &str, saved: bool) {
        let mut v = self.vault.lock().unwrap();
        let c = v
            .state
            .chats
            .entry(a.into())
            .or_default()
            .entry(j.into())
            .or_insert(json!({"_contact_only":true}));
        if !name.is_empty() {
            c["name"] = json!(name);
            if saved {
                c["_saved_name"] = json!(name)
            }
        }
        v.dirty = true;
        drop(v);
        self.publish_chat(a, j);
    }
    pub fn expire(&self) {
        let mut changed = vec![];
        let mut deleted = vec![];
        let mut v = self.vault.lock().unwrap();
        let time = now() / 1000;
        for (a, chats) in v.state.chats.iter_mut() {
            for (j, c) in chats.iter_mut() {
                let until = n(c, "mute_end");
                if until > 0 && until < i32::MAX as i64 && until <= time {
                    c["mute_end"] = json!(0);
                    changed.push((a.clone(), j.clone()));
                }
            }
        }
        for (a, chats) in v.state.messages.iter_mut() {
            for (j, ms) in chats {
                let ids = ms
                    .iter()
                    .filter(|m| {
                        n(m, "expiration") > 0
                            && n(m, "ts") > 0
                            && n(m, "ts") + n(m, "expiration") <= time
                    })
                    .map(|m| n(m, "_id"))
                    .collect::<Vec<_>>();
                if !ids.is_empty() {
                    ms.retain(|m| !ids.contains(&n(m, "_id")));
                    deleted.push((a.clone(), j.clone(), ids));
                }
            }
        }
        if !changed.is_empty() || !deleted.is_empty() {
            v.dirty = true
        }
        drop(v);
        for (a, j) in changed {
            self.publish_chat(&a, &j)
        }
        for (a, j, ids) in deleted {
            self.emit(
                &a,
                json!({"@type":"updateDeleteMessages","chat_id":chat_id(&j),"message_ids":ids}),
            );
            self.publish_chat(&a, &j)
        }
    }
    fn merge_alias(&self, a: &str, old: &str, new: &str) {
        if old.is_empty() || new.is_empty() || old == new {
            return;
        }
        let mut v = self.vault.lock().unwrap();
        let aliases = v.state.aliases.entry(a.into()).or_default();
        if aliases.get(old).is_some_and(|existing| existing == new) {
            return;
        }
        aliases.insert(old.into(), new.into());
        let chats = v.state.chats.entry(a.into()).or_default();
        let had_chat = chats.contains_key(old);
        if let Some(c) = chats.remove(old) {
            let dest = chats.entry(new.into()).or_insert(json!({}));
            if n(&c, "_mute_stamp") > n(dest, "_mute_stamp")
                || (n(dest, "_mute_stamp") == 0
                    && n(dest, "mute_end") == 0
                    && n(&c, "mute_end") != 0)
            {
                dest["mute_end"] = c["mute_end"].clone();
                dest["_mute_stamp"] = c["_mute_stamp"].clone();
            }
            if !b(&c, "_contact_only") {
                dest["_contact_only"] = json!(false);
            }
            for (k, value) in c.as_object().into_iter().flatten() {
                if dest[k].is_null() {
                    dest[k] = value.clone()
                }
            }
        }
        let ms = v.state.messages.entry(a.into()).or_default();
        if let Some(messages) = ms.remove(old) {
            let dest = ms.entry(new.into()).or_default();
            for mut m in messages {
                m["chat"] = json!(new);
                merge_message(dest, m)
            }
        }
        for messages in ms.values_mut() {
            for m in messages {
                if s(m, "sender") == old {
                    m["sender"] = json!(new)
                }
                if let Some(reactions) = m["_reactions"].as_object_mut() {
                    if let Some(r) = reactions.remove(old) {
                        if reactions.get(new).is_none_or(|existing| {
                            existing["timestamp_ms"].as_i64().unwrap_or(0) <= n(&r, "timestamp_ms")
                        }) {
                            reactions.insert(new.into(), r);
                        }
                    }
                }
            }
        }
        // A target may already be stored under the phone number when its LID is resolved.
        let loaded: std::collections::HashSet<_> = ms
            .get(new)
            .into_iter()
            .flatten()
            .map(|m| format!("{new}\n{}", s(m, "id")))
            .collect();
        let pending = v.state.pending.entry(a.into()).or_default();
        for key in pending.keys().cloned().collect::<Vec<_>>() {
            if let Some(suffix) = key.strip_prefix(&format!("{old}\n")) {
                let target = format!("{new}\n{suffix}");
                let entries = pending.remove(&key).unwrap_or_default();
                pending.entry(target).or_default().extend(entries);
            }
        }
        for entries in pending.values_mut() {
            for e in entries {
                if s(e, "sender") == old {
                    e["sender"] = json!(new)
                }
            }
        }
        let ready: Vec<_> = loaded
            .into_iter()
            .filter_map(|key| pending.remove(&key))
            .flatten()
            .collect();
        v.dirty = true;
        drop(v);
        if had_chat {
            self.emit(
                a,
                json!({"@type":"updateDeleteChat","chat_id":chat_id(old)}),
            );
            self.publish_chat(a, new);
        }
        for mut event in ready {
            event["chat"] = json!(new);
            self.apply_linked(a, event);
        }
    }
    fn import_history(&self, a: &str, mut chunk: Value) {
        self.merge_alias(a, s(&chunk, "lid"), s(&chunk, "pn"));
        let j = self.canonical(a, s(&chunk, "jid"));
        if j.is_empty() || j.ends_with("@broadcast") || j.ends_with("@newsletter") {
            return;
        }
        let mut messages = chunk["messages"].take();
        // On-demand history describes the past, not the current chat settings. Other
        // chunks encode absent protobuf options as null, including the mute expiry.
        let older = s(&chunk, "sync_type")
            .replace('_', "")
            .to_ascii_lowercase()
            .contains("ondemand");
        if !older {
            let mut fields = json!({"_contact_only":false});
            for key in [
                "name",
                "description",
                "ts",
                "unread",
                "marked_unread",
                "archived",
                "read_only",
                "ephemeral",
                "mute_end",
            ] {
                if !chunk[key].is_null() {
                    fields[key] = chunk[key].take();
                }
            }
            if !chunk["pinned"].is_null() {
                fields["pinned"] = json!(b(&chunk, "pinned") || n(&chunk, "pinned") > 0);
            }
            if n(&fields, "mute_end") > 10_000_000_000 {
                fields["mute_end"] = json!(n(&fields, "mute_end") / 1000);
            }
            self.update_chat(a, &j, fields);
        }
        if let Some(rows) = messages.as_array_mut() {
            for row in rows.iter_mut().filter(|row| row.is_object()) {
                row["chat"] = json!(j);
                row["_history"] = json!(true);
                row["t"] = json!("msg");
                self.apply_linked(a, row.take());
            }
            if !rows.is_empty() {
                self.publish_chat(a, &j);
            }
        }
    }
    pub fn apply_linked(&self, a: &str, e: Value) {
        match s(&e,"t") {
   "qr"|"pair_code"=>self.emit(a,json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateWaitOtherDeviceConfirmation","link":s(&e,"code"),"is_pairing_code":s(&e,"t")=="pair_code"}})),
   "connected"=>{let mut v=self.vault.lock().unwrap();let profile=v.state.profiles.entry(a.into()).or_insert(json!({}));profile["jid"]=e["me"].clone();profile["name"]=e["name"].clone();if let Some(account)=v.state.accounts.get_mut(a){account["name"]=e["name"].clone();account["me"]=e["me"].clone();}v.dirty=true;drop(v);self.emit(a,json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateReady"}}));self.emit(a,json!({"@type":"updateConnectionState","state":{"@type":"connectionStateReady"}}));},
   "disconnected"|"replaced"=>self.emit(a,json!({"@type":"updateConnectionState","state":{"@type":"connectionStateConnecting"},"detail":if s(&e,"t")=="replaced"{"Another WhatsApp client took over this session"}else{s(&e,"error")}})),
   "logged_out"=>self.emit(a,json!({"@type":"updateAuthorizationState","authorization_state":{"@type":"authorizationStateClosed"}})),
   "fatal"|"pair_error"|"outdated"|"banned"=>self.emit(a,json!({"@type":"error","message":if s(&e,"error").is_empty(){s(&e,"t")}else{s(&e,"error")}})),
   "chat"=>self.import_history(a,e),
   "msg"=>{
    let j=self.canonical(a,s(&e,"chat"));if j.is_empty(){return}
    let mut e=e.clone();e["chat"]=json!(j);let mut sender=self.canonical(a,s(&e,"sender"));if sender.is_empty()&&b(&e,"from_me"){sender=self.vault.lock().unwrap().state.profiles.get(a).map(|p|s(p,"jid").to_string()).unwrap_or_default()}e["sender"]=json!(sender);
    let kind=s(&e,"kind").to_string();
    if matches!(kind.as_str(),"reaction"|"edit"|"revoke"|"poll_vote") {
        if s(&e,"target").is_empty(){return}
    } else if kind!="ephemeral" && s(&e,"id").is_empty(){return}
    let mut v=self.vault.lock().unwrap();
    v.state.chats.entry(a.into()).or_default().entry(j.clone()).or_insert(json!({"name":s(&e,"push_name")}))["_contact_only"]=json!(false);
    if kind=="reaction"||kind=="edit"||kind=="revoke"||kind=="poll_vote"{
     let target=s(&e,"target").to_string();let ms=v.state.messages.entry(a.into()).or_default().entry(j.clone()).or_default();
     if let Some(m)=ms.iter_mut().find(|m|s(m,"id")==target){
      if kind=="poll_vote"{poll_vote(m,&e,&sender)}else if kind=="reaction"{reaction(m,&e,&sender)}else if kind=="edit"{edit_message(m,&e);}else{m["kind"]=json!("revoke")}
      let update=message(m);v.dirty=true;drop(v);self.emit(a,json!({"@type":"updateLinkedMessage","message":update}));
     }else{v.state.pending.entry(a.into()).or_default().entry(format!("{j}\n{target}")).or_default().push(e.clone());v.dirty=true;drop(v)}
    }else if kind=="ephemeral"{drop(v);self.update_chat(a,&j,json!({"ephemeral":n(&e,"expiration")}));}
    else{
     let key=format!("{j}\n{}",s(&e,"id"));let pending=v.state.pending.entry(a.into()).or_default().remove(&key).unwrap_or_default();let state=&mut v.state;
     let aliases=state.aliases.get(a);
     let ms=state.messages.entry(a.into()).or_default().entry(j.clone()).or_default();
     let existed=ms.iter().any(|m|s(m,"id")==s(&e,"id"));let rawid=s(&e,"id").to_string();let embedded=array(&e,"reactions");
     merge_message(ms,e.clone());let m=ms.iter_mut().find(|m|s(m,"id")==rawid).unwrap();
     for r in embedded.iter().chain(pending.iter()){let who=if b(r,"from_me"){"self"}else{aliases.and_then(|map|map.get(s(r,"sender"))).map(String::as_str).unwrap_or(s(r,"sender"))};match s(r,"kind"){"edit"=>{edit_message(m,r)},"revoke"=>m["kind"]=json!("revoke"),"poll_vote"=>poll_vote(m,r,who),_=>reaction(m,r,who)}}
     let update=message(m);if !existed&&!b(&e,"from_me")&&!b(&e,"_history")&&s(&e,"t")=="msg" {let c=v.state.chats.get_mut(a).unwrap().get_mut(&j).unwrap();c["unread"]=json!(n(c,"unread")+1)}
     v.dirty=true;drop(v);self.emit(a,json!({"@type":if existed {"updateLinkedMessage"}else{"updateNewMessage"},"message":update}));
    }if !b(&e,"_history") || kind=="call" {self.publish_chat(a,&j);}if kind=="poll_vote"||kind=="poll"{let _=self.out.send(json!({"event":"pollChanged","account":a,"chat_id":chat_id(&j),"message_id":if kind=="poll"{id(s(&e,"id"))}else{id(s(&e,"target"))}}));}
   },
   "mute"=>{let j=self.canonical(a,s(&e,"jid"));let stamp=n(&e,"timestamp_ms");let old=self.vault.lock().unwrap().state.chats.get(a).and_then(|cs|cs.get(&j)).map(|c|n(c,"_mute_stamp")).unwrap_or(0);if stamp>=old{let end=if !b(&e,"muted"){0}else if n(&e,"until")==0{i32::MAX as i64}else{let until=n(&e,"until");if until>10_000_000_000{until/1000}else{until}};self.update_chat(a,&j,json!({"mute_end":end,"_mute_stamp":stamp.max(1)}));}},
   "pin"|"archive"|"chat_read"=>{let j=self.canonical(a,s(&e,"jid"));let fields=match s(&e,"t"){"pin"=>json!({"pinned":b(&e,"pinned")}),"archive"=>json!({"archived":b(&e,"archived")}),_=>json!({"unread":if b(&e,"read"){0}else{1},"marked_unread":!b(&e,"read")})};self.update_chat(a,&j,fields)},
   "chat_deleted"|"chat_cleared"=>{let j=self.canonical(a,s(&e,"jid"));let mut v=self.vault.lock().unwrap();let ids=v.state.messages.entry(a.into()).or_default().remove(&j).unwrap_or_default().iter().map(|m|n(m,"_id")).collect::<Vec<_>>();if s(&e,"t")=="chat_deleted"{v.state.chats.entry(a.into()).or_default().remove(&j);}else if let Some(c)=v.state.chats.entry(a.into()).or_default().get_mut(&j){c["unread"]=json!(0)}v.dirty=true;drop(v);self.emit(a,json!({"@type":"updateDeleteMessages","chat_id":chat_id(&j),"message_ids":ids}));if s(&e,"t")=="chat_deleted"{self.emit(a,json!({"@type":"updateDeleteChat","chat_id":chat_id(&j)}));}else{self.publish_chat(a,&j)}},
   "lid_map"=>for m in array(&e,"maps"){self.merge_alias(a,s(&m,"lid"),s(&m,"pn"))},
   "number_changed"=>self.merge_alias(a,s(&e,"old"),s(&e,"new")),
   "pushnames"=>for m in array(&e,"names"){self.update_contact(a,&self.canonical(a,s(&m,"jid")),s(&m,"name"),false)},
   "contact"=>self.update_contact(a,&self.canonical(a,s(&e,"jid")),s(&e,"full_name"),true),
   "typing"=>self.emit(a,json!({"@type":"updateChatAction","chat_id":chat_id(&self.canonical(a,s(&e,"chat"))),"sender_id":{"@type":"messageSenderUser","user_id":id(s(&e,"sender"))},"action":{"@type":if s(&e,"state")=="composing"{"chatActionTyping"}else{"chatActionCancel"}}})),
   "receipt"=>{
    let j=self.canonical(a,s(&e,"chat"));let typ=s(&e,"type");
    if typ.starts_with("readself")||(b(&e,"from_me")&&typ.starts_with("read")){self.update_chat(a,&j,json!({"unread":0,"marked_unread":false}));}
    else if ["delivered","read","played"].contains(&typ){let ids=array(&e,"ids");let mut v=self.vault.lock().unwrap();let mut changed=vec![];
     if let Some(ms)=v.state.messages.get_mut(a).and_then(|m|m.get_mut(&j)){for m in ms.iter_mut().filter(|m|ids.iter().any(|i|i.as_str()==Some(s(m,"id")))){let old=s(m,"_receipt");if (old=="read"||old=="played")&&typ=="delivered"{continue}m["_receipt"]=json!(typ);changed.push(message(m));}}
     v.dirty=true;drop(v);for m in changed{self.emit(a,json!({"@type":"updateLinkedMessage","message":m}));}
    }
   },
   "presence"=>self.emit(a,json!({"@type":"updateUserStatus","user_id":id(s(&e,"jid")),"status":{"@type":if s(&e,"status")=="available"{"userStatusOnline"}else{"userStatusOffline"},"was_online":n(&e,"last_seen")}})),
   "self_name"=>{let mut v=self.vault.lock().unwrap();v.state.profiles.entry(a.into()).or_insert(json!({}))["name"]=e["name"].clone();v.dirty=true;},
   "groups"=>{for group in array(&e,"groups"){self.update_chat(a,&self.canonical(a,s(&group,"jid")),json!({"name":s(&group,"subject"),"description":s(&group,"description")}));}},
   "group_changed"=>{let _=self.out.send(json!({"event":"groupChanged","account":a,"chat_id":chat_id(&self.canonical(a,s(&e,"jid")))}));},
   "call"|"call_log"=>{let calls=if s(&e,"t")=="call_log"{array(&e,"calls")}else{vec![e.clone()]};for c in calls{let j=if !s(&c,"group").is_empty(){s(&c,"group")}else if !s(&c,"creator").is_empty(){s(&c,"creator")}else{s(&c,"from")};if !j.is_empty(){self.apply_linked(a,json!({"t":"msg","chat":j,"id":format!("call:{}",s(&c,"call_id")),"kind":"call","sender":j,"from_me":c["incoming"]==false,"ts":n(&c,"ts"),"duration":n(&c,"duration"),"video":b(&c,"video"),"result":s(&c,"kind"),"_history":true}));}}let _=self.out.send(json!({"event":"linkedCall","account":a,"data":e}));},
   _=>{}
  }
    }
    async fn network(
        &self,
        a: &str,
        c: &Arc<RpcChild>,
        p: &str,
        cmd: &str,
        args: Value,
    ) -> Result<Value> {
        if p == "signal" {
            signal::call(self, a, c, cmd, args).await
        } else {
            c.call(cmd, args).await
        }
    }
    pub async fn linked_request(
        &self,
        a: &str,
        c: &Arc<RpcChild>,
        p: &str,
        r: Value,
    ) -> Result<Value> {
        let ok = json!({"@type":"ok"});
        let typ = s(&r, "@type");
        let jid = if n(&r, "chat_id") != 0 {
            self.jid(a, n(&r, "chat_id")).unwrap_or_default()
        } else {
            String::new()
        };
        let raw = || self.raw_message(a, &jid, n(&r, "message_id"));
        match typ {
            "refreshPoll" => {
                let mut m = raw()?;
                if s(&m, "kind") != "poll" {
                    bail!("Poll not loaded")
                };
                let votes = m["_votes"]
                    .as_object()
                    .map(|v| v.values().cloned().collect::<Vec<_>>())
                    .unwrap_or_default();
                if votes.is_empty() {
                    return Ok(message(&m));
                }
                let response=self.network(a,c,p,"poll_tally",json!({"target":s(&m,"id"),"creator":s(&m,"sender"),"secret":s(&m,"poll_secret"),"options":m["poll_options"],"votes":votes})).await?;
                m["_poll_results"] = response["results"].clone();
                let me = self
                    .vault
                    .lock()
                    .unwrap()
                    .state
                    .profiles
                    .get(a)
                    .map(|p| s(p, "jid").to_string())
                    .unwrap_or_default();
                m["_chosen"] = json!(
                    array(&response, "results")
                        .iter()
                        .filter(|r| array(r, "voters").contains(&json!(me)))
                        .map(|r| r["name"].clone())
                        .collect::<Vec<_>>()
                );
                let mut v = self.vault.lock().unwrap();
                let list = v
                    .state
                    .messages
                    .entry(a.into())
                    .or_default()
                    .entry(jid)
                    .or_default();
                if let Some(stored) = list.iter_mut().find(|x| s(x, "id") == s(&m, "id")) {
                    stored["_poll_results"] = m["_poll_results"].clone();
                    stored["_chosen"] = m["_chosen"].clone();
                }
                v.dirty = true;
                drop(v);
                let result = message(&m);
                self.emit(a, json!({"@type":"updateLinkedMessage","message":result}));
                Ok(result)
            }
            "setPinnedChats" => {
                let ids = array(&r, "chat_ids");
                for (index, value) in ids.iter().enumerate() {
                    let j = self.jid(a, value.as_i64().unwrap_or(0))?;
                    self.update_chat(
                        a,
                        &j,
                        json!({"pinned":true,"_pin_order":i64::MAX-index as i64}),
                    );
                }
                Ok(ok)
            }
            "getChatPhoto" => {
                let dir = self.root.join("accounts").join(a).join("media");
                std::fs::create_dir_all(&dir)?;
                let path = dir.join(format!("avatar-{}.jpg", chat_id(&jid)));
                let result = self
                    .network(a, c, p, "avatar", json!({"jid":jid,"path":path}))
                    .await?;
                Ok(result)
            }
            "getStorageStatisticsFast" | "getStorageStatistics" => {
                let files = crate::cache::directories(&self.root, a)
                    .iter()
                    .flat_map(|p| crate::cache::files(p))
                    .collect::<Vec<_>>();
                let size = files
                    .iter()
                    .filter_map(|p| p.metadata().ok())
                    .map(|m| m.len())
                    .sum::<u64>();
                Ok(
                    json!({"@type":"storageStatisticsFast","files_size":size,"file_count":files.len(),"database_size":std::fs::metadata(self.root.join("state.enc")).map(|m|m.len()).unwrap_or(0)}),
                )
            }
            "optimizeStorage" => {
                let files = crate::cache::directories(&self.root, a)
                    .iter()
                    .flat_map(|p| crate::cache::files(p))
                    .collect::<Vec<_>>();
                let mut removed = std::collections::BTreeSet::new();
                for path in files {
                    if std::fs::remove_file(&path).is_ok() {
                        removed.insert(path.to_string_lossy().into_owned());
                    }
                }
                let mut v = self.vault.lock().unwrap();
                if let Some(chats) = v.state.messages.get_mut(a) {
                    for ms in chats.values_mut() {
                        for m in ms {
                            if removed.contains(s(m, "_local")) {
                                m["_local"] = json!("");
                            }
                        }
                    }
                }
                v.dirty = true;
                Ok(json!({"@type":"storageStatistics","size":0,"count":0,"by_chat":[]}))
            }
            "cancelDownloadFile" | "readAllChatMentions" | "readAllChatReactions" => Ok(ok),
            "getScopeNotificationSettings" => {
                let v = self.vault.lock().unwrap();
                Ok(v.state.profiles.get(a).map(|p|p["scopes"][s(&r["scope"],"@type")].clone()).filter(|v|v.is_object()).unwrap_or(json!({"@type":"scopeNotificationSettings","mute_for":0,"show_preview":true})))
            }
            "setScopeNotificationSettings" => {
                let mut v = self.vault.lock().unwrap();
                let profile = v.state.profiles.entry(a.into()).or_insert(json!({}));
                if !profile["scopes"].is_object() {
                    profile["scopes"] = json!({})
                }
                profile["scopes"][s(&r["scope"], "@type")] = r["notification_settings"].clone();
                v.dirty = true;
                Ok(ok)
            }
            "requestQrCodeAuthentication" => Ok(ok),
            "setAuthenticationPhoneNumber" => {
                self.network(a, c, p, "pair_phone", json!({"phone":s(&r,"phone_number")}))
                    .await
            }
            "logOut" => {
                self.network(a, c, p, "logout", json!({})).await?;
                Ok(ok)
            }
            "getMe" => {
                let v = self.vault.lock().unwrap();
                let profile = &v.state.profiles[a];
                Ok(
                    json!({"@type":"user","id":id(s(profile,"jid")),"first_name":s(profile,"name"),"phone_number":s(profile,"jid").split('@').next().unwrap_or("")}),
                )
            }
            "loadChats" => {
                self.replay(a);
                Ok(ok)
            }
            "getChat" | "openChat" => {
                if typ == "openChat" {
                    self.update_chat(a, &jid, json!({"_contact_only":false}))
                }
                Ok(self.chat_value(a, &jid))
            }
            "closeChat" => Ok(ok),
            "getChatHistory"
            | "searchChatMessages"
            | "searchMessages"
            | "getChatScheduledMessages"
            | "searchCallMessages" => {
                let mut ms = if jid.is_empty() {
                    self.vault
                        .lock()
                        .unwrap()
                        .state
                        .messages
                        .get(a)
                        .map(|m| m.values().flatten().cloned().collect::<Vec<_>>())
                        .unwrap_or_default()
                } else {
                    self.messages(a, &jid)
                };
                let q = s(&r, "query").to_lowercase();
                ms.retain(|m| {
                    q.is_empty()
                        || format!("{} {}", s(m, "text"), s(m, "caption"))
                            .to_lowercase()
                            .contains(&q)
                });
                if typ == "getChatScheduledMessages" {
                    ms.clear()
                }
                if typ == "searchCallMessages" {
                    ms.retain(|m| s(m, "kind") == "call")
                }
                let from = n(&r, "from_message_id");
                if from > 0 {
                    if let Some(pos) = ms.iter().position(|m| n(m, "_id") == from) {
                        let end = (pos as i64 - n(&r, "offset")).clamp(0, ms.len() as i64) as usize;
                        ms.truncate(end)
                    }
                }
                let count = ms.len();
                ms.reverse();
                ms.truncate(n(&r, "limit").clamp(1, 100) as usize);
                if p == "whatsapp"
                    && typ == "getChatHistory"
                    && ms.len() < (n(&r, "limit") as usize)
                {
                    if let Some(old) = ms.last() {
                        let rpc = c.clone();
                        let args = json!({"chat":jid,"oldest_id":s(old,"id"),"from_me":b(old,"from_me"),"ts_ms":n(old,"ts")*1000,"count":50});
                        tokio::spawn(async move {
                            let _ = rpc.call("fetch_history", args).await;
                        });
                    }
                }
                Ok(
                    json!({"@type":"messages","total_count":count,"messages":ms.iter().map(message).collect::<Vec<_>>()}),
                )
            }
            "getMessage" | "getRepliedMessage" => {
                let m = raw()?;
                if typ == "getRepliedMessage" {
                    let target = s(&m, "reply_to");
                    let m = self
                        .messages(a, &jid)
                        .into_iter()
                        .find(|m| s(m, "id") == target)
                        .context("Reply not in local history")?;
                    Ok(message(&m))
                } else {
                    Ok(message(&m))
                }
            }
            "getMessageProperties" => {
                let m = raw()?;
                Ok(
                    json!({"@type":"messageProperties","can_be_edited":b(&m,"from_me"),"can_be_deleted_only_for_self":true,"can_be_deleted_for_all_users":b(&m,"from_me"),"can_be_forwarded":true,"can_be_replied":true}),
                )
            }
            "sendMessage" => {
                if jid.is_empty() {
                    bail!("Select a chat before sending")
                }
                let content = &r["input_message_content"];
                let t = s(content, "@type");
                let is_text = t == "inputMessageText";
                let kind = match t {
                    "inputMessagePhoto" => "image",
                    "inputMessageVideo" | "inputMessageAnimation" => "video",
                    "inputMessageVoiceNote" => "voice",
                    "inputMessageAudio" => "audio",
                    _ => "document",
                };
                let mut args = json!({"chat":jid});
                let formatted = if is_text {
                    &content["text"]
                } else {
                    &content["caption"]
                };
                let rendered = to_markup(formatted);
                let text = rendered.as_str();
                args[if is_text { "text" } else { "caption" }] = json!(text);
                for (source, dest) in [
                    ("link_preview_url", "link_url"),
                    ("link_preview_title", "link_title"),
                ] {
                    if !s(content, source).is_empty() {
                        args[dest] = content[source].clone()
                    }
                }
                let expiration = self
                    .vault
                    .lock()
                    .unwrap()
                    .state
                    .chats
                    .get(a)
                    .and_then(|cs| cs.get(&jid))
                    .map(|c| n(c, "ephemeral"))
                    .unwrap_or(0);
                args["expiration"] = json!(expiration);
                let mut path = String::new();
                if !is_text {
                    for key in [
                        "photo",
                        "video",
                        "animation",
                        "voice_note",
                        "audio",
                        "document",
                    ] {
                        if !s(&content[key], "path").is_empty() {
                            path = s(&content[key], "path").into();
                            break;
                        }
                    }
                    args["path"] = json!(path);
                    args["kind"] = json!(kind);
                    args["gif"] = json!(t == "inputMessageAnimation");
                    let thumb =
                        std::path::PathBuf::from(s(&content["thumbnail"]["thumbnail"], "path"));
                    if thumb.is_file() {
                        use base64::Engine as _;
                        args["thumb"] = json!(
                            base64::engine::general_purpose::STANDARD.encode(std::fs::read(thumb)?)
                        );
                    }
                    args["mime"] = json!(
                        mime_guess::from_path(&path)
                            .first_or_octet_stream()
                            .essence_str()
                    );
                    args["file_name"] = json!(
                        std::path::Path::new(&path)
                            .file_name()
                            .unwrap_or_default()
                            .to_string_lossy()
                    );
                    for k in ["width", "height", "duration", "waveform"] {
                        if !content[k].is_null() {
                            args[if k == "duration" { "seconds" } else { k }] = content[k].clone()
                        }
                    }
                }
                if let Ok(reply) = self.raw_message(a, &jid, n(&r["reply_to"], "message_id")) {
                    args["reply_to"] = reply["id"].clone();
                    args["reply_sender"] = reply["sender"].clone();
                    args["reply_text"] = reply["text"].clone();
                }
                let result = self
                    .network(
                        a,
                        c,
                        p,
                        if is_text { "send_text" } else { "send_media" },
                        args,
                    )
                    .await?;
                let profile = self
                    .vault
                    .lock()
                    .unwrap()
                    .state
                    .profiles
                    .get(a)
                    .cloned()
                    .unwrap_or_default();
                let mut m = json!({"t":"msg","chat":jid,"id":s(&result,"message_id"),"sender":s(&profile,"jid"),"from_me":true,"kind":if is_text{"text"}else{kind},"ts":now()/1000,"text":if is_text{text}else{""},"caption":if is_text{""}else{text},"_local":path,"blob":s(&result,"blob"),"file_name":std::path::Path::new(&path).file_name().unwrap_or_default().to_string_lossy(),"mime":mime_guess::from_path(&path).first_or_octet_stream().essence_str()});
                m["size"] = json!(std::fs::metadata(&path).map(|m| m.len()).unwrap_or(0));
                for (source, dest) in [
                    ("link_preview_url", "link"),
                    ("link_preview_title", "link_title"),
                ] {
                    if !s(content, source).is_empty() {
                        m[dest] = content[source].clone()
                    }
                }
                for key in ["width", "height", "waveform"] {
                    m[key] = content[key].clone()
                }
                m["seconds"] = content["duration"].clone();
                if t == "inputMessageAnimation" {
                    m["kind"] = json!("gif")
                }
                self.apply_linked(a, m);
                Ok(message(
                    &self
                        .messages(a, &jid)
                        .into_iter()
                        .find(|m| s(m, "id") == s(&result, "message_id"))
                        .context("Sent message missing")?,
                ))
            }
            "sendMessageAlbum" => {
                let mut sent = vec![];
                for content in array(&r, "input_message_contents") {
                    let mut req = r.clone();
                    req["@type"] = json!("sendMessage");
                    req["input_message_content"] = content;
                    sent.push(Box::pin(self.linked_request(a, c, p, req)).await?)
                }
                Ok(json!({"@type":"messages","messages":sent,"total_count":sent.len()}))
            }
            "editMessageText" | "editMessageCaption" => {
                let m = raw()?;
                let text = if typ == "editMessageText" {
                    s(&r["input_message_content"]["text"], "text")
                } else {
                    s(&r["caption"], "text")
                };
                self.network(
                    a,
                    c,
                    p,
                    "edit",
                    json!({"chat":jid,"target":s(&m,"id"),"text":text}),
                )
                .await?;
                self.apply_linked(a,json!({"t":"msg","kind":"edit","chat":jid,"target":s(&m,"id"),"text":text,"ts":now()/1000}));
                Ok(ok)
            }
            "addMessageReaction" | "removeMessageReaction" => {
                let m = raw()?;
                let emoji = if typ == "removeMessageReaction" {
                    ""
                } else {
                    s(&r["reaction_type"], "emoji")
                };
                self.network(a,c,p,"react",json!({"chat":jid,"target":s(&m,"id"),"from_me":b(&m,"from_me"),"sender":s(&m,"sender"),"emoji":emoji,"old_emoji":s(&m["_reactions"]["self"],"emoji")})).await?;
                self.apply_linked(a,json!({"t":"msg","kind":"reaction","chat":jid,"target":s(&m,"id"),"from_me":true,"emoji":emoji,"timestamp_ms":now()}));
                Ok(ok)
            }
            "deleteMessages" => {
                for mid in array(&r, "message_ids") {
                    let m = self.raw_message(a, &jid, mid.as_i64().unwrap_or(0))?;
                    self.network(a,c,p,if b(&r,"revoke"){"revoke"}else{"delete_for_me"},json!({"chat":jid,"target":s(&m,"id"),"sender":s(&m,"sender"),"from_me":b(&m,"from_me"),"ts":n(&m,"ts")})).await?;
                    let mut v = self.vault.lock().unwrap();
                    if let Some(ms) = v.state.messages.get_mut(a).and_then(|m| m.get_mut(&jid)) {
                        ms.retain(|x| n(x, "_id") != mid.as_i64().unwrap_or(0));
                    }
                    v.dirty = true;
                }
                self.emit(a,json!({"@type":"updateDeleteMessages","chat_id":n(&r,"chat_id"),"message_ids":r["message_ids"]}));
                self.publish_chat(a, &jid);
                Ok(ok)
            }
            "viewMessages" => {
                let ms = self.messages(a, &jid);
                for sender in ms
                    .iter()
                    .map(|m| s(m, "sender"))
                    .collect::<std::collections::BTreeSet<_>>()
                {
                    let ids = ms
                        .iter()
                        .filter(|m| {
                            !b(m, "from_me")
                                && s(m, "sender") == sender
                                && array(&r, "message_ids").contains(&m["_id"])
                        })
                        .map(|m| m["id"].clone())
                        .collect::<Vec<_>>();
                    if !ids.is_empty() {
                        self.network(
                            a,
                            c,
                            p,
                            "mark_read",
                            json!({"chat":jid,"sender":sender,"ids":ids}),
                        )
                        .await?;
                    }
                }
                self.network(a, c, p, "mark_chat_read", json!({"jid":jid,"read":true}))
                    .await?;
                self.update_chat(a, &jid, json!({"unread":0,"marked_unread":false}));
                Ok(ok)
            }
            "toggleChatIsPinned"
            | "addChatToList"
            | "setChatNotificationSettings"
            | "toggleChatIsMarkedAsUnread" => {
                let (cmd, fields) = match typ {
                    "toggleChatIsPinned" => (
                        if b(&r, "is_pinned") { "pin" } else { "unpin" },
                        json!({"pinned":b(&r,"is_pinned")}),
                    ),
                    "addChatToList" => {
                        let ar = s(&r["chat_list"], "@type") == "chatListArchive";
                        (
                            if ar { "archive" } else { "unarchive" },
                            json!({"archived":ar}),
                        )
                    }
                    "setChatNotificationSettings" => {
                        let seconds = n(&r["notification_settings"], "mute_for");
                        (
                            if seconds > 0 { "mute" } else { "unmute" },
                            json!({"mute_end":if seconds>=i32::MAX as i64{i32::MAX as i64}else if seconds==0{0}else{now()/1000+seconds},"_mute_stamp":now()}),
                        )
                    }
                    _ => (
                        "mark_chat_read",
                        json!({"marked_unread":b(&r,"is_marked_as_unread"),"unread":if b(&r,"is_marked_as_unread"){1}else{0}}),
                    ),
                };
                let mut args = json!({"jid":jid,"read":!b(&r,"is_marked_as_unread"),"seconds":n(&r["notification_settings"],"mute_for")});
                if cmd == "mute" && n(&args, "seconds") < i32::MAX as i64 {
                    args["until_ms"] = json!(n(&fields, "mute_end") * 1000);
                }
                if let Some(m) = self.messages(a, &jid).last() {
                    args["last_id"] = m["id"].clone();
                    args["last_ts"] = m["ts"].clone();
                    args["last_sender"] = m["sender"].clone();
                    args["last_from_me"] = m["from_me"].clone();
                }
                self.network(a, c, p, cmd, args).await?;
                self.update_chat(a, &jid, fields);
                Ok(ok)
            }
            "sendChatAction" => {
                self.network(
                    a,
                    c,
                    p,
                    "typing",
                    json!({"chat":jid,"on":s(&r["action"],"@type")!="chatActionCancel"}),
                )
                .await?;
                Ok(ok)
            }
            "setChatDraftMessage" => {
                self.update_chat(a, &jid, json!({"draft":r["draft_message"]}));
                Ok(ok)
            }
            "getFile" | "downloadFile" => {
                let fid = n(&r, "file_id");
                let found = {
                    let v = self.vault.lock().unwrap();
                    v.state
                        .messages
                        .get(a)
                        .and_then(|m| m.values().flatten().find(|m| file_id(m) == fid))
                        .cloned()
                }
                .context("File not found")?;
                let mut m = found;
                if typ == "downloadFile" && s(&m, "_local").is_empty() {
                    let folder = self.root.join("accounts").join(a).join("media");
                    std::fs::create_dir_all(&folder)?;
                    let ext = mime_guess::get_mime_extensions_str(s(&m, "mime"))
                        .and_then(|e| e.first())
                        .unwrap_or(&"bin");
                    let path = folder.join(format!("{fid}.{ext}"));
                    let result=self.network(a,c,p,"download",json!({"blob":s(&m,"blob"),"path":path,"chat":s(&m,"chat"),"msg_id":s(&m,"id"),"sender":s(&m,"sender"),"from_me":b(&m,"from_me")})).await?;
                    m["_local"] = json!(path);
                    if !s(&result, "blob").is_empty() {
                        m["blob"] = result["blob"].clone()
                    }
                    let mut v = self.vault.lock().unwrap();
                    let ms = v
                        .state
                        .messages
                        .get_mut(a)
                        .and_then(|cs| cs.get_mut(s(&m, "chat")))
                        .context("Chat no longer exists")?;
                    merge_message(ms, m.clone());
                    if let Some(stored) = ms.iter_mut().find(|x| s(x, "id") == s(&m, "id")) {
                        stored["_local"] = m["_local"].clone();
                    }
                    v.dirty = true;
                    drop(v);
                    self.emit(a, json!({"@type":"updateFile","file":file(&m)}));
                }
                Ok(file(&m))
            }
            "searchChats" | "searchContacts" | "getContacts" | "searchPublicChats" => {
                let q = s(&r, "query").to_lowercase();
                let v = self.vault.lock().unwrap();
                let ids = v
                    .state
                    .chats
                    .get(a)
                    .map(|cs| {
                        cs.iter()
                            .filter(|(_, c)| s(c, "name").to_lowercase().contains(&q))
                            .map(|(j, _)| chat_id(j))
                            .collect::<Vec<_>>()
                    })
                    .unwrap_or_default();
                if typ == "getContacts" || typ == "searchContacts" {
                    Ok(
                        json!({"@type":"users","total_count":ids.len(),"user_ids":ids.into_iter().filter(|i|*i>0).collect::<Vec<_>>()}),
                    )
                } else {
                    Ok(json!({"@type":"chats","total_count":ids.len(),"chat_ids":ids}))
                }
            }
            "createPrivateChat" => {
                let id = n(&r, "user_id");
                let j = self.jid(a, id)?;
                Ok(self.chat_value(a, &j))
            }
            "searchUserByPhoneNumber" => {
                let j = format!(
                    "{}@s.whatsapp.net",
                    s(&r, "phone_number")
                        .chars()
                        .filter(|c| c.is_ascii_digit())
                        .collect::<String>()
                );
                self.update_chat(a, &j, json!({}));
                Ok(
                    json!({"@type":"user","id":chat_id(&j),"phone_number":s(&r,"phone_number"),"first_name":s(&r,"phone_number")}),
                )
            }
            "getUser" | "getUserFullInfo" => {
                let profile = self
                    .vault
                    .lock()
                    .unwrap()
                    .state
                    .profiles
                    .get(a)
                    .cloned()
                    .unwrap_or_default();
                let is_me = id(s(&profile, "jid")) == n(&r, "user_id");
                let j = if is_me {
                    s(&profile, "jid").to_string()
                } else {
                    self.jid(a, n(&r, "user_id"))?
                };
                let cv = if is_me {
                    json!({"title":s(&profile,"name")})
                } else {
                    self.chat_value(a, &j)
                };
                Ok(
                    json!({"@type":if typ=="getUser"{"user"}else{"userFullInfo"},"id":n(&r,"user_id"),"first_name":s(&cv,"title"),"phone_number":j.split('@').next().unwrap_or(""),"bio":{"text":""}}),
                )
            }
            "setName" => {
                self.network(
                    a,
                    c,
                    p,
                    "set_name",
                    json!({"name":format!("{} {}",s(&r,"first_name"),s(&r,"last_name")).trim()}),
                )
                .await
            }
            "setBio" => {
                self.network(a, c, p, "set_about", json!({"text":s(&r,"bio")}))
                    .await
            }
            "setProfilePhoto" => {
                self.network(
                    a,
                    c,
                    p,
                    "set_photo",
                    json!({"path":s(&r["photo"]["photo"],"path")}),
                )
                .await
            }
            "deleteChatHistory" => {
                self.network(
                    a,
                    c,
                    p,
                    if b(&r, "remove_from_chat_list") {
                        "delete_chat"
                    } else {
                        "clear_chat"
                    },
                    json!({"jid":jid}),
                )
                .await?;
                self.apply_linked(a,json!({"t":if b(&r,"remove_from_chat_list"){"chat_deleted"}else{"chat_cleared"},"jid":jid}));
                Ok(ok)
            }
            "leaveChat" => {
                self.network(a, c, p, "leave_group", json!({"jid":jid}))
                    .await
            }
            "setChatTitle" => {
                self.network(
                    a,
                    c,
                    p,
                    "set_subject",
                    json!({"jid":jid,"subject":s(&r,"title")}),
                )
                .await?;
                self.update_chat(a, &jid, json!({"name":s(&r,"title")}));
                Ok(ok)
            }
            "getBasicGroupFullInfo" => {
                let j = self.jid(a, n(&r, "basic_group_id"))?;
                {
                    let info = self
                        .network(a, c, p, "group_info", json!({"jid":j}))
                        .await?;
                    self.update_chat(
                        a,
                        &j,
                        json!({"name":s(&info,"subject"),"description":s(&info,"description")}),
                    );
                    Ok(info)
                }
            }
            "createNewBasicGroupChat" => {
                let mut members = vec![];
                for u in array(&r, "user_ids") {
                    members.push(self.jid(a, u.as_i64().unwrap_or(0))?)
                }
                let result = self
                    .network(
                        a,
                        c,
                        p,
                        "create_group",
                        json!({"subject":s(&r,"title"),"participants":members}),
                    )
                    .await?;
                let j = s(&result, "jid");
                self.update_chat(a, j, json!({"name":s(&r,"title")}));
                Ok(self.chat_value(a, j))
            }
            "setMessageSenderBlockList" => {
                let j = self.jid(a, n(&r["sender_id"], "user_id"))?;
                self.network(
                    a,
                    c,
                    p,
                    if r["block_list"].is_null() {
                        "unblock"
                    } else {
                        "block"
                    },
                    json!({"jid":j}),
                )
                .await
            }
            "getBlockedMessageSenders" => {
                let response = self.network(a, c, p, "blocklist", json!({})).await?;
                let mut senders = vec![];
                for j in array(&response, "jids") {
                    let j = self.canonical(a, j.as_str().unwrap_or(""));
                    self.update_chat(a, &j, json!({}));
                    let cv = self.chat_value(a, &j);
                    senders.push(
                        json!({"@type":"messageSenderUser","user_id":id(&j),"name":s(&cv,"title")}),
                    );
                }
                Ok(json!({"@type":"messageSenders","total_count":senders.len(),"senders":senders}))
            }
            "forwardMessages" => {
                let source = self.jid(a, n(&r, "from_chat_id"))?;
                let mut results = vec![];
                for mid in array(&r, "message_ids") {
                    let m = self.raw_message(a, &source, mid.as_i64().unwrap_or(0))?;
                    if s(&m, "kind") == "revoke" {
                        bail!("Deleted messages cannot be forwarded");
                    }
                    let response = self
                        .network(
                            a,
                            c,
                            p,
                            "forward",
                            json!({"chat":jid,"blob":s(&m,"blob"),"text":s(&m,"text")}),
                        )
                        .await?;
                    let sent = s(&response, "message_id");
                    if sent.is_empty() {
                        bail!("Missing forwarded message ID");
                    }
                    self.apply_linked(a, forwarded(m, &jid, sent));
                    results.push(message(&self.raw_message(a, &jid, id(sent))?))
                }
                Ok(json!({"@type":"messages","messages":results}))
            }
            "setPollAnswer" => {
                let m = raw()?;
                let options = array(&m, "poll_options");
                let selected = array(&r, "option_ids")
                    .iter()
                    .filter_map(|v| options.get(v.as_u64()? as usize).cloned())
                    .collect::<Vec<_>>();
                self.network(a,c,p,"poll_vote",json!({"chat":jid,"target":s(&m,"id"),"creator":s(&m,"sender"),"secret":s(&m,"poll_secret"),"options":selected})).await
            }
            "getMessageAvailableReactions" => Ok(
                json!({"@type":"availableReactions","top_reactions":(["👍","❤️","😂","😮","😢","🙏"]).iter().map(|e|json!({"type":{"@type":"reactionTypeEmoji","emoji":e}})).collect::<Vec<_>>()}),
            ),
            "getChatPinnedMessage" => bail!("This network does not expose pinned messages"),
            "setOption" | "setNetworkType" => {
                if s(&r, "name") == "online" {
                    self.network(
                        a,
                        c,
                        p,
                        "presence",
                        json!({"available":b(&r["value"],"value")}),
                    )
                    .await?;
                }
                Ok(ok)
            }
            "getInstalledStickerSets" | "getRecentStickers" | "getSavedAnimations" => {
                Ok(json!({"@type":"stickers","stickers":[]}))
            }
            _ => bail!("{typ} is not available on {p}"),
        }
    }
}
// A forward is a fresh outgoing message. Only the content belongs to both chats.
fn forwarded(mut m: Value, jid: &str, sent: &str) -> Value {
    for key in [
        "_id",
        "_history",
        "_receipt",
        "_reactions",
        "reactions",
        "sender",
        "push_name",
        "edit_date",
        "reply_to",
        "mentions",
        "_votes",
        "_chosen",
        "_poll_results",
        "expiration",
    ] {
        m.as_object_mut().unwrap().remove(key);
    }
    m["t"] = json!("msg");
    m["id"] = json!(sent);
    m["chat"] = json!(jid);
    m["from_me"] = json!(true);
    m["ts"] = json!(now() / 1000);
    m
}

#[cfg(test)]
mod tests {
    use super::*;
    #[tokio::test]
    async fn syncing_one_account_does_not_block_another_account() {
        let e = Engine::fixture();
        for a in ["a", "b"] {
            e.apply_linked(
                a,
                json!({"t":"connected","me":format!("{a}@s.whatsapp.net"),"name":a}),
            );
        }
        let script = "import sys,json,time\nfor line in sys.stdin:\n c=json.loads(line); print(json.dumps({'t':'started'}),flush=True); time.sleep(0.3); print(json.dumps({'t':'resp','id':c['id'],'ok':True,'data':{}}),flush=True)";
        let mut cmd =
            tokio::process::Command::new(if cfg!(windows) { "python" } else { "python3" });
        cmd.args(["-u", "-c", script]);
        let (child, mut events) = RpcChild::start(cmd, false).await.unwrap();
        for a in ["a", "b"] {
            e.sessions.lock().await.insert(
                a.into(),
                crate::Session::Linked(child.clone(), "whatsapp".into()),
            );
        }
        let engine = e.clone();
        let sync = tokio::spawn(async move {
            engine
                .request(json!({"id":1,"method":"sync","account":"a","args":{}}))
                .await
        });
        assert_eq!(events.recv().await.unwrap()["t"], "started");
        let result = tokio::time::timeout(
            std::time::Duration::from_millis(150),
            e.request(json!({"id":2,"method":"td","account":"b","args":{"@type":"getMe"}})),
        )
        .await
        .expect("Other accounts must stay responsive during a settings replay")
        .unwrap()
        .unwrap();
        assert_eq!(result["first_name"], "b");
        sync.await.unwrap().unwrap();
        child.stop().await;
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[tokio::test]
    async fn sent_photo_echo_and_reaction_reconcile_through_stdio() {
        let e = Engine::fixture();
        let j = "peer@s.whatsapp.net";
        let a = "account";
        e.apply_linked(
            a,
            json!({"t":"connected","me":"me@s.whatsapp.net","name":"Me"}),
        );
        e.update_chat(a, j, json!({"name":"Peer"}));
        let path = e.root.join("photo.jpg");
        std::fs::write(&path, b"fixture").unwrap();
        let script = r#"import sys,json,time
for line in sys.stdin:
 c=json.loads(line)
 assert c['cmd']=='send_media' and c['kind']=='image'
 print(json.dumps({'t':'msg','chat':c['chat'],'id':'photo-id','kind':'image','from_me':True,'sender':'me@s.whatsapp.net','ts':1}),flush=True)
 print(json.dumps({'t':'msg','chat':c['chat'],'id':'reaction-id','kind':'reaction','target':'photo-id','sender':c['chat'],'emoji':'❤️','timestamp_ms':20}),flush=True)
 time.sleep(0.05)
 print(json.dumps({'t':'resp','id':c['id'],'ok':True,'data':{'message_id':'photo-id','blob':'AQ=='}}),flush=True)
"#;
        let mut command =
            tokio::process::Command::new(if cfg!(windows) { "python" } else { "python3" });
        command.args(["-u", "-X", "utf8", "-c", script]);
        let (child, mut events) = RpcChild::start(command, false).await.unwrap();
        let engine = e.clone();
        let reader = tokio::spawn(async move {
            while let Some(event) = events.recv().await {
                engine.apply_linked(a, event)
            }
        });
        let response=e.linked_request(a,&child,"whatsapp",json!({"@type":"sendMessage","chat_id":chat_id(j),"input_message_content":{"@type":"inputMessagePhoto","photo":{"@type":"inputFileLocal","path":path},"caption":formatted("Photo caption")}})).await.unwrap();
        assert_eq!(response["content"]["@type"], "messagePhoto");
        for _ in 0..50 {
            if e.messages(a, j)
                .first()
                .is_some_and(|m| m["_reactions"].as_object().is_some_and(|r| !r.is_empty()))
            {
                break;
            }
            tokio::time::sleep(std::time::Duration::from_millis(20)).await;
        }
        let messages = e.messages(a, j);
        assert_eq!(messages.len(), 1);
        assert_eq!(messages[0]["_local"], path.to_string_lossy().as_ref());
        assert_eq!(
            message(&messages[0])["interaction_info"]["reactions"]["reactions"][0]["total_count"],
            1
        );
        child.stop().await;
        reader.abort();
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn contacts_do_not_create_phantom_conversations() {
        let e = Engine::fixture();
        let j = "saved@s.whatsapp.net";
        e.apply_linked("a", json!({"t":"contact","jid":j,"full_name":"Alice"}));
        assert_eq!(e.chat_value("a", j)["positions"], json!([]));
        e.apply_linked(
            "a",
            json!({"t":"msg","chat":j,"id":"hello","kind":"text","text":"Hi","ts":10}),
        );
        assert_eq!(
            e.chat_value("a", j)["positions"].as_array().unwrap().len(),
            1
        );
        assert_eq!(e.chat_value("a", j)["title"], "Alice");
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn alias_replays_pending_reaction_on_existing_photo_and_keeps_newest_mute() {
        let e = Engine::fixture();
        let j = "peer@s.whatsapp.net";
        let lid = "peer@lid";
        e.apply_linked(
            "a",
            json!({"t":"msg","chat":j,"id":"photo","kind":"image","from_me":true}),
        );
        e.apply_linked(
            "a",
            json!({"t":"mute","jid":j,"muted":true,"until":-1,"timestamp_ms":100}),
        );
        e.apply_linked(
            "a",
            json!({"t":"mute","jid":lid,"muted":false,"timestamp_ms":200}),
        );
        e.apply_linked("a",json!({"t":"msg","chat":lid,"target":"photo","kind":"reaction","sender":lid,"emoji":"❤️","timestamp_ms":100}));
        e.apply_linked("a", json!({"t":"lid_map","maps":[{"lid":lid,"pn":j}]}));
        assert_eq!(e.chat_value("a", j)["notification_settings"]["mute_for"], 0);
        assert_eq!(e.messages("a", j)[0]["_reactions"][j]["emoji"], "❤️");
        e.apply_linked("a", json!({"t":"msg","chat":j,"kind":"image","id":""}));
        assert_eq!(e.messages("a", j).len(), 1);
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[tokio::test]
    async fn timed_mute_sends_absolute_milliseconds_only_for_finite_durations() {
        let e = Engine::fixture();
        let j = "peer@s.whatsapp.net";
        e.update_chat("a", j, json!({"name":"Peer"}));
        let script = r#"import sys,json,time
for line in sys.stdin:
 c=json.loads(line)
 seconds=c['seconds']
 if seconds==3600:
  assert c['cmd']=='mute' and abs(c['until_ms']/1000-time.time()-seconds)<10
 else:
  assert 'until_ms' not in c and c['cmd']==('unmute' if seconds==0 else 'mute')
 print(json.dumps({'t':'resp','id':c['id'],'ok':True,'data':{}}),flush=True)
"#;
        let mut cmd =
            tokio::process::Command::new(if cfg!(windows) { "python" } else { "python3" });
        cmd.args(["-u", "-c", script]);
        let (child, _events) = RpcChild::start(cmd, false).await.unwrap();
        for seconds in [3600, i32::MAX, 0] {
            e.linked_request("a",&child,"whatsapp",json!({"@type":"setChatNotificationSettings","chat_id":chat_id(j),"notification_settings":{"mute_for":seconds}})).await.unwrap();
            let left = e.chat_value("a", j)["notification_settings"]["mute_for"]
                .as_i64()
                .unwrap();
            assert!((left - seconds as i64).abs() <= 1);
        }
        child.stop().await;
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn history_and_live_reactions_share_one_canonical_actor() {
        let e = Engine::fixture();
        let j = "user@s.whatsapp.net";
        let lid = "user@lid";
        e.apply_linked("a", json!({"t":"lid_map","maps":[{"pn":j,"lid":lid}]}));
        e.apply_linked("a",json!({"t":"msg","chat":j,"id":"photo","kind":"image","reactions":[{"sender":lid,"emoji":"❤️","timestamp_ms":10}]}));
        e.apply_linked("a",json!({"t":"msg","chat":j,"id":"reaction","kind":"reaction","sender":j,"target":"photo","emoji":"❤️","timestamp_ms":20}));
        assert_eq!(
            message(&e.messages("a", j)[0])["interaction_info"]["reactions"]["reactions"][0]["total_count"],
            1
        );
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn clearing_history_keeps_the_conversation() {
        let e = Engine::fixture();
        let j = "user@s.whatsapp.net";
        e.apply_linked("a", json!({"t":"msg","chat":j,"id":"photo","kind":"image"}));
        e.apply_linked("a", json!({"t":"chat_cleared","jid":j}));
        assert!(e.messages("a", j).is_empty());
        assert_eq!(e.chat_value("a", j)["id"], chat_id(j));
        assert!(e.vault.lock().unwrap().state.chats["a"].contains_key(j));
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn live_mute_wins_over_history_and_older_actions() {
        let e = Engine::fixture();
        let a = "one";
        let j = "123@s.whatsapp.net";
        e.apply_linked(
            a,
            json!({"t":"mute","jid":j,"muted":true,"until":0,"timestamp_ms":200}),
        );
        e.apply_linked(
            a,
            json!({"t":"chat","jid":j,"name":"Alice","mute_end":0,"unread":2,"messages":[]}),
        );
        e.apply_linked(
            a,
            json!({"t":"mute","jid":j,"muted":false,"timestamp_ms":100}),
        );
        assert_eq!(
            e.chat_value(a, j)["notification_settings"]["mute_for"],
            i32::MAX
        );
        e.apply_linked(
            a,
            json!({"t":"mute","jid":j,"muted":false,"timestamp_ms":300}),
        );
        assert_eq!(e.chat_value(a, j)["notification_settings"]["mute_for"], 0);
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn forwarding_a_photo_does_not_copy_source_reactions_or_receipts() {
        let e = Engine::fixture();
        let original = json!({"id":"photo","_id":12,"kind":"image","_local":"photo.jpg",
            "_receipt":"read","_history":true,"sender":"friend","reply_to":"another",
            "reactions":[{"sender":"friend","emoji":"❤️"}],"_reactions":{"friend":{"emoji":"❤️"}}});
        e.apply_linked("a", forwarded(original, "dest", "new"));
        let m = e.raw_message("a", "dest", id("new")).unwrap();
        assert_eq!(m["_local"], "photo.jpg");
        assert!(m["_receipt"].is_null() && m["_reactions"].is_null() && m["reply_to"].is_null());
        assert!(b(&m, "from_me") && !b(&m, "_history"));
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn sparse_and_on_demand_history_preserve_settings_and_revocations() {
        let e = Engine::fixture();
        let j = "123@s.whatsapp.net";
        let photo = json!({"id":"m","kind":"image","ts":1,"from_me":true});
        e.apply_linked("a",json!({"t":"chat","jid":j,"pinned":2,"archived":true,"mute_end":-1,"unread":4,"messages":[photo]}));
        e.apply_linked(
            "a",
            json!({"t":"msg","chat":j,"kind":"revoke","target":"m"}),
        );
        e.apply_linked(
            "a",
            json!({"t":"chat","jid":j,"mute_end":null,"pinned":null,"unread":null,"archived":null}),
        );
        e.apply_linked("a",json!({"t":"chat","jid":j,"sync_type":"ON_DEMAND","mute_end":0,"pinned":0,"unread":0,"archived":false,"messages":[photo,{"id":"older","kind":"text","ts":0}]}));
        let chat = e.chat_value("a", j);
        assert_eq!(chat["notification_settings"]["mute_for"], i32::MAX);
        assert_eq!(chat["positions"][0]["is_pinned"], true);
        assert_eq!(chat["positions"][0]["list"]["@type"], "chatListArchive");
        assert_eq!(chat["unread_count"], 4);
        let ms = e.messages("a", j);
        assert_eq!(ms.len(), 2);
        assert_eq!(ms[1]["kind"], "revoke");
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn initial_history_does_not_increment_unread() {
        let e = Engine::fixture();
        let j = "123@s.whatsapp.net";
        e.apply_linked("a",json!({"t":"chat","jid":j,"unread":4,"messages":[{"chat":j,"id":"m","kind":"text","text":"old","ts":1}]}));
        assert_eq!(e.chat_value("a", j)["unread_count"], 4);
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn reaction_before_message_survives_alias_merge() {
        let e = Engine::fixture();
        let old = "123@lid";
        let pn = "123@s.whatsapp.net";
        e.apply_linked("a",json!({"t":"msg","chat":old,"id":"reaction","kind":"reaction","target":"photo","sender":old,"emoji":"❤️","timestamp_ms":5}));
        e.apply_linked("a", json!({"t":"lid_map","maps":[{"lid":old,"pn":pn}]}));
        e.apply_linked(
            "a",
            json!({"t":"msg","chat":pn,"id":"photo","kind":"image","from_me":true,"ts":1}),
        );
        let ms = e.messages("a", pn);
        assert_eq!(ms.len(), 1);
        assert_eq!(
            message(&ms[0])["interaction_info"]["reactions"]["reactions"][0]["total_count"],
            1
        );
        e.apply_linked(
            "a",
            json!({"t":"msg","chat":old,"id":"photo","kind":"image","from_me":true,"ts":1}),
        );
        assert_eq!(e.messages("a", pn).len(), 1);
        std::fs::remove_dir_all(&e.root).unwrap();
    }
    #[test]
    fn finite_mutes_expire() {
        let c = chat("a", &json!({"mute_end":now()/1000-2}), &[]);
        assert_eq!(c["notification_settings"]["mute_for"], 0);
    }
}
