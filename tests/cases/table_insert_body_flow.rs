//! 관계형·고정형: table_insert_body_flow의 공개 입력·편집·저장 계약.
//! 주석 갱신 2026-12-28T16:29:30+09:00. 직전 파일 변경 2026-12-20T08:19:51+09:00 (bf6a6cd2ee467c4d30ec455171469a225a12eecf).
//! 공개 53회 편집의 과거 저장본 notice-edited.hwpx에는 flowWithText=0, pageBreak=NONE이 남아 있다.
//! 같은 호출로 새로 만든 본문 표에는 한글의 기본값인 본문 영역 제한(#10647)과 쪽 경계 나눔
//! (#7216, HWPX pageBreak=CELL)을 적용한다. 편집 중과 HWPX·HWP 재열기에서 모두 확인한다.
//! 아래 인쇄 수치와 첫 쪽에만 놓인 요약표는 과거 저장본의 근거다. 새 표는 본문보다 높아
//! 두 쪽에 걸치며 기존 본문은 두 경우 모두 24쪽 문서의 21쪽에 남는다.
//! 측정: 2026-11-03, 96 DPI·색상 경계 보정 전 2px raw 실루엣. notice 편집 상태 전 24쪽 Native 최저 97.74%, fresh WASM 97.46%; 실제 53회 호출의 live 24쪽 97.71%/97.46%, 실제 저장본 교차 재열기 각 24쪽 97.74%/97.46%. 쪽수와 내용 대응·순서·누락·소유·배치 관계를 함께 검사한다.
//! 정식 증거: mydocs/pr/assets/semanticist21-20261103/validation.md 및 전쪽 TSV·확대 PNG.
//! 실제 요약표 삽입 요청 뒤에도 기존 본문의 소유·내용·정렬을 유지한다.
//! 시각 근거: mydocs/pr/assets/table-insertion-flow/manifest.json
#![cfg(not(target_arch = "wasm32"))]
use rhwp::{
    document_core::DocumentCore,
    model::{
        control::Control,
        table::{TablePageBreak, VerticalAlign},
    },
};
use serde_json::{json, Value};
use std::{fs, path::Path};

const MARKER: &str = "산·학·연 공동연구";
fn words(s: &str) -> String {
    s.chars()
        .filter(|c| !c.is_whitespace() && !c.is_control() && *c != '\u{fffc}')
        .collect()
}
fn text(node: &Value) -> String {
    let mut s = node["text"].as_str().unwrap_or("").to_owned();
    if let Some(children) = node["children"].as_array() {
        for child in children {
            s.push_str(&text(child));
        }
    }
    s
}
fn find<'a>(node: &'a Value, kind: &str, out: &mut Vec<&'a Value>) {
    if node["type"] == kind {
        out.push(node);
    }
    if let Some(children) = node["children"].as_array() {
        for child in children {
            find(child, kind, out);
        }
    }
}
fn box_value(node: &Value, key: &str) -> f64 {
    node["bbox"][key].as_f64().unwrap()
}
fn replay(core: &mut DocumentCore, trace: &[Value]) {
    for call in trace {
        let a = call["args"].as_array().unwrap();
        let n = |i: usize| usize::try_from(a[i].as_u64().unwrap()).unwrap();
        match call["name"].as_str().unwrap() {
            "saveSnapshot" => {
                core.save_snapshot_native();
            }
            "splitParagraph" => {
                assert!(a[3].is_null());
                core.split_paragraph_native(n(0), n(1), n(2), None).unwrap();
            }
            "createTable" => {
                core.create_table_native(
                    n(0),
                    n(1),
                    n(2),
                    n(3).try_into().unwrap(),
                    n(4).try_into().unwrap(),
                )
                .unwrap();
            }
            "insertTextInCellDeferredPagination" => {
                core.insert_text_in_cell_native_deferred_pagination(
                    n(0),
                    n(1),
                    n(2),
                    n(3),
                    n(4),
                    n(5),
                    a[6].as_str().unwrap(),
                )
                .unwrap();
            }
            "insertTextInCell" => {
                core.insert_text_in_cell_native(
                    n(0),
                    n(1),
                    n(2),
                    n(3),
                    n(4),
                    n(5),
                    a[6].as_str().unwrap(),
                )
                .unwrap();
            }
            "splitParagraphInCell" => {
                assert!(a[6].is_null());
                core.split_paragraph_in_cell_native(n(0), n(1), n(2), n(3), n(4), n(5), None)
                    .unwrap();
            }
            "flushDeferredPagination" => {
                core.flush_deferred_pagination();
            }
            other => panic!("재현에 없는 API: {other}"),
        }
    }
}
fn relations(core: &DocumentCore, expected: &str, expected_summary_pages: &[usize]) -> Value {
    let count = core.page_count();
    let pages: Vec<Value> = (0..count)
        .map(|page| {
            serde_json::from_str(&core.build_page_render_tree(page).unwrap().root.to_json())
                .unwrap()
        })
        .collect();
    let mut summary_pages = Vec::new();
    let mut tail = Vec::new();
    let mut penalty = Vec::new();
    for (page, tree) in pages.iter().enumerate() {
        let mut tables = Vec::new();
        find(tree, "Table", &mut tables);
        for table in tables {
            if table["pi"] == 1 && table["ci"] == 0 && table["rows"] == 6 && table["cols"] == 3 {
                summary_pages.push(page + 1);
            }
            if words(&text(table)).starts_with("감점사항") {
                penalty.push((page, table));
            }
            let mut cells = Vec::new();
            find(table, "Cell", &mut cells);
            for cell in cells {
                if text(cell).contains(MARKER) {
                    tail.push((page, table, cell));
                }
            }
        }
    }
    assert_eq!(tail.len(), 1, "실제 꼬리 셀은 한 번만 존재한다");
    let (page, table, cell) = tail[0];
    let mut lines = Vec::new();
    find(cell, "TextLine", &mut lines);
    lines.retain(|line| !text(line).trim().is_empty());
    assert!(!lines.is_empty());
    let top = lines
        .iter()
        .map(|line| box_value(line, "y"))
        .fold(f64::INFINITY, f64::min);
    let bottom = lines
        .iter()
        .map(|line| box_value(line, "y") + box_value(line, "h"))
        .fold(f64::NEG_INFINITY, f64::max);
    let top_gap = top - box_value(cell, "y");
    let bottom_gap = box_value(cell, "y") + box_value(cell, "h") - bottom;
    assert_eq!(summary_pages, expected_summary_pages, "요약표가 차지한 쪽");
    let checks = json!({
        "independentPageCount": count == 24,
        "tailOwnedByIndependentPage": page == 20,
        "originalTailContentPreserved": words(&text(cell)) == words(expected),
        "tailInsideCell": top_gap >= 0.0 && bottom_gap >= 0.0,
        "tailCentered": (top_gap - bottom_gap).abs() <= 1.0,
        "penaltyExactlyOnceInDocument": penalty.len() == 1,
        "penaltyFollowsTail": penalty.len() == 1 && penalty[0].0 == page && box_value(penalty[0].1, "y") >= box_value(table, "y") + box_value(table, "h"),
    });
    json!({"pageCount":count,"tailPage":page + 1,"cell":cell["bbox"],"lineCount":lines.len(),"topGap":top_gap,"bottomGap":bottom_gap,"centerDifference":(top_gap-bottom_gap).abs(),"actualTailText":text(cell),"expectedTailText":expected,"pass":checks.as_object().unwrap().values().all(|v| v.as_bool() == Some(true)),"checks":checks})
}
fn check_summary_properties(
    core: &DocumentCore,
    page_break: TablePageBreak,
    restrict_in_page: bool,
) {
    let summary = core.document().sections[0].paragraphs[1]
        .controls
        .iter()
        .find_map(|control| match control {
            Control::Table(table) => Some(table),
            _ => None,
        })
        .expect("삽입한 요약표");
    assert_eq!((summary.row_count, summary.col_count), (6, 3));
    assert_eq!(summary.page_break, page_break);
    assert_eq!(summary.common.flow_with_text, restrict_in_page);
    assert_eq!(summary.attr & (1 << 13) != 0, restrict_in_page);
    assert_eq!(summary.common.attr & (1 << 13) != 0, restrict_in_page);
}

#[test]
fn inserted_summary_keeps_existing_body_flow_live_and_after_reopen() {
    let input = fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join("samples/pic-in-table-01.hwp"))
        .unwrap();
    let trace: Vec<Value> =
        serde_json::from_slice(include_bytes!("../fixtures/inserted_summary_calls.json")).unwrap();
    assert_eq!(trace.len(), 53);
    let source = rhwp::parse_document(&input).unwrap();
    let mut expected = Vec::new();
    for section in &source.sections {
        for para in &section.paragraphs {
            for control in &para.controls {
                if let Control::Table(table) = control {
                    for cell in &table.cells {
                        if let Some(first) =
                            cell.paragraphs.iter().position(|p| p.text.contains(MARKER))
                        {
                            assert_eq!(cell.vertical_align, VerticalAlign::Center);
                            assert_eq!(cell.padding.top, cell.padding.bottom);
                            assert_eq!(table.padding.top, table.padding.bottom);
                            expected.push(
                                cell.paragraphs[first..]
                                    .iter()
                                    .map(|p| p.text.as_str())
                                    .collect::<String>(),
                            );
                        }
                    }
                }
            }
        }
    }
    assert_eq!(expected.len(), 1);
    // 과거 인쇄본의 한 쪽짜리 배치는 당시의 저장본으로 검사한다.
    let original = fs::read(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("mydocs/pr/assets/table-insertion-flow/notice-edited.hwpx"),
    )
    .unwrap();
    let mut previous = DocumentCore::from_bytes(&original).unwrap();
    previous.convert_to_editable_native().unwrap();
    previous.set_hangul2024_compat(false);
    check_summary_properties(&previous, TablePageBreak::None, false);
    let previous_result = relations(&previous, &expected[0], &[1]);
    assert_eq!(
        previous_result["pass"], true,
        "과거 저장본의 본문 소유·내용·정렬: {previous_result}"
    );

    let mut core = DocumentCore::from_bytes(&input).unwrap();
    core.convert_to_editable_native().unwrap();
    core.set_hangul2024_compat(false);
    let _ = core.page_count();
    replay(&mut core, &trace);
    // 저장으로 live 측정 캐시를 교체하기 전에 실제 편집 결과부터 검사한다.
    check_summary_properties(&core, TablePageBreak::RowBreak, true);
    let live = relations(&core, &expected[0], &[1, 2]);
    let saved = core.export_hwpx_native().unwrap();
    let mut reopened = DocumentCore::from_bytes(&saved).unwrap();
    reopened.convert_to_editable_native().unwrap();
    reopened.set_hangul2024_compat(false);
    check_summary_properties(&reopened, TablePageBreak::RowBreak, true);
    let reopened_result = relations(&reopened, &expected[0], &[1, 2]);
    assert_eq!(
        live["pass"], true,
        "편집 중 원본 본문 소유·내용·정렬: {live}"
    );
    assert_eq!(
        reopened_result["pass"], true,
        "재열기 후 원본 본문 소유·내용·정렬: {reopened_result}"
    );
    let hwp = core.export_hwp_native().unwrap();
    check_summary_properties(
        &DocumentCore::from_bytes(&hwp).unwrap(),
        TablePageBreak::RowBreak,
        true,
    );
}
