//! 관계형. 갱신 2026-12-20T10:26:40+09:00. 직전 변경 ed9bee7ab202e6df1f2bd4003457104b206b285a (2026-12-20T10:19:06+09:00).
//! 합성한 명시 프로그램 조회명 두 가지에서 사용자 선택을 보존하는지 추가 검증한다.
//! 관계형. 교육혁신선도지역 9쪽 글머리표의 조판과 표시용 대체 글꼴 선택을 분리한다.
//! 작성 시각 2026-12-20T10:12:13+09:00. 한컴 2020 Print에서 맑은 고딕 기호 슬롯의 U+25AA는
//! 함초롬돋움이다. 같은 출력 환경의 독립 HWPX 5개에서도 보통 53개와 굵게 10개가 일치한다.
//! 이 검사는 저장소에 포함한 두 글꼴을 별칭으로 명시하고 공급 선택과 픽셀의 관계만 검사한다.
//! 합성 문서의 독립 인쇄본은 없으므로 특정 위치나 Native·WASM 일치율을 기대값으로 두지 않는다.
#![cfg(all(feature = "native-skia", not(target_arch = "wasm32")))]

use rhwp::{
    paint::RenderProfile,
    renderer::{
        font_environment::FontEnvironment, layer_renderer::LayerRasterRenderer,
        skia::SkiaLayerRenderer,
    },
    DocumentCore,
};

const DISPLAY: &str = "Noto Sans Symbols2";
const SUPPLIER: &str = "Noto Sans KR";

fn renderer(primary: &str, supply: bool) -> SkiaLayerRenderer {
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("ttfs/opensource");
    let programs = ["NotoSansSymbols2-Regular.ttf", "NotoSansKR-Regular.ttf"]
        .map(|name| std::fs::read(root.join(name)).unwrap());
    for data in &programs {
        let face = ttf_parser::Face::parse(data, 0).unwrap();
        let id = face.glyph_index('▪').unwrap();
        assert!(face.glyph_bounding_box(id).is_some());
    }
    let renderer = SkiaLayerRenderer::new()
        .try_with_font_data(&programs)
        .unwrap()
        .with_font_family_alias("Pretendard-Regular", primary)
        .unwrap();
    if supply {
        renderer
            .with_font_family_alias("HCR Dotum", SUPPLIER)
            .unwrap()
    } else {
        renderer
    }
}

fn sample(source: &str, compat_2024: bool, explicit: bool, hft: bool) -> DocumentCore {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, "▪").unwrap();
    let mut doc = core.document().clone();
    doc.provenance.format = rhwp::model::provenance::SourceFormat::Hwpx;
    for f in doc.doc_info.font_faces.iter_mut().flatten() {
        *f = rhwp::model::style::Font {
            name: source.into(),
            alt_type: if hft { 2 } else { 1 },
            ..Default::default()
        };
    }
    core.set_document(doc);
    core.set_hangul2024_compat(compat_2024);
    let mut config = serde_json::json!({
        "id":"display", "preserveSourceMetrics":true,
        "substitutions":{(source):"Pretendard-Regular"},
    });
    if explicit {
        config["glyphFallbacks"] = serde_json::json!({"Pretendard-Regular":["HCR Dotum"]});
    }
    core.set_font_environment(Some(
        FontEnvironment::from_json(&config.to_string()).unwrap(),
    ))
    .unwrap();
    core
}

fn resolved(core: &DocumentCore, renderer: &SkiaLayerRenderer) -> String {
    let trace: serde_json::Value = serde_json::from_str(
        &renderer
            .get_font_decision_trace(core, 0, r#"{"maxCharacters":8}"#)
            .unwrap(),
    )
    .unwrap();
    let row = trace["records"]
        .as_array()
        .unwrap()
        .iter()
        .find(|r| r["source"]["character"] == "▪")
        .unwrap();
    row["paint"]["native"]["resolved"].as_str().unwrap().into()
}

#[test]
fn display_only_malgun_square_uses_the_print_supplier_for_ink_only() {
    let core = sample("맑은 고딕", false, false, false);
    let display = renderer(DISPLAY, false);
    let supplied = renderer(DISPLAY, true);
    let control = renderer(SUPPLIER, false);

    assert_eq!(resolved(&core, &display), DISPLAY);
    assert_eq!(resolved(&core, &control), SUPPLIER);
    assert_eq!(resolved(&core, &supplied), SUPPLIER);
    for profile in [RenderProfile::Print, RenderProfile::Screen] {
        let page = core.build_page_layer_tree_with_profile(0, profile).unwrap();
        let expected = control.render_png(&page).unwrap();
        assert_ne!(display.render_png(&page).unwrap(), expected);
        assert_eq!(supplied.render_png(&page).unwrap(), expected);
    }
}

#[test]
fn user_order_other_sources_and_newer_compatibility_keep_the_display_face() {
    let supplied = renderer(DISPLAY, true);
    let mut legacy = sample("맑은 고딕", false, false, false);
    let mut doc = legacy.document().clone();
    doc.provenance.format = rhwp::model::provenance::SourceFormat::Hwp5;
    doc.provenance.hwpx_lineage = false;
    legacy.set_document(doc);
    for core in [
        legacy,
        sample("맑은 고딕", true, false, false),
        sample("맑은 고딕", false, true, false),
        sample("맑은 고딕", false, false, true),
        sample("돋움", false, false, false),
    ] {
        assert_eq!(resolved(&core, &supplied), DISPLAY);
    }
}

#[test]
fn an_explicit_display_program_takes_precedence_over_automatic_ink() {
    let renderer = renderer(DISPLAY, true);
    let mut core = sample("맑은 고딕", false, false, false);
    for query in ["맑은 고딕", "Pretendard-Regular"] {
        let config = serde_json::json!({
            "id":"selected", "preserveSourceMetrics":true,
            "substitutions": {"맑은 고딕": "Pretendard-Regular"},
            "selectedPrograms": {"맑은 고딕": {
                "query":query, "family":"Pretendard-Regular",
                "programId":"a".repeat(64), "openTypeCff":true
            }}
        });
        core.set_font_environment(Some(
            FontEnvironment::from_json(&config.to_string()).unwrap(),
        ))
        .unwrap();
        assert_eq!(resolved(&core, &renderer), DISPLAY, "{query}");
    }
}
