//! 관계형·고정형. 합성 문서의 중첩 표에서 원본 폭과 정규화 경로의 관계를 검사한다.
//! 주석 갱신 2026-12-20T05:02:52+09:00. 직전 변경 a2d3a9b7180, 2026-12-20T01:57:53+09:00.
//! 고정값은 합성 IR의 원본 폭·투영 개수다. 한컴 인쇄와 비교할 실제 문서가 없다.

use rhwp::model::control::Control;
use rhwp::model::document::{Document, Section};
use rhwp::model::paragraph::Paragraph;
use rhwp::model::shape::{TextWrap, VertRelTo};
use rhwp::model::table::{Cell, Table, TablePageBreak};
use rhwp::renderer::render_normalization::{
    RenderNormalizationOverlay, RenderPath, RenderPathEntry,
};

/// 비-TAC nested table은 근소 미달도 포함해 선언 폭을 유지한다.
#[test]
fn nested_tables_keep_declared_width() {
    let narrow = document_with_nested_table(1_358, 2_000); // 0.679 — 직인 fixture 실측 비율
    let overlay = RenderNormalizationOverlay::from_document(&narrow);
    assert_eq!(overlay.nested_table_projection_count(), 0);

    // 0.956처럼 부모 셀에 거의 맞더라도 한컴 PDF는 저장 폭을 넓히지 않는다
    // (76076 p34의 36,572HU nested table).
    let near_fit = document_with_nested_table(1_912, 2_000); // 0.956
    let overlay = RenderNormalizationOverlay::from_document(&near_fit);
    assert_eq!(overlay.nested_table_projection_count(), 0);
}

fn document_with_nested_table(source_width: u32, parent_width: u32) -> Document {
    let mut nested = Table::default();
    nested.row_count = 1;
    nested.col_count = 1;
    nested.common.width = source_width;
    nested.cells.push(Cell {
        col_span: 1,
        row_span: 1,
        width: source_width,
        paragraphs: vec![Paragraph::default()],
        ..Cell::default()
    });

    let mut cell_paragraph = Paragraph::default();
    cell_paragraph
        .controls
        .push(Control::Table(Box::new(nested)));

    let mut owner = Table::default();
    owner.row_count = 1;
    owner.col_count = 1;
    owner.common.width = parent_width;
    owner.cells.push(Cell {
        col_span: 1,
        row_span: 1,
        width: parent_width,
        paragraphs: vec![cell_paragraph],
        ..Cell::default()
    });

    let mut parent = Paragraph::default();
    parent.controls.push(Control::Table(Box::new(owner)));
    let mut section = Section::default();
    section.paragraphs.push(parent);
    let mut document = Document::default();
    document.sections.push(section);
    document
}

fn nested_table(document: &Document) -> &Table {
    let Control::Table(owner) = &document.sections[0].paragraphs[0].controls[0] else {
        panic!("owner table");
    };
    let Control::Table(nested) = &owner.cells[0].paragraphs[0].controls[0] else {
        panic!("nested table");
    };
    nested
}

#[test]
fn parent_and_child_height_order_does_not_expand_absolute_child_width() {
    let document = short_rowbreak_document(1_912, 2_000, 1_000, 2_000);
    let overlay = RenderNormalizationOverlay::from_document(&document);
    let nested = nested_table_at_final_row(&document);
    assert!(overlay
        .projection_for_path(&short_rowbreak_nested_path())
        .is_none());
    assert_eq!(nested.common.width, 1_912, "원본 절대 폭 보존");
    assert_eq!(overlay.nested_table_width_scale(nested), 1.0);
    assert!(!overlay.uses_owner_content_box(nested));

    // 높이의 대소관계를 뒤집어도 자식의 절대 폭 계약은 같다.
    let long_owner = short_rowbreak_document(1_912, 2_000, 5_000, 1_000);
    let overlay = RenderNormalizationOverlay::from_document(&long_owner);
    let nested = nested_table_at_final_row(&long_owner);
    assert!(overlay
        .projection_for_path(&short_rowbreak_nested_path())
        .is_none());
    assert!(!overlay.uses_owner_content_box(nested));
}

fn short_rowbreak_document(
    source_width: u32,
    parent_width: u32,
    parent_height: u32,
    child_height: u32,
) -> Document {
    let mut nested = Table::default();
    nested.row_count = 1;
    nested.col_count = 1;
    nested.common.width = source_width;
    nested.common.height = child_height;
    nested.cells.push(Cell {
        col_span: 1,
        row_span: 1,
        width: source_width,
        paragraphs: vec![Paragraph::default()],
        ..Cell::default()
    });

    let mut host = Paragraph::default();
    host.controls.push(Control::Table(Box::new(nested)));

    let mut owner = Table::default();
    owner.row_count = 2;
    owner.col_count = 1;
    owner.page_break = TablePageBreak::RowBreak;
    owner.common.width = parent_width;
    owner.common.height = parent_height;
    owner.common.text_wrap = TextWrap::TopAndBottom;
    owner.common.vert_rel_to = VertRelTo::Para;
    owner.cells.push(Cell {
        row: 0,
        col_span: 1,
        row_span: 1,
        width: parent_width,
        paragraphs: vec![Paragraph::default()],
        ..Cell::default()
    });
    owner.cells.push(Cell {
        row: 1,
        col_span: 1,
        row_span: 1,
        width: parent_width,
        paragraphs: vec![host, Paragraph::default()],
        ..Cell::default()
    });

    let mut parent = Paragraph::default();
    parent.controls.push(Control::Table(Box::new(owner)));
    let mut section = Section::default();
    section.paragraphs.push(parent);
    let mut document = Document::default();
    document.sections.push(section);
    document
}

fn nested_table_at_final_row(document: &Document) -> &Table {
    let Control::Table(owner) = &document.sections[0].paragraphs[0].controls[0] else {
        panic!("owner table");
    };
    let Control::Table(nested) = &owner.cells[1].paragraphs[0].controls[0] else {
        panic!("nested table");
    };
    nested
}

fn short_rowbreak_nested_path() -> RenderPath {
    RenderPath {
        section_index: 0,
        parent_paragraph_index: 0,
        entries: vec![RenderPathEntry::TableCell {
            control_index: 0,
            cell_index: 1,
            paragraph_index: 0,
        }],
        target_control_index: Some(0),
    }
}

fn nested_path() -> RenderPath {
    RenderPath {
        section_index: 0,
        parent_paragraph_index: 0,
        entries: vec![RenderPathEntry::TableCell {
            control_index: 0,
            cell_index: 0,
            paragraph_index: 0,
        }],
        target_control_index: Some(0),
    }
}

#[test]
fn near_fit_nested_table_has_no_render_width_projection() {
    let document = document_with_nested_table(1_900, 2_000);
    let overlay = RenderNormalizationOverlay::from_document(&document);
    let nested = nested_table(&document);

    assert_eq!(nested.common.width, 1_900, "source width must not change");
    assert_eq!(nested.cells[0].width, 1_900, "source cell width");
    assert!(
        (overlay.nested_table_width_scale(nested) - 1.0).abs() < f64::EPSILON,
        "stored nested-table width must be used without parent-cell projection"
    );
    assert!(overlay.projection_for_path(&nested_path()).is_none());
}

#[test]
fn repeated_normalization_has_no_stale_width_projection() {
    let document = document_with_nested_table(1_900, 2_000);
    let first = RenderNormalizationOverlay::from_document(&document);
    let second = RenderNormalizationOverlay::from_document_reusing(&document, &first);

    assert_eq!(first.nested_table_projection_count(), 0);
    assert_eq!(second.nested_table_projection_count(), 0);
    assert!(first.projection_for_path(&nested_path()).is_none());
    assert!(second.projection_for_path(&nested_path()).is_none());
}

#[test]
fn removed_source_path_does_not_reuse_stale_projection() {
    let mut document = document_with_nested_table(1_900, 2_000);
    let first = RenderNormalizationOverlay::from_document(&document);
    let Control::Table(owner) = &mut document.sections[0].paragraphs[0].controls[0] else {
        panic!("owner table");
    };
    owner.cells[0].paragraphs[0].controls.clear();

    let second = RenderNormalizationOverlay::from_document_reusing(&document, &first);

    assert_eq!(second.nested_table_projection_count(), 0);
    assert!(
        second.projection_for_path(&nested_path()).is_none(),
        "a missing logical source path must never fall back to the previous projection"
    );
}
