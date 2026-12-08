//! Preserve drawings in the parent cell while editing an imported nested grid.
//! The native editor wraps both observations and the edit in one rollback transaction.
use super::{error, intersect, prepare, retained_paint, DocumentCore, HwpError, Rect};
use crate::model::border_paint::{cell_frame_digest, valid_paint, PaintRef, Resources};
use crate::model::control::Control;
use crate::renderer::render_tree::{doc_path_for_node, BoundingBox, DocPath, RenderNodeType};
use std::collections::{BTreeMap, BTreeSet};

type CellPath = [(usize, usize, usize)];
type GridPoint = (u16, u16);

#[derive(PartialEq)]
struct Binding {
    drawing: u32,
    owner: u32,
    cell_size: (u32, u32),
    digest: [u8; 32],
    border_source: Option<u32>,
}

#[derive(PartialEq)]
struct Observation {
    page: u32,
    bindings: BTreeMap<DocPath, Binding>,
    // Both the whole drawing and its visible crop must stay in place.
    bounds: BTreeMap<DocPath, (Rect, Rect)>,
}

pub(crate) struct ParentFrameEdit {
    before: Observation,
    child_sources: BTreeSet<u32>,
}

fn rect(b: BoundingBox) -> Rect {
    [b.x, b.y, b.x + b.width, b.y + b.height]
}

fn coordinate(n: usize) -> Result<u32, HwpError> {
    u32::try_from(n).map_err(|_| error())
}

impl DocumentCore {
    fn parent_paint_bindings(
        &self,
        si: usize,
        pi: usize,
        parents: &CellPath,
    ) -> Result<BTreeMap<DocPath, Binding>, HwpError> {
        let mut result = BTreeMap::new();
        let mut resources = Resources::new(&self.document.bin_data_content);
        let mut prefix = vec![coordinate(si)?, coordinate(pi)?];
        for (depth, &(ti, ci, leaf)) in parents.iter().enumerate() {
            let paragraph = if depth == 0 {
                self.get_render_paragraph_ref(si, pi)?
            } else {
                self.resolve_paragraph_by_path(si, pi, &parents[..depth])?
            };
            prefix.extend([coordinate(ti)?, coordinate(ci)?]);
            if let Some(Control::Table(table)) = paragraph.controls.get(ti) {
                let cell = table.cells.get(ci).ok_or_else(error)?;
                for (p, paragraph) in cell.paragraphs.iter().enumerate() {
                    for (c, control) in paragraph.controls.iter().enumerate() {
                        let Some(paint) = PaintRef::from_control(control) else {
                            continue;
                        };
                        let a = paint.common();
                        if !a.cell_frame_paint
                            && a.cell_border_paint.is_none()
                            && a.outside_cell_border_paint.is_none()
                        {
                            continue;
                        }
                        if a.outside_cell_border_paint.is_some() || result.len() >= 4096 {
                            return Err(error());
                        }
                        let digest = cell_frame_digest(
                            table.common.instance_id,
                            cell,
                            paint,
                            &mut resources,
                        )
                        .ok_or_else(error)?;
                        let border_source = if a.cell_border_paint.is_some() {
                            Some(
                                valid_paint(table.common.instance_id, cell, paint, &mut resources)
                                    .ok_or_else(error)?
                                    .source_id,
                            )
                        } else {
                            None
                        };
                        let mut address = prefix.clone();
                        address.extend([coordinate(p)?, coordinate(c)?]);
                        result.insert(
                            address,
                            Binding {
                                drawing: a.instance_id,
                                owner: table.common.instance_id,
                                cell_size: (cell.width, cell.height),
                                digest,
                                border_source,
                            },
                        );
                    }
                }
            }
            prefix.push(coordinate(leaf)?);
        }
        Ok(result)
    }

    fn observe_parent_paint(
        &self,
        si: usize,
        pi: usize,
        path: &CellPath,
        bindings: BTreeMap<DocPath, Binding>,
        child_sources: &BTreeSet<u32>,
    ) -> Result<Observation, HwpError> {
        let pages = self.find_pages_for_paragraph(si, pi)?;
        let [page] = pages.as_slice() else {
            return Err(error());
        };
        let (&(ti, _, _), parents) = path.split_last().ok_or_else(error)?;
        self.with_page_tree_cached(*page, |tree| {
            let mut bounds = BTreeMap::new();
            let mut child = None;
            let mut pending = vec![(&tree.root, rect(tree.root.bbox))];
            let mut visited = 0usize;
            while let Some((node, clip)) = pending.pop() {
                visited += 1;
                if visited > 200_000 {
                    return Err(error());
                }
                if !node.visible || node.editor_only {
                    continue;
                }
                let clip = match &node.node_type {
                    RenderNodeType::Body {
                        clip_rect: Some(body),
                        ..
                    } => intersect(clip, rect(*body)),
                    RenderNodeType::TableCell(cell) if cell.clip => {
                        intersect(clip, rect(node.bbox))
                    }
                    _ => Some(clip),
                };
                let Some(clip) = clip else { continue };
                pending.extend(node.children.iter().map(|node| (node, clip)));
                if let RenderNodeType::Table(table) = &node.node_type {
                    if table.model_address(node).is_some_and(|(s, p, c, prefix)| {
                        (s, p, c) == (si, pi, ti)
                            && prefix.len() == parents.len()
                            && prefix.iter().zip(parents).all(|(a, b)| {
                                (a.control_index, a.cell_index, a.cell_para_index) == *b
                            })
                    }) && child.replace(rect(node.bbox)).is_some()
                    {
                        return Err(error());
                    }
                }
                if !matches!(
                    node.node_type,
                    RenderNodeType::Image(_) | RenderNodeType::Rectangle(_)
                ) {
                    continue;
                }
                if let Some(address) = doc_path_for_node(node).filter(|a| bindings.contains_key(a))
                {
                    let full = rect(node.bbox);
                    let visible = intersect(clip, full).ok_or_else(error)?;
                    if !full.into_iter().all(f64::is_finite)
                        || bounds.insert(address, (full, visible)).is_some()
                    {
                        return Err(error());
                    }
                }
            }
            let child = child.ok_or_else(error)?;
            if bounds.len() != bindings.len() {
                return Err(error());
            }
            for (address, binding) in &bindings {
                // An authenticated independent ancestor border may meet the child.
                // An unassigned crop (or a piece of the child's own source) must
                // stay outside the child before AND after the real layout.
                if binding
                    .border_source
                    .is_none_or(|s| child_sources.contains(&s))
                    && intersect(child, bounds[address].1).is_some()
                {
                    return Err(error());
                }
            }
            Ok(Observation {
                page: *page,
                bounds,
                bindings,
            })
        })
    }

    pub(crate) fn prepare_native_parent_frame_edit(
        &mut self,
        si: usize,
        pi: usize,
        path: &CellPath,
        merge: Option<(GridPoint, GridPoint)>,
    ) -> Result<Option<ParentFrameEdit>, HwpError> {
        let (&(ti, _, _), parents) = path.split_last().ok_or_else(error)?;
        if parents.is_empty() {
            return Ok(None);
        }
        let bindings = self.parent_paint_bindings(si, pi, parents)?;
        if bindings.is_empty() {
            return Ok(None);
        }
        let parent = self.resolve_paragraph_by_path(si, pi, parents)?;
        let Some(Control::Table(table)) = parent.controls.get(ti) else {
            return Err(error());
        };
        let child_sources = table
            .cells
            .iter()
            .flat_map(|c| &c.paragraphs)
            .flat_map(|p| &p.controls)
            .filter_map(PaintRef::from_control)
            .filter_map(|p| p.common().cell_border_paint.map(|v| v.source_id))
            .collect();
        let before = self.observe_parent_paint(si, pi, path, bindings, &child_sources)?;
        if retained_paint(parent, table) != (false, false) {
            self.ensure_nested_grid_geometry(si, pi, path, table)?;
            let mut prepared =
                prepare(&self.document, si, pi, parent, ti, true)?.ok_or_else(error)?;
            let merged = merge
                .map(|(first, last)| {
                    prepared
                        .merged_fill(ti, first, last, &self.document.doc_info.border_fills)
                        .map(|fill| (first, fill))
                })
                .transpose()?;
            let Some(Control::Table(mut converted)) = prepared.parent.controls.into_iter().nth(ti)
            else {
                return Err(error());
            };
            if let Some(((row, col), fill)) = merged {
                let index = converted.cell_index_at(row, col).ok_or_else(error)?;
                converted.cells[index].border_fill_id = fill;
            }
            *self.resolve_table_mut_by_cell_path(si, pi, path)? = *converted;
            self.document.doc_info.border_fills.extend(prepared.fills);
            self.document.doc_info.raw_stream_dirty = true;
            self.rebuild_resolved_styles();
        }
        Ok(Some(ParentFrameEdit {
            before,
            child_sources,
        }))
    }
}

impl ParentFrameEdit {
    pub(crate) fn verify(
        self,
        core: &DocumentCore,
        si: usize,
        pi: usize,
        path: &CellPath,
    ) -> Result<(), HwpError> {
        let (_, parents) = path.split_last().ok_or_else(error)?;
        let bindings = core.parent_paint_bindings(si, pi, parents)?;
        let after = core.observe_parent_paint(si, pi, path, bindings, &self.child_sources)?;
        if self.before != after {
            return Err(error());
        }
        Ok(())
    }
}
