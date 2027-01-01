#![allow(unsafe_op_in_unsafe_fn)]
use crate::{Out, b, n, s};
use anyhow::{Result, bail};
use base64::{Engine as _, engine::general_purpose::STANDARD as B64};
use serde_json::{Value, json};
use std::{
    ffi::{CStr, CString},
    ptr,
};
#[allow(
    non_upper_case_globals,
    non_camel_case_types,
    non_snake_case,
    dead_code
)]
mod ffi {
    include!(concat!(env!("OUT_DIR"), "/ntg.rs"));
}
use ffi::*;
pub struct Calls {
    handle: *mut ntg_instance,
    context: Box<Out>,
    strings: Vec<CString>,
}
unsafe impl Send for Calls {}
unsafe fn text(p: *const std::ffi::c_char) -> String {
    if p.is_null() {
        String::new()
    } else {
        CStr::from_ptr(p).to_string_lossy().into_owned()
    }
}
fn check(code: ntg_result) -> Result<()> {
    if code != 0 {
        bail!("Call media error ({code}): {}", unsafe {
            text(ntg_last_error())
        })
    }
    Ok(())
}
unsafe extern "C" fn signal(
    _: *mut ntg_instance,
    user: i64,
    data: *const u8,
    len: usize,
    context: *mut std::ffi::c_void,
) {
    let tx = &*(context as *const Out);
    if !data.is_null() && len < 1024 * 1024 {
        let _=tx.send(json!({"event":"callSignal","user_id":user,"data":B64.encode(std::slice::from_raw_parts(data,len))}));
    }
}
unsafe extern "C" fn connection(
    _: *mut ntg_instance,
    user: i64,
    state: ntg_connection_info,
    context: *mut std::ffi::c_void,
) {
    let tx = &*(context as *const Out);
    let _ = tx.send(json!({"event":"callConnection","user_id":user,"state":state.state}));
}
unsafe extern "C" fn upgrade(
    _: *mut ntg_instance,
    user: i64,
    state: ntg_media_state,
    context: *mut std::ffi::c_void,
) {
    let tx = &*(context as *const Out);
    let _=tx.send(json!({"event":"callRemoteMedia","user_id":user,"muted":state.muted,"camera_off":state.video_paused||state.video_stopped}));
}
unsafe extern "C" fn frames(
    _: *mut ntg_instance,
    user: i64,
    mode: ntg_stream_mode,
    device: ntg_stream_device,
    frames: *const ntg_frame,
    len: usize,
    context: *mut std::ffi::c_void,
) {
    if frames.is_null() || len == 0 || (device != 2 && device != 3) {
        return;
    }
    use std::sync::atomic::{AtomicI64, Ordering};
    static LAST_LOCAL: AtomicI64 = AtomicI64::new(0);
    static LAST_REMOTE: AtomicI64 = AtomicI64::new(0);
    let last = if mode == 0 { &LAST_LOCAL } else { &LAST_REMOTE };
    let stamp = crate::now();
    let prior = last.load(Ordering::Relaxed);
    if stamp - prior < 83
        || last
            .compare_exchange(prior, stamp, Ordering::Relaxed, Ordering::Relaxed)
            .is_err()
    {
        return;
    }
    let f = &*frames;
    let expected = f.frame_data.width as usize * f.frame_data.height as usize * 4;
    if f.data.is_null() || f.data_len < expected || expected > 1920 * 1080 * 4 {
        return;
    }
    let tx = &*(context as *const Out);
    let _=tx.send(json!({"event":"callFrame","user_id":user,"local":mode==0,"width":f.frame_data.width,"height":f.frame_data.height,"rotation":f.frame_data.rotation,"data":B64.encode(std::slice::from_raw_parts(f.data,expected))}));
}
impl Calls {
    pub fn new(tx: Out) -> Result<Self> {
        unsafe {
            let handle = ntg_instance_create();
            if handle.is_null() {
                bail!("Could not initialize call media")
            }
            let mut c = Self {
                handle,
                context: Box::new(tx),
                strings: vec![],
            };
            let ctx = &mut *c.context as *mut Out as *mut std::ffi::c_void;
            check(ntg_on_signaling_data_callback(handle, Some(signal), ctx))?;
            check(ntg_on_connection_change_callback(
                handle,
                Some(connection),
                ctx,
            ))?;
            check(ntg_on_frames_callback(handle, Some(frames), ctx))?;
            check(ntg_on_upgrade_callback(handle, Some(upgrade), ctx))?;
            Ok(c)
        }
    }
    fn string(&mut self, s: &str) -> *mut std::ffi::c_char {
        self.strings
            .push(CString::new(s.replace('\0', "")).unwrap());
        self.strings.last().unwrap().as_ptr() as *mut _
    }
    pub fn request(&mut self, cmd: &str, args: &Value) -> Result<Value> {
        unsafe {
            let user = n(args, "user_id");
            match cmd {
                "protocol" => {
                    let mut p: ntg_protocol = std::mem::zeroed();
                    check(ntg_get_protocol(&mut p))?;
                    let versions = if p.library_versions.is_null() {
                        vec![]
                    } else {
                        std::slice::from_raw_parts(p.library_versions, p.library_versions_len)
                            .iter()
                            .map(|p| text(*p))
                            .collect::<Vec<_>>()
                    };
                    let result = json!({"@type":"callProtocol","udp_p2p":p.udp_p2p,"udp_reflector":p.udp_reflector,"min_layer":p.min_layer,"max_layer":p.max_layer,"library_versions":versions,"native_version":text(ntg_get_version())});
                    ntg_protocol_free(&mut p);
                    return Ok(result);
                }
                "devices" => {
                    let mut d: ntg_media_devices = std::mem::zeroed();
                    check(ntg_get_media_devices(&mut d))?;
                    let list = |p: *mut ntg_device_info, len: usize| {
                        if p.is_null() {
                            vec![]
                        } else {
                            std::slice::from_raw_parts(p, len)
                                .iter()
                                .map(|d| json!({"name":text(d.name),"id":text(d.metadata)}))
                                .collect::<Vec<_>>()
                        }
                    };
                    let result = json!({"microphones":list(d.microphone,d.microphone_len),"speakers":list(d.speaker,d.speaker_len),"cameras":list(d.camera,d.camera_len)});
                    ntg_media_devices_free(&mut d);
                    return Ok(result);
                }
                "prepare" | "media" => {
                    if cmd == "prepare" {
                        check(ntg_create_p2p_call(self.handle, user))?
                    }
                    let mut d: ntg_media_devices = std::mem::zeroed();
                    check(ntg_get_media_devices(&mut d))?;
                    let default = |p: *mut ntg_device_info, len: usize| {
                        if len > 0 && !p.is_null() {
                            text((*p).metadata)
                        } else {
                            String::new()
                        }
                    };
                    let microphone = if s(args, "microphone").is_empty() {
                        default(d.microphone, d.microphone_len)
                    } else {
                        s(args, "microphone").into()
                    };
                    let speaker = if s(args, "speaker").is_empty() {
                        default(d.speaker, d.speaker_len)
                    } else {
                        s(args, "speaker").into()
                    };
                    let camera = if s(args, "camera").is_empty() {
                        default(d.camera, d.camera_len)
                    } else {
                        s(args, "camera").into()
                    };
                    ntg_media_devices_free(&mut d);
                    let mut mic = ntg_audio_description {
                        media_source: 4,
                        sample_rate: 48000,
                        channel_count: 1,
                        input: self.string(&microphone),
                        keep_open: false,
                    };
                    let mut spk = ntg_audio_description {
                        media_source: 4,
                        sample_rate: 48000,
                        channel_count: 2,
                        input: self.string(&speaker),
                        keep_open: false,
                    };
                    let mut cam = ntg_video_description {
                        media_source: 4,
                        width: 1280,
                        height: 720,
                        fps: 30,
                        input: self.string(&camera),
                        keep_open: false,
                    };
                    check(ntg_set_stream_sources(
                        self.handle,
                        user,
                        0,
                        ntg_media_description {
                            microphone: &mut mic,
                            speaker: ptr::null_mut(),
                            camera: if b(args, "video") {
                                &mut cam
                            } else {
                                ptr::null_mut()
                            },
                            screen: ptr::null_mut(),
                        },
                    ))?;
                    check(ntg_set_stream_sources(
                        self.handle,
                        user,
                        1,
                        ntg_media_description {
                            microphone: ptr::null_mut(),
                            speaker: &mut spk,
                            camera: ptr::null_mut(),
                            screen: ptr::null_mut(),
                        },
                    ))?;
                }
                "connect" => {
                    let ready = &args["ready"];
                    let key = B64.decode(s(ready, "encryption_key"))?;
                    check(ntg_skip_exchange(
                        self.handle,
                        user,
                        key.as_ptr(),
                        key.len(),
                        b(args, "outgoing"),
                    ))?;
                    let values = ready["servers"].as_array().cloned().unwrap_or_default();
                    let tags = values
                        .iter()
                        .map(|s| {
                            B64.decode(crate::s(&s["type"], "peer_tag"))
                                .unwrap_or_default()
                        })
                        .collect::<Vec<_>>();
                    let mut servers = vec![];
                    for (i, v) in values.iter().enumerate() {
                        let t = &v["type"];
                        servers.push(ntg_rtc_server {
                            id: n(v, "id") as u64,
                            ipv4: self.string(s(v, "ip_address")),
                            ipv6: self.string(s(v, "ipv6_address")),
                            port: n(v, "port") as u16,
                            username: self.string(s(t, "username")),
                            password: self.string(s(t, "password")),
                            turn: s(t, "@type") == "callServerTypeTelegramReflector"
                                || b(t, "supports_turn"),
                            stun: b(t, "supports_stun"),
                            tcp: b(t, "is_tcp"),
                            peer_tag: tags[i].as_ptr() as *mut u8,
                            peer_tag_len: tags[i].len(),
                        })
                    }
                    let mut versions = ready["protocol"]["library_versions"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .map(|v| self.string(v.as_str().unwrap_or("")) as *const _)
                        .collect::<Vec<_>>();
                    let custom = self.string(s(ready, "custom_parameters"));
                    check(ntg_connect_p2p(
                        self.handle,
                        user,
                        servers.as_ptr(),
                        servers.len(),
                        versions.as_mut_ptr(),
                        versions.len(),
                        b(ready, "allow_p2p"),
                        custom,
                    ))?;
                }
                "signal" => {
                    let data = B64.decode(s(args, "data"))?;
                    check(ntg_send_signaling_data(
                        self.handle,
                        user,
                        data.as_ptr(),
                        data.len(),
                    ))?
                }
                "mute" => {
                    let mut result = false;
                    check(if b(args, "muted") {
                        ntg_mute(self.handle, user, &mut result)
                    } else {
                        ntg_unmute(self.handle, user, &mut result)
                    })?
                }
                "stop" => {
                    check(ntg_stop(self.handle, user))?;
                    self.strings.clear()
                }
                _ => bail!("Unknown call media operation"),
            }
            Ok(json!({"@type":"ok"}))
        }
    }
}
impl Drop for Calls {
    fn drop(&mut self) {
        unsafe { ntg_instance_destroy(self.handle) }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn bundled_native_protocol_is_available() {
        let (out, _) = tokio::sync::mpsc::unbounded_channel();
        let mut calls = Calls::new(out).unwrap();
        let p = calls.request("protocol", &json!({})).unwrap();
        assert!(!s(&p, "native_version").is_empty());
        assert!(n(&p, "max_layer") >= n(&p, "min_layer"));
        assert!(!p["library_versions"].as_array().unwrap().is_empty());
    }
}
