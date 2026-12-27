//! Studio sends the entire caret path, including the final cell paragraph. Grid
//! coordinates always belong to that table, even when a preceding cell owns it.
use serde::Deserialize;

use super::border_paint_structure::{StructureEdit, TopologyChange};
use crate::document_core::native_interaction::{
    legacy_cell_path, NativeCellPathEntry, NativeTextPosition,
};
use crate::document_core::DocumentCore;
use crate::error::HwpError;
use crate::model::control::Control;
use crate::model::identity::walk::{walk_ref, RefNode};
use crate::model::shape::ShapeObject;
use crate::model::table::{Table, MAX_TABLE_GRID_CELLS};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Step {
    control_index: u32,
    cell_index: u32,
    cell_para_index: u32,
}

#[derive(Clone, Copy, Deserialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
enum Edit {
    InsertRow {
        index: u16,
        after: bool,
        count: u16,
    },
    InsertColumn {
        index: u16,
        after: bool,
        count: u16,
    },
    DeleteRow {
        index: u16,
        count: u16,
    },
    DeleteColumn {
        index: u16,
        count: u16,
    },
    Merge {
        start_row: u16,
        start_col: u16,
        end_row: u16,
        end_col: u16,
    },
    Split {
        start_row: u16,
        start_col: u16,
        end_row: u16,
        end_col: u16,
        rows: u16,
        columns: u16,
        equal_row_height: bool,
        merge_first: bool,
    },
}

fn invalid(s: &str) -> HwpError {
    HwpError::RenderError(s.into())
}

impl Edit {
    fn axis(self) -> Option<(bool, u16, u16, Option<bool>)> {
        match self {
            Self::InsertRow {
                index,
                after,
                count,
            } => Some((true, index, count, Some(after))),
            Self::InsertColumn {
                index,
                after,
                count,
            } => Some((false, index, count, Some(after))),
            Self::DeleteRow { index, count } => Some((true, index, count, None)),
            Self::DeleteColumn { index, count } => Some((false, index, count, None)),
            _ => None,
        }
    }

    fn plan(self, table: &Table, focus: (u16, u16)) -> Result<(u16, u16), HwpError> {
        if let Some((row_axis, index, count, after)) = self.axis() {
            let (size, cross, old) = if row_axis {
                (table.row_count, table.col_count, focus.0)
            } else {
                (table.col_count, table.row_count, focus.1)
            };
            if index >= size || count == 0 {
                return Err(invalid("줄·칸 범위가 올바르지 않습니다"));
            }
            let next = if let Some(after) = after {
                let total = size
                    .checked_add(count)
                    .ok_or_else(|| invalid("줄·칸 수가 범위를 벗어납니다"))?;
                if usize::from(total) * usize::from(cross) > MAX_TABLE_GRID_CELLS {
                    return Err(invalid("한 번에 추가할 수 있는 줄·칸 수를 넘었습니다"));
                }
                if old > index || (!after && old == index) {
                    old + count
                } else {
                    old
                }
            } else {
                if count >= size || index.checked_add(count).is_none_or(|end| end > size) {
                    return Err(invalid("지울 범위가 표를 벗어나거나 남을 줄·칸이 없습니다"));
                }
                for cell in &table.cells {
                    let (start, span) = if row_axis {
                        (cell.row, cell.row_span)
                    } else {
                        (cell.col, cell.col_span)
                    };
                    // A cell spanning a surviving row or column retains its contents.
                    if start >= index
                        && u32::from(start) + u32::from(span) <= u32::from(index + count)
                    {
                        let mut protected = false;
                        let Ok(()) = walk_ref(
                            RefNode::Paragraphs(&cell.paragraphs),
                            &crate::storage::Unbounded,
                            |node| {
                                protected |= match node {
                                    RefNode::Control(Control::Table(child)) => {
                                        child.common.locked
                                            || child.cells.iter().any(|c| c.cell_protect())
                                    }
                                    RefNode::Control(Control::Picture(picture))
                                    | RefNode::Shape(ShapeObject::Picture(picture)) => {
                                        picture.lock || picture.common.locked
                                    }
                                    RefNode::Control(Control::Equation(equation)) => {
                                        equation.common.locked
                                    }
                                    RefNode::Shape(shape) => shape.common().locked,
                                    _ => false,
                                };
                                Ok(())
                            },
                        );
                        if protected {
                            return Err(invalid("지울 셀에 보호된 개체나 셀이 있습니다"));
                        }
                    }
                }
                if old < index {
                    old
                } else if old >= index + count {
                    old - count
                } else {
                    index.min(size - count - 1)
                }
            };
            return Ok(if row_axis {
                (next, focus.1)
            } else {
                (focus.0, next)
            });
        }
        let (top, left, bottom, right) = match self {
            Self::Merge {
                start_row,
                start_col,
                end_row,
                end_col,
            }
            | Self::Split {
                start_row,
                start_col,
                end_row,
                end_col,
                ..
            } => (start_row, start_col, end_row, end_col),
            _ => unreachable!(),
        };
        if top > bottom || left > right || bottom >= table.row_count || right >= table.col_count {
            return Err(invalid("선택한 셀 범위가 올바르지 않습니다"));
        }
        let first = table
            .cell_index_at(top, left)
            .and_then(|i| table.cells.get(i))
            .ok_or_else(|| invalid("선택한 시작 셀이 없습니다"))?;
        if (first.row, first.col) != (top, left) {
            return Err(invalid("선택 영역이 병합된 셀의 일부만 포함합니다"));
        }
        let single_point = top == bottom && left == right;
        let mut selected = 0u64;
        let mut area = 0u64;
        for cell in &table.cells {
            let last_r = u32::from(cell.row) + u32::from(cell.row_span);
            let last_c = u32::from(cell.col) + u32::from(cell.col_span);
            if last_r <= u32::from(top)
                || cell.row > bottom
                || last_c <= u32::from(left)
                || cell.col > right
            {
                continue;
            }
            if !single_point
                && (cell.row < top
                    || cell.col < left
                    || last_r > u32::from(bottom) + 1
                    || last_c > u32::from(right) + 1)
            {
                return Err(invalid("선택 영역이 병합된 셀의 일부만 포함합니다"));
            }
            selected += 1;
            area += u64::from(cell.row_span) * u64::from(cell.col_span);
        }
        if selected == 0
            || (!single_point
                && area != (u64::from(bottom - top) + 1) * (u64::from(right - left) + 1))
        {
            return Err(invalid("선택 영역이 완전한 셀 사각형이 아닙니다"));
        }
        match self {
            Self::Merge { .. } if selected < 2 => {
                return Err(invalid("병합할 셀을 둘 이상 선택하세요"))
            }
            Self::Split {
                rows,
                columns,
                merge_first,
                ..
            } => {
                if rows == 0
                    || columns == 0
                    || rows > 256
                    || columns > 256
                    || selected * (u64::from(rows) * u64::from(columns) - 1)
                        > MAX_TABLE_GRID_CELLS as u64
                {
                    return Err(invalid("셀 분할 크기가 범위를 벗어납니다"));
                }
                if merge_first && !single_point {
                    return Err(invalid("먼저 병합 해제하려면 셀 하나를 선택하세요"));
                }
            }
            _ => {}
        }
        Ok((top, left))
    }
}

impl DocumentCore {
    pub(crate) fn edit_studio_table_grid(
        &mut self,
        section: u32,
        paragraph: u32,
        path_json: &str,
        edit_json: &str,
    ) -> Result<String, HwpError> {
        let steps: Vec<Step> =
            serde_json::from_str(path_json).map_err(|e| HwpError::RenderError(e.to_string()))?;
        let edit: Edit =
            serde_json::from_str(edit_json).map_err(|e| HwpError::RenderError(e.to_string()))?;
        let position = NativeTextPosition {
            section,
            paragraph,
            scalar_offset: 0,
            cell_path: steps
                .into_iter()
                .map(|s| NativeCellPathEntry {
                    control: s.control_index,
                    cell: s.cell_index,
                    paragraph: s.cell_para_index,
                })
                .collect(),
            inline_affinity: 0,
        };
        let last = position
            .cell_path
            .last()
            .ok_or_else(|| invalid("표 셀 경로가 비어 있습니다"))?;
        self.native_editable_text_paragraph(&position)
            .map_err(|e| HwpError::RenderError(e.to_string()))?;
        let path = legacy_cell_path(&position.cell_path);
        let (section, paragraph) = (section as usize, paragraph as usize);
        let table = self.resolve_table_by_path(section, paragraph, &path)?;
        if table.common.locked || table.cells.iter().any(|c| c.cell_protect()) {
            return Err(invalid("보호된 표나 셀을 수정할 수 없습니다"));
        }
        let cell = table
            .cells
            .get(last.cell as usize)
            .ok_or_else(|| invalid("경로의 마지막 셀이 없습니다"))?;
        let (row, col) = edit.plan(table, (cell.row, cell.col))?;

        // The core grid edits replace this owning paragraph (including retained
        // borders), append border fills and invalidate the section's source bytes.
        // A local rollback does not consume a slot in Studio's undo history.
        let original = self.document.sections[section].paragraphs[paragraph].clone();
        let raw = self.document.sections[section].raw_stream.take();
        let fills = self.document.doc_info.border_fills.len();
        let dirty = self.document.doc_info.raw_stream_dirty;
        let reflow = self.text_reflowed_table_paths_for_snapshot();
        let events = self.event_log.len();
        let result = (|| {
            match edit {
                Edit::Merge {
                    start_row,
                    start_col,
                    end_row,
                    end_col,
                } => {
                    self.merge_table_cells_at(
                        section, paragraph, &path, start_row, start_col, end_row, end_col,
                    )?;
                }
                Edit::Split {
                    start_row,
                    start_col,
                    end_row,
                    end_col,
                    rows,
                    columns,
                    equal_row_height,
                    merge_first,
                } => {
                    if start_row == end_row && start_col == end_col {
                        self.split_table_cell_into_at(
                            section,
                            paragraph,
                            &path,
                            start_row,
                            start_col,
                            rows,
                            columns,
                            equal_row_height,
                            merge_first,
                        )?;
                    } else {
                        self.split_table_cells_in_range_at(
                            section,
                            paragraph,
                            &path,
                            start_row,
                            start_col,
                            end_row,
                            end_col,
                            rows,
                            columns,
                            equal_row_height,
                        )?;
                    }
                }
                _ => {
                    let (row_axis, index, count, after) = edit.axis().unwrap();
                    let action = match (row_axis, after) {
                        (true, Some(after)) => StructureEdit::InsertRow(index, after),
                        (false, Some(after)) => StructureEdit::InsertColumn(index, after),
                        (true, None) => StructureEdit::DeleteRow(index),
                        (false, None) => StructureEdit::DeleteColumn(index),
                    };
                    // Retained cell-owned strokes are converted once before editing.
                    // Let the final step reflow and paginate the owner's paragraph.
                    if path.len() > 1 && count > 1 {
                        self.edit_table_topology_at(
                            section,
                            paragraph,
                            &path,
                            TopologyChange::Grid,
                            |table| {
                                for _ in 1..count {
                                    action.apply(table, |_, _| {})?;
                                }
                                Ok(())
                            },
                        )?;
                    } else {
                        for _ in 1..count {
                            self.mutate_table_structure(section, paragraph, path[0].0, action)?;
                        }
                    }
                    self.edit_table_structure_at(section, paragraph, &path, action)?;
                }
            }
            let table = self.resolve_table_by_path(section, paragraph, &path)?;
            if usize::from(table.row_count) * usize::from(table.col_count) > MAX_TABLE_GRID_CELLS {
                return Err(invalid("수정된 표가 격자 크기 한도를 넘습니다"));
            }
            let focus = table
                .cell_index_at(row, col)
                .ok_or_else(|| invalid("수정 후 커서 셀이 없습니다"))?;
            Ok(serde_json::json!({"ok":true,"rowCount":table.row_count,"colCount":table.col_count,"cellCount":table.cells.len(),"focusCellIndex":focus}).to_string())
        })();
        if result.is_err() {
            self.document.sections[section].paragraphs[paragraph] = original;
            self.document.sections[section].raw_stream = raw;
            self.document.doc_info.border_fills.truncate(fills);
            self.document.doc_info.raw_stream_dirty = dirty;
            self.restore_text_reflowed_tables_from_snapshot(&reflow);
            self.rebuild_derived_state();
            self.event_log.truncate(events);
        }
        result
    }
}
