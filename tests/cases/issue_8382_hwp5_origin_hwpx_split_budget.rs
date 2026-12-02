//! 관계형·고정형: [Issue #8382] HWP5 출처 HWPX 의 표 분할 예산 — 쪽 나눔 측정기도 저장 첫 조각 행 상자를 쓴다.
//! 주석 갱신: 2026-11-01T12:22:22+09:00; 직전 파일 커밋: 2026-10-31T23:20:33+09:00 (dd801e4e51e9e1c705a725a1e819f56faa41cc4c).
//!
//! 결함: HWP5 출처 HWPX 에서 쪽 나눔 측정기가 `native_hwp5_layout()`(HWP5 원본만 참)을 넘겨
//! 저장 첫 조각 행 상자를 쓰지 않았다. 배치 경로는 `hwp5_stored_pagination_layout()` 을 쓰므로
//! 원본 HWP 와 같은 문서인데도 쪽 끝 표 행을 행 안에서 자르거나 다음 쪽으로 넘겼다.
//!
//! 독립 기준: 각 원본의 한컴 Print PDF 쪽수와, 같은 문서인 원본 HWP 의 쪽 구성.
//! head 의 HWPX 저장본 Native Visual Sweep(2px 관용 실루엣, TSV 4열) 전쪽 최저:
//! headerrow-2020 31쪽 100.00% · reservefit-2020 65쪽 100.00% · rowfit-2020 33쪽 100.00% ·
//! 71352 48쪽 96.91%. base 는 각각 33.32% · 44.67% · 35.44% · 40.90% 였다.
#![cfg(not(target_arch = "wasm32"))]

use std::path::Path;

use rhwp::document_core::DocumentCore;
use serde_json::Value;

/// (원본 HWP, 한컴 Print PDF 쪽수)
const CASES: &[(&str, u32)] = &[
    ("samples/issue8149/headerrow-2020.hwp", 31),
    ("samples/issue8149/reservefit-2020.hwp", 65),
    ("samples/issue8149/rowfit-2020.hwp", 33),
    ("samples/issue8060/71352_lpg_regulatory_impact.hwp", 48),
];

const NESTED_TABLE: &str = "samples/basic/issue2007_nested_cell_pagination_42065.hwp";

fn bottom_margin(doc: &DocumentCore) -> u32 {
    doc.document().sections[0]
        .section_def
        .page_def
        .margin_bottom
}

fn set_bottom_margin(doc: &mut DocumentCore, margin: u32) {
    doc.set_page_def_native(0, &format!(r#"{{"marginBottom":{margin}}}"#))
        .expect("edit bottom margin");
}

fn open_hwp(sample: &str) -> DocumentCore {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join(sample);
    DocumentCore::from_bytes(&std::fs::read(path).expect("read sample")).expect("open hwp")
}

fn open_exported_hwpx(hwp: &DocumentCore) -> DocumentCore {
    let hwpx = hwp.export_hwpx_native().expect("export hwpx");
    DocumentCore::from_bytes(&hwpx).expect("reopen hwpx")
}

/// 쪽마다 (구역, 문단, 종류, 컨트롤, 시작/끝 행, 시작/끝 컷, 줄 범위) — 좌표 없는 쪽 구성.
fn page_structure(core: &DocumentCore) -> Vec<(u64, Vec<String>)> {
    let dump = core.dump_page_items_json(None);
    dump.as_array()
        .expect("pages")
        .iter()
        .map(|page| {
            let section = page
                .get("section")
                .and_then(Value::as_u64)
                .expect("section");
            let items = page
                .pointer("/columns")
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .flat_map(|column| {
                    column
                        .get("items")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                })
                .map(|item| {
                    [
                        "kind",
                        "paraIndex",
                        "controlIndex",
                        "startRow",
                        "endRow",
                        "startCut",
                        "endCut",
                        "startLine",
                        "endLine",
                    ]
                    .iter()
                    .map(|key| item.get(*key).unwrap_or(&Value::Null).to_string())
                    .collect::<Vec<_>>()
                    .join(":")
                })
                .collect();
            (section, items)
        })
        .collect()
}

#[test]
fn hwp5_origin_hwpx_paginates_like_its_source_hwp() {
    for &(sample, hancom_pages) in CASES {
        let hwp = open_hwp(sample);
        let hwpx = open_exported_hwpx(&hwp);
        assert_eq!(hwp.page_count(), hancom_pages, "{sample}: HWP 쪽수");
        assert_eq!(hwpx.page_count(), hancom_pages, "{sample}: HWPX 쪽수");

        // 같은 문서다 — 쪽마다 항목·행·컷·줄 구성이 원본 HWP 와 같아야 한다.
        let source = page_structure(&hwp);
        let exported = page_structure(&hwpx);
        for (index, (a, b)) in source.iter().zip(&exported).enumerate() {
            assert_eq!(a, b, "{sample}: {}쪽 구성이 원본 HWP 와 다르다", index + 1);
        }
    }
}

#[test]
fn edited_bottom_margin_keeps_nested_table_page_breaks_after_reopen() {
    let mut edited = open_hwp(NESTED_TABLE);
    let original_pages = edited.page_count();
    let margin = bottom_margin(&edited) + 1200;
    set_bottom_margin(&mut edited, margin);
    assert!(edited.page_count() > original_pages);

    // 변경한 여백에서 한컴 기준 쪽수는 없다. 같은 문서의 편집 화면과 저장본이
    // 쪽마다 같은 문단, 표 행과 잘린 셀 범위를 보여 주어야 한다.
    let expected = page_structure(&edited);
    let hwp = edited.export_hwp_native().expect("export hwp");
    let hwpx = edited.export_hwpx_native().expect("export hwpx");
    for (format, bytes) in [("HWP", hwp), ("HWPX", hwpx)] {
        let reopened = DocumentCore::from_bytes(&bytes).expect("reopen edited document");
        assert_eq!(
            bottom_margin(&reopened),
            margin,
            "{format}: 저장한 아래쪽 여백"
        );
        assert_eq!(reopened.page_count(), edited.page_count(), "{format}: 쪽수");
        for (page, (saved, live)) in page_structure(&reopened).iter().zip(&expected).enumerate() {
            assert_eq!(saved, live, "{format}: {}쪽의 문단·표 조각", page + 1);
        }
    }
}

#[test]
fn restoring_a_vertical_margin_consumes_the_section_capture_and_preserves_hwp() {
    let mut doc = open_hwp(NESTED_TABLE);
    let before = doc.export_hwp_native().expect("export before edit");
    let original_margin = bottom_margin(&doc);
    let capture = doc.capture_section_raw_native(0).expect("capture section");
    let second = doc
        .capture_section_raw_native(0)
        .expect("capture same section");
    set_bottom_margin(&mut doc, original_margin + 1200);
    set_bottom_margin(&mut doc, original_margin);
    doc.restore_section_raw_native(capture)
        .expect("restore section after undo");
    assert!(doc.restore_section_raw_native(capture).is_err());
    assert!(doc.restore_section_raw_native(second).is_err());
    let after = doc.export_hwp_native().expect("export after undo");
    assert!(
        before == after,
        "여백을 되돌리면 원래 HWP 저장 바이트가 복구되어야 한다"
    );
}

#[test]
fn text_edit_after_a_vertical_margin_change_is_saved() {
    let mut doc = open_hwp(NESTED_TABLE);
    let margin = bottom_margin(&doc) + 1200;
    set_bottom_margin(&mut doc, margin);
    assert!(!doc.document().layout_profile().session_edited());
    let text = "여백 변경 후 본문 편집";
    doc.insert_text_native(0, 0, 0, text).expect("insert text");
    assert!(doc.document().layout_profile().session_edited());
    let bytes = doc.export_hwp_native().expect("export edited text");
    let reopened = DocumentCore::from_bytes(&bytes).expect("reopen edited HWP");
    assert_eq!(bottom_margin(&reopened), margin);
    assert!(reopened.document().sections[0].paragraphs[0]
        .text
        .starts_with(text));
}

#[test]
fn unsealed_section_raw_must_not_override_an_edited_margin() {
    let mut doc = open_hwp(NESTED_TABLE);
    // 파서 밖에서 구성한 구역처럼 raw 바이트만 있고 출처 봉인이 없는 모델이다.
    doc.document_mut().sections[0].raw_provenance = None;
    let margin = bottom_margin(&doc) + 1200;
    set_bottom_margin(&mut doc, margin);
    let bytes = doc.export_hwp_native().expect("export unsealed section");
    let reopened = DocumentCore::from_bytes(&bytes).expect("reopen unsealed section");
    assert_eq!(bottom_margin(&reopened), margin);
}
