//! 고정형·관계형. 빈 문서는 한 쪽, 높이 2,000 HWPUNIT인 가시 문단 100개는 A4 네 쪽에 원래 순서로 배치된다.
//! 주석 갱신 2026-12-22T09:16:45+09:00. 이관 전 `src/renderer/typeset.rs`의 마지막 변경 2026-12-22T01:11:45+09:00 (353230d77054b0b5dc035b1e6cd4e878afd99e2d).
//! 합성 문단과 용지 조건을 고정해 쪽수와 문단 순번을 검사한다. 원본 문서나 PDF 시각 측정은 사용하지 않는다.

use rhwp::model::page::{ColumnDef, PageDef};
use rhwp::model::paragraph::{LineSeg, Paragraph};
use rhwp::renderer::composer::ComposedParagraph;
use rhwp::renderer::pagination::PageItem;
use rhwp::renderer::style_resolver::ResolvedStyleSet;
use rhwp::renderer::typeset::TypesetEngine;

fn a4_page_def() -> PageDef {
    PageDef {
        width: 59528,
        height: 84188,
        margin_left: 8504,
        margin_right: 8504,
        margin_top: 5669,
        margin_bottom: 4252,
        margin_header: 4252,
        margin_footer: 4252,
        margin_gutter: 0,
        ..Default::default()
    }
}

fn make_paragraph_with_height(line_height: i32) -> Paragraph {
    Paragraph {
        line_segs: vec![LineSeg {
            line_height,
            ..Default::default()
        }],
        ..Default::default()
    }
}

#[test]
fn test_typeset_empty_paragraphs() {
    let engine = TypesetEngine::with_default_dpi();
    let styles = ResolvedStyleSet::default();
    let composed: Vec<ComposedParagraph> = Vec::new();

    let result = engine.typeset_section(
        &[],
        &composed,
        &styles,
        &a4_page_def(),
        &ColumnDef::default(),
        0,
        &[],
        false,
        &std::collections::HashSet::new(),
    );

    assert_eq!(result.pages.len(), 1, "빈 문서도 최소 1페이지");
}

#[test]
fn test_typeset_page_overflow() {
    let engine = TypesetEngine::with_default_dpi();
    let styles = ResolvedStyleSet::default();
    // 빈 문단만으로는 마지막 blank-only page 제거 경로를 검증하게 된다. 이
    // 테스트의 계약은 overflow 중 가시 문단의 배치이므로, 실제 내용도 넣는다.
    let mut paras: Vec<Paragraph> = (0..100).map(|_| make_paragraph_with_height(2000)).collect();
    for (idx, para) in paras.iter_mut().enumerate() {
        para.text = format!("paragraph {idx}");
    }
    let composed: Vec<ComposedParagraph> = Vec::new();
    let page_def = a4_page_def();
    let col_def = ColumnDef::default();

    let new_result = engine.typeset_section(
        &paras,
        &composed,
        &styles,
        &page_def,
        &col_def,
        0,
        &[],
        false,
        &std::collections::HashSet::new(),
    );

    // `Paginator`의 옛 measured-height 근사는 독립적인 oracle이 아니다. 이
    // synthetic case는 가시 문단 100개의 전량 보존과 body-fit(4쪽)을 직접
    // 고정한다.
    assert_eq!(
        new_result.pages.len(),
        4,
        "100개 2000-HWPUNIT 문단은 A4 4쪽"
    );
    let placed: Vec<_> = new_result
        .pages
        .iter()
        .flat_map(|page| page.column_contents.iter())
        .flat_map(|column| column.items.iter())
        .map(PageItem::para_index)
        .collect();
    assert_eq!(
        placed,
        (0..100).collect::<Vec<_>>(),
        "문단 손실·중복 없이 배치"
    );
}
