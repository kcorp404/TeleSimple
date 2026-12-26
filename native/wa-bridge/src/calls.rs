//! One private duplex pipe per media type, owned by the desktop for the life of the call.
//! Closing the audio pipe also cancels setup or hangs up if the UI goes away.
use super::{Client, Out, emit, parse_jid, s};
use anyhow::{Result, ensure};
use async_channel::{Receiver, Sender, bounded};
use openh264::{
    OpenH264API,
    decoder::Decoder,
    encoder::{BitRate, Encoder, EncoderConfig, FrameRate, IntraFramePeriod},
    formats::{BgraSliceU8, YUVBuffer, YUVSource},
};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    sync::{
        Arc, LazyLock, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::windows::named_pipe::{ClientOptions, NamedPipeClient};
use wacore::types::call::{CallAction, IncomingCall};
use whatsapp_rust::voip::{CallEvent, CallHandle, VideoFrame, VideoState};
use whatsapp_rust::wacore_binary::JidExt;

static OFFERS: LazyLock<Mutex<HashMap<String, (Instant, IncomingCall)>>> =
    LazyLock::new(Default::default);
static BUSY: AtomicBool = AtomicBool::new(false);

pub fn observe(call: &IncomingCall) {
    let mut offers = OFFERS.lock().unwrap();
    offers.retain(|_, (at, _)| at.elapsed().as_secs() < 90);
    match &call.action {
        CallAction::Offer { call_id, .. } if !call.offline && offers.len() < 16 => {
            offers.insert(call_id.clone(), (Instant::now(), call.clone()));
        }
        CallAction::Terminate { call_id, .. } | CallAction::Accept { call_id, .. } => {
            offers.remove(call_id);
        }
        _ => {}
    }
}

struct Reservation;
impl Drop for Reservation {
    fn drop(&mut self) {
        BUSY.store(false, Ordering::Release);
    }
}

pub async fn command(client: Arc<Client>, cmd: Value, out: Out) -> Result<Value> {
    let id = s(&cmd, "offer");
    let incoming = if id.is_empty() {
        None
    } else {
        let (at, offer) = OFFERS
            .lock()
            .unwrap()
            .remove(id)
            .ok_or_else(|| anyhow::anyhow!("Call has ended"))?;
        ensure!(at.elapsed().as_secs() < 90, "Call expired");
        if cmd["decline"] == true {
            client.voip().reject(&offer).await?;
            return Ok(json!({}));
        }
        Some(offer)
    };
    ensure!(!BUSY.swap(true, Ordering::AcqRel), "Another call is active");
    let reservation = Reservation;
    let token = s(&cmd, "token").to_owned();
    ensure!(
        token.len() == 32 && token.bytes().all(|b| b.is_ascii_hexdigit()),
        "Invalid media pipe"
    );
    let path = format!(r"\\.\pipe\TeleSimple-{token}");
    let audio = ClientOptions::new().open(&path)?;
    let video = ClientOptions::new().open(format!("{path}-video"))?;
    let peer = parse_jid(s(&cmd, "chat"))?;
    let camera = cmd["video"] == true;
    let group = peer.is_group() || incoming.as_ref().is_some_and(|offer| offer.group.is_some());
    ensure!(!group || !camera, "Group video is unavailable");
    tokio::spawn(async move {
        let _guard = reservation;
        let report = |state: &str, call_id: &str| {
            emit(
                &out,
                json!({"t":"voip","token":token,"state":state,"call_id":call_id}),
            )
        };
        let (mic, source) = bounded(4);
        let (sink, speaker) = bounded(6);
        let (frames, camera_source) = bounded(2);
        let (display, remote) = bounded(3);
        let (control, commands) = bounded(8);
        let force = AtomicBool::new(false);
        let setup = async {
            let voip = client.voip();
            if let Some(offer) = &incoming {
                let answer = voip.accept(offer).audio(source, sink);
                return if camera {
                    answer.video(camera_source.clone(), display.clone())
                } else {
                    answer
                }
                .start()
                .await;
            }
            if group {
                return voip
                    .group_call_by_id(&peer)
                    .audio(source, sink)
                    .start()
                    .await;
            }
            let dial = voip.call(&peer).audio(source, sink);
            if camera {
                dial.video(camera_source.clone(), display.clone())
            } else {
                dial
            }
            .start()
            .await
        };
        let audio_io = audio_pipe(audio, mic, speaker, control);
        tokio::pin!(audio_io);
        let handle = tokio::select! {
            _ = &mut audio_io => {report("ended",""); return;},
            result = tokio::time::timeout(Duration::from_secs(45),setup) => match result {
                Ok(Ok(handle)) => handle,
                _ => {report("failed",""); return;}
            }
        };
        report("calling", handle.call_id());
        let state = tokio::select! {
            _ = &mut audio_io => "ended",
            _ = video_pipe(video, frames, remote, &force) => "failed",
            state = monitor(&handle, commands, camera_source, display, camera, group, &force, |state| report(state,handle.call_id())) => state
        };
        report(state, handle.call_id());
        let _ = tokio::time::timeout(Duration::from_secs(4), handle.terminate()).await;
    });
    Ok(json!({}))
}

// 0 + 960 signed little-endian samples at 16 kHz, or one control byte.
async fn audio_pipe(
    pipe: NamedPipeClient,
    mic: Sender<Vec<i16>>,
    speaker: Receiver<Vec<i16>>,
    control: Sender<u8>,
) -> Result<()> {
    let (mut read, mut write) = tokio::io::split(pipe);
    let capture = async {
        let mut buf = [0u8; 1920];
        loop {
            let kind = read.read_u8().await?;
            if kind == 0 {
                read.read_exact(&mut buf).await?;
                let samples = buf
                    .chunks_exact(2)
                    .map(|x| i16::from_le_bytes([x[0], x[1]]))
                    .collect();
                let _ = mic.try_send(samples);
            } else {
                control.send(kind).await?;
            }
        }
    };
    let playback = async {
        while let Ok(samples) = speaker.recv().await {
            let bytes: Vec<_> = samples.into_iter().flat_map(i16::to_le_bytes).collect();
            write.write_all(&bytes).await?;
        }
        Ok(())
    };
    tokio::select! { r = capture => r, r = playback => r }
}

async fn monitor(
    handle: &CallHandle,
    commands: Receiver<u8>,
    camera: Receiver<Vec<u8>>,
    display: Sender<VideoFrame>,
    mut video: bool,
    group: bool,
    force: &AtomicBool,
    report: impl Fn(&str),
) -> &'static str {
    let Some(mut events) = handle.take_events() else {
        return "failed";
    };
    let mut upgrade = None;
    let mut connected = false;
    let mut resumed = video;
    let mut tick = tokio::time::interval(Duration::from_millis(250));
    let start = Instant::now();
    loop {
        tokio::select! {
            _ = handle.wait_ended() => return "ended",
            _ = tick.tick() => {
                if !connected && handle.media_connected() { connected = true; report("connected"); }
                if !connected && start.elapsed().as_secs() >= 60 {return "timeout"}
            }
            event = events.recv() => match event {
                Ok(CallEvent::RelayAllocated) if group && !connected => {
                    connected = true;
                    report("connected");
                }
                Ok(CallEvent::VideoKeyframeNeeded) => force.store(true,Ordering::Release),
                Ok(CallEvent::PeerMuteChanged { muted,.. }) if !group => report(if muted {"muted"} else {"unmuted"}),
                Ok(CallEvent::PeerVideoStateChanged {state, upgrade_token, ..}) => {
                    if let Some(request) = upgrade_token { upgrade = Some(request); report("upgrade"); }
                    match state {
                        VideoState::Disabled | VideoState::Stopped | VideoState::Paused => report("hidden"),
                        VideoState::UpgradeReject | VideoState::UpgradeRejectByTimeout | VideoState::UpgradeCancelByTimeout => {
                            resumed = false; video = false; report("camera_off");
                        }
                        VideoState::UpgradeCancel => {upgrade = None; report("cancel_upgrade");}
                        _ => {}
                    }
                }
                Ok(CallEvent::MediaSetupFailed(_) | CallEvent::RelayAllocateFailed(_) | CallEvent::RelayAllocateTimedOut | CallEvent::RelayReconnectTimedOut) => return "failed",
                Ok(CallEvent::Closed(_)) | Err(_) => return "ended",
                _ => {}
            },
            command = commands.recv() => match command {
                Ok(c @ (1|2)) => { let _ = handle.set_muted(c==1).await; }
                Ok(3) if !video => {
                    force.store(true, Ordering::Release);
                    let result = if let Some(token) = upgrade.take() {
                        handle.accept_video(token,camera.clone(),display.clone()).await
                    } else if resumed {
                        handle.resume_video(camera.clone(),display.clone()).await
                    } else { handle.start_video(camera.clone(),display.clone()).await };
                    video = result.is_ok();
                    resumed = video;
                    if !video {report("camera_off");}
                }
                Ok(4) => {video = false; let _ = handle.stop_video().await;}
                Err(_) => return "ended",
                _ => {}
            }
        }
    }
}

fn encoder() -> Result<Encoder> {
    let config = EncoderConfig::new()
        .bitrate(BitRate::from_bps(600_000))
        .max_frame_rate(FrameRate::from_hz(15.0))
        .intra_frame_period(IntraFramePeriod::from_num_frames(30));
    Ok(Encoder::with_api_config(
        OpenH264API::from_source(),
        config,
    )?)
}

async fn video_pipe(
    pipe: NamedPipeClient,
    frames: Sender<Vec<u8>>,
    remote: Receiver<VideoFrame>,
    force: &AtomicBool,
) -> Result<()> {
    let (mut read, mut write) = tokio::io::split(pipe);
    let capture = async {
        let mut encoder_state = None;
        let mut pixels = Vec::new();
        loop {
            let w = read.read_u32_le().await? as usize;
            let h = read.read_u32_le().await? as usize;
            ensure!(w > 0 && h > 0 && w <= 1920 && h <= 1920 && w % 2 == 0 && h % 2 == 0);
            pixels.resize(w * h * 4, 0);
            read.read_exact(&mut pixels).await?;
            if frames.is_full() {
                force.store(true, Ordering::Release);
                continue;
            }
            let yuv = YUVBuffer::from_bgra8_source(BgraSliceU8::new(&pixels, (w, h)));
            let keyframe = force.swap(false, Ordering::AcqRel);
            if encoder_state.is_none() {
                encoder_state = Some(encoder()?);
            } else if keyframe && let Some(codec) = &mut encoder_state {
                codec.force_intra_frame();
            }
            let data = encoder_state.as_mut().unwrap().encode(&yuv)?.to_vec();
            if !data.is_empty() {
                let _ = frames.try_send(data);
            }
        }
    };
    let playback = async {
        let mut decoder = None;
        while let Ok(frame) = remote.recv().await {
            if decoder.is_none() {
                decoder = Some(Decoder::new()?);
            }
            let Ok(Some(decoded)) = decoder.as_mut().unwrap().decode(&frame.data) else {
                continue;
            };
            let (w, h) = decoded.dimensions();
            if w > 1920 || h > 1920 {
                continue;
            }
            let mut rgba = vec![0; w * h * 4];
            decoded.write_rgba8(&mut rgba);
            for pixel in rgba.chunks_exact_mut(4) {
                pixel.swap(0, 2);
            }
            write.write_u32_le(w as u32).await?;
            write.write_u32_le(h as u32).await?;
            write.write_u8(frame.orientation).await?;
            write.write_all(&rgba).await?;
        }
        Ok(())
    };
    tokio::select! {r = capture => r, r = playback => r}
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::net::windows::named_pipe::{NamedPipeServer, ServerOptions};

    async fn pair(name: &str) -> Result<(NamedPipeServer, NamedPipeClient)> {
        let path = format!(r"\\.\pipe\TeleSimple-test-{}-{name}", std::process::id());
        let server = ServerOptions::new()
            .first_pipe_instance(true)
            .create(&path)?;
        let client = ClientOptions::new().open(path)?;
        server.connect().await?;
        Ok((server, client))
    }

    #[tokio::test]
    async fn windows_audio_round_trip_and_mute() -> Result<()> {
        let (mut app, bridge) = pair("audio").await?;
        let (mic, input) = bounded(1);
        let (output, speaker) = bounded(1);
        let (control, signals) = bounded(1);
        let io = tokio::spawn(audio_pipe(bridge, mic, speaker, control));
        let bytes: Vec<u8> = (0..960i16).flat_map(i16::to_le_bytes).collect();
        app.write_u8(1).await?;
        app.write_u8(0).await?;
        app.write_all(&bytes).await?;
        assert_eq!(signals.recv().await?, 1);
        let samples = input.recv().await?;
        assert_eq!(samples[959], 959);
        output.send(samples).await?;
        let mut result = [0; 1920];
        app.read_exact(&mut result).await?;
        assert_eq!(bytes, result);
        drop(app);
        tokio::time::timeout(Duration::from_secs(3), io)
            .await??
            .unwrap_err();
        Ok(())
    }

    #[tokio::test]
    async fn windows_video_round_trip() -> Result<()> {
        let (mut app, bridge) = pair("video").await?;
        let (frames, stream) = bounded(2);
        let (display, remote) = bounded(2);
        let force = AtomicBool::new(false);
        let test = async {
            let pixels = [20u8, 40, 220, 255].repeat(320 * 240);
            for i in 0..3 {
                app.write_u32_le(320).await?;
                app.write_u32_le(240).await?;
                app.write_all(&pixels).await?;
                let data = stream.recv().await?;
                display
                    .send(
                        VideoFrame::builder()
                            .data(data)
                            .keyframe(i == 0)
                            .orientation(1)
                            .timestamp(i * 6000)
                            .generation(1)
                            .build(),
                    )
                    .await?;
            }
            assert_eq!(app.read_u32_le().await?, 320);
            assert_eq!(app.read_u32_le().await?, 240);
            assert_eq!(app.read_u8().await?, 1);
            let mut decoded = vec![0; pixels.len()];
            app.read_exact(&mut decoded).await?;
            assert!(decoded[2] > 180 && decoded[0] < 60);
            Ok(())
        };
        tokio::select! {
            result = test => result,
            result = video_pipe(bridge,frames,remote,&force) => panic!("video ended: {result:?}"),
            _ = tokio::time::sleep(Duration::from_secs(8)) => panic!("no frame"),
        }
    }
}
