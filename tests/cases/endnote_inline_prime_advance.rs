//! 관계형 검사. 같은 단에서 프라임이 더한 폭과 풀이의 어절 경계를 비교한다.
//! 주석 갱신 2026-12-19T22:44:07+09:00.
//! 2026-12-11 `ec06d8429c`의 한컴 2024 Print 대조. 96 DPI, 2px 실루엣 raw.
//! 24쪽 중 전쪽 최저 Native 96.52%, fresh WASM 95.24%.
//! 정본 `mydocs/pr/assets/pr_7600_control_print_20261006/input-07-3-09월_교육_통합_2024-미주사이20-2024.pdf`.
//! 이전 측정 기록 `education/sweeps/{native,wasm}/september/silhouette/silhouette.tsv`.
//! 22쪽 Native 97.53%, fresh WASM 97.62%. 한컴의 두 번째 줄에서 C′와 D′의
//! 프라임은 모두 한컴바탕이다. D′ 뒤의 한글 원점까지 3.48pt와 3.60pt가 남는다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::renderer::render_tree::{RenderNode, RenderNodeType};
use rhwp::DocumentCore;

fn lines<'a>(node: &'a RenderNode, out: &mut Vec<&'a RenderNode>) {
    if matches!(node.node_type, RenderNodeType::TextLine(_)) {
        out.push(node);
    }
    for child in &node.children {
        lines(child, out);
    }
}

fn text(line: &RenderNode) -> String {
    line.children
        .iter()
        .filter_map(|child| match &child.node_type {
            RenderNodeType::TextRun(run) => Some(run.text.as_str()),
            _ => None,
        })
        .collect::<String>()
        .split_whitespace()
        .collect()
}

fn equations(line: &RenderNode) -> Vec<(&str, f64)> {
    line.children
        .iter()
        .filter_map(|child| match &child.node_type {
            RenderNodeType::Equation(eq) => Some((eq.script.trim(), child.bbox.width)),
            _ => None,
        })
        .collect()
}

#[test]
fn literal_and_command_primes_keep_the_same_advance_before_the_word_wrap() {
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("samples/3-09월_교육_통합_2024-미주사이20.hwp");
    let mut core = DocumentCore::from_bytes(&std::fs::read(path).unwrap()).unwrap();
    core.set_hangul2024_compat(true);
    let page = core.build_page_render_tree(21).unwrap();
    let mut rows = Vec::new();
    lines(&page.root, &mut rows);
    let target = rows
        .windows(3)
        .find(|window| {
            text(window[0]).starts_with("두점,에서두점,를포함하는밑면에")
                && text(window[1]).starts_with("각각,이라하고,두점")
        })
        .expect("첫 풀이의 연속 세 줄");
    let plain = equations(target[0]);
    let primed = equations(target[1]);
    assert_eq!(
        plain.iter().map(|v| v.0).collect::<Vec<_>>(),
        ["rmC", "rmD", "rmA", "rmB"]
    );
    assert_eq!(
        primed.iter().map(|v| v.0).collect::<Vec<_>>(),
        ["rmC prime", "rmD′", "rmC prime", "rmD′", "rmAB"]
    );
    let c_prime = primed[0].1 - plain[0].1;
    assert!(c_prime > 0.0);
    for pair in primed[..4].chunks_exact(2) {
        assert!((pair[0].1 - plain[0].1 - c_prime).abs() < 0.01);
        assert!((pair[1].1 - plain[1].1 - c_prime).abs() < 0.01);
    }
    // 앞 줄은 재측정할 수식의 소유 범위 밖이다. 두 번째 줄의 마지막
    // 어절은 다음 줄로 옮겨 가며 텍스트와 인라인 개체는 한 번만 남는다.
    assert!(text(target[0]).ends_with("내린수선의발을"));
    assert!(text(target[1]).ends_with("선분에내린"));
    assert_eq!(text(target[2]), "수선의발을각각,라하자.");
    assert_eq!(
        equations(target[2]).iter().map(|v| v.0).collect::<Vec<_>>(),
        ["rm E", "rmF"]
    );
}
