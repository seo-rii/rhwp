//! Issue #2063: 초대형 표(52,694셀 CellBreak)에서 셀 측정 O(n²) 폭증 → 렌더 타임아웃.
//!
//! 재현 문서 (tracked 공개 샘플): `samples/issue2063_huge_cellbreak_table.hwp`
//! (화성시 사무전결 처리규칙 [별표 2], 행정규칙 공개 문서 admrul, HWP5, 694KB).
//! 단일 표 5,277행 × 10열 = **52,694셀**, 쪽나눔 CellBreak.
//!
//! 결함 본질: `cell_units_uncached` 가 **표 단위 불변량** `has_visible_text_with_nested_table`
//! (전체 셀 스캔)를 셀별 함수 안에서 계산. `cell_units` 는 셀별 메모이즈되지만 캐시를
//! 채우는 과정에서 셀마다 전체 셀(52,694)을 스캔 → 52,694² ≈ **28억 회**(각 회 문단·컨트롤
//! 중첩 순회) → dump-pages 47s→timeout, render-diff >420s TIMEOUT.
//!
//! 정정: 표 포인터 키 캐시 `table_nested_text_flag_cache` 로 표 단위 1회 계산하도록 hoist.
//! O(셀²) → O(셀). 수정 후 dump-pages 2s, render-diff 283s(배치 임계 이내). 페이지 수·좌표
//! 불변(순수 최적화, render-diff 0.00px PASS).
//!
//! [#10092] 이후 `reflow_block_cell_flow_in_cell` 이 셀마다 표 전체(52,694셀)의 재조판 호스트
//! 여부를 다시 훑어 O(셀²) 가 재발했다(`devel` `f6054aea67` release dump-pages 138.4s,
//! 부하 평균 약 9). 셀 자신의 호스트 판정을 먼저 해 14.6s 로 되돌렸다(같은 장비, 출력 바이트
//! 동일). 완주만으로는 이 재발을 잡지 못했으므로 `load_page_count` 에 조판 시간 상한 60s 를 둔다.
//! 이 테스트 실측: 로컬 release-test 수정 4.2~7.2s·재발 48.8~164.6s, GitHub CI nextest 수정 16.6s·
//! 재발 188.0s. 상한은 CI 기준으로 수정과 재발 양쪽에 약 3배 여유를 둔 값이다.
//! 주석 갱신: 2026-12-09 +09:00, 직전 파일 변경 d959ac7329(2026-08-29).
//!
//! 본 테스트는 (1) 페이지네이션이 **완주**함(= O(n²) 재발 시 CI 타임아웃으로 검출)과
//! (2) 산출 페이지 수 안정을 가드한다. #1842/#2070 도 같은 문서의 `page_count()` 를
//! 별도 testcase에서 다시 수행하고 있었으나, #6360에서 중복 조판을 제거하고 가장
//! 엄격한 현재 pin(162쪽, 한글 정답)을 이 sentinel 하나로 통합한다.

use rhwp::diagnostics::perf_counters::thread_cell_paragraph_compositions;
use std::fs;
use std::path::Path;

fn load_page_count(rel: &str) -> u32 {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join(rel);
    let bytes = fs::read(&path).unwrap_or_else(|e| panic!("read {}: {}", rel, e));
    let before = thread_cell_paragraph_compositions();
    let started = std::time::Instant::now();
    let doc = rhwp::wasm_api::HwpDocument::from_bytes(&bytes).expect("parse");
    let pages = doc.page_count();
    let elapsed = started.elapsed();
    // 저장 줄이 없는 한 글자 문단이 3만 개 넘게 반복된다. 문단 주소만으로
    // 구분하면 52,696회, 글자·서식·유효 폭이 같은 칸을 공유하면 21,931회다.
    // 동일 문서의 중복 조판 없이 전체 칸 문단의 절반을 상한으로 확인한다.
    let composed = thread_cell_paragraph_compositions() - before;
    assert!(
        (1..=52_696 / 2).contains(&composed),
        "issue2063: 칸 문단을 {composed}회 구성했다"
    );
    // [#10092] 셀마다 표 전체를 다시 훑는 O(셀²) 는 완주하되 수 분이 걸린다.
    assert!(
        elapsed < std::time::Duration::from_secs(60),
        "issue10092: {rel} 조판이 {:.1}s 걸렸다 — 셀 단위 판정이 표 전체를 다시 훑는 \
         O(셀²) 재발을 의심한다",
        elapsed.as_secs_f64()
    );
    pages
}

#[test]
fn huge_cellbreak_table_paginates_without_quadratic_blowup() {
    // O(n²)(28억 회) 재발 시 이 호출이 완주하지 못해 CI 타임아웃으로 검출된다.
    let pages = load_page_count("samples/issue2063_huge_cellbreak_table.hwp");
    // 한글 정답지는 162쪽이다. 161p면 이어지는 표 조각 끝 여유(#2063 40쪽 행 1226) 회귀,
    // 159p면 #5922 여백 재개방 회귀, 213p면 #1842 synthetic 라인높이 팽창 회귀,
    // 완주 실패면 #2063 O(n²) 회귀다.
    assert_eq!(
        pages, 162,
        "issue2063/#1842/#2070: 화성시 별표2 CellBreak 표는 한글 정답과 같은 162쪽이다. \
         실측 {pages}p"
    );
}

// 같은 칸 폭에서 글자가 바뀌거나 같은 글자에 다른 글자 모양을 적용해도 원래
// 칸의 내용과 서식을 그린다. 자동 생성된 표를 저장 줄 없는 입력으로 다시 연다.
#[test]
fn repeated_cells_keep_their_own_character_and_shape() {
    use rhwp::{
        model::{
            control::Control,
            paragraph::{CharShapeRef, Paragraph},
            table::TablePageBreak,
        },
        renderer::render_tree::{RenderNode, RenderNodeType},
        DocumentCore,
    };

    fn collect(node: &RenderNode, out: &mut Vec<(usize, String, u32)>) {
        if let RenderNodeType::TextRun(run) = &node.node_type {
            if let Some(cell) = run.cell_context.as_ref().filter(|_| !run.text.is_empty()) {
                out.push((
                    cell.path[0].cell_index,
                    run.text.clone(),
                    run.char_shape_id.unwrap(),
                ));
            }
        }
        for child in &node.children {
            collect(child, out);
        }
    }

    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    // 한 쪽에 들어가는 표는 행을 나누기 위한 줄 구성 자체를 생략한다.
    core.create_table_native(0, 0, 0, 96, 1).unwrap();
    let mut doc = core.document().clone();
    let mut large = doc.doc_info.char_shapes[0].clone();
    large.base_size += 300;
    let other = doc.doc_info.char_shapes.len() as u32;
    doc.doc_info.char_shapes.push(large);
    let table = doc.sections[0]
        .paragraphs
        .iter_mut()
        .flat_map(|p| &mut p.controls)
        .find_map(|c| match c {
            Control::Table(t) => Some(t),
            _ => None,
        })
        .unwrap();
    table.page_break = TablePageBreak::CellBreak;
    table.common.treat_as_char = false;
    let mut expected = Vec::new();
    for (i, cell) in table.cells.iter_mut().enumerate() {
        let (text, char_shape_id) = [("○", 0), ("나", 0), ("○", other), ("○", 0)][i % 4];
        cell.paragraphs = vec![Paragraph {
            text: text.into(),
            char_count: 2,
            char_offsets: vec![0],
            char_shapes: vec![CharShapeRef {
                start_pos: 0,
                char_shape_id,
            }],
            has_para_text: true,
            ..Default::default()
        }];
        expected.push((i, text.to_owned(), char_shape_id));
    }
    let before = thread_cell_paragraph_compositions();
    core.set_document(doc);
    let composed = thread_cell_paragraph_compositions() - before;
    assert!(core.page_count() > 1);
    let mut rendered = Vec::new();
    for page in 0..core.page_count() {
        collect(
            &core.build_page_render_tree(page).unwrap().root,
            &mut rendered,
        );
    }
    assert_eq!(rendered, expected);
    // 다른 글자나 모양에는 별도의 줄 구성이 필요하지만 모든 행을 다시 짤 필요는 없다.
    assert!(
        (3..expected.len()).contains(&(composed as usize)),
        "서로 다른 세 가지 칸 문단을 {composed}회 구성했다"
    );
}
