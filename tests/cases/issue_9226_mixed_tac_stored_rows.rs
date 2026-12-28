//! 관계형·고정형. 다른 구역을 편집할 때 혼합 개체의 저장 행 배치와 원본 쪽 구분을 유지한다.
//! 주석 갱신 2026-12-20T22:55:52+09:00. 직전 파일 변경 1023c5a1cae 2026-12-20T19:03:20+09:00.
//! 통합본 `d1fe05b3720` 전쪽 측정 시각은 Native 2026-12-20T22:50:26+09:00, fresh WASM 2026-12-20T22:54:26+09:00.
//! Visual Sweep, 96dpi, 반경 2px, 경계 보정 전 `silhouette_raw_match_percent`. 한/글 2020 Print 3쪽 기준.
//! 2쪽 Native 100.00000%, fresh WASM 100.00000%. 전쪽 최저 Native 100.00000%(1쪽), fresh WASM 100.00000%(1쪽).
//! 원본은 `tests/fixtures/issue9226/mixed-reset-hancom2020.hwp`, 대조 PDF는 `pdf/issue9226/mixed-reset-hancom2020-2020.pdf`.
//! PDF 2쪽 192dpi 확대에서 첫 두 글상자는 같은 줄이고 96dpi 환산 x 간격은 약 194px이다. 표 두 줄은 각자 위 여백을 유지한다.
//! 상류 정식 근거는 `mydocs/pr/assets/issues-oldest-batch09-20261220/9226/{final-native,final-wasm}/silhouette.tsv`와 `review-002.png`.
//! 뒤 구역은 편집만 분리하는 합성 대조군이다. 추가한 구역의 화면과 절대 좌표는 판정하지 않는다.
use rhwp::document_core::DocumentCore;
use serde_json::Value;

fn collect<'a>(node: &'a Value, kind: &str, result: &mut Vec<&'a Value>) {
    if node["type"] == kind {
        result.push(node);
    }
    for child in node["children"].as_array().into_iter().flatten() {
        collect(child, kind, result);
    }
}

const SOURCE: &[u8] = include_bytes!("../fixtures/issue9226/mixed-reset-hancom2020.hwp");

fn row_boxes(doc: &DocumentCore, page: u32) -> [Vec<Value>; 2] {
    let root: Value =
        serde_json::from_str(&doc.build_page_render_tree(page).unwrap().root.to_json()).unwrap();
    ["Table", "Rect"].map(|kind| {
        let mut nodes = Vec::new();
        collect(&root, kind, &mut nodes);
        nodes.into_iter().map(|node| node["bbox"].clone()).collect()
    })
}

#[test]
fn mixed_host_keeps_saved_page_and_horizontal_row_ownership() {
    let doc = DocumentCore::from_bytes(SOURCE).unwrap();
    assert_eq!(doc.page_count(), 3);
    for (index, (table_count, shape_count)) in [(10, 13), (9, 15), (1, 2)].into_iter().enumerate() {
        let [tables, shapes] = row_boxes(&doc, index as u32);
        assert_eq!((tables.len(), shapes.len()), (table_count, shape_count));
        if index == 1 {
            let y = |node: &Value| node["y"].as_f64().unwrap();
            let x = |node: &Value| node["x"].as_f64().unwrap();
            // Independent 2020 Print: first two text boxes share the page's opening line.
            assert!((y(&shapes[0]) - 136.01).abs() < 1.0);
            assert!((y(&shapes[1]) - y(&shapes[0])).abs() < 0.1);
            assert!((x(&shapes[1]) - x(&shapes[0]) - 193.97).abs() < 1.0);
            // Both subsequent table rows include their own upper outside margin.
            assert!((y(&tables[0]) - 172.29).abs() < 1.0);
            assert!((y(&tables[1]) - 261.95).abs() < 1.0);
        }
    }
}

// 원본 구역은 한컴이 저장한 본문을 그대로 쓴다. 뒤에 붙인 A 구역은 편집의
// 영향을 분리하기 위한 대조군이므로 그 구역의 시각 배치는 검사하지 않는다.
#[test]
fn editing_a_later_section_keeps_mixed_rows_on_their_original_pages() {
    let mut builder = DocumentCore::from_bytes(SOURCE).unwrap();
    let original = (0..builder.page_count())
        .map(|page| row_boxes(&builder, page))
        .collect::<Vec<_>>();

    // 첫 구역을 직접 나누면 원본 스트림이 사라지므로 뒤 구역만 옮긴다.
    let n = builder.document().sections[0].paragraphs.len();
    builder.insert_paragraph_native(0, n).unwrap();
    builder.insert_text_native(0, n, 0, "A").unwrap();
    builder.split_section_native(0, n, 0).unwrap();
    let mut model = rhwp::parser::parse_document(SOURCE).unwrap();
    model.sections.push(builder.document().sections[1].clone());
    let bytes = rhwp::serializer::serialize_document(&model).unwrap();

    for viewport in [false, true] {
        let mut doc = if viewport {
            DocumentCore::from_bytes_for_viewport(&bytes, None).unwrap()
        } else {
            DocumentCore::from_bytes(&bytes).unwrap()
        };
        doc.finish_viewport_layout();
        let total = doc.page_count();
        let check = |core: &DocumentCore| {
            assert_eq!(core.page_count(), total);
            assert_eq!(
                core.document().sections[0].raw_stream.as_deref().unwrap(),
                model.sections[0].raw_stream.as_deref().unwrap()
            );
            for (page, boxes) in original.iter().enumerate() {
                assert_eq!(
                    &row_boxes(core, page as u32),
                    boxes,
                    "page {page}, viewport={viewport}"
                );
            }
        };
        check(&doc);
        doc.insert_text_native(1, 0, 1, "가").unwrap();
        doc.finish_viewport_layout();
        assert_eq!(doc.document().sections[1].paragraphs[0].text, "A가");
        assert!(doc.document().layout_profile().session_edited());
        check(&doc);
        let mut fresh = DocumentCore::new_empty();
        fresh.set_document(doc.document().clone());
        check(&fresh);
    }
}
