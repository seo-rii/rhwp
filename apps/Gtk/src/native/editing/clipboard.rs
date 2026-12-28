use super::Worker;
use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::AtomicBool;

/// Rich text above this size is not offered or read. Plain text has its own input limit.
pub const MAX_FRAGMENT_BYTES: usize = 16 * 1024 * 1024;

/// What a copy offers to other programs and to other windows of this app.
#[derive(Clone, Default)]
pub struct Copied {
    pub text: String,
    pub html: Option<String>,
    /// Keeps tables, pictures and styles between rhwp windows.
    pub fragment: Option<Arc<Vec<u8>>>,
}

#[derive(Clone)]
pub enum Pasted {
    Text(String),
    Html(String),
    Fragment(Arc<Vec<u8>>),
    Picture(Arc<Vec<u8>>),
}

impl Pasted {
    pub fn is_large_text(&self, limit: usize) -> bool {
        matches!(self, Self::Text(text) if text.len() > limit)
    }
}

impl Worker {
    /// Copies the selection, then removes it for a cut.
    pub(super) fn copy_selection(
        &mut self,
        cut: bool,
        stop: &AtomicBool,
    ) -> Result<Option<Copied>> {
        let reply = self.current(json!({"op": "copySelection"}), stop)?;
        let Some(text) = reply["payload"]["plainText"].as_str() else {
            return Ok(None);
        };
        let selection = self.read_editor(stop)?.selection;
        let copied = Copied {
            text: text.to_owned(),
            html: reply["payload"]["html"].as_str().map(str::to_owned),
            // A selection the fragment format cannot hold is still copied as text.
            fragment: self
                .copy_fragment(json!({"kind": "text", "selection": selection}), stop)
                .ok(),
        };
        if cut {
            self.edit_command(json!({"op": "cutSelection"}), stop)?;
        }
        Ok(Some(copied))
    }

    /// Reads a table or picture as one fragment, with the text it shows.
    pub fn copy_object(&mut self, source: Value, stop: &AtomicBool) -> Result<Copied> {
        let fragment = self.copy_fragment(source, stop)?;
        Ok(Copied {
            fragment: Some(fragment),
            ..Default::default()
        })
    }

    fn copy_fragment(&self, source: Value, stop: &AtomicBool) -> Result<Arc<Vec<u8>>> {
        let reply = self.current(json!({"op": "copyFragment", "source": source}), stop)?;
        self.take_buffer(&reply, MAX_FRAGMENT_BYTES).map(Arc::new)
    }

    /// Copies a reply's buffer to this process and releases it.
    pub(super) fn take_buffer(&self, reply: &Value, limit: usize) -> Result<Vec<u8>> {
        let buffer = reply["buffer"]
            .as_u64()
            .context("Native 응답에 내용이 없습니다.")?;
        let copied = (|| {
            let length = reply["byteLength"]
                .as_u64()
                .and_then(|length| usize::try_from(length).ok())
                .filter(|length| (1..=limit).contains(length))
                .context("Native 응답의 크기가 올바르지 않습니다.")?;
            let mut bytes = vec![0; length];
            // The buffer stays live on this thread until it is released below.
            let copy = self
                .api
                .response(unsafe { (self.api.copy)(buffer, bytes.as_mut_ptr(), length) })?;
            ensure!(
                copy["byteLength"].as_u64() == Some(length as u64),
                "Native 응답의 내용을 읽을 수 없습니다."
            );
            Ok(bytes)
        })();
        let released = self.api.release_buffer(buffer);
        let bytes = copied?;
        released?;
        Ok(bytes)
    }

    pub(super) fn paste(&mut self, content: Pasted, stop: &AtomicBool) -> Result<()> {
        let reply = match content {
            Pasted::Text(text) => {
                self.edit_command(json!({"op": "pasteText", "text": text}), stop)?;
                return Ok(());
            }
            // The engine reads tables and `data:` pictures only through this request.
            Pasted::Html(html) => self.submit_data("workerPasteHtml", html.as_bytes(), stop)?,
            Pasted::Fragment(bytes) => self.submit_data("workerPasteFragment", &bytes, stop)?,
            Pasted::Picture(bytes) => self.submit_data("workerInsertPicture", &bytes, stop)?,
        };
        ensure!(reply["kind"] != "cancelled", "문서 요청이 취소되었습니다.");
        self.apply_outcome(&reply)
    }

    /// Writes the document in a format other programs read. The open document keeps its own file.
    pub fn export_markup(
        &mut self,
        page: super::Page,
        format: &str,
        destination: &Path,
        stop: &AtomicBool,
    ) -> Result<()> {
        self.feature_document(page, stop)?;
        let caps = self.api.response(unsafe { (self.api.capabilities)() })?;
        let limit = caps["maxDocumentMarkupBytes"]
            .as_u64()
            .and_then(|bytes| usize::try_from(bytes).ok())
            .context("이 Native 라이브러리는 이 형식의 내보내기를 지원하지 않습니다.")?;
        let reply = self.current(
            json!({"op": "exportDocumentMarkup", "format": format, "maxOutputBytes": limit}),
            stop,
        )?;
        let bytes = self.take_buffer(&reply, limit)?;
        super::features::publish_new_file(destination, &bytes, stop)
    }
}
