//! A painted cell edge identifies a logical row or column boundary. Only a completed drag edits the model.
use serde::{Deserialize, Serialize};

use super::commands::MAX_CREATE_TABLE_CELLS;
use super::editor::{NativeEditOutcome, NativeEditor};
use super::table_cell_selection::{
    position_in_cell, resolve_table, walk_table_cells, NativeTableCellPoint,
};
use super::table_object::can_edit_table;
use super::{NativeDocumentSession, NativeHostError};
use crate::document_core::native_interaction::{legacy_cell_path, NativeTextPosition};
use crate::model::{
    shape::SizeCriterion,
    table::{Cell, Table, MIN_RESIZED_CELL_SIZE},
};
use crate::renderer::render_tree::RenderNodeType;
use crate::DocumentCore;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeTableAxis {
    Column,
    Row,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeTableResizeEdge {
    pub position: NativeTextPosition,
    pub axis: NativeTableAxis,
    pub boundary: u16,
    pub coordinate: f64,
    pub start: f64,
    pub end: f64,
    pub min_delta: i32,
    pub max_delta: i32,
    /// The hit cell's original size in HWP units, using the same basis as the edit.
    pub cell_extent: u32,
    pub trailing_edge: bool,
}

impl NativeTableAxis {
    fn interval(self, cell: &Cell) -> (u16, u16, u32) {
        match self {
            Self::Column => (cell.col, cell.col.saturating_add(cell.col_span), cell.width),
            Self::Row => (
                cell.row,
                cell.row.saturating_add(cell.row_span),
                cell.height,
            ),
        }
    }
    fn extent(self, table: &Table) -> (u16, u32, SizeCriterion) {
        match self {
            Self::Column => (
                table.col_count,
                table.common.width,
                table.common.width_criterion,
            ),
            Self::Row => (
                table.row_count,
                table.common.height,
                table.common.height_criterion,
            ),
        }
    }
}

// A stored minimum height can be much smaller than the row laid out around its text.
// Start dragging at the painted size. A page cut is never a stored row edge.
fn drawn_sizes(
    core: &DocumentCore,
    table: &Table,
    position: &NativeTextPosition,
    axis: NativeTableAxis,
    page: u32,
) -> Result<Vec<u32>, NativeHostError> {
    let mut sizes: Vec<_> = table
        .cells
        .iter()
        .map(|cell| axis.interval(cell).2)
        .collect();
    if axis == NativeTableAxis::Row {
        core.with_page_tree_cached(page, |tree| {
            walk_table_cells(&tree.root, tree.root.bbox, &mut |owner, index, _, node| {
                if owner.matches(position)
                    && matches!(&node.node_type, RenderNodeType::TableCell(c) if !c.page_fragment)
                {
                    if let Some(size) = sizes.get_mut(index) {
                        let painted = (node.bbox.height * 75.0).round() as u32;
                        if painted > size.saturating_add(1) {
                            *size = painted;
                        }
                    }
                }
                true
            });
            Ok(())
        })?;
    }
    Ok(sizes)
}

fn delta_bounds(
    table: &Table,
    axis: NativeTableAxis,
    boundary: u16,
    sizes: &[u32],
) -> Option<(i32, i32)> {
    let (count, extent, criterion) = axis.extent(table);
    if boundary > count
        || criterion != SizeCriterion::Absolute
        || table.common.size_protect
        || table.cells.len() > MAX_CREATE_TABLE_CELLS as usize
        || !can_edit_table(table)
    {
        return None;
    }
    let (mut before, mut after) = (false, false);
    let mut minimum = -i32::MAX;
    let mut maximum = i32::MAX;
    for (cell, &size) in table.cells.iter().zip(sizes) {
        let (start, end, _) = axis.interval(cell);
        if start != boundary && end != boundary {
            continue;
        } // A merged cell crossing the line keeps its extent.
        let size = i32::try_from(size).ok()?;
        let shrink = (size - MIN_RESIZED_CELL_SIZE as i32).max(0);
        let grow = i32::MAX - size;
        if end == boundary {
            before = true;
            minimum = minimum.max(-shrink);
            maximum = maximum.min(grow);
        }
        if start == boundary {
            after = true;
            minimum = minimum.max(-grow);
            maximum = maximum.min(shrink);
        }
    }
    if (!before && boundary != 0) || (!after && boundary != count) {
        return None;
    }
    let headroom = i32::MAX - i32::try_from(extent).ok()?;
    if boundary == 0 {
        minimum = minimum.max(-headroom);
    }
    if boundary == count {
        maximum = maximum.min(headroom);
    }
    (minimum < maximum).then_some((minimum, maximum))
}

impl NativeDocumentSession {
    pub fn table_resize_edge(
        &self,
        revision: u64,
        font_generation: u64,
        page: u32,
        point: NativeTableCellPoint,
        tolerance: f64,
    ) -> Result<Option<NativeTableResizeEdge>, NativeHostError> {
        self.check_revision(revision)?;
        if self.font_generation() != font_generation {
            return Err(NativeHostError::InvalidArgument(
                "stale table resize fonts".into(),
            ));
        }
        if !point.x.is_finite() || !point.y.is_finite() || !(0.0..=32.0).contains(&tolerance) {
            return Err(NativeHostError::InvalidArgument(
                "invalid table edge coordinates".into(),
            ));
        }
        let core = self.document();
        let hit = core.with_page_tree_cached(page, |tree| {
            let mut best: Option<(usize, f64, NativeTableResizeEdge)> = None;
            walk_table_cells(
                &tree.root,
                tree.root.bbox,
                &mut |owner, index, clip, node| {
                    let RenderNodeType::TableCell(cell) = &node.node_type else {
                        return true;
                    };
                    let bounds = node.bbox;
                    if point.x < clip.x - tolerance
                        || point.x > clip.x + clip.width + tolerance
                        || point.y < clip.y - tolerance
                        || point.y > clip.y + clip.height + tolerance
                    {
                        return true;
                    }
                    for (axis, at_end, coordinate, start, end, value, on_visible_edge) in [
                        (
                            NativeTableAxis::Column,
                            false,
                            bounds.x,
                            clip.y,
                            clip.y + clip.height,
                            point.x,
                            bounds.x >= clip.x - 0.01,
                        ),
                        (
                            NativeTableAxis::Column,
                            true,
                            bounds.x + bounds.width,
                            clip.y,
                            clip.y + clip.height,
                            point.x,
                            bounds.x + bounds.width <= clip.x + clip.width + 0.01,
                        ),
                        (
                            NativeTableAxis::Row,
                            false,
                            bounds.y,
                            clip.x,
                            clip.x + clip.width,
                            point.y,
                            !cell.page_fragment && bounds.y >= clip.y - 0.01,
                        ),
                        (
                            NativeTableAxis::Row,
                            true,
                            bounds.y + bounds.height,
                            clip.x,
                            clip.x + clip.width,
                            point.y,
                            !cell.page_fragment
                                && bounds.y + bounds.height <= clip.y + clip.height + 0.01,
                        ),
                    ] {
                        let distance = (coordinate - value).abs();
                        if !on_visible_edge || distance > tolerance {
                            continue;
                        }
                        let Some(position) = owner.cell_position(index) else {
                            continue;
                        };
                        let depth = position.cell_path.len();
                        if best.as_ref().is_some_and(|(d, dist, _)| {
                            *d > depth || (*d == depth && *dist <= distance)
                        }) {
                            continue;
                        }
                        let Ok(table) = resolve_table(core, &position) else {
                            continue;
                        };
                        let Some(model) = table.cells.get(index) else {
                            continue;
                        };
                        let (low, high, _) = axis.interval(model);
                        let boundary = if at_end { high } else { low };
                        if table.cells.len() > MAX_CREATE_TABLE_CELLS as usize
                            || table.common.size_protect
                        {
                            continue;
                        }
                        let Some(position) = position_in_cell(core, &position, table, index) else {
                            continue;
                        };
                        best = Some((
                            depth,
                            distance,
                            NativeTableResizeEdge {
                                position,
                                axis,
                                boundary,
                                coordinate,
                                start,
                                end,
                                min_delta: 0,
                                max_delta: 0,
                                cell_extent: 0,
                                trailing_edge: at_end,
                            },
                        ));
                    }
                    true
                },
            );
            Ok(best.map(|(_, _, edge)| edge))
        })?;
        let Some(mut edge) = hit else { return Ok(None) };
        let table = resolve_table(core, &edge.position)?;
        let sizes = drawn_sizes(core, table, &edge.position, edge.axis, page)?;
        let Some((minimum, maximum)) = delta_bounds(table, edge.axis, edge.boundary, &sizes) else {
            return Ok(None);
        };
        edge.cell_extent = edge
            .position
            .cell_path
            .last()
            .and_then(|leaf| sizes.get(leaf.cell as usize))
            .copied()
            .ok_or_else(|| NativeHostError::InvalidArgument("missing table edge cell".into()))?;
        edge.min_delta = minimum;
        edge.max_delta = maximum;
        Ok(Some(edge))
    }
}

// Keep the far edge fixed when a table grows from its leading edge. An inline table's
// anchor stays in its paragraph or enclosing cell. A floating table keeps its alignment.
fn move_outer_anchor(
    table: &mut Table,
    axis: NativeTableAxis,
    boundary: u16,
    delta: i32,
    nested: bool,
) -> Result<(), NativeHostError> {
    use crate::model::shape::{common_obj_offsets as fields, HorzAlign, VertAlign};
    let count = axis.extent(table).0;
    if boundary != 0 && boundary != count {
        return Ok(());
    }
    let invalid =
        || NativeHostError::InvalidArgument("table placement is outside its stored range".into());
    if nested || table.common.treat_as_char {
        if boundary != 0 {
            return Ok(());
        }
        let (outer, common, range) = match axis {
            NativeTableAxis::Column => (
                &mut table.outer_margin_left,
                &mut table.common.margin.left,
                fields::MARGIN_LEFT,
            ),
            NativeTableAxis::Row => (
                &mut table.outer_margin_top,
                &mut table.common.margin.top,
                fields::MARGIN_TOP,
            ),
        };
        let margin = i16::try_from(i64::from(*outer) + i64::from(delta)).map_err(|_| invalid())?;
        *outer = margin;
        *common = margin;
        if let Some(raw) = table.raw_ctrl_data.get_mut(range) {
            raw.copy_from_slice(&margin.to_le_bytes());
        }
        return Ok(());
    }
    let (offset, relative, range) = match axis {
        NativeTableAxis::Column => (
            &mut table.common.horizontal_offset,
            match table.common.horz_align {
                HorzAlign::Center => 1,
                HorzAlign::Right | HorzAlign::Outside => 2,
                _ => 0,
            },
            fields::H_OFFSET,
        ),
        NativeTableAxis::Row => (
            &mut table.common.vertical_offset,
            match table.common.vert_align {
                VertAlign::Center => 1,
                VertAlign::Bottom | VertAlign::Outside => 2,
                _ => 0,
            },
            fields::V_OFFSET,
        ),
    };
    let shift = match (relative, boundary == 0) {
        (0, true) => delta,
        (1, _) => delta / 2,
        (2, false) => -delta,
        _ => 0,
    };
    if shift != 0 {
        let next = (*offset as i32).checked_add(shift).ok_or_else(invalid)?;
        *offset = next as u32;
        if let Some(raw) = table.raw_ctrl_data.get_mut(range) {
            raw.copy_from_slice(&next.to_le_bytes());
        }
    }
    Ok(())
}

impl NativeEditor {
    pub(super) fn resize_table_edge(
        &mut self,
        revision: u64,
        layout: (u32, u64),
        position: NativeTextPosition,
        axis: NativeTableAxis,
        boundary: u16,
        delta: i32,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let (page, font_generation) = layout;
        if self.session().font_generation() != font_generation {
            return Err(NativeHostError::InvalidArgument(
                "stale table resize fonts".into(),
            ));
        }
        let core = self.session().document();
        core.validate_native_text_position(&position)?;
        let table = resolve_table(core, &position)?;
        let leaf = position
            .cell_path
            .last()
            .ok_or_else(|| NativeHostError::InvalidArgument("a table cell is required".into()))?;
        let (start, end, _) = axis.interval(
            table
                .cells
                .get(leaf.cell as usize)
                .ok_or_else(|| NativeHostError::InvalidArgument("invalid resize cell".into()))?,
        );
        if table.cells.len() > MAX_CREATE_TABLE_CELLS as usize {
            return Err(NativeHostError::LimitExceeded(
                "too many table cells for a resize".into(),
            ));
        }
        let sizes = drawn_sizes(core, table, &position, axis, page)?;
        let Some((minimum, maximum)) = delta_bounds(table, axis, boundary, &sizes) else {
            return Err(NativeHostError::Unsupported(
                "table edge is not resizable".into(),
            ));
        };
        if (boundary != start && boundary != end) || delta < minimum || delta > maximum {
            return Err(NativeHostError::InvalidArgument(
                "resize exceeds this cell edge".into(),
            ));
        }
        if delta == 0 {
            return Ok(self.outcome(false, false));
        }
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Update {
            cell_idx: usize,
            width_delta: i32,
            height_delta: i32,
        }
        let updates: Vec<_> = table
            .cells
            .iter()
            .enumerate()
            .filter_map(|(cell_idx, c)| {
                let (start, end, stored) = axis.interval(c);
                let amount = if end == boundary {
                    delta
                } else if start == boundary {
                    -delta
                } else {
                    return None;
                };
                let amount =
                    (i64::from(sizes[cell_idx]) + i64::from(amount) - i64::from(stored)) as i32;
                Some(Update {
                    cell_idx,
                    width_delta: if axis == NativeTableAxis::Column {
                        amount
                    } else {
                        0
                    },
                    height_delta: if axis == NativeTableAxis::Row {
                        amount
                    } else {
                        0
                    },
                })
            })
            .collect();
        let json = serde_json::to_string(&updates)
            .map_err(|err| NativeHostError::InvalidArgument(err.to_string()))?;
        let selection = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, |core| {
            let path = legacy_cell_path(&position.cell_path);
            let table = core.resolve_table_mut_by_cell_path(
                position.section as usize,
                position.paragraph as usize,
                &path,
            )?;
            move_outer_anchor(table, axis, boundary, delta, path.len() > 1)?;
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
