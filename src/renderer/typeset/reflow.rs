//! Reuse starts only at an exact, quiescent whole-paragraph/page boundary.
//! Caches contain source cursors and fit state, never another copy of page IR.
use std::collections::{HashMap, HashSet};
use std::hash::Hash;

use crate::model::provenance::LayoutCompatibilityProfile;
use crate::renderer::float_placement::{FloatCarveEvidence, StoredLineLaneProbe};
use crate::renderer::page_layout::{LayoutRect, PageLayoutInfo};
use crate::renderer::pagination::{
    FootnoteFragment, FootnoteRef, FootnoteSource, PageItem, PaginationResult, StraddleCellCarry,
    TableFootnotePathEntry,
};
use crate::storage::Storage;

const MAX_CACHE_BYTES: usize = 512 * 1024;

#[derive(Default)]
pub(crate) struct Cache {
    pub section_parameters: Vec<u8>,
    pub paragraphs: usize,
    pub paragraph_styles: Vec<(u16, u8)>,
    pub epoch: u64,
    pub uniform_ladder: bool,
    pub float_evidence: Vec<FloatCarveEvidence>,
    pub(super) boundaries: Vec<Boundary>,
}

impl Cache {
    pub(crate) fn boundary_count(&self) -> usize {
        self.boundaries.len()
    }

    pub(crate) fn retained_bytes(&self) -> usize {
        self.section_parameters.capacity()
            + self.paragraph_styles.capacity() * std::mem::size_of::<(u16, u8)>()
            + self.float_evidence.capacity() * std::mem::size_of::<FloatCarveEvidence>()
            + self.boundaries.capacity() * std::mem::size_of::<Boundary>()
            + self
                .boundaries
                .iter()
                .map(|point| point.key.capacity() * 8)
                .sum::<usize>()
    }
}

pub(crate) struct Run<'a> {
    pub previous: Option<(&'a Cache, &'a PaginationResult, usize)>,
    pub output: &'a mut Cache,
}

#[derive(Clone, PartialEq)]
pub(super) struct Boundary {
    /// Start of this body paragraph, scalar/line offset zero.
    pub paragraph: usize,
    pub previous: Option<usize>,
    pub page: usize,
    pub previous_page_first: usize,
    pub key: Vec<u64>,
    pub profile: LayoutCompatibilityProfile,
    pub next_lane: Option<StoredLineLaneProbe>,
}

impl Boundary {
    pub fn copy<S: Storage>(&self, storage: &S) -> Result<Self, S::Error> {
        Ok(Self {
            key: crate::storage::try_clone(&self.key, storage)?,
            ..*self
        })
    }
}

#[derive(Default)]
pub(super) struct Trace {
    pub source: Option<(usize, Option<usize>)>,
    pub boundaries: Vec<Boundary>,
    pub visited: usize,
    pub bytes: usize,
    pub full: bool,
    pub diagnostics: bool,
    pub rejections: std::collections::BTreeMap<&'static str, usize>,
    pub mismatch_logged: std::cell::Cell<bool>,
}
impl Trace {
    pub fn can_record(&self) -> bool {
        !self.full
    }
    pub fn reject(&mut self, field: &'static str) {
        if self.diagnostics {
            *self.rejections.entry(field).or_default() += 1;
        }
    }
    pub fn push<S: Storage>(&mut self, point: Boundary, storage: &S) -> Result<(), S::Error> {
        let bytes = point.key.capacity().saturating_mul(8) + std::mem::size_of::<Boundary>();
        if self.bytes.saturating_add(bytes) <= MAX_CACHE_BYTES {
            storage.push(&mut self.boundaries, point)?;
            self.bytes += bytes;
        } else {
            self.full = true;
        }
        Ok(())
    }
}

/// An injective word encoding for the supported flow state. Collection lengths
/// and Option tags are explicit; unordered containers are sorted before use.
/// Runtime objects with pending source ownership are rejected by state/reflow.
pub(super) trait Words {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error>;
}
macro_rules! scalar_words { ($($ty:ty),*) => { $(impl Words for $ty {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        storage.push(into, *self as u64)
    }
})* }; }
scalar_words!(
    bool,
    u8,
    u16,
    u32,
    u64,
    usize,
    i16,
    i32,
    crate::model::footnote::FootnotePlacement,
    crate::model::page::ColumnType,
    crate::model::page::ColumnDirection
);
impl Words for f64 {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        storage.push(into, self.to_bits())
    }
}
impl<T: Words> Words for Option<T> {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        self.is_some().append(into, storage)?;
        if let Some(value) = self {
            value.append(into, storage)?;
        }
        Ok(())
    }
}
impl<T: Words> Words for Box<T> {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        (**self).append(into, storage)
    }
}
impl<T: Words> Words for Vec<T> {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        self.len().append(into, storage)?;
        for value in self {
            value.append(into, storage)?;
        }
        Ok(())
    }
}
impl<T: Words + Ord + Hash + Eq> Words for HashSet<T> {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let mut ordered = storage.collect(self.iter())?;
        ordered.sort_unstable();
        ordered.len().append(into, storage)?;
        for value in ordered {
            value.append(into, storage)?;
        }
        Ok(())
    }
}
impl<K: Words + Ord + Hash + Eq, V: Words> Words for HashMap<K, V> {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let mut ordered = storage.collect(self.iter())?;
        ordered.sort_unstable_by(|a, b| a.0.cmp(b.0));
        ordered.len().append(into, storage)?;
        for (key, value) in ordered {
            key.append(into, storage)?;
            value.append(into, storage)?;
        }
        Ok(())
    }
}
macro_rules! tuple_words { ($($ty:ident:$index:tt),+) => {
    impl<$($ty: Words),+> Words for ($($ty,)+) {
        fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
            $(self.$index.append(into, storage)?;)+
            Ok(())
        }
    }
}; }
tuple_words!(A:0,B:1);
tuple_words!(A:0,B:1,C:2);
tuple_words!(A:0,B:1,C:2,D:3);
tuple_words!(A:0,B:1,C:2,D:3,E:4,F:5,G:6);

impl Words for LayoutRect {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            x,
            y,
            width,
            height,
        } = self;
        x.append(into, storage)?;
        y.append(into, storage)?;
        width.append(into, storage)?;
        height.append(into, storage)
    }
}

impl Words for PageLayoutInfo {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            page_width,
            page_height,
            header_area,
            body_area,
            unmirrored_body_x,
            column_areas,
            column_direction,
            footnote_area,
            footer_area,
            dpi,
            separator_type,
            separator_width,
            separator_color,
            pagination_tolerance_px,
        } = self;
        page_width.append(into, storage)?;
        page_height.append(into, storage)?;
        header_area.append(into, storage)?;
        body_area.append(into, storage)?;
        unmirrored_body_x.append(into, storage)?;
        column_areas.append(into, storage)?;
        column_direction.append(into, storage)?;
        footnote_area.append(into, storage)?;
        footer_area.append(into, storage)?;
        dpi.append(into, storage)?;
        separator_type.append(into, storage)?;
        separator_width.append(into, storage)?;
        separator_color.append(into, storage)?;
        pagination_tolerance_px.append(into, storage)?;
        Ok(())
    }
}

impl Words for StraddleCellCarry {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            cell_index,
            physical_height,
            owns_blank_band,
            accepted_physical_height,
            accepted_before_fragment,
            next_unit,
            fragment_cut,
        } = self;
        cell_index.append(into, storage)?;
        physical_height.append(into, storage)?;
        owns_blank_band.append(into, storage)?;
        accepted_physical_height.append(into, storage)?;
        accepted_before_fragment.append(into, storage)?;
        next_unit.append(into, storage)?;
        fragment_cut.append(into, storage)?;
        Ok(())
    }
}

impl Words for PageItem {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        match self {
            Self::FullParagraph { para_index } => {
                storage.push(into, 0)?;
                para_index.append(into, storage)?;
            }
            Self::PartialParagraph {
                para_index,
                start_line,
                end_line,
            } => {
                storage.push(into, 1)?;
                para_index.append(into, storage)?;
                start_line.append(into, storage)?;
                end_line.append(into, storage)?;
            }
            Self::Table {
                para_index,
                control_index,
            } => {
                storage.push(into, 2)?;
                para_index.append(into, storage)?;
                control_index.append(into, storage)?;
            }
            Self::PartialTable {
                para_index,
                control_index,
                start_row,
                end_row,
                is_continuation,
                start_cut,
                end_cut,
                is_block_split,
                start_cut_is_block,
                row_cursor_is_nested,
                nested_row_trims,
                end_row_height_override,
                start_row_height_override,
                remaining_child_row,
                straddle_row_relief,
                straddle_page_bands,
                fragment_row_heights,
                fragment_block_frames,
                end_row_owns_stored_frame,
            } => {
                storage.push(into, 3)?;
                para_index.append(into, storage)?;
                control_index.append(into, storage)?;
                start_row.append(into, storage)?;
                end_row.append(into, storage)?;
                is_continuation.append(into, storage)?;
                start_cut.append(into, storage)?;
                end_cut.append(into, storage)?;
                is_block_split.append(into, storage)?;
                start_cut_is_block.append(into, storage)?;
                row_cursor_is_nested.append(into, storage)?;
                let trims = crate::renderer::pagination::NestedRowTrims::slice(nested_row_trims);
                trims.len().append(into, storage)?;
                for trim in trims {
                    trim.cell_index.append(into, storage)?;
                    trim.para_index.append(into, storage)?;
                    trim.child_row.append(into, storage)?;
                    trim.trim.append(into, storage)?;
                }
                end_row_height_override.append(into, storage)?;
                start_row_height_override.append(into, storage)?;
                remaining_child_row.append(into, storage)?;
                straddle_row_relief.append(into, storage)?;
                straddle_page_bands.append(into, storage)?;
                fragment_row_heights.append(into, storage)?;
                fragment_block_frames.append(into, storage)?;
                end_row_owns_stored_frame.append(into, storage)?;
            }
            Self::Shape {
                para_index,
                control_index,
            } => {
                storage.push(into, 4)?;
                para_index.append(into, storage)?;
                control_index.append(into, storage)?;
            }
            Self::EndnoteSeparator {
                flow_origin,
                separator_length,
                margin_above,
                margin_below,
                line_type,
                line_width,
                color,
            } => {
                storage.push(into, 5)?;
                flow_origin.append(into, storage)?;
                separator_length.append(into, storage)?;
                margin_above.append(into, storage)?;
                margin_below.append(into, storage)?;
                line_type.append(into, storage)?;
                line_width.append(into, storage)?;
                color.append(into, storage)?;
            }
        }
        Ok(())
    }
}

/// Complete an exact continuation without running the remaining source loop.
/// The matched key proves prefix-side global output equal; final page controls
/// are reconstructed once from source, rather than inheriting an old carry.
pub(super) fn reuse<S: Storage>(
    mut state: super::TypesetState,
    run: &mut Run<'_>,
    page: usize,
    paragraph: usize,
    storage: &S,
) -> Result<PaginationResult, S::Error> {
    let trace = state.take_reflow_trace().unwrap();
    let (cache, old, _) = run.previous.unwrap();
    let visited = trace.visited;
    let mut result = state.into_result();
    result.pages.truncate(page);
    storage.reserve(&mut result.pages, old.pages.len() - page)?;
    for tail in &old.pages[page..] {
        result.pages.push(crate::storage::try_clone(tail, storage)?);
    }
    result.hidden_empty_paras = crate::storage::try_clone(&old.hidden_empty_paras, storage)?;
    result.pre_emitted_host_paras =
        crate::storage::try_clone(&old.pre_emitted_host_paras, storage)?;
    result.offset_spent_hosts = crate::storage::try_clone(&old.offset_spent_hosts, storage)?;
    result.pre_emitted_host_heights =
        crate::storage::try_clone(&old.pre_emitted_host_heights, storage)?;
    result.pre_emitted_host_content_heights =
        crate::storage::try_clone(&old.pre_emitted_host_content_heights, storage)?;
    result.endnotes = crate::storage::try_clone(&old.endnotes, storage)?;
    result.endnote_paragraphs = crate::storage::try_clone(&old.endnote_paragraphs, storage)?;
    result.endnote_para_sources = crate::storage::try_clone(&old.endnote_para_sources, storage)?;
    result.endnote_measured_tables =
        crate::storage::try_clone(&old.endnote_measured_tables, storage)?;
    result.endnote_between_notes_hu = old.endnote_between_notes_hu;
    result.endnote_separator_above_hu = old.endnote_separator_above_hu;
    result.endnote_separator_below_hu = old.endnote_separator_below_hu;
    run.output.boundaries = trace.boundaries;
    run.output.boundaries.retain(|point| point.page <= page);
    let mut bytes = run.output.retained_bytes();
    for point in cache.boundaries.iter().filter(|point| point.page > page) {
        let additional = point.key.len() * 8 + std::mem::size_of::<Boundary>();
        if bytes.saturating_add(additional) > MAX_CACHE_BYTES {
            break;
        }
        storage.push(&mut run.output.boundaries, point.copy(storage)?)?;
        bytes += additional;
    }
    for page in &mut result.pages {
        page.page_number = 0;
        page.page_number_restarted = false;
        page.active_header = None;
        page.active_footer = None;
        page.page_number_pos = None;
        page.page_hide = None;
        page.active_master_page = None;
        page.extra_master_pages.clear();
    }
    #[cfg(not(target_arch = "wasm32"))]
    if std::env::var("RHWP_2424_PROFILE").is_ok_and(|v| !v.is_empty() && v != "0") {
        eprintln!(
            "RHWP_REFLOW sec={} visited={} reused_pages={} source_para={}",
            result.pages.first().map_or(0, |p| p.section_index),
            visited,
            old.pages.len() - page,
            paragraph
        );
    }
    Ok(result)
}

impl Words for FootnoteRef {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            column_index,
            number,
            source,
            fragment,
        } = self;
        column_index.append(into, storage)?;
        number.append(into, storage)?;
        source.append(into, storage)?;
        fragment.append(into, storage)?;
        Ok(())
    }
}

impl Words for FootnoteFragment {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            start_line,
            end_line,
            draw_separator,
            draw_number,
            refold,
        } = self;
        start_line.append(into, storage)?;
        end_line.append(into, storage)?;
        draw_separator.append(into, storage)?;
        draw_number.append(into, storage)?;
        refold.append(into, storage)?;
        Ok(())
    }
}

impl Words for TableFootnotePathEntry {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            cell_index,
            cell_para_index,
            control_index,
        } = self;
        cell_index.append(into, storage)?;
        cell_para_index.append(into, storage)?;
        control_index.append(into, storage)?;
        Ok(())
    }
}

impl Words for FootnoteSource {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        match self {
            Self::Body {
                para_index,
                control_index,
            } => {
                storage.push(into, 0)?;
                para_index.append(into, storage)?;
                control_index.append(into, storage)?;
            }
            Self::TableCell {
                para_index,
                table_control_index,
                cell_index,
                cell_para_index,
                cell_control_index,
            } => {
                storage.push(into, 1)?;
                para_index.append(into, storage)?;
                table_control_index.append(into, storage)?;
                cell_index.append(into, storage)?;
                cell_para_index.append(into, storage)?;
                cell_control_index.append(into, storage)?;
            }
            Self::NestedTableCell {
                para_index,
                table_control_index,
                cell_path,
            } => {
                storage.push(into, 2)?;
                para_index.append(into, storage)?;
                table_control_index.append(into, storage)?;
                cell_path.append(into, storage)?;
            }
            Self::ShapeTextBox {
                para_index,
                shape_control_index,
                textbox_index,
                tb_para_index,
                tb_control_index,
            } => {
                storage.push(into, 3)?;
                para_index.append(into, storage)?;
                shape_control_index.append(into, storage)?;
                textbox_index.append(into, storage)?;
                tb_para_index.append(into, storage)?;
                tb_control_index.append(into, storage)?;
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::{reuse, Cache, PageItem, PageLayoutInfo, PaginationResult, Run};
    use crate::model::page::{ColumnDef, PageDef};
    use crate::renderer::typeset::TypesetState;
    use crate::storage::Unbounded;

    fn first_boundary(spent: bool) -> TypesetState {
        let columns = ColumnDef::default();
        let layout = PageLayoutInfo::from_page_def_default(&PageDef::a4_default(), &columns);
        let mut state = TypesetState::new(layout, 1, 0, 0.0, 0.0, columns.column_type);
        state.enable_reflow(false);
        state.ensure_page();
        state.mark_pre_emitted_host(1);
        if spent {
            state.mark_offset_spent_host(1);
        }
        state.append_item(PageItem::FullParagraph { para_index: 1 });
        state.begin_reflow_paragraph(2, Some(1));
        state.advance_column_or_new_page();
        state
    }

    fn cached_section() -> (Cache, PaginationResult) {
        let mut state = first_boundary(true);
        let cache = Cache {
            boundaries: state.take_reflow_trace().unwrap().boundaries,
            ..Cache::default()
        };
        state.mark_pre_emitted_host(3);
        state.mark_offset_spent_host(3);
        (cache, state.into_result())
    }

    #[test]
    fn spent_offset_distinguishes_otherwise_matching_page_boundaries() {
        let (cache, old) = cached_section();
        let run = Run {
            previous: Some((&cache, &old, 0)),
            output: &mut Cache::default(),
        };
        assert_eq!(
            first_boundary(true).matching_reflow_boundary(&run, &mut 0),
            Some((1, 2))
        );
        assert_eq!(
            first_boundary(false).matching_reflow_boundary(&run, &mut 0),
            None
        );
    }

    #[test]
    fn reused_pages_keep_offsets_spent_after_the_boundary() {
        let (cache, old) = cached_section();
        let mut run = Run {
            previous: Some((&cache, &old, 0)),
            output: &mut Cache::default(),
        };
        let current = first_boundary(true);
        let (page, paragraph) = current.matching_reflow_boundary(&run, &mut 0).unwrap();
        let result = reuse(current, &mut run, page, paragraph, &Unbounded).unwrap();
        assert_eq!(result.offset_spent_hosts, [1, 3].into());
    }
}
