//! 관계형: 뒤 구역 편집 후 머리말 상속과 수정하지 않은 본문·중첩 셀 프레임을 보존한다.
//! 측정: 2026-10-29, canonical Visual Sweep raw2px/96DPI, source f8f31d0166.
//! 원본 samples/exam_social.hwp; 삽입/삽입·삭제 저장본과 독립 Hancom2020 Print는
//! samples/pr8040/ 및 pdf/pr8040/exam-social-{insert,insert-delete}-2020.pdf.
//! 삽입·삭제 전4쪽 Native: 98.37/98.49/98.58/98.49%, fresh WASM: 99.83/98.74/99.09/99.07%.
//! 삽입 전4쪽 Native: 98.37/98.49/98.58/98.49%, fresh WASM: 99.83/98.75/99.09/99.07%.
//! 각 경로/독립 PDF 4쪽 일치, 최저 Native98.37% / fresh WASM98.74%, 미달·누락0.
//! 2·4쪽 머리말/본문/표/후속 간격과 4쪽 중첩 셀·분수를 확대 판독했다.
//! 정식 증거: mydocs/pr/assets/issue_8040/README.md 및 전쪽 TSV·대표 review/overlay PNG.
//! 독립 PDF가 보존한 중립 편집의 배치 불변 관계를 검사하며 절대 px 기준을 만들지 않는다.
//! 원 머리말 결함 및 본문만 미보정한 1a7c5ad250에서 FAIL, 보정 source에서 PASS.
//! 설치 글꼴을 전제하지 않으며 같은 실행 환경에서 원문·편집 후 소유/순서/상자를 비교한다.
//! 주석 갱신 2026-12-20T08:35:03+09:00. 직전 파일 변경 2026-11-19T03:00:33+09:00 (dc5f347ae87f5156247ea14d40ab2b61209b6fc8).
//! 동일한 중립 편집을 첫 화면 우선 조판과 캐시 없는 전체 조판에서도 대조한다.
//! 편집하지 않은 원본 구역은 문서 전체를 다시 측정한 뒤에도 같은 표·셀의 프레임을 유지한다.
//! 주석 갱신 2026-12-20T09:20:36+09:00. 직전 파일 변경 a048461fba9da389e949930f308e8acdff0832bf (2026-12-20T08:40:00+09:00).
//! 뒤 구역에 먼저 입력한 다음 앞 구역 20번 문단의 한 글자를 교체하고, 같은 문서의 새 조판과 대조한다.
//! 이 순서의 독립 인쇄본은 없으므로 위 중립 편집의 일치율이나 별도 절대 좌표를 이 검사에 적용하지 않는다.
//! 주석 갱신 2026-12-21T17:52:59+09:00. 직전 파일 변경 c603e6de2b17576329d2d3fcbaee64c8f081cb0a (2026-12-20T09:55:40+09:00).
//! 2026-12-21, 39edc7acb63, 원본 4쪽 Print 96DPI raw2px 최저 Native 98.69%, WASM 98.35%.
//! 첫 편집으로 바로 교체했을 때도 같은 모델의 전체 조판 및 HWP 재열기와 비교한다. 교체 후 인쇄의 절대 기준은 아니다.
#![cfg(not(target_arch = "wasm32"))]
use rhwp::{
    renderer::render_tree::{BoundingBox, RenderNode, RenderNodeType},
    DocumentCore,
};
#[derive(Debug)]
struct Placement {
    owner: String,
    bounds: BoundingBox,
}
fn placements(node: &RenderNode, path: &str, out: &mut Vec<Placement>) {
    let owner = match &node.node_type {
        RenderNodeType::TextRun(r) => Some(format!(
            "text:{}:{:?}:{:?}:{:?}:{}",
            path,
            r.section_index,
            r.para_index,
            r.cell_context,
            r.display_or_text()
        )),
        RenderNodeType::Table(t) => Some(format!(
            "table:{}:{:?}:{:?}:{:?}",
            path, t.section_index, t.para_index, t.cell_context
        )),
        RenderNodeType::TableCell(c) => Some(format!(
            "cell:{}:{}:{}:{}:{}",
            path, c.row, c.col, c.row_span, c.col_span
        )),
        _ => None,
    };
    if let Some(owner) = owner {
        out.push(Placement {
            owner,
            bounds: node.bbox,
        });
    }
    for (i, c) in node.children.iter().enumerate() {
        placements(c, &format!("{path}/{i}"), out);
    }
}
fn snapshot(d: &DocumentCore) -> Vec<Vec<Placement>> {
    (0..d.page_count())
        .map(|p| {
            let mut out = vec![];
            placements(&d.build_page_render_tree(p).unwrap().root, "", &mut out);
            out
        })
        .collect()
}
#[test]
fn neutral_later_section_edit_preserves_body_and_nested_cell_frames() {
    let mut d = DocumentCore::from_bytes(include_bytes!("../../samples/exam_social.hwp")).unwrap();
    let before = snapshot(&d);
    assert_eq!(before.len(), 4);
    d.insert_text_native(1, 0, 1, "가").unwrap();
    d.delete_text_native(1, 0, 1, 1).unwrap();
    assert_same_frames(&before, &d);
}

#[test]
fn viewport_and_fresh_layout_preserve_untouched_section_frames() {
    let bytes = include_bytes!("../../samples/exam_social.hwp");
    let mut d = DocumentCore::from_bytes_for_viewport(bytes, None).unwrap();
    d.finish_viewport_layout();
    let before = snapshot(&d);
    assert_eq!(before.len(), 4);
    d.insert_text_native(1, 0, 1, "가").unwrap();
    d.finish_viewport_layout();
    d.delete_text_native(1, 0, 1, 1).unwrap();
    while !d.viewport_progress().complete {
        d.advance_viewport_layout(u32::MAX, 1);
    }
    assert_same_frames(&before, &d);
    let mut fresh = DocumentCore::new_empty();
    fresh.set_document(d.document().clone());
    assert_same_frames(&before, &fresh);
}

#[test]
fn first_local_change_in_the_original_section_rechecks_inline_row_ownership() {
    let bytes = include_bytes!("../../samples/exam_social.hwp");
    let mut d = DocumentCore::from_bytes(bytes).unwrap();
    d.insert_text_native(1, 0, 1, "가").unwrap();
    assert_local_replacements_match_fresh(d);

    // The first change in this section can also be the first edit in the session.
    assert_local_replacements_match_fresh(DocumentCore::from_bytes(bytes).unwrap());
    let mut viewport = DocumentCore::from_bytes_for_viewport(bytes, None).unwrap();
    viewport.finish_viewport_layout();
    assert_local_replacements_match_fresh(viewport);
}

fn assert_local_replacements_match_fresh(mut d: DocumentCore) {
    // Paragraph 20 stays on one line, but paragraph 6 can acquire a new inline table pen.
    for (replacement, first) in [("가", true), ("라", false)] {
        let result = d
            .replace_body_text_local_native(0, 20, 1, 1, replacement)
            .unwrap();
        let change: serde_json::Value = serde_json::from_str(&result).unwrap();
        if change["documentPaginationPending"] == true {
            d.flush_deferred_pagination();
        }
        d.finish_viewport_layout();
        assert_eq!(
            d.document().sections[0].paragraphs[20].text.chars().nth(1),
            replacement.chars().next()
        );
        let mut fresh = DocumentCore::new_empty();
        fresh.set_document(d.document().clone());
        let expected = snapshot(&fresh);
        assert_same_frames(&expected, &d);
        let saved = d.export_hwp_with_adapter_snapshot().unwrap();
        assert_same_frames(&expected, &DocumentCore::from_bytes(&saved).unwrap());
        if !first {
            assert_eq!(change["affectedPageIndex"], 0);
        }
    }
}

fn assert_same_frames(before: &[Vec<Placement>], d: &DocumentCore) {
    let after = snapshot(d);
    assert_eq!(after.len(), before.len());
    for (p, (old, new)) in before.iter().zip(&after).enumerate() {
        assert_eq!(
            old.len(),
            new.len(),
            "page {} content/objects preserved",
            p + 1
        );
        for (a, b) in old.iter().zip(new) {
            assert_eq!(a.owner, b.owner, "page {} ownership/order/text", p + 1);
            for (x, y) in [
                (a.bounds.x, b.bounds.x),
                (a.bounds.y, b.bounds.y),
                (a.bounds.width, b.bounds.width),
                (a.bounds.height, b.bounds.height),
            ] {
                assert!(
                    (x - y).abs() < 1e-7,
                    "page {} {:?}: unchanged input must preserve its frame: {:?} -> {:?}",
                    p + 1,
                    a.owner,
                    a.bounds,
                    b.bounds
                );
            }
        }
    }
}

fn header_text(node: &RenderNode, in_header: bool, output: &mut String) {
    let in_header = in_header || matches!(node.node_type, RenderNodeType::Header);
    if let RenderNodeType::TextRun(run) = &node.node_type {
        if in_header {
            output.push_str(run.display_or_text());
        }
    }
    for child in &node.children {
        header_text(child, in_header, output);
    }
}
fn headers(core: &DocumentCore) -> Vec<String> {
    (0..core.page_count())
        .map(|page| {
            let mut output = String::new();
            header_text(
                &core.build_page_render_tree(page).unwrap().root,
                false,
                &mut output,
            );
            output
        })
        .collect()
}
#[test]
fn inserted_text_keeps_inherited_even_headers_in_render_tree() {
    let mut core =
        DocumentCore::from_bytes(include_bytes!("../../samples/exam_social.hwp")).unwrap();
    let before = headers(&core);
    assert_eq!(before.len(), 4, "독립 Print 전체 쪽수");
    for page in [1, 3] {
        assert!(before[page].contains("사회·문화"));
    }
    let original = core.document().sections[1].paragraphs[0].text.clone();
    core.insert_text_native(1, 0, 1, "가").unwrap();
    assert_ne!(core.document().sections[1].paragraphs[0].text, original);
    assert_eq!(
        headers(&core),
        before,
        "실제 삽입 직후 홀짝 머리말 소유 보존"
    );
    core.delete_text_native(1, 0, 1, 1).unwrap();
    assert_eq!(core.document().sections[1].paragraphs[0].text, original);
    assert_eq!(headers(&core), before, "삭제 직후에도 상속 슬롯 보존");
}
