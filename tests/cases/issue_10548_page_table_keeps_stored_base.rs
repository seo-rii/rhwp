//! 관계형·고정형. 쪽을 여는 빈 앵커 문단이 쪽 기준 자리차지 표를 쪽 아래에 얹고, 그 앵커 줄과 다음 저장 줄이 표 없이 이어지면, 표를 그린 뒤에도 뒤 문단 글줄은 저장 줄 간격과 본문 위끝으로부터의 저장 거리를 그대로 지킨다.
//! 주석 갱신 2026-12-20T22:55:52+09:00. 직전 파일 변경 1023c5a1cae 2026-12-20T19:03:20+09:00.
//! 통합본 `d1fe05b3720` 전쪽 측정 시각은 Native 2026-12-20T22:47:58+09:00, fresh WASM 2026-12-20T22:52:59+09:00.
//! Visual Sweep, 96dpi, 반경 2px, 경계 보정 전 `silhouette_raw_match_percent`. 한/글 2020 Print 52쪽 기준.
//! 2쪽 Native 99.93880%, fresh WASM 98.54249%. 전쪽 최저 Native 98.72698%(4쪽), fresh WASM 98.54249%(2쪽).
//! 마지막 구역의 입력·삭제 후에도 첫 구역 제목 두 줄의 저장 위치와 독립 PDF의 전체 쪽수를 확인한다.
//!
//! 아래는 기존 상류 측정 기록이다.
//! 실제 측정: 2026-12-20, `scripts/visual_sweep.py --silhouette-only --dpi 96` silhouette_raw_match_percent(색상 경계 보정 전 2px 내용 실루엣), Native(release-test, native-skia)·fresh WASM 각 전쪽. 수정 전 = devel `4834687802`, 수정 후 = `5193534cc7`. 글꼴: KoPub·사용자 글꼴 폴더 공급.
//! 원본 `samples/issue10548/polygraph_research_report.hwp`(HWP 5.0.3.4), 전체 52쪽 = 한/글 2020 Print 52쪽. 2쪽: Native 100.00 / fresh WASM 100.00(수정 전 Native 68.21). 전쪽 최저: Native 99.33 / fresh WASM 99.33 — 둘 다 16쪽이며 수정 전과 같은 값. 2쪽 밖 쪽 점수 변화 없음.
//! 정식 TSV·review·overlay·확대: `mydocs/pr/assets/issue_10548/{native,wasm,base-native}/*_silhouette.tsv`, `*_p002_*.png`.
//! 확대 판독: 2쪽 제목 두 줄의 글자 위끝·기준선이 PDF 와 겹치고(수정 전 8.8px 위), 쪽 아래 기관 표 상자와 그 안 글줄도 PDF 와 같다.
//! 수정 전 FAIL(pi=26 첫 줄 위끝 - 본문 위끝 = 0.0px, 저장 거리 25.6px) / 수정 후 PASS.
//! 독립 기대값: 한/글 2020(11.0.0.9172) Print `pdf/issue10548/polygraph_research_report-2020.pdf` 52쪽 — 2쪽 표지 제목 「폴리그래프검사를 이용한 …」 두 줄과 쪽 아래 기관 표.
//! 저장 근거: 구역 0 pi=25 쪽 나누기 빈 앵커 줄 vpos 0·lh 1200·ls 720, 컨트롤은 쪽 기준(아래 정렬) 자리차지 표 하나. pi=26 vpos 1920(= 0+1200+720), pi=27 5280, pi=28 8640, 제목 pi=29 12000·15360.
#![cfg(not(target_arch = "wasm32"))]

use std::path::Path;

use rhwp::document_core::DocumentCore;
use rhwp::renderer::render_tree::{BoundingBox, RenderNode, RenderNodeType};

const SAMPLE: &str = "samples/issue10548/polygraph_research_report.hwp";
/// 독립 한컴 Print PDF 전체 쪽수.
const PDF_PAGES: u32 = 52;
/// 표지 제목이 놓인 0 기반 쪽.
const PAGE: u32 = 1;
/// 쪽 기준 자리차지 표를 얹은 빈 앵커 문단과 그 뒤 저장 사다리 문단.
const ANCHOR: usize = 25;
const LADDER: [(usize, usize); 5] = [(26, 0), (27, 0), (28, 0), (29, 0), (29, 1)];
/// 96dpi 에서 1HU 의 px.
const PX_PER_HU: f64 = 96.0 / 7200.0;

fn load(viewport: bool) -> DocumentCore {
    let bytes = std::fs::read(Path::new(env!("CARGO_MANIFEST_DIR")).join(SAMPLE))
        .expect("#10548 정식 원본 읽기");
    if viewport {
        let mut doc = DocumentCore::from_bytes_for_viewport(&bytes, None).expect("첫 화면 열기");
        doc.finish_viewport_layout();
        doc
    } else {
        DocumentCore::from_bytes(&bytes).expect("문서 로드")
    }
}

fn find_body(node: &RenderNode) -> Option<&RenderNode> {
    if matches!(node.node_type, RenderNodeType::Body { .. }) {
        return Some(node);
    }
    node.children.iter().find_map(find_body)
}

fn collect_lines(node: &RenderNode, out: &mut Vec<(usize, f64)>) {
    if let RenderNodeType::TextLine(line) = &node.node_type {
        if let Some(pi) = line.para_index {
            out.push((pi, node.bbox.y));
        }
        return;
    }
    if matches!(&node.node_type, RenderNodeType::Table(_)) {
        return;
    }
    for child in &node.children {
        collect_lines(child, out);
    }
}

fn anchor_table(node: &RenderNode) -> Option<BoundingBox> {
    if let RenderNodeType::Table(t) = &node.node_type {
        if t.cell_context.is_none() && t.para_index == Some(ANCHOR) {
            return Some(node.bbox);
        }
    }
    node.children.iter().find_map(anchor_table)
}

/// 본문 영역과 본문 글줄(문단, 위끝)들. 표 안 글줄은 뺀다.
fn page_lines(core: &DocumentCore) -> (BoundingBox, Vec<(usize, f64)>, Option<BoundingBox>) {
    let tree = core.build_page_render_tree(PAGE).expect("render tree");
    let body = find_body(&tree.root).expect("Body 노드");
    let mut lines = Vec::new();
    collect_lines(body, &mut lines);
    // 쪽 기준 표는 본문 노드 밖에 그려질 수 있어 쪽 전체에서 찾는다.
    (body.bbox, lines, anchor_table(&tree.root))
}

/// 저장 사다리 각 문단 글줄 위끝은 본문 위끝에서 그 저장 vpos 만큼 떨어진다.
/// 수정 전에는 표를 그린 뒤 기준을 잃어 pi=26 이 본문 위끝(0)에, pi=27~29 가 8.8px 위에 놓인다.
#[test]
fn ladder_after_page_anchored_table_keeps_stored_distance_from_body_top() {
    assert_stored_distance(&load(false));
}

fn assert_stored_distance(core: &DocumentCore) {
    assert_eq!(
        core.page_count(),
        PDF_PAGES,
        "독립 한컴 Print PDF 는 전 52쪽"
    );
    let paragraphs = &core.document().sections[0].paragraphs;
    let anchor = &paragraphs[ANCHOR];
    assert_eq!(anchor.line_segs.len(), 1, "앵커 문단은 저장 줄 하나");
    let (body, lines, table) = page_lines(core);
    let table = table.expect("2쪽에 pi=25 기관 표가 있어야 한다");
    for (pi, row) in LADDER {
        let top = lines
            .iter()
            .filter(|(owner, _)| *owner == pi)
            .nth(row)
            .unwrap_or_else(|| panic!("2쪽에 pi={pi}[{row}] 글줄이 있어야 한다"))
            .1;
        let stored = f64::from(paragraphs[pi].line_segs[row].vertical_pos) * PX_PER_HU;
        assert!(
            (top - body.y - stored).abs() <= 0.5,
            "pi={pi}[{row}] 줄 위끝 {top:.1} - 본문 위끝 {:.1} = {:.1}, 저장 거리 {stored:.1}",
            body.y,
            top - body.y,
        );
        assert!(
            top + 0.5 < table.y,
            "pi={pi}[{row}] 글줄({top:.1})은 쪽 아래 표({:.1}) 위에 있어야 한다",
            table.y
        );
    }
    // 앵커 줄과 다음 저장 줄이 표 없이 이어지는 입력이다.
    let line = &anchor.line_segs[0];
    assert_eq!(
        line.vertical_pos + line.line_height + line.line_spacing,
        paragraphs[LADDER[0].0].line_segs[0].vertical_pos,
        "앵커 줄은 다음 저장 줄을 줄 상자와 뒤 간격으로 닫는다"
    );
    assert!(
        table.y + table.height <= body.y + body.height + 0.5,
        "기관 표는 본문 안 쪽 아래에 있다"
    );
}

// 실제 3개 구역 문서에서 마지막 구역의 편집은 첫 구역의 저장 줄을 바꾸지 않는다.
#[test]
fn editing_the_last_section_preserves_the_first_sections_page_origin() {
    for viewport in [false, true] {
        let mut doc = load(viewport);
        let original = doc.document().sections[0].raw_stream.clone().unwrap();
        let last = doc.document().sections.len() - 1;
        let text = doc.document().sections[last].paragraphs[2].text.clone();
        for insert in [true, false] {
            if insert {
                doc.insert_text_native(last, 2, 1, "가").unwrap();
                assert_ne!(doc.document().sections[last].paragraphs[2].text, text);
            } else {
                doc.delete_text_native(last, 2, 1, 1).unwrap();
                assert_eq!(doc.document().sections[last].paragraphs[2].text, text);
            }
            doc.finish_viewport_layout();
            assert!(doc.document().layout_profile().session_edited());
            assert_eq!(
                doc.document().sections[0].raw_stream.as_ref(),
                Some(&original)
            );
            let mut fresh = DocumentCore::new_empty();
            fresh.set_document(doc.document().clone());
            for core in [&doc, &fresh] {
                assert_stored_distance(core);
            }
        }
    }
}
