//! 표를 빌린 조판 범위에서만 살아 있는 행 높이와 칸 문단 줄 구성의 원장.
//!
//! 분할 스캔과 조각 배치는 컷 후보마다 같은 중첩 표의 행 높이를 측정 원장 없이 다시
//! 묻는다. 원장은 범위를 연 표와 그 셀 안의 표만 받는다. 엔진은 Weak만 보유하고 Strong
//! 소유자는 표와 스타일의 borrow를 함께 쥐므로, 임시 표가 소멸한 뒤 같은 주소에 다른
//! 표가 놓여도 값이 남지 않는다. 칸 문단의 줄 구성도 같은 범위와 소유 규칙을 따른다.

use crate::model::control::Control;
use crate::model::paragraph::{ColumnBreakType, LineSeg, NumberingMarker, Paragraph};
use crate::model::provenance::LayoutCompatibilityProfile;
use crate::model::table::Table;
use crate::renderer::composer::{ComposedLine, ComposedParagraph, ComposedTextRun};
use crate::renderer::height_measurer::MeasuredTable;
use crate::renderer::style_resolver::ResolvedStyleSet;
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::mem::size_of;
use std::sync::{Arc, Mutex, OnceLock, PoisonError, Weak};

/// 행 높이를 푼 때의 조판 문맥. 하나라도 다르면 다시 푼다.
#[derive(Clone, Copy, PartialEq)]
pub(super) struct RowHeightContext {
    pub(super) relaxed_pad: bool,
    pub(super) profile: LayoutCompatibilityProfile,
    /// 본문 높이의 비트 표현. 쪽 조판 전에는 0이다.
    pub(super) body_height: u64,
    /// 표를 담은 칸이 정한 개체 크기 기준. 칸 밖에서는 없다.
    pub(super) object_frame: Option<super::CellObjectSizeFrame>,
}

/// 칸 문단의 줄을 구성한 때의 조판 문맥. 하나라도 다르면 다시 구성한다.
#[derive(Clone, Copy, PartialEq)]
pub(super) struct CellParagraphContext {
    pub(super) profile: LayoutCompatibilityProfile,
    /// 구역 기본 탭 폭. 스타일 주소가 같아도 구역에 따라 달라진다.
    pub(super) section_tab: u64,
    /// 칸 안쪽 너비의 비트 표현.
    pub(super) inner_width: u64,
    pub(super) text_direction: u8,
    pub(super) line_wrap_squeeze: bool,
}

type SolvedRows = Vec<(RowHeightContext, Arc<[f64]>)>;
type ReflowBlockMeasurement = (
    LayoutCompatibilityProfile,
    Option<i32>,
    Option<Arc<MeasuredTable>>,
);

/// 한 표가 같은 범위에서 만나는 문맥은 안쪽 여백 완화 여부와 칸 안팎 정도다.
const CONTEXTS_PER_TABLE: usize = 4;

/// 한 문단은 행 높이 측정과 줄 유닛에서 만나며 안쪽 너비가 다를 수 있다.
const CONTEXTS_PER_PARAGRAPH: usize = 4;
/// 한 범위가 보관하는 줄 구성의 어림 상한. 넘으면 새 문단은 보관하지 않는다.
const MAX_COMPOSED_BYTES: usize = 4 * 1024 * 1024;

// 한 글자짜리 칸이 반복되는 표는 저장 줄이 없어도 같은 폭과 서식에서 같은 줄을 만든다.
// 원장의 문단 주소로 소유권을 확인한 뒤에만 이 키를 쓴다. 폭·프로필·탭·방향은
// 주소 키와 마찬가지로 CellParagraphContext에서 별도로 비교한다.
#[derive(PartialEq, Eq, Hash)]
enum CompositionKey {
    Address(usize),
    SingleChar {
        ch: char,
        char_shape_id: u32,
        para_shape_id: u16,
        style_id: u8,
        marker_resolved: bool,
    },
}

fn composition_key(para: &Paragraph, profile: LayoutCompatibilityProfile) -> CompositionKey {
    let own = CompositionKey::Address(paragraph_address(para));
    // is_plain에서 컨트롤을 걸렀다. HWP5 원본의 한 코드 단위와 문단 끝만 받는다.
    // 저장 줄, 편집 흔적, 별도 공백 정보, 필드, 문단 머리가 있으면 개별 구성한다.
    if para.char_count != 2
        || !profile.native_hwp5_layout()
        || !para.has_para_text
        || para.char_offsets != [0]
        || !para.line_segs.is_empty()
        || para.control_mask != 0
        || !para.ctrl_data_records.is_empty()
        || !para.range_tags.is_empty()
        || !para.field_ranges.is_empty()
        || !para.orphan_field_ends.is_empty()
        || !para.tab_extended.is_empty()
        || !para.title_marks.is_empty()
        || !para.markpen_marks.is_empty()
        || !para.literal_figure_spaces.is_empty()
        || !para.unpaired_surrogates.is_empty()
        || para
            .nb_space_control_indices
            .as_ref()
            .is_some_and(|indices| !indices.is_empty())
        || para.column_type != ColumnBreakType::None
        || para.raw_break_type != 0
        || para.page_break_synthesized
        || para.numbering_restart.is_some()
        || matches!(para.numbering_marker, NumberingMarker::Text(..))
        || para.stored_text_partition_is_dirty()
        || para.cell_lines_edited
        || para.cell_format_vpos_dirty
        || para.created_table_cell
        || para.cell_vpos_reset.is_some()
        || para.stored_flow_shifted
        || !para.hwp3_saved_space_corrections.is_empty()
        || !para.layout_space_metrics.is_empty()
        || para.layout_lines_from_load
        || para.layout_object_projection
        || para.layout_float_band
        || !para.layout_field_values.is_empty()
        || para.hwpx_axis_shift != 0
        || para.layout_only_fill_lines != 0
        || para.source_terminal_inline_shape_line.is_some()
        || para.source_line_seg_vertical_pos.is_some()
        || para.rebuilt_source_line_frame
        || para.layout_stored_first_origin.is_some()
        || para.layout_owns_row_height
        || para.layout_rebased_body_axis
        || para.layout_cell_grid.is_some()
    {
        return own;
    }
    let [shape] = para.char_shapes.as_slice() else {
        return own;
    };
    let mut chars = para.text.chars();
    let Some(ch) = chars.next() else {
        return own;
    };
    if shape.start_pos != 0 || ch.is_control() || ch.len_utf16() != 1 || chars.next().is_some() {
        return own;
    }
    CompositionKey::SingleChar {
        ch,
        char_shape_id: shape.char_shape_id,
        para_shape_id: para.para_shape_id,
        style_id: para.style_id,
        marker_resolved: matches!(para.numbering_marker, NumberingMarker::Absent),
    }
}

#[derive(Default)]
struct ComposedParagraphs {
    entries: HashMap<CompositionKey, Vec<(CellParagraphContext, ComposedParagraph)>>,
    bytes: usize,
}

fn paragraph_address(para: &Paragraph) -> usize {
    para as *const Paragraph as usize
}

/// 줄 구성이 문단과 스타일만으로 정해지는 문단. 컨트롤이 있으면 중첩 표의 높이나
/// 개체 상태도 읽으므로 받지 않고, 빈 문단은 다시 구성하는 편이 싸다.
fn is_plain(para: &Paragraph) -> bool {
    para.controls.is_empty() && !para.text.is_empty()
}

fn composed_bytes(comp: &ComposedParagraph) -> usize {
    let runs = comp.lines.iter().flat_map(|line| &line.runs);
    size_of::<(CompositionKey, CellParagraphContext, ComposedParagraph)>()
        + comp.lines.len() * (size_of::<ComposedLine>() + size_of::<LineSeg>())
        + comp.tab_extended.len() * size_of::<[u16; 7]>()
        + runs
            .map(|run| {
                size_of::<ComposedTextRun>()
                    + run.text.len()
                    + run.display_text.as_ref().map_or(0, String::len)
            })
            .sum::<usize>()
}

struct Ledger {
    styles: usize,
    /// 범위를 연 표와 그 셀 안의 표. Strong 소유자가 사는 동안 모두 살아 있다.
    tables: HashMap<usize, OnceLock<bool>>,
    /// 위 표의 칸이 직접 소유한 문단 중 줄 구성을 보관할 수 있는 문단.
    paragraphs: HashSet<usize>,
    rows: Mutex<HashMap<usize, SolvedRows>>,
    composed: Mutex<ComposedParagraphs>,
    reflow_blocks: Mutex<HashMap<usize, ReflowBlockMeasurement>>,
}

fn address(table: &Table) -> usize {
    table as *const Table as usize
}

fn collect(
    table: &Table,
    tables: &mut HashMap<usize, OnceLock<bool>>,
    paragraphs: &mut HashSet<usize>,
) {
    tables.entry(address(table)).or_default();
    for para in table.cells.iter().flat_map(|cell| &cell.paragraphs) {
        if is_plain(para) {
            paragraphs.insert(paragraph_address(para));
        }
        for control in &para.controls {
            if let Control::Table(child) = control {
                collect(child, tables, paragraphs);
            }
        }
    }
}

pub(crate) struct TableRowHeights<'a> {
    _owner: Option<(&'a Table, &'a ResolvedStyleSet, Arc<Ledger>)>,
}

// Drop glue alone does not keep the borrows live: NLL may end them after the
// last field use while the Arc still owns a ledger. An explicit destructor
// makes drop checking retain them until this strong owner is dropped.
impl Drop for TableRowHeights<'_> {
    fn drop(&mut self) {}
}

#[derive(Default)]
pub(super) struct TableRowHeightScopes {
    live: RefCell<Vec<Weak<Ledger>>>,
}

impl TableRowHeightScopes {
    /// 표와 그 안의 자식 표를 같은 범위에서 빌리는 동안에만 원본 검사를 공유한다.
    /// 저장 레코드와 줄 정보는 스타일·페이지 높이와 무관하다.
    pub(super) fn source_is_current(&self, table: &Table) -> bool {
        let check = || {
            // 중첩 셀을 경로로 편집하면 원본 레코드와 행 속성이 남아도
            // 자식 안에서 다시 만든 글줄은 저장 줄이 아니다.
            crate::renderer::float_placement::stored_complete_table_source_is_current(table)
                && !table.has_edited_cell_lines()
        };
        self.live
            .borrow()
            .iter()
            .rev()
            .filter_map(Weak::upgrade)
            .find_map(|ledger| {
                let current = ledger.tables.get(&address(table))?;
                Some(*current.get_or_init(check))
            })
            .unwrap_or_else(check)
    }

    fn find(
        &self,
        styles: &ResolvedStyleSet,
        accepts: impl Fn(&Ledger) -> bool,
    ) -> Option<Arc<Ledger>> {
        let styles = styles as *const ResolvedStyleSet as usize;
        self.live
            .borrow()
            .iter()
            .rev()
            .filter_map(Weak::upgrade)
            .find(|ledger| ledger.styles == styles && accepts(ledger))
    }

    fn ledger(&self, table: &Table, styles: &ResolvedStyleSet) -> Option<Arc<Ledger>> {
        let table = address(table);
        self.find(styles, |ledger| ledger.tables.contains_key(&table))
    }

    /// 이미 바깥 범위가 받는 표에서는 새 원장을 열지 않는다. 원장의 Strong 소유자는
    /// 범위를 처음 연 guard 하나다.
    pub(super) fn scope<'a>(
        &self,
        table: &'a Table,
        styles: &'a ResolvedStyleSet,
    ) -> TableRowHeights<'a> {
        if self.ledger(table, styles).is_some() {
            return TableRowHeights { _owner: None };
        }
        let mut tables = HashMap::new();
        let mut paragraphs = HashSet::new();
        collect(table, &mut tables, &mut paragraphs);
        let ledger = Arc::new(Ledger {
            styles: styles as *const ResolvedStyleSet as usize,
            tables,
            paragraphs,
            rows: Mutex::default(),
            composed: Mutex::default(),
            reflow_blocks: Mutex::default(),
        });
        let mut live = self.live.borrow_mut();
        live.retain(|ledger| ledger.strong_count() > 0);
        live.push(Arc::downgrade(&ledger));
        TableRowHeights {
            _owner: Some((table, styles, ledger)),
        }
    }

    pub(super) fn get(
        &self,
        table: &Table,
        styles: &ResolvedStyleSet,
        context: RowHeightContext,
    ) -> Option<Arc<[f64]>> {
        let ledger = self.ledger(table, styles)?;
        let rows = ledger.rows.lock().unwrap_or_else(PoisonError::into_inner);
        rows.get(&address(table))?
            .iter()
            .find(|(solved, _)| *solved == context)
            .map(|(_, rows)| Arc::clone(rows))
    }

    /// 범위 밖의 표는 받지 않는다. 받았으면 true.
    pub(super) fn put(
        &self,
        table: &Table,
        styles: &ResolvedStyleSet,
        context: RowHeightContext,
        heights: &[f64],
    ) -> bool {
        let Some(ledger) = self.ledger(table, styles) else {
            return false;
        };
        let mut rows = ledger.rows.lock().unwrap_or_else(PoisonError::into_inner);
        let solved = rows.entry(address(table)).or_default();
        if solved.len() >= CONTEXTS_PER_TABLE {
            solved.clear();
        }
        solved.push((context, heights.into()));
        true
    }

    /// 범위가 소유한 문단이면 보관한 줄 구성을 돌려주고, 없으면 `compose`로 구성해
    /// 보관한다. 범위 밖 문단과 투영한 임시 문단은 그대로 구성한다.
    pub(super) fn compose_paragraph(
        &self,
        para: &Paragraph,
        styles: &ResolvedStyleSet,
        context: CellParagraphContext,
        compose: impl FnOnce() -> ComposedParagraph,
    ) -> ComposedParagraph {
        let address = paragraph_address(para);
        let ledger = is_plain(para)
            .then(|| self.find(styles, |ledger| ledger.paragraphs.contains(&address)))
            .flatten();
        let Some(ledger) = ledger else {
            return compose();
        };
        let key = composition_key(para, context.profile);
        let lock = || {
            ledger
                .composed
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
        };
        let saved = lock().entries.get(&key).and_then(|saved| {
            saved
                .iter()
                .find(|(solved, _)| *solved == context)
                .map(|(_, comp)| comp.clone())
        });
        if let Some(comp) = saved {
            return comp;
        }
        let comp = compose();
        let mut composed = lock();
        let bytes = composed.bytes + composed_bytes(&comp);
        if bytes <= MAX_COMPOSED_BYTES {
            let saved = composed.entries.entry(key).or_default();
            if saved.len() < CONTEXTS_PER_PARAGRAPH {
                saved.push((context, comp.clone()));
                composed.bytes = bytes;
            }
        }
        comp
    }

    pub(super) fn clear(&self) {
        self.live.borrow_mut().clear();
    }

    pub(super) fn get_reflow_block(
        &self,
        table: &Table,
        styles: &ResolvedStyleSet,
        profile: LayoutCompatibilityProfile,
        column_spacing: Option<i32>,
    ) -> Option<Option<Arc<MeasuredTable>>> {
        let ledger = self.ledger(table, styles)?;
        let blocks = ledger
            .reflow_blocks
            .lock()
            .unwrap_or_else(PoisonError::into_inner);
        let (saved_profile, saved_spacing, measured) = blocks.get(&address(table))?;
        (*saved_profile == profile && *saved_spacing == column_spacing).then(|| measured.clone())
    }

    pub(super) fn put_reflow_block(
        &self,
        table: &Table,
        styles: &ResolvedStyleSet,
        profile: LayoutCompatibilityProfile,
        column_spacing: Option<i32>,
        measured: Option<Arc<MeasuredTable>>,
    ) {
        if let Some(ledger) = self.ledger(table, styles) {
            ledger
                .reflow_blocks
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .insert(address(table), (profile, column_spacing, measured));
        }
    }
}
