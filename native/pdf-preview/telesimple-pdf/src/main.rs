//! TeleSimple PDF preview helper.
//!
//! Renders PDF pages with Carmine's renderer (`pdfcraft-render`, hayro-based). TeleSimple talks to
//! it with JSON lines: commands on stdin, one `{"t":"resp",...}` per command on stdout.
//!
//!   {"id":1,"cmd":"open","path":"C:\\a.pdf"}                → {"doc":1,"pages":[{"w":595.0,"h":842.0}],"encrypted":false}
//!   {"id":2,"cmd":"render","doc":1,"page":0,"width":360,"out":"C:\\p.png","preview":true}
//!                                                          → {"width":360,"height":509,"ms":31}
//!   {"id":3,"cmd":"close","doc":1}                         → {}
//!
//! Pages are drawn onto white and written as opaque PNGs. Nothing is sent anywhere.

use std::collections::HashMap;
use std::io::{BufRead, Write};
use std::sync::Arc;

use pdfcraft_render::{PageRenderer, RenderConfig, RenderRequest, RequestKind, inspect};
use serde_json::{Value, json};

/// Files larger than this are not opened for a preview.
const MAX_FILE: u64 = 512 * 1024 * 1024;
/// A rendered preview is never wider or taller than this.
const MAX_SIDE_PX: u32 = 4096;

struct Doc {
    renderer: PageRenderer,
    pages: Vec<(f32, f32)>,
}

fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v.get(k).and_then(|x| x.as_str()).unwrap_or("")
}

fn open(path: &str) -> Result<(Doc, bool), String> {
    let meta = std::fs::metadata(path).map_err(|e| format!("can't read the file: {e}"))?;
    if meta.len() > MAX_FILE {
        return Err("the PDF is too large to preview".into());
    }
    let bytes = Arc::new(std::fs::read(path).map_err(|e| format!("can't read the file: {e}"))?);
    let info = inspect(bytes.clone(), None).map_err(|e| e.to_string())?;
    let pages: Vec<(f32, f32)> = info.pages.iter().map(|p| (p.width, p.height)).collect();
    if pages.is_empty() {
        return Err("the PDF has no pages".into());
    }
    let renderer = PageRenderer::new(bytes, RenderConfig { reject_oversize: true, ..Default::default() });
    Ok((Doc { renderer, pages }, info.encrypted))
}

/// Premultiplied RGBA → RGB on white, written as PNG.
fn write_png(path: &str, width: u32, height: u32, rgba: &[u8]) -> Result<(), String> {
    let mut rgb = Vec::with_capacity(width as usize * height as usize * 3);
    for px in rgba.chunks_exact(4) {
        let inv = 255 - u16::from(px[3]);
        for c in &px[..3] {
            rgb.push((u16::from(*c) + inv).min(255) as u8);
        }
    }
    let tmp = format!("{path}.part");
    {
        let file = std::fs::File::create(&tmp).map_err(|e| e.to_string())?;
        let mut enc = png::Encoder::new(std::io::BufWriter::new(file), width, height);
        enc.set_color(png::ColorType::Rgb);
        enc.set_depth(png::BitDepth::Eight);
        enc.set_compression(png::Compression::Fast);
        let mut writer = enc.write_header().map_err(|e| e.to_string())?;
        writer.write_image_data(&rgb).map_err(|e| e.to_string())?;
    }
    std::fs::rename(&tmp, path).map_err(|e| e.to_string())
}

fn render(doc: &mut Doc, cmd: &Value) -> Result<Value, String> {
    let page = cmd.get("page").and_then(Value::as_u64).unwrap_or(0) as usize;
    let &(w_pt, h_pt) = doc.pages.get(page).ok_or("no such page")?;
    let want = cmd.get("width").and_then(Value::as_u64).unwrap_or(360).clamp(16, u64::from(MAX_SIDE_PX)) as f32;
    let mut scale = want / w_pt.max(1.0);
    if h_pt * scale > MAX_SIDE_PX as f32 {
        scale = MAX_SIDE_PX as f32 / h_pt.max(1.0);
    }
    let preview = cmd.get("preview").and_then(Value::as_bool).unwrap_or(false);
    let r = doc.renderer.render(RenderRequest { page, kind: RequestKind::Pixels, tile: None, scale, tag: 0, preview });
    if let Some(e) = r.error {
        return Err(e);
    }
    let out = s(cmd, "out");
    if out.is_empty() {
        return Err("missing out path".into());
    }
    write_png(out, r.width, r.height, &r.rgba)?;
    Ok(json!({"width": r.width, "height": r.height, "ms": r.millis}))
}

fn main() {
    let stdin = std::io::stdin();
    let mut stdout = std::io::stdout().lock();
    let mut docs: HashMap<u64, Doc> = HashMap::new();
    let mut next = 1u64;
    for line in stdin.lock().lines() {
        let Ok(line) = line else { break };
        let Ok(cmd) = serde_json::from_str::<Value>(&line) else { continue };
        let id = cmd.get("id").cloned().unwrap_or(Value::Null);
        // A malformed page must not take the helper down with it.
        let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| -> Result<Value, String> {
            match s(&cmd, "cmd") {
                "open" => {
                    let (doc, encrypted) = open(s(&cmd, "path"))?;
                    let pages: Vec<Value> = doc.pages.iter().map(|(w, h)| json!({"w": w, "h": h})).collect();
                    let handle = next;
                    next += 1;
                    docs.insert(handle, doc);
                    Ok(json!({"doc": handle, "pages": pages, "encrypted": encrypted}))
                }
                "render" => {
                    let handle = cmd.get("doc").and_then(Value::as_u64).unwrap_or(0);
                    let doc = docs.get_mut(&handle).ok_or("document is not open")?;
                    render(doc, &cmd)
                }
                "close" => {
                    docs.remove(&cmd.get("doc").and_then(Value::as_u64).unwrap_or(0));
                    Ok(json!({}))
                }
                other => Err(format!("unknown command {other}")),
            }
        }))
        .unwrap_or_else(|_| Err("the PDF couldn't be drawn".into()));
        let reply = match result {
            Ok(data) => json!({"t": "resp", "id": id, "ok": true, "data": data}),
            Err(e) => json!({"t": "resp", "id": id, "ok": false, "error": e}),
        };
        if writeln!(stdout, "{reply}").and_then(|()| stdout.flush()).is_err() {
            break;
        }
    }
}
