//! Structural edits may inherit a native border only after proving the complete
//! retained source ink has that native equivalent. Arbitrary paint is not a style.
use crate::{
    document_core::DocumentCore,
    error::HwpError,
    model::{
        bin_data::{self, BinDataContent},
        border_paint::{
            outside_binding, outside_owner, picture_digest, valid_paint, CellBorderPaint, PaintRef,
            Resources,
        },
        control::Control,
        document::Document,
        paragraph::Paragraph,
        pdf_stroke::PdfStroke,
        shape::{HorzAlign, HorzRelTo, VertAlign, VertRelTo},
        style::{border_width_index, BorderFill, BorderLineType, BORDER_WIDTHS},
        table::Table,
    },
};
use std::collections::{BTreeMap, BTreeSet};

#[cfg(not(target_arch = "wasm32"))]
mod parent_frame;

const UNSUPPORTED: &str = "PDF 경계의 행·열 편집에는 완전한 연속 불투명 실선의 동등성이 필요합니다";
fn error() -> HwpError {
    HwpError::RenderError(UNSUPPORTED.into())
}
type Rect = [f64; 4];
pub(super) type Key = (bool, usize, usize); // horizontal, boundary index, interval index
#[derive(Clone, Copy)]
pub(crate) enum StructureEdit {
    InsertRow(u16, bool),
    InsertColumn(u16, bool),
    DeleteRow(u16),
    DeleteColumn(u16),
}
impl StructureEdit {
    pub(super) fn apply(
        self,
        table: &mut Table,
        inherit: impl FnMut(&crate::model::table::Cell, &crate::model::table::Cell),
    ) -> Result<(), String> {
        match self {
            Self::InsertRow(i, below) => table.insert_row_inheriting(i, below, inherit),
            Self::InsertColumn(i, right) => table.insert_column_inheriting(i, right, inherit),
            Self::DeleteRow(i) => table.delete_row(i),
            Self::DeleteColumn(i) => table.delete_column(i),
        }
    }
    /// Coordinates of a surviving original cell, never a template guess.
    pub(super) fn destination(self, cell: &crate::model::table::Cell) -> Option<(u16, u16)> {
        let (row, col) = (cell.row, cell.col);
        Some(match self {
            Self::InsertRow(i, below) => (
                row.checked_add(u16::from(u32::from(row) >= u32::from(i) + u32::from(below)))?,
                col,
            ),
            Self::InsertColumn(i, right) => (
                row,
                col.checked_add(u16::from(u32::from(col) >= u32::from(i) + u32::from(right)))?,
            ),
            Self::DeleteRow(i) if row == i && cell.row_span == 1 => return None,
            Self::DeleteColumn(i) if col == i && cell.col_span == 1 => return None,
            Self::DeleteRow(i) => (row - u16::from(row > i), col),
            Self::DeleteColumn(i) => (row, col - u16::from(col > i)),
        })
    }
}
struct Edge {
    color: u32,
    width: Option<u8>,
    rectangle: bool,
    pen: f64,
    source_pen: f64,
    rects: Vec<Rect>,
}
struct Proof<'a> {
    nested: bool,
    table: &'a Table,
    x: Vec<f64>,
    y: Vec<f64>,
    resources: Resources<'a>,
    contents: &'a [BinDataContent],
    strokes: BTreeMap<u16, (PdfStroke, [f64; 2])>,
    edges: BTreeMap<Key, Edge>,
    work: usize,
    z: [[Option<i32>; 2]; 2], // inside/outside, vertical/horizontal
    layer_range: Option<(i32, i32)>,
}
fn boundaries(sizes: Vec<u32>) -> Vec<f64> {
    let mut out = vec![0.];
    for n in sizes {
        out.push(out.last().unwrap() + f64::from(n));
    }
    out
}
pub(super) fn side_keys(c: &crate::model::table::Cell, side: usize) -> impl Iterator<Item = Key> {
    let (r, col, rs, cs) = (
        c.row as usize,
        c.col as usize,
        c.row_span as usize,
        c.col_span as usize,
    );
    let (horizontal, boundary, start, end) = match side {
        0 => (false, col, r, r + rs),
        1 => (false, col + cs, r, r + rs),
        2 => (true, r, col, col + cs),
        _ => (true, r + rs, col, col + cs),
    };
    (start..end).map(move |interval| (horizontal, boundary, interval))
}
pub(super) struct Grid {
    pub x: Vec<f64>,
    pub y: Vec<f64>,
    pub edges: BTreeSet<Key>,
}
/// A complete tiling, not a dense set of 1x1 origins. An interior cut of a
/// merged cell is not a physical border and must never be synthesized.
pub(super) fn grid(table: &Table) -> Result<Grid, HwpError> {
    let slots = usize::from(table.row_count) * usize::from(table.col_count);
    if slots == 0 || slots > 4096 || table.cell_spacing != 0 || !table.zones.is_empty() {
        return Err(error());
    }
    let x = boundaries(table.get_column_widths());
    let y = boundaries(table.get_row_heights());
    if x.last().copied() != Some(f64::from(table.common.width))
        || y.last().copied() != Some(f64::from(table.common.height))
    {
        return Err(error());
    }
    let mut covered = vec![false; slots];
    let mut edges = BTreeSet::new();
    for c in &table.cells {
        let end_row = c.row.checked_add(c.row_span).ok_or_else(error)?;
        let end_col = c.col.checked_add(c.col_span).ok_or_else(error)?;
        if c.row_span == 0
            || c.col_span == 0
            || end_row > table.row_count
            || end_col > table.col_count
            || f64::from(c.width) != x[end_col as usize] - x[c.col as usize]
            || f64::from(c.height) != y[end_row as usize] - y[c.row as usize]
        {
            return Err(error());
        }
        for row in c.row..end_row {
            for col in c.col..end_col {
                if std::mem::replace(
                    &mut covered
                        [usize::from(row) * usize::from(table.col_count) + usize::from(col)],
                    true,
                ) {
                    return Err(error());
                }
            }
        }
        for side in 0..4 {
            edges.extend(side_keys(c, side));
        }
    }
    if covered.iter().any(|v| !v) {
        return Err(error());
    }
    Ok(Grid { x, y, edges })
}
fn intersect(a: Rect, b: Rect) -> Option<Rect> {
    let r = [
        a[0].max(b[0]),
        a[1].max(b[1]),
        a[2].min(b[2]),
        a[3].min(b[3]),
    ];
    (r[0] < r[2] && r[1] < r[3]).then_some(r)
}
fn stroke_band(e: Rect, width: f64) -> Rect {
    let half = width / 2.;
    if e[1] == e[3] {
        [e[0].min(e[2]), e[1] - half, e[0].max(e[2]), e[1] + half]
    } else {
        [e[0] - half, e[1].min(e[3]), e[0] + half, e[1].max(e[3])]
    }
}
impl Proof<'_> {
    fn tick(&mut self) -> Result<(), HwpError> {
        self.work += 1;
        if self.work > 200_000 {
            return Err(error());
        }
        Ok(())
    }
    fn add(
        &mut self,
        ctrl: &Control,
        ci: usize,
        tag: CellBorderPaint,
        outside: bool,
    ) -> Result<(), HwpError> {
        self.tick()?;
        let z = PaintRef::from_control(ctrl)
            .ok_or_else(error)?
            .common()
            .z_order;
        let range = self.layer_range.get_or_insert((z, z));
        range.0 = range.0.min(z);
        range.1 = range.1.max(z);
        let mask = tag.mask().ok_or_else(error)?;
        for side in 0..4 {
            if mask & (1 << side) != 0 {
                let slot = &mut self.z[usize::from(outside)][side / 2];
                slot.get_or_insert(z);
            }
        }
        if let Control::Shape(shape) = ctrl {
            return self.add_rectangle(shape, ci, tag, outside);
        }
        let Control::Picture(p) = ctrl else {
            return Err(error());
        };
        let id = p.image_attr.bin_data_id;
        if let std::collections::btree_map::Entry::Vacant(e) = self.strokes.entry(id) {
            let i = bin_data::content_index(self.contents, id).ok_or_else(error)?;
            let bytes = self.contents[i]
                .data
                .load_limited(bin_data::MAX_BIN_DATA_BYTES)
                .ok_or_else(error)?;
            let s = PdfStroke::read(&bytes).ok_or_else(error)?;
            if s.alpha != 1. || !s.dash.is_empty() {
                return Err(error());
            }
            let dim = [
                u32::from_be_bytes(bytes[16..20].try_into().unwrap()) as f64 * 75.,
                u32::from_be_bytes(bytes[20..24].try_into().unwrap()) as f64 * 75.,
            ];
            e.insert((s, dim));
        }
        let (s, dim) = &self.strokes[&id];
        let c = &self.table.cells[ci];
        let a = &p.common;
        let origin = if outside {
            [
                f64::from(a.horizontal_offset as i32)
                    - f64::from(self.table.common.horizontal_offset as i32),
                f64::from(a.vertical_offset as i32)
                    - f64::from(self.table.common.vertical_offset as i32),
            ]
        } else {
            [
                self.x[c.col as usize]
                    + f64::from(c.padding.left)
                    + f64::from(a.horizontal_offset as i32),
                self.y[c.row as usize]
                    + f64::from(c.padding.top)
                    + f64::from(a.vertical_offset as i32),
            ]
        };
        let crop = [
            f64::from(p.crop.left) / dim[0] * s.frame[0],
            f64::from(p.crop.top) / dim[1] * s.frame[1],
            f64::from(p.crop.right) / dim[0] * s.frame[0],
            f64::from(p.crop.bottom) / dim[1] * s.frame[1],
        ];
        let scale = [
            f64::from(a.width) / (crop[2] - crop[0]),
            f64::from(a.height) / (crop[3] - crop[1]),
        ];
        let map = |r: Rect| {
            [
                origin[0] + (r[0] - crop[0]) * scale[0],
                origin[1] + (r[1] - crop[1]) * scale[1],
                origin[0] + (r[2] - crop[0]) * scale[0],
                origin[1] + (r[3] - crop[1]) * scale[1],
            ]
        };
        let mask = tag.mask().ok_or_else(error)?;
        if self.nested {
            // Also prove the inverse: retiring this crop must not discard any
            // ink outside its tagged sides. A source path can contain many
            // separate strokes even when a particular side is fully covered.
            let cell = [
                self.x[usize::from(c.col)],
                self.y[usize::from(c.row)],
                self.x[usize::from(c.col + c.col_span)],
                self.y[usize::from(c.row + c.row_span)],
            ];
            for e in std::iter::once(s.endpoints).chain(s.segments.iter().copied()) {
                let Some(ink) = intersect(stroke_band(e, s.width), crop).map(map) else {
                    continue;
                };
                let covered = (0..4).any(|side| {
                    let cross = usize::from(side >= 2);
                    let along = 1 - cross;
                    let center = cell[cross + 2 * (side % 2)];
                    let half = s.width * scale[cross] / 2.;
                    mask & (1 << side) != 0
                        && ink[cross] >= center - half - 1.
                        && ink[cross + 2] <= center + half + 1.
                        && ink[along] >= cell[along] - 1.
                        && ink[along + 2] <= cell[along + 2] + 1.
                });
                if !covered {
                    return Err(error());
                }
            }
        }
        for side in 0..4 {
            if mask & (1 << side) == 0 {
                continue;
            }
            for k in side_keys(c, side) {
                let (at, lo, hi) = if k.0 {
                    (self.y[k.1], self.x[k.2], self.x[k.2 + 1])
                } else {
                    (self.x[k.1], self.y[k.2], self.y[k.2 + 1])
                };
                let pen = s.width * scale[if k.0 { 1 } else { 0 }];
                // HWP prints native rules on a 600 dpi grid. A nested PDF
                // drawing has no authored HWP style: compare the actual ink,
                // not just the nominal millimetres in the style dialog.
                let width = border_width_index(pen * 25.4 / 7200.);
                let native_pen = if self.nested {
                    crate::renderer::layout::border_width_to_px(width) * 7200. / 96.
                } else {
                    BORDER_WIDTHS[usize::from(width)].0 * 7200. / 25.4
                };
                let width = ((native_pen - pen).abs() <= 1.00001).then_some(width);
                // PdfStroke already carries the model's ColorRef, like BorderFill.
                let color = s.color;
                let edge = self.edges.entry(k).or_insert_with(|| Edge {
                    color,
                    width,
                    pen: if width.is_some() { native_pen } else { pen },
                    source_pen: pen,
                    rectangle: false,
                    rects: vec![],
                });
                // Promote only when every fragment proves the same native width.
                // Near a bucket boundary, independently quantized halves can have
                // different native eligibility while still describing one source
                // pen. Preserve that pen instead of rejecting it or rounding it.
                let same_native = edge.width.is_some() && edge.width == width;
                if edge.rectangle
                    || edge.color != color
                    || ((if same_native {
                        edge.pen
                    } else {
                        edge.source_pen
                    }) - pen)
                        .abs()
                        > 1.00001
                {
                    return Err(error());
                }
                if !same_native {
                    edge.width = None;
                    edge.pen = edge.source_pen;
                }
                for e in std::iter::once(s.endpoints).chain(s.segments.iter().copied()) {
                    self.work += 1;
                    if self.work > 200_000 {
                        return Err(error());
                    }
                    if (e[1] == e[3]) != k.0 {
                        continue;
                    }
                    let center = map(e);
                    if ((if k.0 { center[1] } else { center[0] }) - at).abs() > 1. {
                        continue;
                    }
                    let band = stroke_band(e, s.width);
                    if let Some(r) = intersect(band, crop).map(map) {
                        let want = if k.0 {
                            [lo, at - pen / 2., hi, at + pen / 2.]
                        } else {
                            [at - pen / 2., lo, at + pen / 2., hi]
                        };
                        if let Some(r) = intersect(r, want) {
                            edge.rects.push(r);
                        }
                    }
                }
            }
        }
        Ok(())
    }
    fn add_rectangle(
        &mut self,
        shape: &crate::model::shape::ShapeObject,
        ci: usize,
        tag: CellBorderPaint,
        outside: bool,
    ) -> Result<(), HwpError> {
        use crate::model::shape::ShapeObject;
        let ShapeObject::Rectangle(r) = shape else {
            return Err(error());
        };
        let mask = tag.mask().ok_or_else(error)?;
        // A single axial band has an unambiguous cross-section. Other retained
        // fills/compound roles are never reinterpreted as a complete solid pen.
        if mask.count_ones() != 1 {
            return Err(error());
        }
        let side = mask.trailing_zeros() as usize;
        let c = &self.table.cells[ci];
        let a = &r.common;
        let x = f64::from(a.horizontal_offset as i32)
            + if outside {
                -f64::from(self.table.common.horizontal_offset as i32)
            } else {
                self.x[c.col as usize] + f64::from(c.padding.left)
            };
        let y = f64::from(a.vertical_offset as i32)
            + if outside {
                -f64::from(self.table.common.vertical_offset as i32)
            } else {
                self.y[c.row as usize] + f64::from(c.padding.top)
            };
        let color = r
            .drawing
            .fill
            .solid
            .as_ref()
            .ok_or_else(error)?
            .background_color;
        for k in side_keys(c, side) {
            let edge = self.edges.entry(k).or_insert_with(|| Edge {
                color,
                width: None,
                pen: 0.,
                source_pen: 0.,
                rectangle: true,
                rects: Vec::new(),
            });
            if !edge.rectangle || edge.color != color {
                return Err(error());
            }
            edge.rects
                .push([x, y, x + f64::from(a.width), y + f64::from(a.height)]);
        }
        Ok(())
    }
    fn complete(&mut self) -> Result<(), HwpError> {
        for (&(h, line, _), edge) in &mut self.edges {
            if !edge.rectangle {
                continue;
            }
            let at = if h { self.y[line] } else { self.x[line] };
            let cross = if h { 1 } else { 0 };
            let lo = edge
                .rects
                .iter()
                .map(|r| r[cross])
                .fold(f64::INFINITY, f64::min);
            let hi = edge
                .rects
                .iter()
                .map(|r| r[cross + 2])
                .fold(f64::NEG_INFINITY, f64::max);
            if ((lo + hi) / 2. - at).abs() > 0.5 {
                return Err(error());
            }
            edge.pen = hi - lo;
            // Retain the exact band on subsequent edits; do not promote the
            // integer split of an odd pen into a slightly wider native bucket.
        }
        // Cover the full physical pen, including the neighbour/outside half.
        // A narrow crop or a partially erased side never acquires a full border.
        for (&(h, line, interval), edge) in &self.edges {
            let (at, lo, hi) = if h {
                (self.y[line], self.x[interval], self.x[interval + 1])
            } else {
                (self.x[line], self.y[interval], self.y[interval + 1])
            };
            let along = if h { 0 } else { 1 };
            let cross = 1 - along;
            let mut cuts = vec![lo, hi];
            for r in &edge.rects {
                // Physical HWP crop endpoints are integer HWPUNITs; their
                // inverse source projection can differ by one such unit.
                // This bounds proof uncertainty, never changes painted geometry.
                cuts.extend([r[along] - 1., r[along + 2] + 1.]);
            }
            cuts.sort_by(f64::total_cmp);
            cuts.dedup();
            for pair in cuts.windows(2) {
                self.work += edge.rects.len();
                if self.work > 200_000 {
                    return Err(error());
                }
                let mid = (pair[0] + pair[1]) / 2.;
                if mid < lo || mid > hi {
                    continue;
                }
                let mut bands: Vec<_> = edge
                    .rects
                    .iter()
                    .filter(|r| r[along] - 1. <= mid && r[along + 2] + 1. >= mid)
                    .map(|r| (r[cross], r[cross + 2]))
                    .collect();
                bands.sort_by(|a, b| a.0.total_cmp(&b.0));
                let mut end = at - edge.pen / 2.;
                for (a, b) in bands {
                    if a > end + 1. {
                        return Err(error());
                    }
                    end = end.max(b);
                }
                if end < at + edge.pen / 2. - 1. {
                    return Err(error());
                }
            }
        }
        Ok(())
    }
}

struct Prepared {
    parent: Paragraph,
    fills: Vec<BorderFill>,
    bands: Option<super::border_paint_bands::Bands>,
}

/// Opaque ink of one colour commutes with itself. Coalescing its source ranks
/// is safe only if no noncommuting drawing lies between (or ties) those ranks.
/// Inspect the candidate after removing only authenticated border pieces; the
/// nested table/content controls remain in this scan. Unranked drawing types
/// are not presumed harmless. No bbox proximity or hidden-paint assumption.
fn preserves_layer_order(
    doc: &Document,
    si: usize,
    pi: usize,
    candidate: &Paragraph,
    range: (i32, i32),
    strokes: &mut BTreeMap<u16, (PdfStroke, [f64; 2])>,
    color: u32,
) -> bool {
    if range.0 == range.1 {
        return true;
    }
    let mut stack = Vec::new();
    let mut resources = Resources::new(&doc.bin_data_content);
    for (s, section) in doc.sections.iter().enumerate() {
        for (p, paragraph) in section.paragraphs.iter().enumerate() {
            let paragraph = if s == si && p == pi {
                candidate
            } else {
                paragraph
            };
            if paragraph.controls.len() > 200_000 - stack.len() {
                return false;
            }
            stack.extend(&paragraph.controls);
        }
    }
    let mut work = 0;
    while let Some(control) = stack.pop() {
        work += 1;
        if work > 200_000 {
            return false;
        }
        let common = match control {
            Control::Picture(p) => Some(&p.common),
            Control::Table(t) => {
                for cell in &t.cells {
                    for p in &cell.paragraphs {
                        if p.controls.len() > 200_000 - stack.len() {
                            return false;
                        }
                        stack.extend(&p.controls);
                    }
                }
                Some(&t.common)
            }
            Control::Shape(s) => {
                if let Some(tb) = s.drawing().and_then(|d| d.text_box.as_ref()) {
                    for p in &tb.paragraphs {
                        if p.controls.len() > 200_000 - stack.len() {
                            return false;
                        }
                        stack.extend(&p.controls);
                    }
                }
                Some(s.common())
            }
            Control::Equation(e) => Some(&e.common),
            Control::Form(_) | Control::Unknown(_) => return false,
            _ => None,
        };
        if stack.len() > 200_000 {
            return false;
        }
        if !common.is_some_and(|a| (range.0..=range.1).contains(&a.z_order)) {
            continue;
        }
        // After save/reopen every owned border may already be a rectangle.
        // Verify the retained PNG independently of having an owned PNG peer.
        // A successful colour/order proof never grants deletion authority.
        let Control::Picture(p) = control else {
            return false;
        };
        if p.border_attr.width != 0 || picture_digest(p, &mut resources).is_none() {
            return false;
        }
        let id = p.image_attr.bin_data_id;
        if let std::collections::btree_map::Entry::Vacant(entry) = strokes.entry(id) {
            let Some(i) = bin_data::content_index(&doc.bin_data_content, id) else {
                return false;
            };
            let Some(bytes) = doc.bin_data_content[i]
                .data
                .load_limited(bin_data::MAX_BIN_DATA_BYTES)
            else {
                return false;
            };
            let Some(stroke) = PdfStroke::read(&bytes) else {
                return false;
            };
            let dim = [
                u32::from_be_bytes(bytes[16..20].try_into().unwrap()) as f64 * 75.,
                u32::from_be_bytes(bytes[20..24].try_into().unwrap()) as f64 * 75.,
            ];
            entry.insert((stroke, dim));
        }
        let (stroke, _) = &strokes[&id];
        if stroke.color != color || stroke.alpha != 1. {
            return false;
        }
    }
    true
}

/// Whether the table's borders are drawn by objects: (paint inside its cells, paint in the
/// paragraph `parent` that holds it bound to the table). Either makes `prepare` return Some.
fn retained_paint(parent: &Paragraph, table: &Table) -> (bool, bool) {
    let has_cell = table
        .cells
        .iter()
        .flat_map(|c| &c.paragraphs)
        .flat_map(|p| &p.controls)
        .filter_map(PaintRef::from_control)
        .any(|p| p.common().cell_border_paint.is_some());
    let has_outside = parent
        .controls
        .iter()
        .filter_map(PaintRef::from_control)
        .filter_map(outside_binding)
        .any(|v| v.0 == table.common.instance_id);
    (has_cell, has_outside)
}

/// Whether the table `ti` of `parent` has borders drawn by objects (`prepare` would take it).
pub(super) fn table_has_border_paint(parent: &Paragraph, ti: usize) -> bool {
    match parent.controls.get(ti) {
        Some(Control::Table(table)) => {
            let (has_cell, has_outside) = retained_paint(parent, table);
            has_cell || has_outside
        }
        _ => false,
    }
}

fn prepare(
    doc: &Document,
    si: usize,
    pi: usize,
    parent: &Paragraph,
    ti: usize,
    nested: bool,
) -> Result<Option<Prepared>, HwpError> {
    let Some(Control::Table(table)) = parent.controls.get(ti) else {
        return Ok(None);
    };
    let (has_cell, has_outside) = retained_paint(parent, table);
    if !has_cell && !has_outside {
        return Ok(None);
    }
    if nested && has_outside {
        return Err(error());
    }
    let Grid {
        x,
        y,
        edges: expected,
    } = grid(table)?;
    if has_outside
        && (table.common.treat_as_char
            || table.common.horz_rel_to != HorzRelTo::Paper
            || table.common.vert_rel_to != VertRelTo::Paper
            || table.common.horz_align != HorzAlign::Left
            || table.common.vert_align != VertAlign::Top)
    {
        return Err(error());
    }
    let mut proof = Proof {
        nested,
        table,
        x,
        y,
        resources: Resources::new(&doc.bin_data_content),
        contents: &doc.bin_data_content,
        strokes: BTreeMap::new(),
        edges: BTreeMap::new(),
        work: 0,
        z: [[None; 2]; 2],
        layer_range: None,
    };
    let mut remove = Vec::new();
    let last_table = parent
        .controls
        .iter()
        .rposition(|c| matches!(c, Control::Table(_)))
        .unwrap_or(ti);
    for (i, ctrl) in parent.controls.iter().enumerate() {
        let Some(p) = PaintRef::from_control(ctrl) else {
            continue;
        };
        if !outside_binding(p).is_some_and(|v| v.0 == table.common.instance_id) {
            continue;
        }
        let (ci, tag) = outside_owner(p, table, &mut proof.resources).ok_or_else(error)?;
        if i <= last_table {
            return Err(error());
        }
        proof.add(ctrl, ci, tag, true)?;
        remove.push(i);
    }
    let mut candidate = super::border_paint_edit::without(parent, &remove, &[]);
    let Control::Table(out) = &mut candidate.controls[ti] else {
        unreachable!()
    };
    for (ci, cell) in table.cells.iter().enumerate() {
        for (pi, p) in cell.paragraphs.iter().enumerate() {
            let mut remove = Vec::new();
            for (i, ctrl) in p.controls.iter().enumerate() {
                if nested {
                    // A frame-only PDF fragment can be the other half of an
                    // edge. A floating drawing can interleave with its ink.
                    // Neither is owned by the cell-border conversion.
                    match ctrl {
                        Control::Picture(p)
                            if !p.common.treat_as_char && p.common.cell_border_paint.is_none() =>
                        {
                            return Err(error())
                        }
                        Control::Shape(s)
                            if !s.common().treat_as_char
                                && s.common().cell_border_paint.is_none() =>
                        {
                            return Err(error())
                        }
                        _ => {}
                    }
                }
                let Some(paint) = PaintRef::from_control(ctrl) else {
                    continue;
                };
                if paint.common().cell_border_paint.is_none() {
                    continue;
                }
                if nested
                    && (paint
                        .common()
                        .cell_border_paint
                        .is_some_and(|tag| tag.cell_pen.is_some())
                        || pi != 0
                        || cell.vertical_align != crate::model::table::VerticalAlign::Top
                        || !crate::model::border_paint::is_cell_frame_paint(ctrl))
                {
                    return Err(error());
                }
                let tag = valid_paint(table.common.instance_id, cell, paint, &mut proof.resources)
                    .ok_or_else(error)?;
                proof.add(ctrl, ci, tag, false)?;
                remove.push(i);
            }
            if !remove.is_empty() {
                out.cells[ci].paragraphs[pi] = super::border_paint_edit::without(p, &remove, &[]);
            }
        }
    }
    proof.complete()?;
    let custom = proof.edges.values().any(|e| e.width.is_none());
    if custom {
        // Restoring a non-native pen needs both the cell and outer paper
        // frames. A nested table has no proven page-owned outside band.
        if nested {
            return Err(error());
        }
        // Cell paint uses Para/Column anchors. table_cell_content positions a
        // later paragraph or a vertically aligned text block at a different
        // origin. This proof uses the top cell frame, so it cannot authorize
        // rewriting those drawings into cell-relative bands.
        for c in &table.cells {
            if c.vertical_align != crate::model::table::VerticalAlign::Top {
                return Err(error());
            }
            for (pi, p) in c.paragraphs.iter().enumerate() {
                for paint in p.controls.iter().filter_map(PaintRef::from_control) {
                    let a = paint.common();
                    if a.cell_border_paint.is_some()
                        && (pi != 0
                            || a.horz_align != HorzAlign::Left
                            || a.vert_align != VertAlign::Top)
                    {
                        return Err(error());
                    }
                }
            }
        }
        if parent
            .controls
            .iter()
            .filter_map(PaintRef::from_control)
            .any(|p| {
                outside_binding(p).is_some_and(|v| v.0 == table.common.instance_id)
                    && (p.common().horz_align != HorzAlign::Left
                        || p.common().vert_align != VertAlign::Top)
            })
        {
            return Err(error());
        }
        let first = proof.edges.values().next().ok_or_else(error)?;
        // Prove each complete cell-side interval. A line may change pen at a
        // grid junction; collapsing its intervals would discard cell styles.
        if proof.edges.keys().copied().collect::<BTreeSet<_>>() != expected {
            return Err(error());
        }
        if !preserves_layer_order(
            doc,
            si,
            pi,
            &candidate,
            proof.layer_range.ok_or_else(error)?,
            &mut proof.strokes,
            first.color,
        ) {
            return Err(error());
        }
        let axis_pens = [false, true].map(|horizontal| {
            proof
                .edges
                .iter()
                .find(|(k, _)| k.0 == horizontal)
                .map(|(_, e)| e.pen)
        });
        let mut lines = BTreeMap::new();
        let mut pens = BTreeMap::new();
        for (&k, edge) in &proof.edges {
            if edge.color != first.color {
                return Err(error());
            }
            let line_pen = *lines.entry((k.0, k.1)).or_insert(edge.pen);
            let axis_pen = axis_pens[usize::from(k.0)].ok_or_else(error)?;
            // Retain prior canonical values within the existing one-HU crop
            // uncertainty, before rounding. Distinct intervals keep their own
            // pen; no tolerance is widened and no source geometry is clamped.
            let observed = if (edge.pen - line_pen).abs() <= 1.00001 {
                line_pen
            } else {
                edge.pen
            };
            let source_pen = if (observed - first.pen).abs() <= 1.00001 {
                first.pen
            } else if (observed - axis_pen).abs() <= 1.00001 {
                axis_pen
            } else {
                observed
            };
            let pen = source_pen.round();
            if pen < 2. || pen > f64::from(i32::MAX) || (pen - source_pen).abs() > 1. {
                return Err(error());
            }
            pens.insert(k, pen as u32);
        }
        for c in &table.cells {
            let f = doc
                .doc_info
                .border_fills
                .get(
                    usize::from(c.border_fill_id)
                        .checked_sub(1)
                        .ok_or_else(error)?,
                )
                .ok_or_else(error)?;
            let physical = super::border_paint_bands::physical_pens(c, &pens)?;
            if f.borders[..4]
                .iter()
                .any(|b| b.line_type != BorderLineType::None)
                || c.width <= physical[0].max(physical[1])
                || c.height <= physical[2].max(physical[3])
            {
                return Err(error());
            }
        }
        return Ok(Some(Prepared {
            parent: candidate,
            fills: Vec::new(),
            bands: Some(super::border_paint_bands::Bands {
                cells: super::border_paint_bands::Bands::cell_pens(table, &pens)?,
                pens,
                color: first.color,
                cell_z: [
                    proof.z[0][0].ok_or_else(error)?,
                    proof.z[0][1].ok_or_else(error)?,
                ],
                outside_z: [
                    proof.z[1][0].ok_or_else(error)?,
                    proof.z[1][1].ok_or_else(error)?,
                ],
            }),
        }));
    }
    let mut fills = Vec::new();
    for (i, c) in table.cells.iter().enumerate() {
        let mut fill = doc
            .doc_info
            .border_fills
            .get(
                usize::from(c.border_fill_id)
                    .checked_sub(1)
                    .ok_or_else(error)?,
            )
            .ok_or_else(error)?
            .clone();
        for side in 0..4 {
            let mut sides = side_keys(c, side).map(|k| proof.edges.get(&k));
            let first = sides.next().ok_or_else(error)?;
            // A native cell has one style per complete side. Missing or unequal
            // intervals cannot be silently reduced to the first interval.
            for other in sides {
                match (first, other) {
                    (None, None) => {}
                    (Some(a), Some(b))
                        if a.color == b.color
                            && a.width == b.width
                            && (a.pen - b.pen).abs() <= 1.00001 => {}
                    _ => return Err(error()),
                }
            }
            if let Some(e) = first {
                if fill.borders[side].line_type != BorderLineType::None {
                    return Err(error());
                }
                fill.borders[side].line_type = BorderLineType::Solid;
                fill.borders[side].color = e.color;
                fill.borders[side].width = e.width.ok_or_else(error)?;
            }
        }
        fill.raw_data = None;
        out.cells[i].border_fill_id = intern_fill(&doc.doc_info.border_fills, &mut fills, fill)?;
    }
    Ok(Some(Prepared {
        parent: candidate,
        fills,
        bands: None,
    }))
}

fn intern_fill(
    existing: &[BorderFill],
    added: &mut Vec<BorderFill>,
    fill: BorderFill,
) -> Result<u16, HwpError> {
    let id = if let Some(index) = existing.iter().position(|f| f == &fill) {
        index + 1
    } else if let Some(index) = added.iter().position(|f| f == &fill) {
        existing.len() + index + 1
    } else {
        added.push(fill);
        existing.len() + added.len()
    };
    u16::try_from(id).map_err(|_| error())
}

pub(super) enum TopologyChange {
    Unchanged,
    Grid,
    Merge { first: (u16, u16), last: (u16, u16) },
}

impl Prepared {
    /// A merged cell has one pen per entire side. Copy the actual perimeter
    /// instead of moving the primary cell's former internal line to its rim.
    fn merged_fill(
        &mut self,
        ti: usize,
        first: (u16, u16),
        last: (u16, u16),
        existing: &[BorderFill],
    ) -> Result<u16, HwpError> {
        let Control::Table(table) = &self.parent.controls[ti] else {
            return Err(error());
        };
        let (r, c) = first;
        let (end_r, end_c) = last;
        if r > end_r || c > end_c || end_r >= table.row_count || end_c >= table.col_count {
            return Err(error());
        }
        let at = |row, col| {
            let cell = &table.cells[table.cell_index_at(row, col).ok_or_else(error)?];
            let i = usize::from(cell.border_fill_id)
                .checked_sub(1)
                .ok_or_else(error)?;
            existing
                .get(i)
                .or_else(|| self.fills.get(i.checked_sub(existing.len())?))
                .ok_or_else(error)
        };
        let mut fill = at(r, c)?.clone();
        for side in 0..4 {
            let range = if side < 2 { r..=end_r } else { c..=end_c };
            let mut border = None;
            for slot in range {
                let cell_fill = match side {
                    0 => at(slot, c),
                    1 => at(slot, end_c),
                    2 => at(r, slot),
                    _ => at(end_r, slot),
                }?;
                let pen = cell_fill.borders[side];
                if border.is_some_and(|prior| prior != pen) {
                    return Err(error());
                }
                border = Some(pen);
            }
            fill.borders[side] = border.ok_or_else(error)?;
        }
        fill.raw_data = None;
        intern_fill(existing, &mut self.fills, fill)
    }
}

impl DocumentCore {
    /// Page-owned outer halves and cell-owned inner halves use the same source
    /// grid. If actual content measurement/placement grows a row, that grid no
    /// longer authorizes fixed bands. Do not alter paragraph origins or clamp
    /// the content to manufacture an equivalent frame.
    fn ensure_banded_layout_grid(
        &self,
        table: &Table,
        si: usize,
        pi: usize,
        ti: usize,
    ) -> Result<(), HwpError> {
        let profile = self.effective_layout_profile();
        let measured = crate::renderer::height_measurer::HeightMeasurer::new(self.dpi)
            .with_hwp3_variant(profile.hwp3_layout())
            .with_legacy_hwp3_stored_geometry(profile.legacy_hwp3_stored_geometry())
            .with_native_hwp5(profile.hwp5_stored_pagination_layout())
            .with_hwpx_stored_layout(profile.hwpx_stored_layout())
            .with_session_edited(profile.session_edited())
            .with_hwp3_origin_flow_spacing_before(profile.hwp3_origin_flow_spacing_before())
            .with_section_column_spacing_hu(i32::from(
                self.document.sections[si].section_def.column_spacing,
            ))
            .with_render_normalization(std::sync::Arc::clone(&self.render_normalization.overlay))
            .measure_table(table, pi, ti, &self.styles);
        // Use the final layout resolver too: it can override the measured rows.
        // A separate engine keeps candidate pointer-keyed caches out of the live
        // engine when this edit is rejected before publication.
        let engine = crate::renderer::layout::LayoutEngine::new(self.dpi);
        engine.set_layout_profile(profile);
        let columns = engine.resolve_column_widths(table, table.col_count as usize);
        let rows = engine.resolve_row_heights(
            table,
            table.col_count as usize,
            table.row_count as usize,
            Some(&measured),
            &self.styles,
            false, // This proof is the direct, non-TAC paper-anchored table.
        );
        let frame = grid(table)?;
        for (actual, axis) in [(&columns, &frame.x), (&rows, &frame.y)] {
            if actual.len() + 1 != axis.len()
                || actual.iter().zip(axis.windows(2)).any(|(&px, cut)| {
                    !px.is_finite() || (px * 7200.0 / self.dpi - (cut[1] - cut[0])).abs() > 1.00001
                })
            {
                return Err(HwpError::RenderError(
                    "실제 셀 배치가 원본 경계의 물리 격자를 유지하지 않아 이 행·열 편집을 지원하지 않습니다".into(),
                ));
            }
        }
        Ok(())
    }

    /// Check the displayed grid before mapping a pixel crop to a native pen.
    /// A clipped, scaled, or reflowed cell can have different physical edges
    /// than its persisted width/height. Only a single complete frame qualifies.
    fn ensure_nested_paint_frame(
        &self,
        si: usize,
        pi: usize,
        path: &[(usize, usize, usize)],
        table: &Table,
    ) -> Result<(), HwpError> {
        let (_, parents) = path.split_last().ok_or_else(error)?;
        for (depth, &(_, ci, _)) in parents.iter().enumerate() {
            let ancestor = self.resolve_table_by_path(si, pi, &parents[..=depth])?;
            let host = ancestor.cells.get(ci).ok_or_else(error)?;
            // Import can retain the outside of a nested rule in a different
            // paragraph of the parent cell as frame-only paint.
            if host
                .paragraphs
                .iter()
                .flat_map(|p| &p.controls)
                .filter_map(PaintRef::from_control)
                .any(|p| {
                    let a = p.common();
                    a.cell_frame_paint
                        || a.cell_border_paint.is_some()
                        || a.outside_cell_border_paint.is_some()
                })
            {
                return Err(error());
            }
        }
        self.ensure_nested_grid_geometry(si, pi, path, table)
    }

    fn ensure_nested_grid_geometry(
        &self,
        si: usize,
        pi: usize,
        path: &[(usize, usize, usize)],
        table: &Table,
    ) -> Result<(), HwpError> {
        use crate::renderer::render_tree::RenderNodeType as Node;
        let (&(ti, _, _), parents) = path.split_last().ok_or_else(error)?;
        if self
            .document
            .sections
            .iter()
            .flat_map(|s| &s.paragraphs)
            .flat_map(|p| &p.controls)
            .filter_map(PaintRef::from_control)
            .filter_map(outside_binding)
            .any(|b| b.0 == table.common.instance_id)
        {
            return Err(error());
        }
        let pages = self.find_pages_for_paragraph(si, pi)?;
        let [page] = pages.as_slice() else {
            return Err(error());
        };
        let frame = grid(table)?;
        self.with_page_tree_cached(*page, |tree| {
            let rect = |b: crate::renderer::render_tree::BoundingBox| {
                [b.x, b.y, b.x + b.width, b.y + b.height]
            };
            let mut nodes = vec![(&tree.root, rect(tree.root.bbox))];
            let mut found = false;
            while let Some((node, clip)) = nodes.pop() {
                if !node.visible || node.editor_only {
                    continue;
                }
                let clip = match &node.node_type {
                    Node::Body {
                        clip_rect: Some(body),
                    } => intersect(clip, rect(*body)),
                    Node::TableCell(cell) if cell.clip => intersect(clip, rect(node.bbox)),
                    _ => Some(clip),
                };
                let Some(clip) = clip else {
                    continue;
                };
                nodes.extend(node.children.iter().map(|child| (child, clip)));
                let Node::Table(rendered) = &node.node_type else {
                    continue;
                };
                let Some((s, p, c, address)) = rendered.model_address(node) else {
                    continue;
                };
                if (s, p, c) != (si, pi, ti)
                    || address.len() != parents.len()
                    || !address
                        .iter()
                        .zip(parents)
                        .all(|(a, b)| (a.control_index, a.cell_index, a.cell_para_index) == *b)
                {
                    continue;
                }
                if found
                    || !rect(node.bbox).iter().enumerate().all(|(i, value)| {
                        if i < 2 {
                            *value + 1e-6 >= clip[i]
                        } else {
                            *value <= clip[i] + 1e-6
                        }
                    })
                {
                    return Err(error());
                }
                found = true;
                let mut seen = vec![false; table.cells.len()];
                let same = |px: f64, hu: f64| (px * 7200. / self.dpi - hu).abs() <= 1.00001;
                for child in &node.children {
                    let Node::TableCell(rendered) = &child.node_type else {
                        continue;
                    };
                    let i = rendered.model_cell_index.ok_or_else(error)? as usize;
                    let cell = table.cells.get(i).ok_or_else(error)?;
                    if std::mem::replace(&mut seen[i], true)
                        || !child.visible
                        || rendered.page_fragment
                        || !same(child.bbox.x - node.bbox.x, frame.x[usize::from(cell.col)])
                        || !same(child.bbox.y - node.bbox.y, frame.y[usize::from(cell.row)])
                        || !same(child.bbox.width, f64::from(cell.width))
                        || !same(child.bbox.height, f64::from(cell.height))
                    {
                        return Err(error());
                    }
                }
                if !seen.into_iter().all(|v| v) {
                    return Err(error());
                }
            }
            if found {
                Ok(())
            } else {
                Err(error())
            }
        })
    }

    /// Merge/split moves cell paragraphs and changes the logical border owners.
    /// Until those edits have a source-paint closure, reject before touching the
    /// model, reflow, events or serializer. Ordinary drawings are not ownership.
    pub(super) fn ensure_table_cell_topology_supported(
        &self,
        si: usize,
        pi: usize,
        ti: usize,
    ) -> Result<(), HwpError> {
        let Some(parent) = self
            .document
            .sections
            .get(si)
            .and_then(|s| s.paragraphs.get(pi))
        else {
            return Ok(()); // The existing table getter owns index/type errors.
        };
        let Some(Control::Table(table)) = parent.controls.get(ti) else {
            return Ok(());
        };
        let (has_cell, has_outside) = retained_paint(parent, table);
        if has_cell || has_outside {
            return Err(HwpError::RenderError(
                "이 표의 원본 테두리를 보존하는 셀 병합·나누기는 아직 지원하지 않습니다".into(),
            ));
        }
        Ok(())
    }

    pub(super) fn ensure_no_direct_border_paint(
        &self,
        si: usize,
        pi: usize,
        ti: usize,
    ) -> Result<(), HwpError> {
        self.ensure_table_cell_topology_supported(si, pi, ti)
    }

    pub(super) fn edit_table_topology_at(
        &mut self,
        si: usize,
        pi: usize,
        path: &[(usize, usize, usize)],
        change: TopologyChange,
        edit: impl FnOnce(&mut Table) -> Result<(), String>,
    ) -> Result<&Table, HwpError> {
        let (&(ti, _, _), parents) = path.split_last().ok_or_else(error)?;
        if !matches!(change, TopologyChange::Unchanged) && parents.is_empty() {
            self.ensure_no_direct_border_paint(si, pi, ti)?;
        } else if !matches!(change, TopologyChange::Unchanged) {
            let parent = self.resolve_paragraph_by_path(si, pi, parents)?;
            if let Some(Control::Table(table)) = parent.controls.get(ti) {
                if retained_paint(parent, table) != (false, false) {
                    self.ensure_nested_paint_frame(si, pi, path, table)?;
                    let mut prepared =
                        prepare(&self.document, si, pi, parent, ti, true)?.ok_or_else(error)?;
                    let merged = if let TopologyChange::Merge { first, last } = change {
                        Some((
                            first,
                            prepared.merged_fill(
                                ti,
                                first,
                                last,
                                &self.document.doc_info.border_fills,
                            )?,
                        ))
                    } else {
                        None
                    };
                    let Some(Control::Table(mut table)) =
                        prepared.parent.controls.into_iter().nth(ti)
                    else {
                        return Err(error());
                    };
                    edit(&mut table).map_err(HwpError::RenderError)?;
                    if let Some(((r, c), fill)) = merged {
                        let i = table.cell_index_at(r, c).ok_or_else(error)?;
                        table.cells[i].border_fill_id = fill;
                    }
                    // A rejected command must not publish border fills, change
                    // the parent's other controls, or consume source ink.
                    *self.resolve_table_mut_by_cell_path(si, pi, path)? = *table;
                    self.document.doc_info.border_fills.extend(prepared.fills);
                    self.document.doc_info.raw_stream_dirty = true;
                    self.rebuild_resolved_styles();
                    return self.resolve_table_by_path(si, pi, path);
                }
            }
        }
        let table = self.resolve_table_mut_by_cell_path(si, pi, path)?;
        edit(table).map_err(HwpError::RenderError)?;
        Ok(table)
    }

    pub(super) fn mutate_table_structure(
        &mut self,
        si: usize,
        pi: usize,
        ti: usize,
        edit: StructureEdit,
    ) -> Result<(u16, u16), HwpError> {
        let prepared = self
            .document
            .sections
            .get(si)
            .and_then(|s| s.paragraphs.get(pi))
            .map(|parent| prepare(&self.document, si, pi, parent, ti, false))
            .transpose()?
            .flatten();
        if let Some(mut prepared) = prepared {
            let Control::Table(table) = &mut prepared.parent.controls[ti] else {
                unreachable!()
            };
            if let Some(bands) = &mut prepared.bands {
                bands.edit(table, edit)?;
            } else {
                edit.apply(table, |_, _| {})
                    .map_err(HwpError::RenderError)?;
            }
            let counts = (table.row_count, table.col_count);
            if let Some(bands) = prepared.bands {
                super::border_paint_bands::apply(&self.document, &mut prepared.parent, ti, bands)?;
                let Control::Table(table) = &prepared.parent.controls[ti] else {
                    unreachable!()
                };
                self.ensure_banded_layout_grid(table, si, pi, ti)?;
            }
            self.document.sections[si].paragraphs[pi] = prepared.parent;
            self.document.doc_info.border_fills.extend(prepared.fills);
            self.document.doc_info.raw_stream_dirty = true;
            self.rebuild_resolved_styles();
            Ok(counts)
        } else {
            let table = self.get_table_mut(si, pi, ti)?;
            edit.apply(table, |_, _| {})
                .map_err(HwpError::RenderError)?;
            Ok((table.row_count, table.col_count))
        }
    }
}
