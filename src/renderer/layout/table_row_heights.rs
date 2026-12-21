//! 표를 빌린 조판 범위에서만 살아 있는 행 높이 원장.
//!
//! 분할 스캔과 조각 배치는 컷 후보마다 같은 중첩 표의 행 높이를 측정 원장 없이 다시
//! 묻는다. 원장은 범위를 연 표와 그 셀 안의 표만 받는다. 엔진은 Weak만 보유하고 Strong
//! 소유자는 표와 스타일의 borrow를 함께 쥐므로, 임시 표가 소멸한 뒤 같은 주소에 다른
//! 표가 놓여도 값이 남지 않는다.

use crate::model::control::Control;
use crate::model::provenance::LayoutCompatibilityProfile;
use crate::model::table::Table;
use crate::renderer::height_measurer::MeasuredTable;
use crate::renderer::style_resolver::ResolvedStyleSet;
use std::cell::RefCell;
use std::collections::HashMap;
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

type SolvedRows = Vec<(RowHeightContext, Arc<[f64]>)>;
type ReflowBlockMeasurement = (
    LayoutCompatibilityProfile,
    Option<i32>,
    Option<Arc<MeasuredTable>>,
);

/// 한 표가 같은 범위에서 만나는 문맥은 안쪽 여백 완화 여부와 칸 안팎 정도다.
const CONTEXTS_PER_TABLE: usize = 4;

struct Ledger {
    styles: usize,
    /// 범위를 연 표와 그 셀 안의 표. Strong 소유자가 사는 동안 모두 살아 있다.
    tables: HashMap<usize, OnceLock<bool>>,
    rows: Mutex<HashMap<usize, SolvedRows>>,
    reflow_blocks: Mutex<HashMap<usize, ReflowBlockMeasurement>>,
}

fn address(table: &Table) -> usize {
    table as *const Table as usize
}

fn collect(table: &Table, tables: &mut HashMap<usize, OnceLock<bool>>) {
    tables.entry(address(table)).or_default();
    for control in table
        .cells
        .iter()
        .flat_map(|cell| &cell.paragraphs)
        .flat_map(|para| &para.controls)
    {
        if let Control::Table(child) = control {
            collect(child, tables);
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

    fn ledger(&self, table: &Table, styles: &ResolvedStyleSet) -> Option<Arc<Ledger>> {
        let table = address(table);
        let styles = styles as *const ResolvedStyleSet as usize;
        self.live
            .borrow()
            .iter()
            .rev()
            .filter_map(Weak::upgrade)
            .find(|ledger| ledger.styles == styles && ledger.tables.contains_key(&table))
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
        collect(table, &mut tables);
        let ledger = Arc::new(Ledger {
            styles: styles as *const ResolvedStyleSet as usize,
            tables,
            rows: Mutex::default(),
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

#[cfg(test)]
mod tests {
    use super::{Control, ResolvedStyleSet, TableRowHeightScopes};
    use crate::DocumentCore;

    #[test]
    fn nested_cell_edits_invalidate_original_lines_after_scope_exit() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("samples/issue10555/artist_rights_act_comparison.hwp");
        let mut core = DocumentCore::from_bytes(&std::fs::read(path).unwrap()).unwrap();
        let styles = ResolvedStyleSet::default();
        let scopes = TableRowHeightScopes::default();
        let check = |core: &DocumentCore, original: bool| {
            let Control::Table(parent) = &core.document().sections[0].paragraphs[7].controls[0]
            else {
                panic!("바깥 표");
            };
            let Control::Table(child) = &parent.cells[0].paragraphs[8].controls[0] else {
                panic!("중첩 표");
            };
            let scope = scopes.scope(parent, &styles);
            assert_eq!(scopes.source_is_current(child), original);
            assert_eq!(scopes.source_is_current(parent), original);
            drop(scope);
            assert_eq!(scopes.source_is_current(parent), original);
            assert_eq!(scopes.source_is_current(child), original);
            child
                .cells
                .iter()
                .position(|c| c.row == 6 && c.col == 1)
                .unwrap()
        };
        let cell = check(&core, true);
        let text = "추가 문장을 넣어 줄을 늘리는 시험입니다. ".repeat(4);
        core.insert_text_in_cell_by_path(0, 7, &[(0, 0, 8), (0, cell, 0)], 0, &text)
            .unwrap();
        check(&core, false);
    }
}
