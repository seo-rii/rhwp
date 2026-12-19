//! 관계형·고정형. 합성 구역의 문단과 표를 공개 측정 경로에 전달해 행 높이와 누적 높이의 관계를 검사한다.
//! 주석 갱신 2026-12-20T05:02:52+09:00. 직전 변경 a2d3a9b7180, 2026-12-20T01:57:53+09:00.
//! 고정값은 합성 입력의 행 개수와 누적 높이 시작값이다. 한컴 인쇄와 비교할 실제 문서가 없다.

use rhwp::model::control::Control;
use rhwp::model::paragraph::{LineSeg, Paragraph};
use rhwp::model::table::{Cell, Table};
use rhwp::renderer::composer::ComposedParagraph;
use rhwp::renderer::height_measurer::{HeightMeasurer, MeasuredTable};
use rhwp::renderer::style_resolver::ResolvedStyleSet;

#[test]
fn test_measure_empty_section() {
    let measurer = HeightMeasurer::with_default_dpi();
    let paragraphs: Vec<Paragraph> = Vec::new();
    let composed: Vec<ComposedParagraph> = Vec::new();
    let styles = ResolvedStyleSet::default();

    let result = measurer.measure_section(&paragraphs, &composed, &styles, None);
    assert!(result.fallback_paragraphs.is_empty());
    assert!(result.tables.is_empty());
}

#[test]
fn test_measure_single_paragraph() {
    let measurer = HeightMeasurer::with_default_dpi();
    let paragraphs = vec![Paragraph {
        line_segs: vec![LineSeg {
            line_height: 400,
            ..Default::default()
        }],
        ..Default::default()
    }];
    let composed: Vec<ComposedParagraph> = Vec::new();
    let styles = ResolvedStyleSet::default();

    let result = measurer.measure_section(&paragraphs, &composed, &styles, None);
    assert_eq!(result.fallback_paragraphs.len(), 1);
    assert!(result.fallback_paragraphs[0].total_height > 0.0);
}

fn measure_single_table(table: Table) -> MeasuredTable {
    let host = Paragraph {
        controls: vec![Control::Table(Box::new(table))],
        ..Default::default()
    };
    let section = HeightMeasurer::with_default_dpi().measure_section(
        &[host],
        &[],
        &ResolvedStyleSet::default(),
        None,
    );
    assert_eq!(section.tables.len(), 1);
    section.tables.into_iter().next().unwrap()
}

#[test]
fn test_measure_table() {
    let table = Table {
        row_count: 2,
        col_count: 2,
        cells: vec![
            Cell {
                row: 0,
                col: 0,
                row_span: 1,
                col_span: 1,
                height: 500,
                width: 1000,
                ..Default::default()
            },
            Cell {
                row: 0,
                col: 1,
                row_span: 1,
                col_span: 1,
                height: 500,
                width: 1000,
                ..Default::default()
            },
            Cell {
                row: 1,
                col: 0,
                row_span: 1,
                col_span: 1,
                height: 600,
                width: 1000,
                ..Default::default()
            },
            Cell {
                row: 1,
                col: 1,
                row_span: 1,
                col_span: 1,
                height: 600,
                width: 1000,
                ..Default::default()
            },
        ],
        ..Default::default()
    };

    let measured = measure_single_table(table);
    assert_eq!(measured.row_heights.len(), 2);
    assert!(measured.total_height > 0.0);
    // #2063 기본 96 dpi에서 75 HU가 1 px이다. 같은 행의 두 칸을 합산하지 않는다.
    assert_eq!(
        measured.baseline_declared_row_heights,
        [500.0, 600.0].map(|hu| hu / 75.0)
    );
}

#[test]
fn test_cumulative_heights_consistency() {
    // cumulative_heights[row_count] == table_height (cell_spacing 포함)
    let table = Table {
        row_count: 3,
        col_count: 1,
        cell_spacing: 100,
        cells: vec![
            Cell {
                row: 0,
                col: 0,
                row_span: 1,
                col_span: 1,
                height: 1000,
                width: 5000,
                ..Default::default()
            },
            Cell {
                row: 1,
                col: 0,
                row_span: 1,
                col_span: 1,
                height: 2000,
                width: 5000,
                ..Default::default()
            },
            Cell {
                row: 2,
                col: 0,
                row_span: 1,
                col_span: 1,
                height: 1500,
                width: 5000,
                ..Default::default()
            },
        ],
        ..Default::default()
    };
    let mt = measure_single_table(table);

    // 행 사이의 간격은 누적 높이에만 포함하고 선언 높이에서 제외한다.
    assert_eq!(
        mt.baseline_declared_row_heights,
        [1000.0, 2000.0, 1500.0].map(|hu| hu / 75.0)
    );
    assert_eq!(mt.cumulative_heights.len(), 4); // row_count + 1
    assert_eq!(mt.cumulative_heights[0], 0.0);

    // cumulative_heights 마지막 값은 row_heights 합 + cs * (row_count - 1)
    let expected_total: f64 = mt.row_heights.iter().sum::<f64>() + mt.cell_spacing * 2.0;
    assert!(
        (mt.cumulative_heights[3] - expected_total).abs() < 0.001,
        "cumulative_heights[3]={} expected={}",
        mt.cumulative_heights[3],
        expected_total
    );
}
