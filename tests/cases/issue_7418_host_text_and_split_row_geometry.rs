//! 관계형·고정형. 표의 행 경계·호스트 줄간격과 기존 쪽·칸 좌표.
//! 주석 갱신 2026-12-20T17:35:48+09:00. 직전 파일 커밋 2026-12-20T16:23:57+09:00 (769bdb692554d1e9af5d105053a8e3b4151795d7).
//! 바깥 표의 배치와 용지 높이를 바꾼 분할 대조본에는 독립 인쇄본이 없다.
//! 중첩 표와 뒤 문단이 한 조각에 온전히 남으면 두 상자 사이 거리가 같아야 한다.
//! 36384689 원본의 칸·여백·글줄에서 계산한 상대 거리. 2026-12-20 KST 한컴 2022·2024
//! 두 인쇄본의 600dpi 선 경계와 PDFium 글자 원점을 대조했다. 96dpi 환산 시 표 아래끝
//! 800.16px부터 `붙임` 줄 827.20px까지 27.04px, 마지막 행 높이 34.24px다.
//! 후속 문단에 여유를 둔 대조와 크기 보호 대조는 같은 모델의 한 조건만 바꾼다.
//! 이 변형에는 독립 인쇄본이 없어 원본 행·문단 사이의 관계만 검사한다.
//! 기존 절대 좌표의 선행 자료는 아래 mydocs/pr/assets/의 96dpi 2px 실루엣 raw다.
//! 수치는 Native / fresh WASM 순서이며 이 변경의 측정과 구분한다.
//! - issue7642/bitmap_visible_palette_20261019/의 78494(74쪽) 20쪽 96.95049 / 96.95624%,
//!   전쪽 최저 94.95118 / 94.80658%. 위치는 한컴 PDF의 괘선으로 대조했다.
//! - issues7777_7787/의 7784-76076-hwp(82쪽) 34쪽 99.93 / 99.93%, 최저 98.91 / 98.94%.
//! - issue7728/phase10-all-pages-98-20261106/의 70833(18쪽) 12쪽 99.84 / 99.84%,
//!   13쪽 99.97 / 99.97%, 최저 98.83905 / 98.83565%.
//! - planet6897_green_20261002/의 hy_ladder3(2쪽) 1쪽 90.86083 / 90.86083%(최저),
//!   2쪽 100 / 100%. 이 원본은 표 뒤 문단이 어느 쪽에 속하는지만 검사한다.
//! 전체 피델리티 미달의 차단 검사만 #7445(comment5981655880)로 이관했습니다. 나머지 검사는 유지합니다.
//! [#7418] 저장 줄 없는 문서에서 표 host 글·칸 조각의 기하를 한/글 출력에 맞춘다.
//!
//! 기존 절대 좌표는 같은 원본의 한/글 PDF(`pdf/` 정본)에서 쟀다(px@96dpi, 허용 2px —
//! Visual Sweep 실루엣 판정과 같은 관용). 78494·76076·70833의 대상 표 호스트와 칸에는
//! 저장 `LINE_SEG` 가 없어 rhwp가 직접 조판한다.
//!
//! | 검사 | 원인 | 수정 전 |
//! |---|---|---|
//! | 78494 9쪽 표 위끝 | 문단 기준 오프셋의 기준점이 host 글줄 **뒤** | 229.5 |
//! | 78494 20쪽 줄 끝 | 글자 단위 모드에서 숫자→한글 경계를 끊지 못함 | `…평균연봉은` |
//! | 78494 20쪽·76076 34쪽 괘선 위끝 | 2열 표 이어진 조각이 바깥 위 여백을 안 연다 | 75.6 |
//! | 70833 12쪽 행 5·6 위끝 | 선언 높이 축소 가드·TAC host 줄간격 누락 | 596.3 / 967.0 |
//! | 70833 12쪽 4행 첫 줄 x | 칸 여백 축소가 마지막 줄간격까지 세었다 | 241.0 |
//! | 70833 13쪽 이어진 줄 x | 이어진 조각이 목록 마커 영역을 잃었다 | 246.8 |
//! | 36384689 칸 안 표 뒤 문단 | 합성 줄이 품은 host 줄간격을 한 번 더 더했다 | 408.5 |
//!
//! 70833 의 쪽 수·본문 없는 쪽은 `issue_6854_empty_para_orphan_page` 가 본다.

#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::DocumentCore;
use rhwp::renderer::render_tree::{RenderNode, RenderNodeType};

const DOC_78494: &str = "samples/issue6776/78494-virtual-convergence-industry-decree.hwpx";
const DOC_70833: &str = "samples/issue6854/70833-electrical-safety-rule-regulatory-analysis.hwp";
const DOC_76076: &str = "samples/76076_regulatory_analysis.hwp";
const DOC_36384689: &str =
    "samples/hwpx/opengov/36384689_결재문서본문_화재발생종합보고서(제2026-298호).hwpx";

fn load(doc: &str) -> DocumentCore {
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join(doc);
    let bytes = std::fs::read(&path).unwrap_or_else(|e| panic!("{doc} 읽기: {e}"));
    DocumentCore::from_bytes(&bytes).unwrap_or_else(|e| panic!("{doc} 로드: {e:?}"))
}

fn page(core: &DocumentCore, page: u32) -> RenderNode {
    core.build_page_render_tree(page)
        .unwrap_or_else(|e| panic!("{}쪽 render tree: {e:?}", page + 1))
        .root
}

fn walk<'a>(node: &'a RenderNode, out: &mut Vec<&'a RenderNode>) {
    out.push(node);
    for child in &node.children {
        walk(child, out);
    }
}

fn nodes(root: &RenderNode) -> Vec<&RenderNode> {
    let mut out = Vec::new();
    walk(root, &mut out);
    out
}

/// 최상위 표(`para_index`)의 bbox.
fn table_top(root: &RenderNode, para_index: usize) -> f64 {
    nodes(root)
        .into_iter()
        .find_map(|n| match &n.node_type {
            RenderNodeType::Table(t) if t.para_index == Some(para_index) => Some(n.bbox.y),
            _ => None,
        })
        .unwrap_or_else(|| panic!("표 pi={para_index} 가 이 쪽에 없다"))
}

/// 최상위 표의 행 위끝 — 첫 열 칸의 bbox.
fn row_top(root: &RenderNode, para_index: usize, row: u16) -> f64 {
    let all = nodes(root);
    let table = all
        .iter()
        .find(|n| matches!(&n.node_type, RenderNodeType::Table(t) if t.para_index == Some(para_index)))
        .unwrap_or_else(|| panic!("표 pi={para_index} 가 이 쪽에 없다"));
    table
        .children
        .iter()
        .find_map(|c| match &c.node_type {
            RenderNodeType::TableCell(cell) if cell.row == row && cell.col == 0 => Some(c.bbox.y),
            _ => None,
        })
        .unwrap_or_else(|| panic!("행 {row} 의 첫 칸이 없다"))
}

/// 글자 run 을 y 로 묶은 줄: (y, 줄 첫 run x, 공백 뺀 글).
fn lines(root: &RenderNode) -> Vec<(f64, f64, String)> {
    let mut runs: Vec<(f64, f64, String)> = nodes(root)
        .into_iter()
        .filter_map(|n| match &n.node_type {
            RenderNodeType::TextRun(run) => Some((n.bbox.y, n.bbox.x, run.text.clone())),
            _ => None,
        })
        .collect();
    runs.sort_by(|a, b| (a.0, a.1).partial_cmp(&(b.0, b.1)).unwrap());
    let mut out: Vec<(f64, f64, String)> = Vec::new();
    for (y, x, text) in runs {
        match out.last_mut() {
            Some((ly, lx, buf)) if (*ly - y).abs() < 0.5 => {
                buf.push_str(&text);
                *lx = lx.min(x);
            }
            _ => out.push((y, x, text)),
        }
    }
    out.into_iter()
        .map(|(y, x, t)| (y, x, t.chars().filter(|c| !c.is_whitespace()).collect()))
        .collect()
}

fn near(actual: f64, expected: f64, tol: f64, what: &str) {
    assert!(
        (actual - expected).abs() <= tol,
        "{what}: rhwp {actual:.1} · 한/글 {expected:.1} (허용 {tol})"
    );
}

/// 마지막 행 안에서 이어지는 2열 표 조각은 바깥 위 여백(141 HU)을 연다.
#[test]
fn two_column_terminal_row_continuation_reopens_the_outer_top_margin() {
    let core = load(DOC_78494);
    near(
        table_top(&page(&core, 19), 193),
        77.5,
        0.6,
        "78494 20쪽 표 pi=193 괘선 위끝",
    );

    let core = load(DOC_76076);
    near(
        table_top(&page(&core, 33), 325),
        77.4,
        0.6,
        "76076 34쪽 표 pi=325 괘선 위끝",
    );
}

/// 칸 안 중첩 표를 품은 행이 선언 높이 축소에 눌리지 않고, TAC 표 host 줄 뒤 줄간격까지
/// 행에 넣어 한/글처럼 12쪽 바닥에서 나뉜다.
#[test]
fn nested_table_row_keeps_its_content_height_and_host_line_spacing() {
    let core = load(DOC_70833);
    let root = page(&core, 11);
    near(
        row_top(&root, 83, 5),
        601.3,
        2.0,
        "70833 12쪽 표 pi=83 5행 위끝",
    );
    near(
        row_top(&root, 83, 6),
        989.0,
        2.0,
        "70833 12쪽 표 pi=83 6행 위끝",
    );
}

/// 줄바꿈 결과가 칸에 들어가면 칸 안 여백을 깎지 않는다 — 마지막 줄의 줄간격은 칸을
/// 채우지 않는다. 한/글 4행 첫 줄(`☞ 업종과 무관하게…`) x = 246.7.
#[test]
fn cell_padding_is_kept_when_wrapped_lines_fit_without_the_last_line_spacing() {
    let core = load(DOC_70833);
    let root = page(&core, 11);
    let all = lines(&root);
    let line = all
        .iter()
        .find(|(_, _, t)| t.contains("업종과무관하게"))
        .expect("4행 첫 줄");
    near(line.1, 246.7, 1.0, "70833 12쪽 4행 첫 줄 x");
}

/// 쪽을 넘어 이어지는 칸 문단의 줄은 글머리표 영역만큼 들어간 자리에서 시작한다.
#[test]
fn continued_list_paragraph_lines_keep_the_marker_area() {
    let core = load(DOC_70833);
    let root = page(&core, 12);
    let all = lines(&root);
    let line = all
        .iter()
        .find(|(_, _, t)| t.starts_with("확인이필요한"))
        .expect("13쪽 이어진 줄");
    near(line.1, 266.7, 1.5, "70833 13쪽 이어진 줄 x");
}

fn table_and_attachment(root: &RenderNode) -> Option<(&RenderNode, f64)> {
    let mut tables = nodes(root)
        .into_iter()
        .filter(|n| matches!(&n.node_type, RenderNodeType::Table(t) if t.row_count == 8 && t.col_count == 3));
    let all = lines(root);
    let mut attachments = all
        .iter()
        .flat_map(|(y, _, text)| text.matches("붙임").map(move |_| *y));
    match (tables.next(), attachments.next()) {
        (None, None) => None,
        (Some(table), Some(y)) => {
            assert!(tables.next().is_none(), "8×3 중첩 표가 중복됨");
            assert!(attachments.next().is_none(), "붙임 문구가 중복됨");
            Some((table, y))
        }
        _ => panic!("중첩 표와 붙임 문구 중 하나만 배치됨"),
    }
}

#[test]
fn whole_nested_host_keeps_its_advance_in_a_continued_outer_table() {
    use rhwp::model::control::Control;
    fn gap(split: bool, extra_space: bool) -> f64 {
        let mut core = load(DOC_36384689);
        let mut doc = core.document().clone();
        let section = &mut doc.sections[0];
        if split {
            section.section_def.page_def.height = 71100;
            for para in &mut section.paragraphs {
                for ctrl in &mut para.controls {
                    if let Control::SectionDef(def) = ctrl {
                        def.page_def.height = 71100;
                    }
                }
            }
        }
        let Control::Table(outer) = &mut section.paragraphs[0].controls[2] else {
            panic!("바깥 표");
        };
        // 같은 바깥 표를 글자처럼 취급하지 않으면 셀 단위로 쪽을 나눌 수 있다.
        outer.common.treat_as_char = false;
        outer.invalidate_layout_page_break();
        if extra_space {
            let cell = outer.cells.iter_mut().find(|cell| cell.row == 2).unwrap();
            for para in &mut cell.paragraphs[1..] {
                for line in &mut para.line_segs {
                    line.vertical_pos += 750;
                }
            }
        }
        core.set_document(doc);
        let index = u32::from(split);
        assert_eq!(core.page_count(), index + 1);
        if split {
            assert!(
                table_and_attachment(&page(&core, 0)).is_none(),
                "첫 쪽에도 중첩 표가 남음"
            );
        }
        let root = page(&core, index);
        let (table, attachment) = table_and_attachment(&root).expect("칸[2]의 중첩 표와 붙임 문구");
        attachment - (table.bbox.y + table.bbox.height)
    }

    let normal = gap(false, false);
    let separated = gap(false, true);
    // 합성 호스트는 실제 높이에 맞춘다. 따로 띄웠다면 저장한 표 높이와
    // 실측 행의 차이(547 HU)와 추가한 공백(750 HU)을 모두 남긴다.
    let after_table = 141.0 + 600.0 + 800.0 + 480.0;
    assert!(
        (normal - after_table / 75.0).abs() < 0.1,
        "기본 간격 {normal}"
    );
    assert!(
        (separated - (after_table + 547.0 + 750.0) / 75.0).abs() < 0.1,
        "별도 간격 {separated}"
    );
    for (extra, full) in [(true, separated), (false, normal)] {
        let continued = gap(true, extra);
        assert!(
            (continued - full).abs() < 0.1,
            "추가 공백 {extra}, 일반 셀 {full:.2}, 이월된 셀 {continued:.2}",
        );
    }
}

/// 36384689의 셋째 칸. 저장 줄이 없는 표 문단은 위아래 바깥 여백을 포함해
/// 합성한다. 합성 줄에 이미 포함된 600 HU를 뒤 문단으로 갈 때 더하면 안 된다.
#[test]
fn host_line_spacing_is_not_added_again_over_a_synthesized_host_line() {
    let core = load(DOC_36384689);
    let root = page(&core, 0);
    let (table, attachment) = table_and_attachment(&root).expect("칸[2]의 중첩 표와 붙임 문구");
    // 칸 위 안 여백 141 HU와 표 위 바깥 여백 141 HU는 별개다.
    near(
        table.bbox.y - row_top(&root, 0, 2),
        (141.0 + 141.0) / 75.0,
        1.0,
        "36384689 셋째 칸 위끝에서 중첩 표 위끝까지",
    );
    // 저장 vertpos 30040 HU는 표 위끝이 아닌 문단 원점 기준이며 옛 표 높이를
    // 포함한다. 실제 표 아래끝부터 아래 여백 + 줄간격 한 번 + 빈 줄을 잰다.
    near(
        attachment - (table.bbox.y + table.bbox.height),
        (141.0 + 600.0 + 800.0 + 480.0) / 75.0,
        1.0,
        "36384689 `붙임` 줄 − 중첩 표 아래끝",
    );

    // 셀 글줄을 새로 계산한 표도 옛 host 줄높이로 다시 압축해서는 안 된다.
    // 같은 원본의 독립 한컴 PDF는 2쪽이며, 표 뒤 문단은 두 번째 쪽에만 있다.
    // Native/fresh WASM 전체 두 쪽의 최소 일치율 90.86083%를 확인한 입력이다.
    let ladder = load("samples/task2070/hy_ladder3.hwpx");
    assert_eq!(
        ladder.page_count(),
        2,
        "실측 표 뒤 문단은 독립 PDF처럼 새 쪽이어야 한다"
    );
    let first = page(&ladder, 0);
    let second = page(&ladder, 1);
    assert!(
        lines(&first)
            .iter()
            .all(|(_, _, text)| !text.contains("NEXTPARAGRAPH")),
        "표 뒤 문단이 첫 쪽의 표와 함께 쪽 밖으로 밀렸다"
    );
    assert_eq!(
        lines(&second)
            .iter()
            .filter(|(_, _, text)| text == "NEXTPARAGRAPH")
            .count(),
        1,
        "표 뒤 문단을 두 번째 쪽에 한 번 보존해야 한다"
    );
    assert!(
        nodes(&first)
            .iter()
            .any(|node| matches!(node.node_type, RenderNodeType::Table(_))),
        "표 본체는 첫 쪽에 남아야 한다"
    );
    assert!(
        nodes(&second)
            .iter()
            .all(|node| !matches!(node.node_type, RenderNodeType::Table(_))),
        "원본의 글자처럼 취급 표를 임의로 분할하지 않는다"
    );
}

/// 같은 문서에서 칸의 실측으로 자란 행과, 저장 칸 높이로 닫히는 행을 구별한다.
#[test]
fn nested_inline_rows_keep_content_growth_without_an_object_height_surplus() {
    let root = page(&load(DOC_36384689), 0);
    let tables = nodes(&root);
    let cell_height = |rows, cols, row| {
        let table = tables
            .iter()
            .find(|n| {
                matches!(
                    &n.node_type,
                    RenderNodeType::Table(t) if t.row_count == rows && t.col_count == cols
                )
            })
            .expect("중첩 표");
        table
            .children
            .iter()
            .find_map(|n| match &n.node_type {
                RenderNodeType::TableCell(cell) if cell.row == row && cell.col == 0 => {
                    Some(n.bbox.height)
                }
                _ => None,
            })
            .expect("첫 열 칸")
    };
    // 결재란 첫 행은 두 줄과 위아래 안 여백이 2018 HU보다 크다.
    near(
        cell_height(6, 5, 0),
        (1600.0 + 1000.0 + 282.0) / 75.0,
        1.0,
        "36384689 결재란의 두 줄을 담은 첫 행",
    );
    // 피해 내역 표는 병합 칸까지 정확히 닫힌다. 개체 높이 27878 HU와
    // 행 합 27331 HU의 차이 547 HU를 마지막 행에 다시 붙이지 않는다.
    near(
        cell_height(8, 3, 7),
        2576.0 / 75.0,
        1.0,
        "36384689 참고사항 행의 칸 높이",
    );
}

/// 원본의 다음 줄이 옛 표 바로 뒤에 놓이지 않았거나 개체 크기를 고정한 경우.
#[test]
fn an_independent_successor_or_protected_table_keeps_its_own_frame() {
    use rhwp::model::control::Control;
    for protected in [false, true] {
        let mut core = load(DOC_36384689);
        let mut doc = core.document().clone();
        let Control::Table(outer) = &mut doc.sections[0].paragraphs[0].controls[2] else {
            panic!("바깥 표");
        };
        let cell = outer.cells.iter_mut().find(|cell| cell.row == 2).unwrap();
        let Control::Table(inner) = &mut cell.paragraphs[0].controls[0] else {
            panic!("칸[2]의 중첩 표");
        };
        if protected {
            inner.common.size_protect = true;
        } else {
            for paragraph in &mut cell.paragraphs[1..] {
                for line in &mut paragraph.line_segs {
                    line.vertical_pos += 750;
                }
            }
        }
        let saved_top = cell.paragraphs[2].line_segs[0].vertical_pos;
        core.set_document(doc);
        let root = page(&core, 0);
        let y = lines(&root)
            .into_iter()
            .find(|(_, _, t)| t.starts_with("붙임"))
            .unwrap()
            .0;
        near(
            y - row_top(&root, 0, 2),
            (141.0 + f64::from(saved_top)) / 75.0,
            1.0,
            "저장 원점이 독립적인 뒤 문단",
        );
        if protected {
            let h = nodes(&root)
                .into_iter()
                .find_map(|n| match &n.node_type {
                    RenderNodeType::Table(t) if t.row_count == 8 && t.col_count == 3 => {
                        Some(n.bbox.height)
                    }
                    _ => None,
                })
                .unwrap();
            near(h, 27878.0 / 75.0, 1.0, "보호된 표 선언 높이");
        }
    }
}
