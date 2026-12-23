//! Runs entries of the shared editing menu and keeps the state they depend on:
//! a block of table cells and the header, footer or note being edited.

use super::super::Target;
use super::Worker;
use super::{Document, EditReceipt, EditorInfo, Page, Position, Selection, SelectionRect, Story};
use crate::native::actions::{Action, Needs, catalog, evaluate, walk};
use crate::viewport::Rect;
use anyhow::{Context, Result, bail, ensure};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashSet;
use std::sync::atomic::AtomicBool;

/// A block of table cells. The text selection stays on one place in its first cell.
#[derive(Clone, Debug)]
pub struct Cells {
    target: Target,
    page: u32,
    endpoints: Selection,
    bounds: Vec<Rect>,
    pub count: usize,
}

impl Cells {
    pub(super) fn rects(&self) -> Vec<SelectionRect> {
        self.bounds
            .iter()
            .map(|&bounds| SelectionRect {
                page: self.page,
                bounds,
            })
            .collect()
    }
}

/// A picture, shape, equation or chart that was pointed at.
#[derive(Clone)]
pub struct ObjectTarget {
    source: Page,
    pub address: Value,
    hit: Value,
    state: Value,
}

impl ObjectTarget {
    fn belongs_to(&self, page: Page) -> bool {
        self.source.same_document_revision(page)
    }

    pub fn belongs_to_same_document(&self, other: &Self) -> bool {
        self.belongs_to(other.source)
    }

    /// Only pictures can be copied on their own.
    pub fn picture_source(&self) -> Option<Value> {
        self.hit["properties"]
            .get("originalWidth")
            .map(|_| json!({"kind": "picture", "address": self.address}))
    }

    /// Whether this object has what the entry works on.
    pub fn accepts(&self, action: &Action) -> bool {
        action.when.as_deref().is_none_or(|path| {
            let scope = json!({"hit": self.hit, "state": self.state});
            walk(&scope, path).is_some_and(|found| !found.is_null() && found != &Value::Bool(false))
        })
    }
}

#[derive(Clone)]
pub struct ActionRequest {
    pub name: String,
    pub object: Option<ObjectTarget>,
    pub objects: Vec<ObjectTarget>,
    /// The chosen row of an entry that starts with a list.
    pub row: Option<Value>,
}

/// What the entry needs from the user before it can run.
pub struct ActionForm {
    pub page: Page,
    pub request: ActionRequest,
    pub scope: Value,
    /// Rows to choose from. The entry is opened again with the chosen one.
    pub rows: Option<Vec<Value>>,
}

pub enum ActionStart {
    Form(Box<ActionForm>),
    Done(Box<EditReceipt>),
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CellSelection {
    #[serde(flatten)]
    endpoints: Selection,
    bounds: Vec<Rect>,
    selected_cell_count: usize,
}

impl Worker {
    /// Names of the features this library declares. A size limit also counts as one.
    pub fn features(&self) -> Result<HashSet<String>> {
        let capabilities = self.api.response(unsafe { (self.api.capabilities)() })?;
        Ok(capabilities
            .as_object()
            .into_iter()
            .flatten()
            .filter(|(_, value)| {
                value.as_bool().unwrap_or(false) || value.as_u64().is_some_and(|limit| limit > 0)
            })
            .map(|(name, _)| name.clone())
            .collect())
    }

    fn query(&self, query: Value, stop: &AtomicBool) -> Result<Value> {
        let mut reply = self.current(json!({"op": "documentQuery", "query": query}), stop)?;
        Ok(reply["data"].take())
    }

    pub(super) fn drag_cells(
        &mut self,
        page: u32,
        anchor: &Position,
        focus: &Position,
        stop: &AtomicBool,
    ) -> Result<()> {
        let document = self.active.context("열린 문서가 없습니다.")?;
        self.cells = self.select_cells(document, page, anchor, focus, stop)?;
        let caret = Selection {
            anchor: anchor.clone(),
            focus: anchor.clone(),
        };
        self.preferred_x = None;
        self.edit_command(json!({"op": "setSelection", "selection": caret}), stop)?;
        Ok(())
    }

    fn select_cells(
        &self,
        document: Document,
        page: u32,
        anchor: &Position,
        focus: &Position,
        stop: &AtomicBool,
    ) -> Result<Option<Cells>> {
        let mut reply = self.current(
            json!({"op": "tableCellSelection", "page": page,
                "fontGeneration": document.font_generation, "anchor": anchor, "focus": focus}),
            stop,
        )?;
        let block: Option<CellSelection> = serde_json::from_value(reply["selection"].take())?;
        Ok(block
            .filter(|block| block.selected_cell_count > 1)
            .map(|block| Cells {
                target: document.target,
                page,
                endpoints: block.endpoints,
                bounds: block.bounds,
                count: block.selected_cell_count,
            }))
    }

    /// An edit ends the choice of cells, since rows or columns may have moved.
    pub(super) fn keep_cells(&mut self, info: &EditorInfo) {
        self.cells.take_if(|cells| {
            cells.target != info.document.target
                || info
                    .selection
                    .as_ref()
                    .is_none_or(|selection| selection.anchor != selection.focus)
        });
    }

    /// Puts the caret in a header or footer, or in the text of a note number, that was
    /// clicked twice. Returns false when the click was on ordinary body text.
    pub(super) fn enter_story(
        &mut self,
        info: &EditorInfo,
        page: u32,
        x: f64,
        y: f64,
        stop: &AtomicBool,
    ) -> Result<bool> {
        if self.story.is_some() || !self.features()?.contains("storyTextEditing") {
            return Ok(false);
        }
        let mut hit = self.current(
            json!({"op": "hitTest", "page": page, "x": x, "y": y, "headerFooter": true}),
            stop,
        )?["hit"]
            .take();
        let position: Position = serde_json::from_value(hit["position"].take())?;
        let caret = &hit["caret"];
        let story: Option<Story> = caret
            .get("story")
            .cloned()
            .and_then(|story| serde_json::from_value(story).ok());
        if story.is_some_and(|story| story.is_header_footer()) {
            self.place(info, &position, stop)?;
            return Ok(true);
        }
        for is_header in [true, false] {
            let area = self.current(
                json!({"op": "headerFooter", "page": page, "isHeader": is_header}),
                stop,
            )?;
            let bounds: Option<Rect> =
                serde_json::from_value(area["headerFooter"]["bounds"].clone()).unwrap_or(None);
            if bounds
                .is_some_and(|b| x >= b.x && y >= b.y && x <= b.x + b.width && y <= b.y + b.height)
            {
                self.begin_object_edit(info, page, stop)?;
                self.edit_story(
                    json!({"kind": "openHeaderFooter", "page": page, "isHeader": is_header}),
                    stop,
                )?;
                return Ok(true);
            }
        }
        // The number is as wide as about half of its line height.
        let beside = caret["page"].as_u64() == Some(page.into())
            && caret["x"]
                .as_f64()
                .zip(caret["height"].as_f64())
                .is_some_and(|(at, height)| (at - x).abs() <= height * 0.6);
        if beside
            && !self.query(json!({"kind": "noteAt", "position": position}), stop)?["note"].is_null()
        {
            self.place(info, &position, stop)?;
            self.edit_story(json!({"kind": "openNote"}), stop)?;
            return Ok(true);
        }
        Ok(false)
    }

    fn place(&mut self, info: &EditorInfo, position: &Position, stop: &AtomicBool) -> Result<()> {
        let op = if info.selection.is_some() {
            "setSelection"
        } else {
            "beginEdit"
        };
        self.preferred_x = None;
        self.edit_command(
            json!({"op": op, "selection": {"anchor": position, "focus": position}}),
            stop,
        )?;
        Ok(())
    }

    fn edit_story(&mut self, action: Value, stop: &AtomicBool) -> Result<Value> {
        self.edit_command(
            json!({"op": "executeCommand",
                "command": {"command": "editStory", "action": action}}),
            stop,
        )
    }

    /// The object at a point, for entries of the shared "object" menu.
    pub fn object_target(
        &mut self,
        source: Page,
        sheet: u32,
        x: f64,
        y: f64,
        stop: &AtomicBool,
    ) -> Result<Option<ObjectTarget>> {
        self.feature_document(source, stop)?;
        let mut reply = self.current(
            json!({"op": "pictureObjectAt", "page": sheet, "x": x, "y": y,
                "includeShapes": true, "includeEquations": true}),
            stop,
        )?;
        let Some(hit) = ["picture", "shape", "equation"]
            .into_iter()
            .map(|kind| reply[kind].take())
            .find(|hit| !hit.is_null())
        else {
            return Ok(None);
        };
        let address = hit["address"].clone();
        let state = self.query(json!({"kind": "objectState", "object": address}), stop)?;
        Ok(Some(ObjectTarget {
            source,
            address,
            hit,
            state,
        }))
    }

    /// Opens an entry: reads what it shows, or runs it when nothing has to be asked.
    pub fn start_action(
        &mut self,
        page: Page,
        request: ActionRequest,
        stop: &AtomicBool,
    ) -> Result<ActionStart> {
        let action = catalog()
            .action(&request.name)
            .context("편집 메뉴에 없는 동작입니다.")?;
        for object in request.object.iter().chain(&request.objects) {
            ensure!(
                object.belongs_to(page),
                "문서가 바뀌었습니다. 개체를 다시 골라 주세요."
            );
        }
        let info = self.feature_document(page, stop)?;
        if info.selection.is_none() {
            // A header or an object can be edited before the body has a caret.
            ensure!(
                matches!(action.needs, Needs::Page | Needs::Object | Needs::Objects),
                "편집할 자리를 먼저 클릭해 주세요."
            );
            self.begin_object_edit(&info, page.index, stop)?;
        }
        let mut scope = self.action_scope(page, &request, stop)?;
        if let Some(pick) = &action.pick
            && request.row.is_none()
        {
            let found = self.ask(&pick.read, &scope, stop)?;
            let rows = walk(&found, &pick.rows)
                .and_then(Value::as_array)
                .cloned()
                .unwrap_or_default();
            ensure!(!rows.is_empty(), "{}", pick.empty);
            return Ok(ActionStart::Form(Box::new(ActionForm {
                page,
                request,
                scope,
                rows: Some(rows),
            })));
        }
        if let Some(read) = &action.read {
            scope["read"] = self.ask(read, &scope, stop)?;
            if let (Some(missing), Some(at)) = (&action.missing, &action.inputs.at) {
                ensure!(
                    walk(&scope, at).is_some_and(|value| !value.is_null()),
                    "{missing}"
                );
            }
        }
        if let Some(repeat) = &action.repeat {
            let rows = walk(&scope["read"], &repeat.rows)
                .and_then(Value::as_array)
                .cloned()
                .unwrap_or_default();
            ensure!(!rows.is_empty(), "{}", repeat.empty);
            scope["rows"] = rows.into();
        }
        if let Some(send) = &action.send
            && action.inputs.is_empty()
            && action.repeat.is_none()
        {
            let send = evaluate(send, &scope).map_err(|_| nothing_to_send())?;
            let edit = self.send_action(page, send, stop)?;
            return Ok(ActionStart::Done(Box::new(edit)));
        }
        Ok(ActionStart::Form(Box::new(ActionForm {
            page,
            request,
            scope,
            rows: None,
        })))
    }

    fn action_scope(
        &mut self,
        page: Page,
        request: &ActionRequest,
        stop: &AtomicBool,
    ) -> Result<Value> {
        let selection = self
            .read_editor(stop)?
            .selection
            .context("편집할 자리를 먼저 클릭해 주세요.")?;
        let mut scope = json!({
            "page": page.index,
            "section": selection.focus.section,
            "selection": selection,
            "position": selection.focus,
            "cells": self.cells.as_ref().map_or(&selection, |cells| &cells.endpoints),
            "cellBlock": self.cells.is_some(),
        });
        // A new header may not be drawn on any page yet, so the caret can have no page.
        if let Ok(caret) = self.current(
            json!({"op": "caretRect", "position": selection.focus}),
            stop,
        ) {
            scope["caretPage"] = caret["caret"]["page"].clone();
        }
        if let Some(object) = &request.object {
            scope["object"] = object.address.clone();
            scope["hit"] = object.hit.clone();
            scope["state"] = object.state.clone();
        }
        if !request.objects.is_empty() {
            scope["objects"] = request
                .objects
                .iter()
                .map(|object| object.address.clone())
                .collect();
        }
        if let Some(row) = &request.row {
            scope["row"] = row.clone();
        }
        Ok(scope)
    }

    fn ask(&self, template: &Value, scope: &Value, stop: &AtomicBool) -> Result<Value> {
        self.current(
            evaluate(template, scope).map_err(|_| nothing_to_send())?,
            stop,
        )
    }

    /// Runs a filled-in entry. A template without `op` is an editing command.
    pub fn send_action(
        &mut self,
        page: Page,
        request: Value,
        stop: &AtomicBool,
    ) -> Result<EditReceipt> {
        self.feature_document(page, stop)?;
        let request = if request["command"].is_string() {
            json!({"op": "executeCommand", "command": request})
        } else if request["op"].is_string() {
            request
        } else {
            bail!("보낼 편집 명령이 없습니다.");
        };
        if request["op"] == "setSelection" {
            self.cells = None;
        }
        self.edit_command(request, stop)?;
        self.preferred_x = None;
        self.editor_receipt(page.index, true, stop)
    }
}

fn nothing_to_send() -> anyhow::Error {
    anyhow::anyhow!("바꿀 내용이 없습니다.")
}
