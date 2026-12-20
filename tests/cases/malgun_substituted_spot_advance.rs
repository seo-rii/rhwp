//! 관계형·고정형. 맑은 고딕 기호 슬롯의 U+2027 전진과 인쇄 공급자를 보통·굵게에서 대조한다.
//! 갱신 2026-12-20T12:22:04+09:00. 직전 변경 4c5f8f36e0b4e7d73a083f88f9f0bccec411fd62 (2026-12-20T06:49:39+09:00).
//! 2026-12-20 KST, 아래 institution-086의 원본·한컴 2020 Print, 2022 호환, PDFium 96dpi
//! 2px 실루엣 raw. 변경 전 b613b1f7a6f의 전 1쪽 최저 Native 99.95836%, fresh WASM 99.94051%.
//! 원본 기호 2개의 공급 글꼴은 HCRDotum이고 인쇄 전진은 각각 288/1000em이다.
//! 변형한 굵기·기울임·호환 버전·명시 공급은 합성 대조이며 독립적인 쪽 인쇄 좌표를 가정하지 않는다.
//! 관계형·고정형 검사. 글머리표의 글자 크기 대비 전진폭 및 보통 6개와 굵게 4개.
//! 주석 갱신 2026-12-19T22:21:09+09:00. 직전 파일 커밋 2026-12-13T09:03:20+09:00 (68e9ec43275f8d611ccb1562eac3f410e5abc5b0).
//! 이전 단독 수정본의 측정 완료일(KST) Native 2026-12-12, fresh WASM 2026-12-13.
//! PDFium 96 DPI 인쇄 비교. 색상 경계 보정 전 2px 실루엣 raw (`silhouette_raw_match_percent`).
//! `regional-bullets-source-host.hwpx` (`moe-regional-education-brief-2026` 원본 8쪽 발췌), 한컴 2020 Print 기준, 2022 호환.
//! 1쪽 Native 99.34500% / fresh WASM 98.38371%.
//! 전 1쪽 최저 Native 99.34500% / fresh WASM 98.38371%.
//! 당시 근거 `68e9ec43275:mydocs/pr/assets/institution-086/metrics.json` 및 같은 폴더의 `native.tsv`, `wasm.tsv`, `images/regional-bullets-source-host/`.
//! 시각 수치는 발췌본의 결과다. HFT 전각 대조에는 합성 서식을 사용한다.
//! 관계형 검사. 표시 글꼴을 치환한 맑은 고딕의 ⦁와 원본 HFT 전각 처리를 구분한다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{
    renderer::{
        font_environment::FontEnvironment,
        layout::{EmbeddedTextMeasurer, TextMeasurer},
        TextStyle,
    },
    DocumentCore,
};
use serde_json::Value;

fn regional_bullets() -> DocumentCore {
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures/institution-rendering/regional-bullets-source-host.hwpx");
    DocumentCore::from_bytes(&std::fs::read(path).unwrap()).unwrap()
}

fn trace(core: &mut DocumentCore, compat_2024: bool, explicit: bool) -> Value {
    core.set_hangul2024_compat(compat_2024);
    let mut config = serde_json::json!({
        "id": "spot-display-only", "preserveSourceMetrics": true,
        "substitutions": {"맑은 고딕": "Pretendard-Regular"}
    });
    if explicit {
        config["glyphFallbacks"] = serde_json::json!({"Pretendard-Regular": ["Haansoft Batang"]});
    }
    core.set_font_environment(Some(
        FontEnvironment::from_json(&config.to_string()).unwrap(),
    ))
    .unwrap();
    serde_json::from_str(
        &core
            .get_font_decision_trace_native(0, r#"{"maxCharacters":4096}"#)
            .unwrap(),
    )
    .unwrap()
}

#[test]
fn substituted_malgun_spots_keep_the_suppliers_width_in_both_weights() {
    let mut core = regional_bullets();
    let trace = trace(&mut core, false, false);
    let mut counts = [0usize; 2];
    for record in trace["records"].as_array().unwrap() {
        if record["source"]["character"] != "⦁" {
            continue;
        }
        assert_eq!(record["document"]["face"], "맑은 고딕");
        let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        let slot = record["document"]["languageSlot"].as_u64().unwrap() as usize;
        let shape = &core.document().doc_info.char_shapes[id];
        let em = f64::from(shape.base_size) * f64::from(shape.relative_sizes[slot]) / 100.0;
        let metric = &record["layoutMetric"];
        // 한컴 2020 Print의 HCRDotum과 HCRDotum-Bold는 모두 970/1000em이다.
        // 원문 자간이 다른 셀도 포함하므로 자간을 적용하기 전의 전진을 비교한다.
        assert_eq!(metric["widthSource"], "declaredGlyphFallbackMetric");
        let base = metric["baseAdvanceHwpunit"].as_f64().unwrap();
        assert!(
            (base - em * 0.97).abs() <= 1.0,
            "원본 크기 {em}HU, 전진 {base}HU"
        );
        counts[usize::from(shape.bold)] += 1;
    }
    assert_eq!(
        counts,
        [6, 4],
        "표의 보통·굵은 글머리표가 각각 한 번씩 출력돼야 한다"
    );
}

#[test]
fn spot_does_not_override_the_legacy_fullwidth_contract() {
    let mut style = TextStyle {
        font_family: "Pretendard-Regular".into(),
        metric_font_family: Some("맑은 고딕".into()),
        font_size: 16.0,
        source_font_is_ttf: true,
        ..Default::default()
    };
    let width = |s: &TextStyle| EmbeddedTextMeasurer.compute_char_positions("⦁", s)[1];
    let ttf = width(&style);
    style.source_font_is_ttf = false;
    style.source_font_is_hft = true;
    let hft = width(&style);
    assert!((hft - style.font_size).abs() < 0.06);
    assert!((ttf / hft - 0.97).abs() < 0.004);
}

fn hyphenation_points(result: &Value) -> Vec<&Value> {
    let points: Vec<_> = result["records"]
        .as_array()
        .unwrap()
        .iter()
        .filter(|record| record["source"]["character"] == "‧")
        .collect();
    assert_eq!(points.len(), 2);
    points
}

#[test]
fn malgun_hyphenation_point_uses_the_observed_print_advance() {
    let mut core = regional_bullets();
    let regular = trace(&mut core, false, false);
    let mut bold = core.document().clone();
    for record in hyphenation_points(&regular) {
        let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        assert!(!core.document().doc_info.char_shapes[id].bold);
        bold.doc_info.char_shapes[id].bold = true;
    }
    let check = |core: &DocumentCore, result: &Value, is_bold: bool| {
        for record in hyphenation_points(result) {
            assert_eq!(record["document"]["face"], "맑은 고딕");
            let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
            let slot = record["document"]["languageSlot"].as_u64().unwrap() as usize;
            let shape = &core.document().doc_info.char_shapes[id];
            assert_eq!(shape.bold, is_bold);
            let em = f64::from(shape.base_size) * f64::from(shape.relative_sizes[slot]) / 100.0;
            let metric = &record["layoutMetric"];
            assert_eq!(metric["widthSource"], "metricGlyphFallback", "{metric}");
            assert_eq!(metric["aliasResolvedFace"], "HCR Dotum");
            let base = metric["baseAdvanceHwpunit"].as_f64().unwrap();
            assert!((base - em * 0.288).abs() <= 1.0, "{metric}");
        }
    };
    check(&core, &regular, false);
    core.set_document(bold);
    let result = trace(&mut core, false, false);
    check(&core, &result, true);
}

#[test]
fn newer_compatibility_explicit_supply_and_italic_do_not_inherit_the_point_metric() {
    let mut core = regional_bullets();
    let newer = trace(&mut core, true, false);
    let explicit = trace(&mut core, false, true);
    let mut doc = core.document().clone();
    for record in hyphenation_points(&explicit) {
        let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        doc.doc_info.char_shapes[id].italic = true;
    }
    core.set_document(doc);
    for result in [newer, explicit, trace(&mut core, false, false)] {
        for record in hyphenation_points(&result) {
            assert_ne!(record["layoutMetric"]["aliasResolvedFace"], "HCR Dotum");
        }
    }
}
