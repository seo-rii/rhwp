//! Single-undo table edits addressed by a reference paragraph and model grid coordinates.
use super::cell_appearance::{property_bytes, with_batch, CellBlock};
use super::{NativeCellBorderScope, NativeEditOutcome, NativeEditor, NativeTableGridAction};
use crate::document_core::helpers::logical_paragraph_length;
use crate::document_core::native_interaction::{
    legacy_cell_path, NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
    NATIVE_CELL_PATH_MAX_DEPTH,
};
use crate::model::shape::SizeCriterion;
use crate::native_host::table_cell_selection::{
    cell_index, position_in_cell, resolve_table, CellRange,
};
use crate::native_host::NativeHostError;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeTablePlacement {
    Start,
    End,
    After,
    AfterCell,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeTableScope {
    Cell,
    Row,
    Column,
    Table,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeTableMergeDirection {
    Right,
    Down,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativeAddressedTableAction {
    SetText {
        row: u16,
        column: u16,
        text: String,
    },
    SetSize {
        column_width: Option<u32>,
        row_height: Option<u32>,
    },
    Format {
        scope: NativeTableScope,
        properties: Map<String, Value>,
    },
    Merge {
        direction: NativeTableMergeDirection,
        span: u16,
    },
}

impl NativeAddressedTableAction {
    pub(crate) fn retained_bytes(&self) -> usize {
        match self {
            Self::SetText { text, .. } => text.capacity(),
            Self::Format { properties, .. } => property_bytes(properties),
            _ => 0,
        }
    }
}

fn invalid(message: &str) -> NativeHostError {
    NativeHostError::InvalidArgument(message.into())
}

fn cell_text(text: &str) -> Result<(), NativeHostError> {
    if text.chars().count() > 2000
        || text
            .chars()
            .any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}'))
    {
        return Err(invalid(
            "cell text must be a single line of up to 2000 characters",
        ));
    }
    Ok(())
}

fn caret(position: &NativeTextPosition) -> NativeTextSelection {
    NativeTextSelection {
        anchor: position.clone(),
        focus: position.clone(),
    }
}

pub(in crate::native_host) fn addressed_text<'a>(
    core: &'a crate::DocumentCore,
    position: &NativeTextPosition,
    row: u16,
    column: u16,
) -> Result<(NativeTextSelection, &'a str), NativeHostError> {
    let block = CellBlock::resolve(core, &caret(position), false)?;
    if !block.editable {
        return Err(NativeHostError::Unsupported(
            "the reference table is locked".into(),
        ));
    }
    let table = resolve_table(core, position)?;
    let index = table
        .cell_index_at(row, column)
        .ok_or_else(|| invalid("cell coordinates are outside the reference table"))?;
    let cell = &table.cells[index];
    if (cell.row, cell.col) != (row, column) {
        return Err(invalid("use the top-left coordinate of a merged cell"));
    }
    if cell.cell_protect() {
        return Err(NativeHostError::Unsupported(
            "the target cell is protected".into(),
        ));
    }
    let paragraph = cell
        .paragraphs
        .first()
        .ok_or_else(|| invalid("cell has no paragraph"))?;
    let mut start = position.clone();
    start.scalar_offset = 0;
    let leaf = start
        .cell_path
        .last_mut()
        .ok_or_else(|| invalid("the reference is not in a table"))?;
    leaf.cell = index as u32;
    leaf.paragraph = 0;
    let mut end = start.clone();
    end.scalar_offset = paragraph
        .text
        .chars()
        .count()
        .try_into()
        .map_err(|_| invalid("cell paragraph is too long"))?;
    let range = NativeTextSelection {
        anchor: start,
        focus: end,
    };
    NativeEditor::check_editable_text_span(core, &range)?;
    Ok((range, &paragraph.text))
}

pub(super) fn populate_table(
    core: &mut crate::DocumentCore,
    first: NativeTextPosition,
    cells: &[String],
) -> Result<NativeTextSelection, NativeHostError> {
    let mut path = legacy_cell_path(&first.cell_path);
    let leaf = path
        .len()
        .checked_sub(1)
        .ok_or_else(|| invalid("created table has no cell address"))?;
    with_batch(core, |core| {
        for (index, text) in cells
            .iter()
            .enumerate()
            .filter(|(_, text)| !text.is_empty())
        {
            path[leaf].1 = index;
            core.insert_text_in_cell_by_path(
                first.section as usize,
                first.paragraph as usize,
                &path,
                0,
                text,
            )?;
        }
        Ok(())
    })?;
    Ok(caret(&first))
}

impl NativeEditor {
    pub(super) fn create_populated_table(
        &mut self,
        revision: u64,
        placement: NativeTablePlacement,
        anchor: Option<NativeTextPosition>,
        columns: u16,
        cells: Vec<String>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        if !(1..=20).contains(&columns)
            || cells.is_empty()
            || cells.len() > 400
            || !cells.len().is_multiple_of(usize::from(columns))
        {
            return Err(invalid(
                "the table must contain 1..400 cells in complete rows, with 1..20 columns",
            ));
        }
        for text in &cells {
            cell_text(text)?;
        }
        let rows = (cells.len() / usize::from(columns)) as u16;
        let model = self.session().document();
        if placement == NativeTablePlacement::AfterCell {
            let mut at =
                anchor.ok_or_else(|| invalid("afterCell requires an observed cell paragraph"))?;
            model.native_editable_text_paragraph(&at)?;
            if at.cell_path.is_empty() || model.native_is_shape_text(&at) {
                return Err(invalid("afterCell requires a table-cell paragraph"));
            }
            if at.cell_path.len() >= NATIVE_CELL_PATH_MAX_DEPTH {
                return Err(NativeHostError::LimitExceeded(format!(
                    "a nested table would exceed {NATIVE_CELL_PATH_MAX_DEPTH} levels"
                )));
            }
            return self.edit_explicit_ranges_transaction(revision, |core| {
                let index = core.create_table_after_cell_paragraph(
                    at.section as usize,
                    at.paragraph as usize,
                    &legacy_cell_path(&at.cell_path),
                    rows,
                    columns,
                )?;
                at.set_leaf_paragraph(
                    u32::try_from(index)
                        .map_err(|_| invalid("cell paragraph index is too large"))?,
                );
                at.cell_path.push(NativeCellPathEntry {
                    control: 0,
                    cell: 0,
                    paragraph: 0,
                });
                at.scalar_offset = 0;
                populate_table(core, at, &cells)
            });
        }
        let (section, paragraph, split_at) = match (placement, anchor) {
            (NativeTablePlacement::Start, None) => (0, 0, Some(0)),
            (NativeTablePlacement::End, None) => {
                let section = model
                    .document()
                    .sections
                    .len()
                    .checked_sub(1)
                    .ok_or_else(|| invalid("document has no section"))?;
                let paragraph = model.document().sections[section]
                    .paragraphs
                    .len()
                    .checked_sub(1)
                    .ok_or_else(|| invalid("section has no paragraph"))?;
                let length = logical_paragraph_length(
                    &model.document().sections[section].paragraphs[paragraph],
                );
                (section, paragraph, (length > 0).then_some(length))
            }
            (NativeTablePlacement::After, Some(at)) if at.cell_path.is_empty() => {
                model.validate_native_text_position(&at)?;
                let length = logical_paragraph_length(model.native_text_paragraph(&at)?);
                (at.section as usize, at.paragraph as usize, Some(length))
            }
            _ => {
                return Err(invalid(
                    "start/end take no anchor; after requires a body paragraph and afterCell a cell paragraph",
                ))
            }
        };
        self.edit_explicit_ranges_transaction(revision, |core| {
            if let Some(offset) = split_at {
                core.split_paragraph_native(section, paragraph, offset, None)?;
            }
            let paragraph = paragraph
                + usize::from(
                    split_at.is_some() && !matches!(placement, NativeTablePlacement::Start),
                );
            let props: Value =
                serde_json::from_str(&core.get_para_properties_at_native(section, paragraph)?)
                    .map_err(|_| invalid("invalid paragraph properties"))?;
            if props["headType"]
                .as_str()
                .is_some_and(|head| head != "None")
            {
                core.apply_style_native(section, paragraph, 0)?;
            }
            let at = NativeTextPosition {
                section: section as u32,
                paragraph: paragraph as u32,
                scalar_offset: 0,
                cell_path: vec![],
                inline_affinity: 0,
            };
            let first = Self::create_table_at(core, at, rows, columns)?;
            populate_table(core, first, &cells)
        })
    }

    pub(super) fn edit_addressed_table(
        &mut self,
        revision: u64,
        position: NativeTextPosition,
        action: NativeAddressedTableAction,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let core = self.session().document();
        let selection = caret(&position);
        let block = CellBlock::resolve(core, &selection, false)?;
        if !block.editable {
            return Err(NativeHostError::Unsupported(
                "the reference table is locked".into(),
            ));
        }
        let table = resolve_table(core, &position)?;
        let index = cell_index(&position)?;
        let reference = &table.cells[index];
        let (row, column) = (reference.row, reference.col);
        use NativeAddressedTableAction as A;
        match action {
            A::SetText { row, column, text } => {
                cell_text(&text)?;
                let (range, original) = addressed_text(core, &position, row, column)?;
                if original == text {
                    return Ok(self.outcome(false, false));
                }
                self.replace_range(revision, &range, &text)
            }
            A::Format { scope, properties } => self.format_matching_table_cells(
                revision,
                selection,
                !matches!(scope, NativeTableScope::Cell),
                NativeCellBorderScope::Each,
                properties,
                |other| match scope {
                    NativeTableScope::Cell | NativeTableScope::Table => true,
                    NativeTableScope::Row => other.row == row,
                    NativeTableScope::Column => other.col == column,
                },
            ),
            A::Merge { direction, span } => {
                if !(2..=20).contains(&span) {
                    return Err(invalid("the merge span must be 2..20"));
                }
                let steps = span - 1;
                let (r, c) = match direction {
                    NativeTableMergeDirection::Right => (
                        row,
                        column
                            .checked_add(steps)
                            .ok_or_else(|| invalid("column overflow"))?,
                    ),
                    NativeTableMergeDirection::Down => (
                        row.checked_add(steps)
                            .ok_or_else(|| invalid("row overflow"))?,
                        column,
                    ),
                };
                let last = table
                    .cell_index_at(r, c)
                    .ok_or_else(|| invalid("the merge exceeds the table"))?;
                let range = CellRange::selection(table, index, last, false)?;
                if range.top != row
                    || range.left != column
                    || range.bottom != r + 1
                    || range.right != c + 1
                {
                    return Err(invalid(
                        "the requested merge cuts through an existing merged cell",
                    ));
                }
                let focus = position_in_cell(core, &position, table, last)
                    .ok_or_else(|| invalid("cell has no target paragraph"))?;
                self.edit_table_grid(
                    revision,
                    NativeTextSelection {
                        anchor: position,
                        focus,
                    },
                    false,
                    NativeTableGridAction::Merge {},
                    &[],
                )
            }
            A::SetSize {
                column_width,
                row_height,
            } => {
                if column_width.is_none() && row_height.is_none()
                    || column_width.is_some_and(|v| !(1417..=113386).contains(&v))
                    || row_height.is_some_and(|v| !(850..=113386).contains(&v))
                {
                    return Err(invalid(
                        "column width must be 5..400 mm and row height 3..400 mm",
                    ));
                }
                if table.common.size_protect
                    || column_width.is_some()
                        && table.common.width_criterion != SizeCriterion::Absolute
                    || row_height.is_some()
                        && table.common.height_criterion != SizeCriterion::Absolute
                {
                    return Err(NativeHostError::Unsupported(
                        "table dimensions are protected or relative".into(),
                    ));
                }
                let mut updates = Vec::new();
                for (i, cell) in table.cells.iter().enumerate() {
                    let delta = |size: Option<u32>,
                                 stored: u32,
                                 applies: bool|
                     -> Result<i32, NativeHostError> {
                        let wanted = size.filter(|_| applies).unwrap_or(stored);
                        i32::try_from(i64::from(wanted) - i64::from(stored))
                            .map_err(|_| invalid("cell dimension exceeds its stored range"))
                    };
                    let w = delta(
                        column_width,
                        cell.width,
                        cell.col == column && cell.col_span == 1,
                    )?;
                    let h = delta(
                        row_height,
                        cell.height,
                        cell.row == row && cell.row_span == 1,
                    )?;
                    if w != 0 || h != 0 {
                        if cell.cell_protect() {
                            return Err(NativeHostError::Unsupported(
                                "a target cell is protected".into(),
                            ));
                        }
                        updates
                            .push(serde_json::json!({"cellIdx":i,"widthDelta":w,"heightDelta":h}));
                    }
                }
                if updates.is_empty() {
                    return Ok(self.outcome(false, false));
                }
                let path = legacy_cell_path(&position.cell_path);
                let json = serde_json::to_string(&updates)
                    .map_err(|_| invalid("invalid cell dimensions"))?;
                self.edit_explicit_ranges_transaction(revision, |core| {
                    core.resize_table_cells_by_cell_path_native(
                        position.section as usize,
                        position.paragraph as usize,
                        &path,
                        &json,
                    )?;
                    Ok(selection)
                })
            }
        }
    }
}
