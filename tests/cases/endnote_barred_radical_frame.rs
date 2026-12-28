//! 관계형 검사. 같은 미주에 연달아 나온 두 근호의 첨자와 앞뒤 글줄 간격을 비교한다.
//! 주석 갱신 2026-12-19T22:50:43+09:00.
//! 2026-12-11 `ec06d8429c`의 한컴 2024 Print 대조. 96 DPI, 2px 실루엣 raw.
//! 24쪽 중 전쪽 최저 Native 96.52%, fresh WASM 95.24%.
//! 정본 `mydocs/pr/assets/pr_7600_control_print_20261006/input-07-3-09월_교육_통합_2024-미주사이20-2024.pdf`.
//! 이전 측정 기록 `education/sweeps/{native,wasm}/september/silhouette/silhouette.tsv`.
//! 21쪽 Native 96.52%, fresh WASM 95.24%. 9pt 정본의 앞뒤 본문 기준선
//! 간격은 31.68pt, 윗줄 항의 프라임과 지수는 5.76pt, 숫자와 지수는 3.96pt다.
//! 별도 크기 대조는 pdf/pr7600-equation-font-frame-diagnostic/radical-font-frame-roles-hcr-print-2020.pdf.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::renderer::equation::layout::{LayoutBox, LayoutKind};
use rhwp::renderer::render_tree::{RenderNode, RenderNodeType};
use rhwp::DocumentCore;

fn lines<'a>(node: &'a RenderNode, out: &mut Vec<(&'a RenderNode, f64)>) {
    if let RenderNodeType::TextLine(line) = &node.node_type {
        out.push((node, node.bbox.y + line.baseline));
    }
    for child in &node.children {
        lines(child, out);
    }
}

fn rises(value: &LayoutBox, out: &mut Vec<f64>) {
    match &value.kind {
        LayoutKind::Row(items) => {
            for item in items {
                rises(item, out);
            }
        }
        LayoutKind::FontStyle { body, .. } | LayoutKind::Sqrt { body, .. } => rises(body, out),
        LayoutKind::Superscript { base, sup } => {
            rises(base, out);
            out.push(base.y + base.baseline - (sup.y + sup.baseline));
        }
        _ => {}
    }
}

#[test]
fn barred_powers_share_one_radical_frame_without_moving_plain_powers() {
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("samples/3-09월_교육_통합_2024-미주사이20.hwp");
    let mut core = DocumentCore::from_bytes(&std::fs::read(path).unwrap()).unwrap();
    core.set_hangul2024_compat(true);
    let page = core.build_page_render_tree(20).unwrap();
    let mut rows = Vec::new();
    lines(&page.root, &mut rows);
    // 두 번째 지수는 앞의 전체 그룹에 결합한다. 원본 스크립트와 각 항의
    // 소유 관계를 유지한 채 같은 높이의 두 윗줄 위에 표시되어야 한다.
    let script = "=sqrt { rm {bar { AF prime}}^2 -{bar { AF}}}^2 }";
    let target = rows
        .windows(3)
        .find(|rows| {
            rows[1].0.children.iter().any(|child|
            matches!(&child.node_type, RenderNodeType::Equation(eq) if eq.script.trim() == script))
        })
        .expect("미주 25의 두 번째 풀이 줄");
    let equations: Vec<_> = target[1]
        .0
        .children
        .iter()
        .filter_map(|child| match &child.node_type {
            RenderNodeType::Equation(eq) => Some(eq),
            _ => None,
        })
        .collect();
    assert_eq!(equations.len(), 4);
    assert_eq!(equations[1].script.trim(), script);
    assert_eq!(equations[2].script.trim(), "=sqrt {  5^2 - 3^2}");
    let size = equations[1].font_size;
    assert_eq!(size, equations[2].font_size);
    // 정본 0.12pt 격자에서 양쪽 기준선에 걸리는 반올림 오차를 허용한다.
    let check_interval = |px: f64, pt: f64| {
        let relative = px / size;
        assert!(
            (relative - pt / 9.0).abs() < 0.24 / 9.0,
            "9pt 환산 간격이 {}pt, 정본 {pt}pt",
            relative * 9.0
        );
    };
    for (eq, expected) in [(equations[1], 5.76), (equations[2], 3.96)] {
        let mut shifts = Vec::new();
        rises(&eq.layout_box, &mut shifts);
        assert_eq!(shifts.len(), 2);
        assert!((shifts[0] - shifts[1]).abs() < 0.01);
        check_interval(shifts[0], expected);
    }
    check_interval(target[2].1 - target[0].1, 31.68);
}
