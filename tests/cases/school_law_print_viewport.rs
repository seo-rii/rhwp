//! 관계형·고정형. 주석 갱신 2026-12-20T18:12:54+09:00. 직전 파일 커밋 2026-12-20T16:14:22+09:00 (9a36436a6d6d7fd7a76a5fe6cf99617d3b70c111).
//! tests/fixtures/issue8406/synam-001.hwpx와 pdf/issue8406/synam-001-2024.pdf, 2024 호환.
//! 2026-12-20 KST 변경 전 024bb90a7bc8의 Native PDFium 96dpi 2px 실루엣 raw.
//! 1쪽 99.96880%, 2쪽 99.99173%, 전체 35쪽 최저 98.83054%. 정밀도는 독립 PDF의 cm·Tf로 확인한다.
//! 관계형·고정형. 주석 갱신 2026-12-20T16:07:59+09:00. 직전 변경 87ba77d4e3ce55fc42053f2e55173274f1054c65 (2026-12-20T15:18:00+09:00).
//! 한컴 2024 원본 PDF 7쪽의 맑은 고딕은 앞 쪽의 첫 채우기 이후 세 자리 행렬로 인쇄되며
//! 7쪽 자체 채우기는 없다. 같은 원본의 인쇄·화면 변환 관계를 비교한다.
//! 관계형·고정형. 한컴 2024 Print의 채우기 전후 텍스트 투영과 화면 좌표 대조.
//! 주석 갱신 2026-12-20T15:16:00+09:00. 직전 파일 커밋 2026-12-20T14:10:39+09:00 (f3c9fee391f656e3979e438701b8a2b87c472f80).
//! 기준 `samples/hwpx_sample2.hwpx`와 `pdf/hwpx_sample2-2024.pdf`. 호환 2024로 비교한다.
//! 변경 전 3c568476dfd의 Native, 2026-12-20 KST, PDFium 96dpi 2px 실루엣 raw.
//! 1쪽 99.77105%, 8쪽 78.62613% (전 29쪽 최저). 아래 좌표의 독립 근거는 PDF cm 연산이다.
//! 관계형 검사. 화면과 인쇄의 논리 원점·기준선 및 용지 크기로 계산한 배율 비교.
//! 주석 갱신 2026-12-19T22:21:10+09:00. 직전 파일 커밋 2026-12-13T12:16:02+09:00 (21e5d05ac58db3ee134387977bbee26140590f64).
//! 이전 단독 수정본의 측정 완료일(KST) Native 2026-12-13, fresh WASM 2026-12-13.
//! PDFium 96 DPI 인쇄 비교. 색상 경계 보정 전 2px 실루엣 raw (`silhouette_raw_match_percent`).
//! `school-software-law.hwpx` (`moe-school-software-brief-2025` 원본 5쪽 발췌), 한컴 2020 Print 기준, 2022 호환.
//! 1쪽 Native 99.95228% / fresh WASM 99.86028%.
//! 전 1쪽 최저 Native 99.95228% / fresh WASM 99.86028%.
//! 당시 근거 `21e5d05ac58:mydocs/pr/assets/institution-097/metrics.json` 및 같은 폴더의 `native.tsv`, `wasm.tsv`, `images/school-software-law/`.
//! 시각 수치는 발췌본의 결과다. 화면과 인쇄의 용지 변환은 표시 글꼴을 바꿔서도 대조한다.
//! 한컴 2020 Print의 선정 기준 발췌. 원본 TTF와 표시 대체 프로그램의 좌표를 구분한다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{
    paint::{LayerAffineTransform, LayerNode, LayerNodeKind, PaintOp, RenderProfile},
    renderer::font_environment::FontEnvironment,
    DocumentCore,
};

fn sample(
    node: &LayerNode,
    needle: &str,
) -> Option<(f64, f64, bool, Option<LayerAffineTransform>)> {
    match &node.kind {
        LayerNodeKind::Group { children, .. } => children.iter().find_map(|n| sample(n, needle)),
        LayerNodeKind::ClipRect { child, .. } | LayerNodeKind::ClipPath { child, .. } => {
            sample(child, needle)
        }
        LayerNodeKind::Leaf { ops } => ops.iter().find_map(|op| match op {
            PaintOp::TextRun {
                run,
                bbox,
                paint_transform,
                ..
            } if run.text.contains(needle) => Some((
                bbox.x,
                bbox.y + run.baseline,
                run.style.bold,
                *paint_transform,
            )),
            _ => None,
        }),
    }
}

#[test]
fn malgun_hwpx_print_keeps_the_original_paper_frame_with_display_substitution() {
    let mut core = DocumentCore::from_bytes(include_bytes!(
        "../fixtures/institution-rendering/school-software-law.hwpx"
    ))
    .unwrap();
    core.set_hangul2024_compat(false);
    let display = FontEnvironment::from_json(
        r#"{"id":"display-only","substitutions":{"맑은 고딕":"HCR Dotum"},"preserveSourceMetrics":true}"#,
    ).unwrap();
    for env in [None, Some(display)] {
        core.set_font_environment(env).unwrap();
        let screen = core
            .build_page_layer_tree_with_profile(0, RenderProfile::Screen)
            .unwrap();
        let print = core
            .build_page_layer_tree_with_profile(0, RenderProfile::Print)
            .unwrap();
        // 한컴 PDF의 CTM은 용지의 정수 pt 크기를 600 dpi 정수 장치 폭과 높이에 맞춘다.
        // 본문 좌표를 고정하지 않고 실제 가로·세로 용지 크기에서 양축 비율을 구한다.
        let scale = |logical: f64, physical: f64| {
            physical * (600.0 / 96.0) / (logical * (600.0 / 96.0)).round()
        };
        for (needle, bold) in [("교육부장관", true), ("전자적", false)] {
            let (x, y, _, frame) = sample(&screen.root, needle).unwrap();
            assert!(frame.is_none());
            let (px, py, weight, frame) = sample(&print.root, needle).unwrap();
            assert_eq!(
                (x, y, bold),
                (px, py, weight),
                "논리 원점과 기준선은 유지한다"
            );
            let m = frame.expect("대체 글꼴도 원본 텍스트의 인쇄 좌표를 쓴다");
            assert!((m.a - scale(screen.page_width, print.page_width)).abs() < 1e-9);
            assert!((m.d - scale(screen.page_height, print.page_height)).abs() < 1e-9);
            assert!(m.d * py + m.f < py);
        }
    }

    // 원본 메트릭 보존을 해제한 명시적 프로그램은 기존 자연 좌표를 유지한다.
    core.set_font_environment(Some(FontEnvironment::from_json(
        r#"{"id":"natural","substitutions":{"맑은 고딕":"HCR Dotum"},"trueTypeFaces":["HCR Dotum"],"preserveSourceMetrics":false}"#,
    ).unwrap())).unwrap();
    let print = core
        .build_page_layer_tree_with_profile(0, RenderProfile::Print)
        .unwrap();
    assert!(sample(&print.root, "전자적").unwrap().3.is_none());
}

#[test]
fn malgun_hwpx_2024_uses_the_print_dc_precision_at_each_run() {
    // 실제 한컴 2024 PDF의 첫 장에서 맑은 고딕은 음영을 칠하기 전에는
    // 0.119935 / -0.119869, 칠한 뒤부터는 0.120 / -0.120을 쓴다.
    // 가운데 쪽부터 열어도 앞 쪽의 정밀도 전환을 유지해야 한다.
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("samples/hwpx_sample2.hwpx");
    let bytes = std::fs::read(path).unwrap();
    let display = FontEnvironment::from_json(
        r#"{"id":"display-only","substitutions":{"맑은 고딕":"Pretendard-Regular"},"preserveSourceMetrics":true}"#,
    ).unwrap();
    for env in [None, Some(display)] {
        let mut core = DocumentCore::from_bytes(&bytes).unwrap();
        core.set_hangul2024_compat(true);
        core.set_font_environment(env).unwrap();
        for (page, needles) in [
            // 7쪽에는 채우기가 없어 앞 쪽에서 바뀐 정밀도만 관찰된다.
            (6, &[("기존건물평가액", false)][..]),
            (7, &[("신청 편의", false)][..]),
            (
                0,
                &[
                    ("건설위치", true),
                    ("콜센터", false),
                    ("고객 여러분", false),
                ][..],
            ),
        ] {
            let print = core
                .build_page_layer_tree_with_profile(page, RenderProfile::Print)
                .unwrap();
            let screen = core
                .build_page_layer_tree_with_profile(page, RenderProfile::Screen)
                .unwrap();
            for &(needle, precise) in needles {
                let (x, y, bold, frame) = sample(&print.root, needle)
                    .unwrap_or_else(|| panic!("{}쪽 {needle}", page + 1));
                assert_eq!(sample(&screen.root, needle), Some((x, y, bold, None)));
                assert_eq!(
                    frame.is_some(),
                    precise,
                    "{}쪽 {needle}: {frame:?}",
                    page + 1
                );
                if let Some(m) = frame {
                    assert!((m.a * 0.12 - 0.119935).abs() <= 0.0000005);
                    assert!((m.d * 0.12 - 0.119869).abs() <= 0.0000005);
                }
            }
        }
    }
}

#[test]
fn simple_shape_rectangles_keep_the_precise_print_frame_after_a_page_break() {
    // 한컴 2024의 synam-001은 35쪽에서 7,353개 도형을 모두 PDF re로 칠한다.
    // 첫 녹색 사각형은 HWPX polygon이고 표의 셀 테두리는 별도 rect 도형이다.
    // 한 쪽 안의 판단과 이전 쪽의 상태 계산이 같은 규칙을 써야 한다.
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
    let bytes = std::fs::read(root.join("tests/fixtures/issue8406/synam-001.hwpx")).unwrap();
    let mut core = DocumentCore::from_bytes(&bytes).unwrap();
    core.set_hangul2024_compat(true);
    for (page, needle) in [(1, "임대조건"), (0, "숙지하시기")] {
        let print = core
            .build_page_layer_tree_with_profile(page, RenderProfile::Print)
            .unwrap();
        let transform = sample(&print.root, needle).expect(needle).3;
        // 같은 문서의 맑은 고딕 Tf 27,852개가 모두 0.120008 / −0.119989다.
        // 여기서는 정밀도 전환만 검사하며 세로 용지 배율 계산은 별도다.
        let m = transform
            .unwrap_or_else(|| panic!("{}쪽 {needle}: 직각 도형 뒤 정밀 인쇄 좌표 누락", page + 1));
        assert!(
            (m.a * 0.12 - 0.120008).abs() <= 0.0000005,
            "{needle}: {m:?}"
        );
    }
}
