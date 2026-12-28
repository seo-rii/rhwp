//! Read-only, revision-scoped model snapshots for document history comparisons.
//! Layout caches, raw file records and formatter-generated table/style IDs are excluded.
use super::{NativeDocumentSession, NativeHostError};
use crate::document_core::DocumentCore;
use crate::model::{
    bin_data::{content_index, BinDataBytes},
    control::Control,
    image::Picture,
    paragraph::Paragraph,
    shape::{Caption, CommonObjAttr, ShapeComponentAttr, ShapeObject},
    style::Fill,
    table::Table,
};
use blake3::{Hash, Hasher};
use serde::Serialize;
use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::io::{self, Write};

// A continuation is the next paragraph index in the same section. A row never splits its controls.
pub const HISTORY_PAGE: usize = 32;
const TEXT_PREVIEW: usize = 512;
const OBJECT_PREVIEW: usize = 96;
const MAX_CONTROLS: usize = 2048;
const MAX_NODES: usize = 65536;
const MAX_DEPTH: usize = 48;
const MAX_WORK: usize = 128 * 1024 * 1024;

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeHistoryChunk {
    pub section_count: u32,
    pub paragraph_count: u32,
    pub paragraphs: Vec<NativeHistoryParagraph>,
}
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeHistoryParagraph {
    pub section: u32,
    pub paragraph: u32,
    pub identity: String,
    pub text: String,
    pub text_hash: String,
    pub format_hash: String,
    pub controls: Vec<NativeHistoryControl>,
}
#[derive(Debug, Serialize)]
pub struct NativeHistoryControl {
    pub kind: &'static str,
    pub slot: u32,
    pub hash: String,
    pub preview: String,
}

impl NativeHistoryChunk {
    pub(crate) fn retained_bytes(&self) -> usize {
        self.paragraphs.capacity() * std::mem::size_of::<NativeHistoryParagraph>()
            + self
                .paragraphs
                .iter()
                .map(|p| {
                    p.identity.capacity()
                        + p.text.capacity()
                        + p.text_hash.capacity()
                        + p.format_hash.capacity()
                        + p.controls.capacity() * std::mem::size_of::<NativeHistoryControl>()
                        + p.controls
                            .iter()
                            .map(|c| c.hash.capacity() + c.preview.capacity())
                            .sum::<usize>()
                })
                .sum::<usize>()
    }
}

fn limit(what: &str) -> NativeHostError {
    NativeHostError::LimitExceeded(format!("document history {what} limit exceeded"))
}
fn invalid(what: &str) -> NativeHostError {
    NativeHostError::InvalidArgument(format!("invalid document history {what}"))
}

struct Codec<'a> {
    sink: &'a mut Hasher,
    remaining: &'a mut usize,
}
impl Write for Codec<'_> {
    fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
        *self.remaining = self
            .remaining
            .checked_sub(bytes.len())
            .ok_or_else(|| io::Error::other("history work budget"))?;
        self.sink.update(bytes);
        Ok(bytes.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

struct Snapshot<'a> {
    core: &'a DocumentCore,
    section: usize,
    work: usize,
    nodes: usize,
    controls: usize,
    char_shapes: HashMap<u32, Hash>,
    para_shapes: HashMap<u16, Hash>,
    borders: HashMap<u16, Hash>,
    assets: HashMap<u16, Hash>,
    ole_charts: HashSet<u16>,
}

impl NativeDocumentSession {
    pub fn document_history(
        &self,
        revision: u64,
        section: u32,
        start: u32,
    ) -> Result<NativeHistoryChunk, NativeHostError> {
        self.check_revision(revision)?;
        let core = self.document();
        let sections = &core.document().sections;
        let paragraphs = &sections
            .get(section as usize)
            .ok_or_else(|| invalid("section"))?
            .paragraphs;
        let first = start as usize;
        if first > paragraphs.len() {
            return Err(invalid("start index"));
        }
        let mut snapshot = Snapshot {
            core,
            section: section as usize,
            work: MAX_WORK,
            nodes: MAX_NODES,
            controls: MAX_CONTROLS,
            char_shapes: HashMap::new(),
            para_shapes: HashMap::new(),
            borders: HashMap::new(),
            assets: HashMap::new(),
            ole_charts: HashSet::new(),
        };
        let mut rows = Vec::with_capacity(HISTORY_PAGE.min(paragraphs.len() - first));
        for (i, para) in paragraphs.iter().enumerate().skip(first).take(HISTORY_PAGE) {
            snapshot.node(0)?;
            let (text_hash, text) = snapshot.text(&para.text, TEXT_PREVIEW)?;
            let format_hash = snapshot.format(para)?;
            let identity = para
                .raw_header_extra
                .get(6..10)
                .and_then(|b| <[u8; 4]>::try_from(b).ok())
                .map(u32::from_le_bytes)
                .filter(|&id| id != 0 && id != u32::MAX)
                .map(|n| n.to_string())
                .unwrap_or_default();
            let mut controls = Vec::new();
            let anchors = para.control_scalar_positions();
            for (slot, control) in para.controls.iter().enumerate() {
                if let Some((kind, preview)) = control_preview(control) {
                    snapshot.controls = snapshot
                        .controls
                        .checked_sub(1)
                        .ok_or_else(|| limit("control count"))?;
                    let mut h = Hasher::new();
                    snapshot.item(&mut h, &anchors[slot])?;
                    snapshot.control(&mut h, control, 1)?;
                    let kind = match control {
                        Control::Shape(shape) if matches!(shape.as_ref(),ShapeObject::Ole(ole) if u16::try_from(ole.bin_data_id).is_ok_and(|id|snapshot.ole_charts.contains(&id))) => {
                            "chart"
                        }
                        _ => kind,
                    };
                    controls.push(NativeHistoryControl {
                        kind,
                        slot: slot.try_into().map_err(|_| limit("control index"))?,
                        hash: h.finalize().to_hex().to_string(),
                        preview,
                    });
                }
            }
            rows.push(NativeHistoryParagraph {
                section,
                paragraph: i.try_into().map_err(|_| limit("paragraph index"))?,
                identity,
                text,
                text_hash: text_hash.to_hex().to_string(),
                format_hash: format_hash.to_hex().to_string(),
                controls,
            });
        }
        Ok(NativeHistoryChunk {
            section_count: sections
                .len()
                .try_into()
                .map_err(|_| limit("section count"))?,
            paragraph_count: paragraphs
                .len()
                .try_into()
                .map_err(|_| limit("paragraph count"))?,
            paragraphs: rows,
        })
    }
}

impl Snapshot<'_> {
    fn node(&mut self, depth: usize) -> Result<(), NativeHostError> {
        if depth > MAX_DEPTH {
            return Err(limit("nesting depth"));
        }
        self.nodes = self
            .nodes
            .checked_sub(1)
            .ok_or_else(|| limit("model node count"))?;
        Ok(())
    }
    fn bytes(&mut self, length: usize) -> Result<(), NativeHostError> {
        self.work = self
            .work
            .checked_sub(length)
            .ok_or_else(|| limit("snapshot work byte"))?;
        Ok(())
    }
    fn item(&mut self, h: &mut Hasher, value: &impl Serialize) -> Result<(), NativeHostError> {
        serde_json::to_writer(
            Codec {
                sink: h,
                remaining: &mut self.work,
            },
            value,
        )
        .map_err(|_| limit("model byte"))?;
        // JSON never writes a literal NUL, which separates consecutive typed values.
        h.update(&[0]);
        Ok(())
    }
    fn text(&mut self, text: &str, max: usize) -> Result<(Hash, String), NativeHostError> {
        self.bytes(text.len())?;
        let mut h = Hasher::new();
        let mut out = String::new();
        let mut remaining = max;
        for (n, word) in text.split_whitespace().enumerate() {
            if n > 0 {
                h.update(b" ");
                if remaining > 0 {
                    out.push(' ');
                    remaining -= 1;
                }
            }
            h.update(word.as_bytes());
            if remaining > 0 {
                for c in word.chars().take(remaining) {
                    out.push(c);
                    remaining -= 1;
                }
            }
        }
        Ok((h.finalize(), out))
    }

    fn style(&mut self, id: u32, character: bool) -> Result<Hash, NativeHostError> {
        let small = u16::try_from(id).map_err(|_| invalid("style ID"))?;
        if let Some(hash) = if character {
            self.char_shapes.get(&id)
        } else {
            self.para_shapes.get(&small)
        } {
            return Ok(*hash);
        }
        let core = self.core;
        let info = &core.document().doc_info;
        let source = if character {
            core.build_char_properties_json_by_id(small)
        } else {
            core.build_para_properties_json(small, self.section)
        };
        self.bytes(source.len())?;
        let mut value: serde_json::Map<String, Value> =
            serde_json::from_str(&source).map_err(|_| invalid("model style"))?;
        for key in [
            "charShapeId",
            "paraShapeId",
            "borderFillId",
            "numberingId",
            "fontFamily",
            "fontFamilies",
            "marginLeftPx",
            "marginRightPx",
            "indentPx",
            "spacingBeforePx",
            "spacingAfterPx",
        ] {
            value.remove(key);
        }
        let mut h = Hasher::new();
        if character {
            let cs = info
                .char_shapes
                .get(id as usize)
                .ok_or_else(|| invalid("character style reference"))?;
            for (slot, id) in cs.font_ids.iter().enumerate() {
                self.item(
                    &mut h,
                    &info
                        .font_faces
                        .get(slot)
                        .and_then(|names| names.get(*id as usize))
                        .map(|font| font.name.as_str()),
                )?;
            }
            h.update(self.border(cs.border_fill_id)?.as_bytes());
        } else {
            let ps = info
                .para_shapes
                .get(id as usize)
                .ok_or_else(|| invalid("paragraph style reference"))?;
            for key in [
                "marginLeft",
                "marginRight",
                "indent",
                "spacingBefore",
                "spacingAfter",
                "lineSpacing",
            ] {
                value.remove(key);
            }
            self.item(
                &mut h,
                &(
                    ps.margin_left,
                    ps.margin_right,
                    ps.indent,
                    ps.spacing_before,
                    ps.spacing_after,
                    ps.line_spacing,
                ),
            )?;
            h.update(self.border(ps.border_fill_id)?.as_bytes());
            if ps.numbering_id != 0 {
                let idx = usize::from(ps.numbering_id - 1);
                use crate::model::style::HeadType;
                match ps.head_type {
                    HeadType::Number | HeadType::Outline => {
                        if let Some(n) = info.numberings.get(idx) {
                            self.item(
                                &mut h,
                                &(
                                    &n.heads,
                                    &n.level_formats,
                                    n.start_number,
                                    &n.level_start_numbers,
                                ),
                            )?;
                        }
                    }
                    HeadType::Bullet => {
                        if let Some(b) = info.bullets.get(idx) {
                            self.item(
                                &mut h,
                                &(
                                    b.attr,
                                    b.width_adjust,
                                    b.text_distance,
                                    b.bullet_char,
                                    b.check_bullet_char,
                                    b.char_shape_id,
                                ),
                            )?;
                            // The sentinel and dangling references have no resolved text style.
                            if (b.char_shape_id as usize) < info.char_shapes.len() {
                                h.update(self.style(b.char_shape_id, true)?.as_bytes());
                            }
                        }
                    }
                    _ => {}
                }
            }
        }
        self.item(&mut h, &value)?;
        let hash = h.finalize();
        if character {
            self.char_shapes.insert(id, hash);
        } else {
            self.para_shapes.insert(small, hash);
        }
        Ok(hash)
    }

    fn format(&mut self, p: &Paragraph) -> Result<Hash, NativeHostError> {
        let mut h = Hasher::new();
        self.item(
            &mut h,
            &(!p.page_break_synthesized).then_some(p.column_type),
        )?;
        h.update(self.style(p.para_shape_id.into(), false)?.as_bytes());
        if let Some(style) = self
            .core
            .document()
            .doc_info
            .styles
            .get(p.style_id as usize)
        {
            self.item(
                &mut h,
                &(&style.local_name, &style.english_name, style.style_type),
            )?;
        }
        self.item(&mut h, &(&p.markpen_marks, &p.title_marks))?;
        let base = self.style(p.char_shape_id_at(0).unwrap_or(0), true)?;
        h.update(base.as_bytes());
        let mut prev = base;
        for run in &p.char_shapes {
            let hash = self.style(run.char_shape_id, true)?;
            if hash != prev {
                let scalar = p
                    .char_offsets
                    .partition_point(|&offset| offset < run.start_pos);
                self.item(&mut h, &scalar)?;
                h.update(hash.as_bytes());
                prev = hash;
            }
        }
        Ok(h.finalize())
    }

    fn border(&mut self, id: u16) -> Result<Hash, NativeHostError> {
        if let Some(v) = self.borders.get(&id) {
            return Ok(*v);
        }
        let mut h = Hasher::new();
        if let Some(b) = id
            .checked_sub(1)
            .and_then(|idx| self.core.document().doc_info.border_fills.get(idx as usize))
        {
            self.item(
                &mut h,
                &(
                    &b.borders,
                    &b.diagonal,
                    b.center_line,
                    b.three_d,
                    b.break_cell_separate_line,
                ),
            )?;
            self.fill(&mut h, &b.fill)?;
        }
        let hash = h.finalize();
        self.borders.insert(id, hash);
        Ok(hash)
    }
    fn fill(&mut self, h: &mut Hasher, f: &Fill) -> Result<(), NativeHostError> {
        self.item(h, &(f.fill_type, &f.solid, &f.gradient, f.alpha))?;
        if let Some(image) = &f.image {
            self.item(
                h,
                &(
                    image.fill_mode,
                    image.brightness,
                    image.contrast,
                    image.effect,
                ),
            )?;
            h.update(self.binary(image.bin_data_id)?.as_bytes());
        }
        Ok(())
    }
    fn binary(&mut self, id: u16) -> Result<Hash, NativeHostError> {
        if let Some(v) = self.assets.get(&id) {
            return Ok(*v);
        }
        let items = &self.core.document().bin_data_content;
        let result = if id == 0 {
            blake3::hash(b"")
        } else {
            let index =
                content_index(items, id).ok_or_else(|| invalid("missing embedded resource"))?;
            match &items[index].data {
                BinDataBytes::Loaded(bytes) => {
                    self.bytes(bytes.len())?;
                    if is_chart_container(bytes) {
                        self.ole_charts.insert(id);
                    }
                    blake3::hash(bytes)
                }
                data => {
                    let bytes = data
                        .load_limited_shared(self.work)
                        .ok_or_else(|| limit("embedded resource"))?;
                    self.bytes(bytes.len())?;
                    if is_chart_container(&bytes) {
                        self.ole_charts.insert(id);
                    }
                    blake3::hash(&bytes)
                }
            }
        };
        self.assets.insert(id, result);
        Ok(result)
    }
    fn common(&mut self, h: &mut Hasher, c: &CommonObjAttr) -> Result<(), NativeHostError> {
        self.item(
            h,
            &(
                c.width,
                c.height,
                c.horizontal_offset,
                c.vertical_offset,
                c.z_order,
                &c.margin,
                c.treat_as_char,
                c.flow_with_text,
                c.allow_overlap,
                c.affect_line_spacing,
                c.size_protect,
                c.locked,
            ),
        )?;
        self.item(
            h,
            &(
                c.vert_rel_to,
                c.horz_rel_to,
                c.vert_align,
                c.horz_align,
                c.text_wrap,
                c.text_flow,
                c.width_criterion,
                c.height_criterion,
                &c.description,
                c.prevent_page_break,
                c.numbering_type,
                c.drop_cap_style,
            ),
        )
    }
    fn geometry(&mut self, h: &mut Hasher, g: &ShapeComponentAttr) -> Result<(), NativeHostError> {
        self.item(
            h,
            &(
                g.offset_x,
                g.offset_y,
                g.original_width,
                g.original_height,
                g.current_width,
                g.current_height,
                g.horz_flip,
                g.vert_flip,
                g.rotation_angle,
                g.rotate_image,
                &g.rotation_center,
            ),
        )?;
        self.item(
            h,
            &(
                g.render_tx,
                g.render_ty,
                g.render_sx,
                g.render_sy,
                g.render_b,
                g.render_c,
            ),
        )
    }
    fn paragraphs(
        &mut self,
        h: &mut Hasher,
        paragraphs: &[Paragraph],
        depth: usize,
    ) -> Result<(), NativeHostError> {
        self.item(h, &paragraphs.len())?;
        for p in paragraphs {
            self.node(depth)?;
            h.update(self.text(&p.text, 0)?.0.as_bytes());
            h.update(self.format(p)?.as_bytes());
            let anchors = p.control_scalar_positions();
            for (slot, c) in p.controls.iter().enumerate() {
                if kind(c).is_some() {
                    self.item(h, &(slot, anchors[slot]))?;
                    self.control(h, c, depth + 1)?;
                }
            }
        }
        Ok(())
    }
    fn caption(
        &mut self,
        h: &mut Hasher,
        caption: Option<&Caption>,
        depth: usize,
    ) -> Result<(), NativeHostError> {
        self.item(h, &caption.is_some())?;
        if let Some(c) = caption {
            self.item(
                h,
                &(
                    c.direction,
                    c.vert_align,
                    c.width,
                    c.spacing,
                    c.max_width,
                    c.include_margin,
                ),
            )?;
            self.paragraphs(h, &c.paragraphs, depth + 1)?;
        }
        Ok(())
    }
    fn table(&mut self, h: &mut Hasher, t: &Table, depth: usize) -> Result<(), NativeHostError> {
        self.common(h, &t.common)?;
        self.item(
            h,
            &(
                t.row_count,
                t.col_count,
                t.cell_spacing,
                &t.padding,
                &t.row_sizes,
                t.page_break,
                t.repeat_header,
                t.outer_margin_left,
                t.outer_margin_right,
                t.outer_margin_top,
                t.outer_margin_bottom,
            ),
        )?;
        h.update(self.border(t.border_fill_id)?.as_bytes());
        for zone in &t.zones {
            self.node(depth)?;
            self.item(
                h,
                &(zone.start_row, zone.start_col, zone.end_row, zone.end_col),
            )?;
            h.update(self.border(zone.border_fill_id)?.as_bytes());
        }
        for cell in &t.cells {
            self.node(depth)?;
            self.item(
                h,
                &(
                    cell.row,
                    cell.col,
                    cell.row_span,
                    cell.col_span,
                    cell.width,
                    cell.height,
                    &cell.padding,
                    cell.vertical_align,
                    cell.text_direction,
                    cell.line_wrap,
                    cell.apply_inner_margin,
                    cell.is_header,
                    cell.cell_protect(),
                    cell.editable_in_form(),
                    &cell.field_name,
                ),
            )?;
            h.update(self.border(cell.border_fill_id)?.as_bytes());
            self.paragraphs(h, &cell.paragraphs, depth + 1)?;
        }
        self.caption(h, t.caption.as_ref(), depth)
    }
    fn picture(
        &mut self,
        h: &mut Hasher,
        p: &Picture,
        depth: usize,
    ) -> Result<(), NativeHostError> {
        self.common(h, &p.common)?;
        self.geometry(h, &p.shape_attr)?;
        self.item(
            h,
            &(
                p.border_color,
                p.border_width,
                &p.border_attr,
                p.border_x,
                p.border_y,
                &p.crop,
                &p.padding,
                p.border_opacity,
                &p.effects,
                p.img_dim,
                p.reverse,
                p.lock,
                &p.href,
            ),
        )?;
        let img = &p.image_attr;
        self.item(
            h,
            &(
                img.brightness,
                img.contrast,
                img.effect,
                img.transparency,
                &img.external_path,
            ),
        )?;
        if img.external_path.is_none()
            || content_index(&self.core.document().bin_data_content, img.bin_data_id).is_some()
        {
            h.update(self.binary(img.bin_data_id)?.as_bytes());
        }
        self.caption(h, p.caption.as_ref(), depth)
    }
    fn shape(
        &mut self,
        h: &mut Hasher,
        s: &ShapeObject,
        depth: usize,
    ) -> Result<(), NativeHostError> {
        self.node(depth)?;
        if let ShapeObject::Picture(p) = s {
            return self.picture(h, p, depth);
        }
        self.common(h, s.common())?;
        self.geometry(h, s.shape_attr())?;
        if let Some(d) = s.drawing() {
            self.item(
                h,
                &(
                    &d.border_line,
                    d.shadow_type,
                    d.shadow_color,
                    d.shadow_offset_x,
                    d.shadow_offset_y,
                    d.shadow_alpha,
                ),
            )?;
            self.fill(h, &d.fill)?;
            if let Some(t) = &d.text_box {
                self.item(
                    h,
                    &(
                        t.list_attr & 0b111,
                        t.vertical_all,
                        t.vertical_align,
                        t.margin_left,
                        t.margin_right,
                        t.margin_top,
                        t.margin_bottom,
                        t.max_width,
                    ),
                )?;
                self.paragraphs(h, &t.paragraphs, depth + 1)?;
            }
            self.caption(h, d.caption.as_ref(), depth)?;
        }
        match s {
            ShapeObject::Line(x) => self.item(
                h,
                &(
                    "line",
                    &x.start,
                    &x.end,
                    x.started_right_or_bottom,
                    &x.connector,
                ),
            ),
            ShapeObject::Rectangle(x) => {
                self.item(h, &("rectangle", x.round_rate, x.x_coords, x.y_coords))
            }
            ShapeObject::Ellipse(x) => self.item(
                h,
                &(
                    "ellipse", x.attr, &x.center, &x.axis1, &x.axis2, &x.start1, &x.end1,
                    &x.start2, &x.end2,
                ),
            ),
            ShapeObject::Arc(x) => {
                self.item(h, &("arc", x.arc_type, &x.center, &x.axis1, &x.axis2))
            }
            ShapeObject::Polygon(x) => self.item(h, &("polygon", &x.points)),
            ShapeObject::Curve(x) => self.item(h, &("curve", &x.points, &x.segment_types)),
            ShapeObject::Group(x) => {
                self.item(h, &("group", x.children.len()))?;
                for child in &x.children {
                    self.shape(h, child, depth + 1)?;
                }
                self.caption(h, x.caption.as_ref(), depth)
            }
            ShapeObject::Chart(x) => {
                self.item(
                    h,
                    &(
                        "chart",
                        x.chart_type,
                        &x.title,
                        &x.legend,
                        &x.x_axis,
                        &x.y_axis,
                        &x.series,
                    ),
                )?;
                if x.series.is_empty() && !x.raw_chart_data.is_empty() {
                    self.bytes(x.raw_chart_data.len())?;
                    h.update(blake3::hash(&x.raw_chart_data).as_bytes());
                }
                self.caption(h, x.caption.as_ref(), depth)
            }
            ShapeObject::Ole(x) => {
                self.item(
                    h,
                    &(
                        "ole",
                        x.extent_x,
                        x.extent_y,
                        x.flags,
                        x.drawing_aspect,
                        &x.chart_id_ref,
                    ),
                )?;
                let id =
                    u16::try_from(x.bin_data_id).map_err(|_| invalid("OLE resource reference"))?;
                h.update(self.binary(id)?.as_bytes());
                if let Some(ole) = x.chart_switch_fallback.as_deref() {
                    let id = u16::try_from(ole.bin_data_id)
                        .map_err(|_| invalid("chart fallback reference"))?;
                    h.update(self.binary(id)?.as_bytes());
                }
                self.caption(h, x.caption.as_ref(), depth)
            }
            ShapeObject::Picture(_) => unreachable!(),
        }
    }
    fn control(
        &mut self,
        h: &mut Hasher,
        c: &Control,
        depth: usize,
    ) -> Result<(), NativeHostError> {
        self.node(depth)?;
        self.item(h, &kind(c))?;
        match c {
            Control::Table(t) => self.table(h, t, depth),
            Control::Picture(p) => self.picture(h, p, depth),
            Control::Shape(s) => self.shape(h, s, depth),
            _ => Ok(()),
        }
    }
}

// HWP5 stores OOXML charts in ordinary OLE objects. Inspect the CFB directory
// without reading presentation or chart streams a second time.
fn is_chart_container(bytes: &[u8]) -> bool {
    const MAGIC: &[u8] = b"\xd0\xcf\x11\xe0";
    let bytes = if bytes.starts_with(MAGIC) {
        bytes
    } else if bytes.get(4..8) == Some(MAGIC)
        && bytes
            .get(..4)
            .and_then(|n| <[u8; 4]>::try_from(n).ok())
            .map(u32::from_le_bytes)
            .is_some_and(|n| n as usize == bytes.len() - 4)
    {
        &bytes[4..]
    } else {
        return false;
    };
    cfb::CompoundFile::open(io::Cursor::new(bytes))
        .ok()
        .is_some_and(|cfb| {
            cfb.read_root_storage()
                .any(|e| e.is_stream() && e.name() == "OOXMLChartContents" && !e.is_empty())
        })
}

fn kind(control: &Control) -> Option<&'static str> {
    Some(match control {
        Control::Table(_) => "table",
        Control::Picture(_) => "image",
        Control::Shape(s) => match s.as_ref() {
            ShapeObject::Picture(_) => "image",
            ShapeObject::Chart(_) => "chart",
            ShapeObject::Ole(ole) if ole.chart_id_ref.is_some() => "chart",
            _ => "shape",
        },
        _ => return None,
    })
}

fn control_preview(c: &Control) -> Option<(&'static str, String)> {
    let kind = kind(c)?;
    let text = match c {
        Control::Table(t) => format!("{}행 × {}열", t.row_count, t.col_count),
        Control::Picture(p) => p.common.description.chars().take(OBJECT_PREVIEW).collect(),
        Control::Shape(s) => match s.as_ref() {
            ShapeObject::Chart(chart) => chart
                .title
                .as_deref()
                .unwrap_or("")
                .chars()
                .take(OBJECT_PREVIEW)
                .collect(),
            ShapeObject::Line(_) => "직선".into(),
            ShapeObject::Rectangle(_) => "사각형".into(),
            ShapeObject::Ellipse(_) => "타원".into(),
            ShapeObject::Arc(_) => "호".into(),
            ShapeObject::Polygon(_) => "다각형".into(),
            ShapeObject::Curve(_) => "곡선".into(),
            ShapeObject::Group(_) => "묶음 도형".into(),
            _ => s
                .common()
                .description
                .chars()
                .take(OBJECT_PREVIEW)
                .collect(),
        },
        _ => return None,
    };
    Some((kind, text))
}
