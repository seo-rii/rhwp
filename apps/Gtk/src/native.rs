pub mod actions;
mod editing;
pub mod graphics;
mod paging;

use crate::file_store::SourceFile;
use crate::viewport::{MAX_FRAME_DIMENSION, Viewport};
use anyhow::{Context, Result, anyhow, bail, ensure};
pub use editing::SelectionRect;
pub use editing::accessibility::{FormState, FormType, PageText};
pub use editing::actions::{ActionForm, ActionRequest, ActionStart, ObjectTarget};
pub use editing::clipboard::MAX_FRAGMENT_BYTES;
pub use editing::features::{FormattingValue, ParagraphAlignment, SearchOptions, SearchResult};
pub use editing::history::{Difference, History, MAX_LABEL_CHARS, Version};
pub use editing::objects::cell_block::{
    BorderChange, BorderScope, CellAppearance, CellBlockContext, CellChange, FillChange, GridRange,
};
pub use editing::objects::editable::{
    BodyObject, BodyObjectChange, BodyObjectContext, ObjectContext,
};
pub use editing::objects::{
    CharacterAppearance, ObjectCapabilities, OriginalPicture, PictureContext, TableGridAction,
};
pub use editing::recovery::RecoveryFile;
pub use editing::{
    Copied, Edit, EditReceipt, EditorView, Overlay, Pasted, PointSelection, Selection,
};
use libloading::Library;
use paging::Paging;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::ffi::{CStr, c_char};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::Duration;

const MAX_FRAME_BYTES: usize = MAX_FRAME_DIMENSION as usize * MAX_FRAME_DIMENSION as usize * 4;
const POLL_INTERVAL: Duration = Duration::from_millis(4);

type HostRequest = unsafe extern "C" fn(*const u8, usize, *const u8, usize) -> *mut c_char;
type Capabilities = unsafe extern "C" fn() -> *mut c_char;
type CopyBuffer = unsafe extern "C" fn(u64, *mut u8, usize) -> *mut c_char;
type ReleaseBuffer = unsafe extern "C" fn(u64) -> *mut c_char;
type FreeString = unsafe extern "C" fn(*mut c_char);

#[derive(Clone, Copy, Debug, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
struct Target {
    document_id: u64,
    revision: u64,
}

#[derive(Clone, Copy, Debug, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
struct Document {
    #[serde(flatten)]
    target: Target,
    font_generation: u64,
    page_count: u32,
    #[serde(default = "paging::complete")]
    page_count_complete: bool,
    #[serde(default)]
    layout_generation: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Deserialize)]
pub struct PageSize {
    pub width: f64,
    pub height: f64,
}

#[derive(Clone, Copy)]
pub struct Page {
    document: Document,
    pub index: u32,
    pub size: PageSize,
}

/// How an imported PDF was placed. The source PDF is never a save target.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PdfLayout {
    /// Positioned text boxes that keep the source page geometry.
    Fidelity,
    /// Recognized body text becomes editable paragraphs.
    Editable,
}

impl PdfLayout {
    fn option(self) -> &'static str {
        match self {
            Self::Fidelity => "fidelity",
            Self::Editable => "editable",
        }
    }

    pub fn label(self) -> &'static str {
        match self {
            Self::Fidelity => "PDF 원래 배치",
            Self::Editable => "PDF 편집용",
        }
    }
}

#[derive(Clone, Copy)]
pub struct Opened {
    pub page: Page,
    pub pdf: Option<PdfLayout>,
}

/// `pdfLayout` values the loaded Native library accepts on `workerOpen`.
#[derive(Clone, Copy, Default)]
struct PdfLayouts {
    fidelity: bool,
    editable: bool,
}

impl PdfLayouts {
    fn from_reply(capabilities: &Value) -> Self {
        let has = |layout: PdfLayout| {
            capabilities["pdfImportLayouts"]
                .as_array()
                .is_some_and(|names| names.iter().any(|name| name == layout.option()))
        };
        Self {
            fidelity: has(PdfLayout::Fidelity),
            editable: has(PdfLayout::Editable),
        }
    }

    fn accepts(self, layout: PdfLayout) -> bool {
        match layout {
            PdfLayout::Fidelity => self.fidelity,
            PdfLayout::Editable => self.editable,
        }
    }
}

/// Explains a failed PDF import. The Native error keeps its stable code.
fn explain_pdf(error: anyhow::Error) -> anyhow::Error {
    let message = format!("{error:#}");
    let reason = [
        (
            "PDF_TEXT_UNSUPPORTED",
            "이 PDF의 글자 그리기 방식은 아직 지원하지 않습니다.",
        ),
        ("PDF_PASSWORD", "암호가 걸린 PDF는 열 수 없습니다."),
        (
            "PDF_ENCRYPTION_UNSUPPORTED",
            "지원하지 않는 방식으로 암호화된 PDF입니다.",
        ),
        ("PDF_RESOURCE", "PDF가 가져오기 한도를 넘습니다."),
        ("PDF_PARSE_FAILED", "손상되었거나 올바르지 않은 PDF입니다."),
        ("PDF_INVALID_INPUT", "손상되었거나 올바르지 않은 PDF입니다."),
        (
            "_UNSUPPORTED",
            "이 PDF에는 아직 지원하지 않는 내용이 있습니다.",
        ),
    ]
    .into_iter()
    .find_map(|(code, reason)| message.contains(code).then_some(reason));
    match reason {
        Some(reason) => anyhow!("{reason} ({message})"),
        None => error,
    }
}

impl Page {
    pub fn same_document_revision(self, other: Self) -> bool {
        self.document.same_source(other.document)
            && self.document.layout_generation == other.document.layout_generation
    }

    pub fn at(self, index: u32, size: PageSize) -> Self {
        Self {
            index,
            size,
            ..self
        }
    }

    pub fn same_content(self, other: Self) -> bool {
        self.index == other.index && self.same_document_revision(other)
    }

    pub fn count(self) -> u32 {
        self.document.page_count
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FrameInfo {
    #[serde(flatten)]
    target: Target,
    font_generation: u64,
    layout_generation: Option<u64>,
    pixel_format: String,
    color_space: String,
    width: i32,
    height: i32,
    stride: usize,
    byte_length: usize,
    origin_x: i32,
    origin_y: i32,
}

pub struct Frame {
    pub width: i32,
    pub height: i32,
    pub stride: usize,
    pub origin_x: i32,
    pub origin_y: i32,
    pub pixels: Vec<u8>,
}

#[derive(Clone, Copy)]
struct Api {
    request: HostRequest,
    capabilities: Capabilities,
    graphics: Option<graphics::GraphicsApi>,
    copy: CopyBuffer,
    release: ReleaseBuffer,
    free: FreeString,
}

impl Api {
    fn load(path: &Path) -> Result<Self> {
        // The configured shared library must come from a trusted rhwp build. Pin it
        // for the process so native thread-local teardown cannot enter unloaded code.
        unsafe {
            let library = Library::new(path).with_context(|| {
                format!("Native 라이브러리를 열 수 없습니다 ({})", path.display())
            })?;
            let free = *library.get(b"rhwp_string_free\0")?;
            let api = Self {
                graphics: graphics::GraphicsApi::load(&library, free),
                request: *library.get(b"rhwp_native_host_request\0")?,
                capabilities: *library.get(b"rhwp_session_capabilities\0")?,
                copy: *library.get(b"rhwp_session_buffer_copy\0")?,
                release: *library.get(b"rhwp_session_buffer_release\0")?,
                free,
            };
            std::mem::forget(library);
            Ok(api)
        }
    }

    fn response(&self, pointer: *mut c_char) -> Result<Value> {
        response(self.free, pointer)
    }

    fn send(&self, message: Value, data: &[u8]) -> Result<Value> {
        let request = serde_json::to_vec(&message)?;
        let payload = if data.is_empty() {
            std::ptr::null()
        } else {
            data.as_ptr()
        };
        // Request and optional document bytes remain valid for the entire call.
        self.response(unsafe {
            (self.request)(request.as_ptr(), request.len(), payload, data.len())
        })
    }

    fn release_buffer(&self, buffer: u64) -> Result<()> {
        self.response(unsafe { (self.release)(buffer) })?;
        Ok(())
    }
}

fn response(free: FreeString, pointer: *mut c_char) -> Result<Value> {
    ensure!(!pointer.is_null(), "Native 응답이 비어 있습니다.");
    // This ABI returns an owned NUL-terminated UTF-8 JSON string.
    let parsed = unsafe {
        let result = serde_json::from_slice(CStr::from_ptr(pointer).to_bytes());
        (free)(pointer);
        result
    };
    checked(parsed?)
}

fn checked(value: Value) -> Result<Value> {
    ensure!(
        value["ok"].as_bool() == Some(true),
        "{}",
        value["error"]
            .as_str()
            .unwrap_or("Native 요청이 실패했습니다.")
    );
    Ok(value)
}

pub struct Worker {
    api: Api,
    handle: u64,
    active: Option<Document>,
    source: Option<SourceFile>,
    /// File name of an imported PDF, used only to name recovery copies.
    import_name: Option<String>,
    pdf_layouts: PdfLayouts,
    paging: Paging,
    preferred_x: Option<f64>,
    story: Option<editing::Story>,
    cells: Option<editing::actions::Cells>,
    overwrite: bool,
    supports_patch: bool,
    supports_wait: bool,
    accessibility: editing::accessibility::Capabilities,
    scenes: graphics::Scenes,
}

impl Worker {
    pub fn create() -> Result<Self> {
        let library = std::env::var_os("RHWP_NATIVE_LIBRARY")
            .map(PathBuf::from)
            .or_else(|| {
                let executable = std::env::current_exe().ok()?;
                let bundled = executable.parent()?.join("librhwp_native_ffi.so");
                bundled.is_file().then_some(bundled)
            })
            .unwrap_or_else(|| PathBuf::from("librhwp_native_ffi.so"));
        let mut api = Api::load(&library)?;
        let capabilities = api.response(unsafe { (api.capabilities)() })?;
        ensure!(
            capabilities["abiVersion"].as_u64() == Some(1)
                && capabilities["worker"].as_bool() == Some(true)
                && capabilities["renderTiledRegion"].as_bool() == Some(true),
            "Native ABI 1의 native-skia 라이브러리가 필요합니다."
        );
        if capabilities["gpuGl"]["hostFboRendering"] != true
            || capabilities["presentation"]["crossThreadHandles"] != true
        {
            api.graphics = None;
        }
        Self::start(
            api,
            capabilities["renderPatch"] == true,
            capabilities["workerWait"] == true,
            editing::accessibility::Capabilities::from_reply(&capabilities),
            PdfLayouts::from_reply(&capabilities),
            Paging::from_reply(&capabilities),
        )
    }

    pub fn sibling(&self) -> Result<Self> {
        Self::start(
            self.api,
            self.supports_patch,
            self.supports_wait,
            self.accessibility,
            self.pdf_layouts,
            self.paging,
        )
    }

    fn start(
        api: Api,
        supports_patch: bool,
        supports_wait: bool,
        accessibility: editing::accessibility::Capabilities,
        pdf_layouts: PdfLayouts,
        paging: Paging,
    ) -> Result<Self> {
        let response = api.send(
            json!({"op": "workerCreate", "config": {"maxOutstanding": 1}}),
            &[],
        )?;
        let handle = response["worker"]
            .as_u64()
            .context("Native worker 핸들이 없습니다.")?;
        Ok(Self {
            api,
            handle,
            scenes: Default::default(),
            active: None,
            source: None,
            import_name: None,
            pdf_layouts,
            paging,
            preferred_x: None,
            story: None,
            cells: None,
            overwrite: false,
            supports_patch,
            supports_wait,
            accessibility,
        })
    }

    fn wait(&self, accepted: Value, stop: &AtomicBool) -> Result<Value> {
        let id = accepted["requestId"]
            .as_u64()
            .context("Native 요청 번호가 없습니다.")?;
        let mut request = json!({"op": "workerPoll", "worker": self.handle});
        if self.supports_wait {
            request["waitMs"] = 10.into();
        }
        loop {
            ensure!(!stop.load(Ordering::Relaxed), "문서 창을 닫았습니다.");
            let mut response = self.api.send(request.clone(), &[])?;
            let completion = response["completion"].take();
            if !completion.is_null() {
                if completion["requestId"].as_u64() != Some(id) {
                    if let Some(buffer) = completion["buffer"].as_u64() {
                        self.api.release_buffer(buffer)?;
                    }
                    bail!("Native 응답이 요청과 일치하지 않습니다.");
                }
                if let Some(cleanup) = completion["saveCleanup"]["requestId"].as_u64() {
                    // A failed prepared-save publication may enqueue token retirement
                    // before the ABI returns the operation error.
                    self.wait(json!({"requestId": cleanup}), &AtomicBool::new(false))?;
                }
                return checked(completion);
            }
            if !self.supports_wait {
                std::thread::sleep(POLL_INTERVAL);
            }
        }
    }

    fn submit(&self, command: Value, stop: &AtomicBool) -> Result<Value> {
        self.wait(
            self.api.send(
                json!({"op": "workerSubmit", "worker": self.handle, "command": command}),
                &[],
            )?,
            stop,
        )
    }

    /// Sends bytes beside the request, for pictures and copied document fragments.
    fn submit_data(&self, op: &str, data: &[u8], stop: &AtomicBool) -> Result<Value> {
        let target = self.active.context("열린 문서가 없습니다.")?.target;
        self.wait(
            self.api.send(
                json!({"op": op, "worker": self.handle, "target": target}),
                data,
            )?,
            stop,
        )
    }

    pub fn open(&mut self, path: &Path, stop: &AtomicBool) -> Result<Page> {
        // The thumbnail and Sushi protocols require a final page count.
        Ok(self.open_file(path, false, false, stop)?.page)
    }

    /// Opens HWP, HWPX or PDF. A PDF is imported with its source page layout,
    /// or with editable body paragraphs when `pdf_editable` is set.
    pub fn open_file(
        &mut self,
        path: &Path,
        pdf_editable: bool,
        viewport: bool,
        stop: &AtomicBool,
    ) -> Result<Opened> {
        ensure!(!stop.load(Ordering::Relaxed), "문서 열기를 취소했습니다.");
        let (input, source) = SourceFile::open(path)?;
        let layout = match (crate::file_store::is_pdf(&input), pdf_editable) {
            (true, true) => PdfLayout::Editable,
            (true, false) => PdfLayout::Fidelity,
            (false, true) => {
                bail!("PDF 파일이 아닙니다. HWP·HWPX 문서는 열기…에서 선택해 주세요.")
            }
            (false, false) => {
                let page = self.open_document(&input, None, Some(source), viewport, stop)?;
                return Ok(Opened { page, pdf: None });
            }
        };
        ensure!(
            layout == PdfLayout::Fidelity || self.pdf_layouts.editable,
            "이 Native 라이브러리는 PDF 편집용 열기를 지원하지 않습니다."
        );
        // A library without the option still detects the PDF and keeps its page layout.
        let option = self.pdf_layouts.accepts(layout).then_some(layout);
        // The PDF stays untouched: without a save source the first save needs a new path.
        let page = self
            .open_document(&input, option, None, false, stop)
            .map_err(explain_pdf)?;
        self.import_name = source.path.file_name().map(|name| {
            name.to_string_lossy()
                .chars()
                .filter(|ch| !ch.is_control())
                .take(128)
                .collect()
        });
        Ok(Opened {
            page,
            pdf: Some(layout),
        })
    }

    pub fn open_bytes(
        &mut self,
        input: &[u8],
        source: Option<SourceFile>,
        stop: &AtomicBool,
    ) -> Result<Page> {
        self.open_document(input, None, source, false, stop)
    }

    fn open_document(
        &mut self,
        input: &[u8],
        pdf_layout: Option<PdfLayout>,
        source: Option<SourceFile>,
        viewport: bool,
        stop: &AtomicBool,
    ) -> Result<Page> {
        ensure!(!stop.load(Ordering::Relaxed), "문서 창을 닫았습니다.");
        let replace = self.active.map(|document| document.target);
        let op = self.paging.open_op(viewport);
        let mut request = json!({"op": op, "worker": self.handle, "replace": replace});
        if let Some(layout) = pdf_layout {
            request["pdfLayout"] = layout.option().into();
        }
        let mut opened = self.wait(self.api.send(request, input)?, stop)?;
        let document = Document::from_open(opened["info"].take(), op == "workerOpenViewport")?;
        self.active = Some(document);
        self.source = source;
        self.import_name = None;
        self.preferred_x = None;
        self.page(0, stop)
    }

    pub fn new_blank(&mut self, stop: &AtomicBool) -> Result<Page> {
        let replace = self.active.map(|document| document.target);
        let mut response = self.submit(json!({"op": "new", "replace": replace}), stop)?;
        let document: Document = serde_json::from_value(response["info"].take())?;
        self.active = Some(document);
        self.source = None;
        self.import_name = None;
        self.preferred_x = None;
        self.page(0, stop)
    }

    pub fn page(&self, index: u32, stop: &AtomicBool) -> Result<Page> {
        let document = self.active.context("열린 문서가 없습니다.")?;
        ensure!(index < document.page_count, "표시할 쪽이 없습니다.");
        let mut response = self.submit(
            json!({"op": "pageSize", "target": document.target, "page": index}),
            stop,
        )?;
        ensure!(
            serde_json::from_value::<Target>(response["target"].take())? == document.target
                && response["page"].as_u64() == Some(u64::from(index)),
            "쪽 크기 응답이 요청과 일치하지 않습니다."
        );
        let size = PageSize::parse(response["size"].take())?;
        Ok(Page {
            document,
            index,
            size,
        })
    }

    pub fn close_document(&mut self, stop: &AtomicBool) -> Result<()> {
        self.scenes = Default::default();
        if let Some(document) = self.active {
            self.submit(
                json!({"op": "closeDocument", "target": document.target}),
                stop,
            )?;
            self.active = None;
            self.source = None;
            self.import_name = None;
            self.preferred_x = None;
        }
        Ok(())
    }

    pub fn render(&self, page: Page, viewport: Viewport, stop: &AtomicBool) -> Result<Frame> {
        self.render_pixels(page, viewport, stop, "renderTiledRegion")
    }

    pub fn render_typing_band(
        &self,
        page: Page,
        viewport: Viewport,
        stop: &AtomicBool,
    ) -> Result<Frame> {
        let op = if self.supports_patch {
            "renderPatch"
        } else {
            "renderTiledRegion"
        };
        self.render_pixels(page, viewport, stop, op)
    }

    fn render_pixels(
        &self,
        page: Page,
        viewport: Viewport,
        stop: &AtomicBool,
        op: &str,
    ) -> Result<Frame> {
        let response = self.submit(
            json!({
                "op": op, "target": page.document.target,
                "fontGeneration": page.document.font_generation, "page": page.index,
                "region": viewport.region, "scale": viewport.scale,
            }),
            stop,
        )?;
        self.with_frame_buffer(response, |buffer, response| {
            self.copy_frame(buffer, response, page, viewport)
        })
    }

    fn with_frame_buffer<T>(
        &self,
        response: Value,
        read: impl FnOnce(u64, Value) -> Result<T>,
    ) -> Result<T> {
        let buffer = response["buffer"]
            .as_u64()
            .context("Native 픽셀 버퍼가 없습니다.")?;
        // A malformed preview scale still carries an owned Native buffer.
        let copied = read(buffer, response);
        let released = self.api.release_buffer(buffer);
        let frame = copied?;
        released?;
        Ok(frame)
    }

    fn copy_frame(
        &self,
        buffer: u64,
        response: Value,
        page: Page,
        viewport: Viewport,
    ) -> Result<Frame> {
        let frame: FrameInfo = serde_json::from_value(response)?;
        ensure!(
            frame.matches(page),
            "픽셀 응답의 문서 배치가 일치하지 않습니다."
        );
        ensure!(
            frame.pixel_format == "rgba8Premultiplied" && frame.color_space == "srgb",
            "지원하지 않는 픽셀 형식입니다."
        );
        ensure!(
            (1..=MAX_FRAME_DIMENSION).contains(&frame.width)
                && (1..=MAX_FRAME_DIMENSION).contains(&frame.height)
                && frame.stride >= frame.width as usize * 4
                && frame.byte_length <= MAX_FRAME_BYTES
                && frame.stride.checked_mul(frame.height as usize) == Some(frame.byte_length)
                && viewport.matches_pixels(
                    frame.origin_x,
                    frame.origin_y,
                    frame.width,
                    frame.height
                ),
            "Native 픽셀 버퍼의 크기 또는 원점이 올바르지 않습니다."
        );
        let mut pixels = vec![0; frame.byte_length];
        let copied = self
            .api
            .response(unsafe { (self.api.copy)(buffer, pixels.as_mut_ptr(), pixels.len()) })?;
        ensure!(
            copied["byteLength"].as_u64() == Some(pixels.len() as u64),
            "Native 픽셀 복사가 완료되지 않았습니다."
        );
        Ok(Frame {
            width: frame.width,
            height: frame.height,
            stride: frame.stride,
            origin_x: frame.origin_x,
            origin_y: frame.origin_y,
            pixels,
        })
    }

    fn finish(&self) -> Result<()> {
        let mut status = self
            .api
            .send(json!({"op": "workerClose", "worker": self.handle}), &[])?;
        while !status["isFinished"]
            .as_bool()
            .ok_or_else(|| anyhow!("Native worker 상태가 올바르지 않습니다."))?
        {
            std::thread::sleep(POLL_INTERVAL);
            status = self
                .api
                .send(json!({"op": "workerStatus", "worker": self.handle}), &[])?;
        }
        self.api
            .send(json!({"op": "workerRelease", "worker": self.handle}), &[])?;
        Ok(())
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        if let Err(error) = self.finish() {
            eprintln!("Native 문서 worker 종료 오류: {error:#}");
        }
    }
}
