pub mod accessibility;
pub(super) mod actions;
pub(super) mod clipboard;
pub(super) mod features;
pub(super) mod history;
#[cfg(test)]
mod live_tests;
pub(super) mod objects;
pub(super) mod recovery;

use super::{Document, Page, Worker};
use crate::file_store::{MAX_DOCUMENT_BYTES, SourceFile};
use crate::viewport::Rect;
use anyhow::{Context, Result, bail, ensure};
pub use clipboard::{Copied, Pasted};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use unicode_segmentation::UnicodeSegmentation;

#[derive(Clone, Debug, Deserialize, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct CellPathEntry {
    control: u32,
    cell: u32,
    paragraph: u32,
}

#[derive(Clone, Debug, Deserialize, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
struct Position {
    section: u32,
    paragraph: u32,
    scalar_offset: u32,
    cell_path: Vec<CellPathEntry>,
    /// Which side of an inline object the caret is on. Older libraries omit it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    inline_affinity: Option<Value>,
}

impl Position {
    /// Both positions are in different cells of one table.
    fn shares_table(&self, other: &Self) -> bool {
        let (Some((cell, outer)), Some((other_cell, other_outer))) =
            (self.cell_path.split_last(), other.cell_path.split_last())
        else {
            return false;
        };
        (self.section, self.paragraph) == (other.section, other.paragraph)
            && outer == other_outer
            && cell.control == other_cell.control
            && cell.cell != other_cell.cell
    }
}

#[derive(Clone, Debug, Deserialize, PartialEq, Eq, Serialize)]
pub struct Selection {
    anchor: Position,
    focus: Position,
}

impl Selection {
    pub fn focus_in_body_table(&self) -> bool {
        self.focus.cell_path.len() == 1
    }
}

#[derive(Clone, Copy, Debug, Deserialize)]
pub struct Caret {
    pub page: u32,
    pub x: f64,
    pub y: f64,
    pub height: f64,
}

#[derive(Clone, Copy, Debug, Deserialize)]
pub struct SelectionRect {
    pub page: u32,
    pub bounds: Rect,
}

#[derive(Clone, Debug, Default)]
pub struct Overlay {
    pub caret: Option<Caret>,
    pub rects: Vec<SelectionRect>,
}

impl Selection {
    /// The innermost table around the caret, as a source for the clipboard.
    pub fn table_source(&self) -> Value {
        json!({"kind": "table", "position": self.focus})
    }
}

/// Text outside the body that is being edited: a header, footer or note.
#[derive(Clone, Debug, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Story {
    kind: String,
    /// A longer cell path is inside a table or text box of this story.
    path_length: usize,
    #[serde(skip)]
    page: u32,
}

impl Story {
    fn is_header_footer(&self) -> bool {
        matches!(self.kind.as_str(), "header" | "footer")
    }

    pub fn label(&self) -> &'static str {
        match self.kind.as_str() {
            "header" => "머리말",
            "footer" => "꼬리말",
            "footnote" => "각주",
            _ => "미주",
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct EditorView {
    pub selection: Option<Selection>,
    pub overlay: Overlay,
    pub dirty: bool,
    pub composing: bool,
    pub has_selection: bool,
    pub collapsed_caret: bool,
    /// The caret is in a table cell or text box, not merely in a header or note.
    pub in_cell: bool,
    pub story: Option<Story>,
    pub cells: Option<actions::Cells>,
    pub overwrite: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct EditorInfo {
    #[serde(flatten)]
    pub(super) document: Document,
    is_dirty: bool,
    composition_id: Option<u64>,
    selection: Option<Selection>,
}

impl EditorInfo {
    fn check_paste_target(&self, page: u32, (source, selection): &(Page, Selection)) -> Result<()> {
        // A queued caret move can change the selection without advancing the revision.
        ensure!(
            source.index == page
                && source.document.target == self.document.target
                && source.document.font_generation == self.document.font_generation
                && self.selection.as_ref() == Some(selection)
                && self.composition_id.is_none(),
            "붙여넣을 위치가 변경되었습니다. 다시 시도해 주세요."
        );
        Ok(())
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum PointSelection {
    Caret,
    Extend,
    Word,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WordContext {
    position: Position,
    absolute_start_scalar: u32,
    cursor_scalar: u32,
    text: String,
}

impl WordContext {
    fn word_selection(self) -> Result<Selection> {
        let cursor = self.cursor_scalar;
        let mut start = 0;
        let mut bounds = (0, 0);
        for unit in self.text.split_word_bounds() {
            // The ABI uses Unicode scalar offsets even when a word contains a
            // combining sequence or an emoji. At EOL retain the last unit.
            let end = start + unit.chars().count() as u32;
            bounds = (start, end);
            if cursor < end {
                break;
            }
            start = end;
        }
        let mut anchor = self.position.clone();
        let mut focus = self.position;
        // 낱말 끝은 다른 글자 위치이므로 커서가 지나온 개체 수를 물려받지 않는다.
        anchor.inline_affinity = None;
        focus.inline_affinity = None;
        anchor.scalar_offset = self
            .absolute_start_scalar
            .checked_add(bounds.0)
            .context("단어 시작 범위 오류")?;
        focus.scalar_offset = self
            .absolute_start_scalar
            .checked_add(bounds.1)
            .context("단어 끝 범위 오류")?;
        Ok(Selection { anchor, focus })
    }
}

#[derive(Clone)]
pub enum Edit {
    Accessible(Page, Selection),
    Form(Page, accessibility::FormEdit),
    Point {
        x: f64,
        y: f64,
        mode: PointSelection,
    },
    Insert(String),
    Preedit(String),
    FinishComposition {
        commit: bool,
    },
    Command(Value),
    Undo,
    Redo,
    ToggleOverwrite,
    Clipboard {
        cut: bool,
    },
    Paste {
        target: (Page, Selection),
        content: Pasted,
    },
}

impl Edit {
    /// Anything but these two ends the choice of table cells.
    fn leaves_cells(&self) -> bool {
        !matches!(self, Self::FinishComposition { .. } | Self::ToggleOverwrite)
    }
}

pub struct EditReceipt {
    pub page: Page,
    pub editor: EditorView,
    pub clipboard: Option<Copied>,
    pub error: Option<String>,
}

impl EditReceipt {
    pub fn save_completed(&self) -> bool {
        self.error.is_none() && !self.editor.dirty && !self.editor.composing
    }
}

impl Worker {
    fn read_editor(&mut self, stop: &AtomicBool) -> Result<EditorInfo> {
        let response = self.submit(json!({"op": "info"}), stop)?;
        let info: EditorInfo = serde_json::from_value(response["info"].clone())?;
        self.active = Some(info.document);
        Ok(info)
    }

    fn current(&self, mut command: Value, stop: &AtomicBool) -> Result<Value> {
        command["target"] =
            serde_json::to_value(self.active.context("열린 문서가 없습니다.")?.target)?;
        let response = self.submit(command, stop)?;
        ensure!(
            response["kind"] != "cancelled",
            "문서 요청이 취소되었습니다."
        );
        Ok(response)
    }

    fn apply_outcome(&mut self, response: &Value) -> Result<()> {
        let outcome = &response["outcome"];
        if let Some(revision) = outcome["outcome"]["revision"]
            .as_u64()
            .or_else(|| outcome["revision"].as_u64())
        {
            self.active
                .as_mut()
                .context("열린 문서가 없습니다.")?
                .target
                .revision = revision;
        }
        Ok(())
    }

    fn edit_command(&mut self, command: Value, stop: &AtomicBool) -> Result<Value> {
        let response = self.current(command, stop)?;
        self.apply_outcome(&response)?;
        Ok(response)
    }

    fn finish_composition(
        &mut self,
        composition: Option<u64>,
        commit: bool,
        stop: &AtomicBool,
    ) -> Result<()> {
        if let Some(id) = composition {
            let op = if commit {
                "commitComposition"
            } else {
                "cancelComposition"
            };
            self.edit_command(json!({"op": op, "compositionId": id}), stop)?;
        }
        Ok(())
    }

    fn apply_edit(&mut self, edit: Edit, page: u32, stop: &AtomicBool) -> Result<Option<Copied>> {
        let mut info = self.read_editor(stop)?;
        if let Some(cells) = self.cells.take_if(|_| edit.leaves_cells()) {
            let refused = match &edit {
                Edit::Clipboard { .. } => true,
                Edit::Command(command) => matches!(
                    command["command"].as_str(),
                    Some("deleteBackward" | "deleteForward")
                ),
                _ => false,
            };
            if refused {
                // Acting on the one cell with the caret would not be what is shown.
                self.cells = Some(cells);
                bail!(
                    "여러 칸을 고른 동안에는 글을 지우거나 복사할 수 없습니다. 한 칸 안의 글을 골라 주세요."
                );
            }
        }
        if matches!(edit, Edit::ToggleOverwrite) {
            self.overwrite = !self.overwrite;
            return Ok(None);
        }
        if let Edit::Form(snapshot, form) = edit {
            ensure!(
                info.document.target == snapshot.document.target && info.composition_id.is_none(),
                "문서가 변경되어 양식 값을 바꿀 수 없습니다."
            );
            self.edit_command(form.command(), stop)?;
            return Ok(None);
        }
        if let Edit::Accessible(snapshot, selection) = edit {
            ensure!(
                snapshot.index == page
                    && info.document.target == snapshot.document.target
                    && info.document.font_generation == snapshot.document.font_generation
                    && info.composition_id.is_none(),
                "문서가 변경되어 이전 문단의 선택을 적용할 수 없습니다."
            );
            let op = if info.selection.is_some() {
                "setSelection"
            } else {
                "beginEdit"
            };
            self.preferred_x = None;
            self.edit_command(json!({"op":op,"selection":selection}), stop)?;
            return Ok(None);
        }
        if let Edit::FinishComposition { commit } = edit {
            self.finish_composition(info.composition_id, commit, stop)?;
            return Ok(None);
        }
        if let Edit::Point { x, y, mode } = edit {
            self.finish_composition(info.composition_id, true, stop)?;
            if info.composition_id.is_some() {
                info = self.read_editor(stop)?;
            }
            let dragged = info
                .selection
                .as_ref()
                .filter(|_| mode == PointSelection::Extend)
                .map(|selection| selection.anchor.clone());
            if mode == PointSelection::Word && self.enter_story(&info, page, x, y, stop)? {
                return Ok(None);
            }
            let mut request = json!({"op": "hitTest", "page": page, "x": x, "y": y});
            if let Some(story) = &self.story {
                request["headerFooter"] = story.is_header_footer().into();
                // A drag that began in a header or note stays inside it.
                if let Some(anchor) = dragged
                    .as_ref()
                    .filter(|anchor| anchor.cell_path.len() == story.path_length)
                {
                    request["within"] = json!(anchor);
                }
            }
            let hit = self.current(request, stop)?;
            let focus: Position = serde_json::from_value(hit["hit"]["position"].clone())?;
            if let Some(anchor) = &dragged
                && anchor.shares_table(&focus)
            {
                return self.drag_cells(page, anchor, &focus, stop).map(|()| None);
            }
            let anchor = dragged.unwrap_or_else(|| focus.clone());
            let op = if info.selection.is_some() {
                "setSelection"
            } else {
                "beginEdit"
            };
            self.preferred_x = None;
            self.edit_command(
                json!({"op": op, "selection": Selection { anchor, focus }}),
                stop,
            )?;
            if mode == PointSelection::Word {
                let mut reply = self.current(json!({"op":"imeContext"}), stop)?;
                let context: WordContext = serde_json::from_value(reply["context"].take())?;
                let selection = context.word_selection()?;
                self.edit_command(json!({"op":"setSelection","selection":selection}), stop)?;
            }
            return Ok(None);
        }
        ensure!(
            info.selection.is_some(),
            "편집할 본문이나 표의 셀을 클릭해 주세요."
        );
        if let Edit::Paste { target, content } = edit {
            info.check_paste_target(page, &target)?;
            self.preferred_x = None;
            self.paste(content, stop)?;
            return Ok(None);
        }
        let command = match edit {
            Edit::Preedit(text) if text.is_empty() => {
                self.finish_composition(info.composition_id, false, stop)?;
                return Ok(None);
            }
            Edit::Preedit(text) => {
                let id = match info.composition_id {
                    Some(id) => id,
                    None => {
                        let over = self.overwrite
                            && info.selection.as_ref().is_some_and(|s| s.anchor == s.focus);
                        let op = if over {
                            "beginOverwriteComposition"
                        } else {
                            "beginComposition"
                        };
                        self.edit_command(json!({"op": op}), stop)?["outcome"]["compositionId"]
                            .as_u64()
                            .context("한글 조합을 시작할 수 없습니다.")?
                    }
                };
                self.preferred_x = None;
                json!({"op": "updateComposition", "compositionId": id, "text": text})
            }
            Edit::Insert(text) if info.composition_id.is_some() => {
                let id = info.composition_id.unwrap();
                self.edit_command(
                    json!({"op": "updateComposition", "compositionId": id, "text": text}),
                    stop,
                )?;
                self.finish_composition(Some(id), true, stop)?;
                return Ok(None);
            }
            Edit::Insert(text) if self.overwrite => json!({"op": "executeCommand",
                "command": {"command": "overwriteText", "text": text}}),
            Edit::Insert(text) => json!({"op": "replace", "text": text}),
            Edit::Undo if info.composition_id.is_some() => {
                self.finish_composition(info.composition_id, false, stop)?;
                return Ok(None);
            }
            Edit::Undo => json!({"op": "undo"}),
            Edit::Redo => json!({"op": "redo"}),
            Edit::Command(mut command) => {
                if matches!(command["command"].as_str(), Some("moveUp" | "moveDown")) {
                    command["preferredX"] = json!(self.preferred_x);
                }
                json!({"op": "executeCommand", "command": command})
            }
            Edit::Clipboard { cut } => {
                self.finish_composition(info.composition_id, true, stop)?;
                self.preferred_x = None;
                return self.copy_selection(cut, stop);
            }
            Edit::Accessible(..)
            | Edit::Form(..)
            | Edit::FinishComposition { .. }
            | Edit::Point { .. }
            | Edit::Paste { .. }
            | Edit::ToggleOverwrite => unreachable!(),
        };
        if info.composition_id.is_some() && command["op"] != "updateComposition" {
            self.finish_composition(info.composition_id, true, stop)?;
        }
        let response = self.edit_command(command, stop)?;
        self.preferred_x = response["preferredX"].as_f64();
        Ok(None)
    }

    fn editor_receipt(
        &mut self,
        page: u32,
        follow_caret: bool,
        stop: &AtomicBool,
    ) -> Result<EditReceipt> {
        let info = self.read_editor(stop)?;
        let mut overlay = Overlay::default();
        let previous = self.story.take();
        if let Some(selection) = &info.selection {
            let mut request = json!({"op": "caretRect", "position": selection.focus});
            // A header is drawn on many pages; keep the caret on the one being edited.
            if let Some(story) = previous
                .as_ref()
                .filter(|story| selection.focus.cell_path.len() >= story.path_length)
            {
                request["page"] = story.page.min(info.document.page_count - 1).into();
            }
            let caret = match self.current(request.clone(), stop) {
                Err(_) if request["page"].is_u64() => {
                    request.as_object_mut().unwrap().remove("page");
                    self.current(request, stop)
                }
                caret => caret,
            };
            match caret {
                Ok(caret) => {
                    overlay.caret = serde_json::from_value(caret["caret"].clone())?;
                    self.story = caret["caret"]
                        .get("story")
                        .map(|story| serde_json::from_value::<Option<Story>>(story.clone()))
                        .transpose()?
                        .flatten();
                    if let (Some(story), Some(caret)) = (&mut self.story, overlay.caret) {
                        story.page = caret.page;
                    }
                }
                // A new header may not be drawn on any page yet.
                Err(_) if !selection.focus.cell_path.is_empty() => self.story = previous,
                Err(error) => return Err(error),
            }
            if selection.anchor != selection.focus {
                let mut request = json!({"op": "selectionRects", "selection": selection});
                if let Some(story) = &self.story {
                    request["page"] = story.page.into();
                }
                let rects = self.current(request, stop)?;
                overlay.rects = serde_json::from_value(rects["rects"].clone())?;
            }
        }
        self.keep_cells(&info);
        if let Some(cells) = &self.cells {
            overlay.rects = cells.rects();
        }
        let page = if follow_caret {
            overlay.caret.map_or(page, |caret| caret.page)
        } else {
            page
        };
        let page = page.min(info.document.page_count.saturating_sub(1));
        Ok(EditReceipt {
            page: self.page(page, stop)?,
            editor: EditorView {
                selection: info.selection.clone(),
                overlay,
                dirty: info.is_dirty,
                composing: info.composition_id.is_some(),
                has_selection: info.selection.is_some(),
                collapsed_caret: info.selection.as_ref().is_some_and(|s| s.anchor == s.focus),
                in_cell: info.selection.as_ref().is_some_and(|selection| {
                    let outside = self.story.as_ref().map_or(0, |story| story.path_length);
                    selection.focus.cell_path.len() > outside
                }),
                story: self.story.clone(),
                cells: self.cells.clone(),
                overwrite: self.overwrite,
            },
            clipboard: None,
            error: None,
        })
    }

    pub fn edit(&mut self, edit: Edit, page: u32, stop: &AtomicBool) -> Result<EditReceipt> {
        let follow_caret = !matches!(edit, Edit::FinishComposition { .. });
        let action = self.apply_edit(edit, page, stop);
        let mut receipt = self.editor_receipt(page, follow_caret && action.is_ok(), stop)?;
        match action {
            Ok(clipboard) => receipt.clipboard = clipboard,
            Err(error) => receipt.error = Some(format!("{error:#}")),
        }
        Ok(receipt)
    }

    pub fn save(
        &mut self,
        destination: Option<&Path>,
        page: u32,
        stop: &AtomicBool,
    ) -> Result<EditReceipt> {
        let saving = self.publish(destination, stop);
        let mut receipt = self.editor_receipt(page, false, stop)?;
        if let Err(error) = saving {
            receipt.error = Some(format!("{error:#}"));
        }
        Ok(receipt)
    }

    fn publish(&mut self, destination: Option<&Path>, stop: &AtomicBool) -> Result<()> {
        let info = self.read_editor(stop)?;
        self.finish_composition(info.composition_id, true, stop)?;
        let source = self.source.as_ref();
        let path = destination
            .or_else(|| source.map(|source| source.path.as_path()))
            .context("다른 이름으로 저장할 경로를 선택해 주세요.")?;
        let extension = path
            .extension()
            .and_then(|ext| ext.to_str())
            .unwrap_or_default()
            .to_ascii_lowercase();
        ensure!(
            matches!(extension.as_str(), "hwp" | "hwpx"),
            "저장할 파일 이름은 .hwp 또는 .hwpx로 끝나야 합니다."
        );
        let target = self.active.context("열린 문서가 없습니다.")?.target;
        let prepared = self.current(json!({"op": "prepareSave", "format": extension}), stop)?;
        let token = prepared["token"]
            .as_u64()
            .context("저장 요청의 번호가 없습니다.")?;
        let written = (|| {
            let buffer = prepared["buffer"]
                .as_u64()
                .context("저장 버퍼가 없습니다.")?;
            let data = (|| {
                ensure!(
                    prepared["documentId"].as_u64() == Some(target.document_id)
                        && prepared["revision"].as_u64() == Some(target.revision),
                    "현재 문서와 다른 저장 결과를 받았습니다."
                );
                ensure!(
                    prepared["report"]["count"].as_u64() == Some(0),
                    "이 형식으로 저장하면 일부 내용이 손실될 수 있습니다. 문서를 유지합니다."
                );
                let length = prepared["byteLength"]
                    .as_u64()
                    .context("저장 버퍼 크기가 없습니다.")?;
                ensure!(
                    (1..=MAX_DOCUMENT_BYTES).contains(&length),
                    "저장 버퍼 크기가 올바르지 않습니다."
                );
                let mut data = vec![0; length as usize];
                // The buffer is still live on the owning thread; data is sized to the reply.
                let copied = self
                    .api
                    .response(unsafe { (self.api.copy)(buffer, data.as_mut_ptr(), data.len()) })?;
                ensure!(
                    copied["byteLength"].as_u64() == Some(length),
                    "저장할 바이트를 읽을 수 없습니다."
                );
                Ok::<_, anyhow::Error>(data)
            })();
            let released = self.api.release_buffer(buffer);
            let data = data?;
            released?;
            ensure!(!stop.load(Ordering::Relaxed), "저장을 취소했습니다.");
            SourceFile::publish(source, path, &data)
        })();
        let (op, publication) = match written {
            Ok(source) => ("acknowledgeSave", Ok(source)),
            Err(error) => ("cancelSave", Err(error)),
        };
        let checkpoint = self.submit(
            json!({"op": op, "documentId": target.document_id, "token": token}),
            &AtomicBool::new(false),
        );
        let source = publication?;
        let checkpoint =
            checkpoint.context("파일을 게시했지만 저장 상태를 확인하지 못했습니다.")?;
        if checkpoint["isDirty"] != false
            || checkpoint["status"]["savedRevision"].as_u64() != Some(target.revision)
        {
            bail!("파일을 게시했지만 현재 문서가 저장된 것으로 표시할 수 없습니다.");
        }
        self.source = Some(source);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_clean_acknowledged_save_can_resume_a_document_transition() {
        let mut receipt = EditReceipt {
            page: Page {
                document: serde_json::from_value(json!({
                    "documentId": 1, "revision": 2, "fontGeneration": 3, "pageCount": 1,
                }))
                .unwrap(),
                index: 0,
                size: super::super::PageSize {
                    width: 100.0,
                    height: 200.0,
                },
            },
            editor: EditorView::default(),
            clipboard: None,
            error: Some("원본이 외부에서 바뀌었습니다.".into()),
        };
        assert!(!receipt.save_completed());
        receipt.error = None;
        receipt.editor.dirty = true;
        assert!(!receipt.save_completed());
        receipt.editor.dirty = false;
        receipt.editor.composing = true;
        assert!(!receipt.save_completed());
        receipt.editor.composing = false;
        assert!(receipt.save_completed());
    }

    #[test]
    fn pending_paste_requires_the_original_selection_and_idle_ime() {
        let mut info: EditorInfo = serde_json::from_value(json!({
            "documentId": 1, "revision": 2, "fontGeneration": 3, "pageCount": 2,
            "isDirty": false,
            "selection": {
                "anchor": {"section": 0, "paragraph": 1, "scalarOffset": 0, "cellPath": []},
                "focus": {"section": 0, "paragraph": 1, "scalarOffset": 4, "cellPath": []}
            }
        }))
        .unwrap();
        let page = Page {
            document: info.document,
            index: 0,
            size: super::super::PageSize {
                width: 100.0,
                height: 200.0,
            },
        };
        let target = (page, info.selection.clone().unwrap());
        info.check_paste_target(0, &target).unwrap();
        assert!(info.check_paste_target(1, &target).is_err());
        info.selection.as_mut().unwrap().anchor.scalar_offset = 4;
        assert!(info.check_paste_target(0, &target).is_err());
        info.selection = Some(target.1.clone());
        info.composition_id = Some(7);
        assert!(info.check_paste_target(0, &target).is_err());
        info.composition_id = None;
        info.document.font_generation += 1;
        assert!(info.check_paste_target(0, &target).is_err());
        info.document = page.document;
        info.document.target.revision += 1;
        assert!(info.check_paste_target(0, &target).is_err());
        info.document = page.document;
        info.document.target.document_id += 1;
        assert!(info.check_paste_target(0, &target).is_err());
    }

    #[test]
    fn a_drag_selects_cells_only_between_cells_of_one_table() {
        let at = |paragraph: u32, path: &[(u32, u32)]| -> Position {
            let path: Vec<_> = path
                .iter()
                .map(|(control, cell)| json!({"control": control, "cell": cell, "paragraph": 0}))
                .collect();
            serde_json::from_value(json!({"section": 0, "paragraph": paragraph,
                "scalarOffset": 0, "cellPath": path}))
            .unwrap()
        };
        assert!(at(1, &[(0, 0)]).shares_table(&at(1, &[(0, 3)])));
        assert!(at(1, &[(0, 2), (1, 0)]).shares_table(&at(1, &[(0, 2), (1, 1)])));
        for other in [
            at(1, &[]),
            at(1, &[(0, 0)]),
            at(1, &[(1, 3)]),
            at(2, &[(0, 3)]),
            at(1, &[(0, 3), (0, 0)]),
        ] {
            assert!(!at(1, &[(0, 0)]).shares_table(&other));
        }
    }

    #[test]
    fn unicode_boundaries_keep_native_scalar_offsets_and_table_position() {
        let position = Position {
            section: 2,
            paragraph: 7,
            scalar_offset: 105,
            cell_path: vec![CellPathEntry {
                control: 3,
                cell: 2,
                paragraph: 1,
            }],
            inline_affinity: None,
        };
        for (cursor, expected) in [
            (0, (100, 102)),
            (3, (103, 106)),
            (7, (107, 110)),
            (10, (107, 110)),
        ] {
            let s = WordContext {
                position: position.clone(),
                absolute_start_scalar: 100,
                cursor_scalar: cursor,
                text: "한글 e\u{301}x 👩‍💻".into(),
            }
            .word_selection()
            .unwrap();
            assert_eq!((s.anchor.scalar_offset, s.focus.scalar_offset), expected);
            assert_eq!(
                (s.anchor.cell_path, s.focus.cell_path),
                (position.cell_path.clone(), position.cell_path.clone())
            );
        }
    }
}
