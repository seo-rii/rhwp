//! 관계형. 갱신 2026-12-20T16:07:59+09:00. 직전 변경 965a7f7adcf0fbea96bc39932ba38f4d4c9ecc5f (2026-12-20T15:19:35+09:00).
//! 굵은 서식의 긍정 대조에는 두 기호의 윤곽과 굵은 속성을 확인한 저장소 글꼴을 명시한다.
//! 보통만 공급한 경우의 대체도 비교한다. 합성 입력이므로 독립 한컴 인쇄본은 없다.
//! 관계형. 갱신 2026-12-20T15:18:16+09:00. 직전 변경 f62ef9d46710030cf1ca83da9e7e35a146b9f413 (2026-12-20T14:23:28+09:00).
//! 합성한 굵은 서식에서도 원본 이름으로 두 기호의 공급자를 찾는지 확인한다.
//! 합성 입력은 한컴 인쇄본이 없어 전쪽 일치율이나 위치를 단언하지 않는다.
//! 관계형. 갱신 2026-12-20T13:42:31+09:00. 직전 변경 0d715419c660f5d00db1e6fde000d0a544ed414b (2026-12-20T10:35:31+09:00).
//! 합성한 슬롯별 프로그램 지정의 우선순위와 U+2027의 측정·그리기 후보가 일치하는지 검사한다.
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
    symbol_sample(source, compat_2024, explicit, hft, "▪")
}

fn symbol_sample(
    source: &str,
    compat_2024: bool,
    explicit: bool,
    hft: bool,
    symbol: &str,
) -> DocumentCore {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, symbol).unwrap();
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
    observed(core, renderer, "▪")["paint"]["native"]["resolved"]
        .as_str()
        .unwrap()
        .into()
}

fn observed(core: &DocumentCore, renderer: &SkiaLayerRenderer, symbol: &str) -> serde_json::Value {
    let trace: serde_json::Value = serde_json::from_str(
        &renderer
            .get_font_decision_trace(core, 0, r#"{"maxCharacters":8}"#)
            .unwrap(),
    )
    .unwrap();
    trace["records"]
        .as_array()
        .unwrap()
        .iter()
        .find(|r| r["source"]["character"] == symbol)
        .unwrap()
        .clone()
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

#[test]
fn a_scoped_program_does_not_need_a_query_to_preserve_the_display_choice() {
    let supplied = renderer(DISPLAY, true);
    for symbol in ["▪", "‧"] {
        let mut core = symbol_sample("맑은 고딕", false, false, false, symbol);
        let record = observed(&core, &supplied, symbol);
        let slot = record["document"]["languageSlot"].as_u64().unwrap() as usize;
        let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        let font = core.document().doc_info.char_shapes[id].font_ids[slot];
        for query in [Some("Pretendard-Regular"), None] {
            let mut choice = serde_json::json!({
                "languageSlot":slot, "fontId":font, "source":"맑은 고딕",
                "target":"Pretendard-Regular", "programId":"scoped-regular"
            });
            if let Some(name) = query {
                choice["query"] = name.into();
            }
            let config = serde_json::json!({
                "id":"scoped", "preserveSourceMetrics":true, "substitutions":{},
                "documentSubstitutions":[choice]
            });
            core.set_font_environment(Some(
                FontEnvironment::from_json(&config.to_string()).unwrap(),
            ))
            .unwrap();
            let row = observed(&core, &supplied, symbol);
            if symbol == "▪" {
                assert_eq!(row["paint"]["native"]["resolved"], DISPLAY, "{query:?}");
            } else {
                assert_ne!(
                    row["layoutMetric"]["aliasResolvedFace"], "HCR Dotum",
                    "{query:?}"
                );
            }
        }
    }
}

#[test]
fn point_observer_starts_with_the_measured_paint_family() {
    let core = symbol_sample("맑은 고딕", false, false, false, "‧");
    for supplied in [false, true] {
        let face = renderer(DISPLAY, supplied);
        let record = observed(&core, &face, "‧");
        let metric = &record["layoutMetric"];
        assert_eq!(metric["aliasResolvedFace"], "HCR Dotum", "{metric}");
        let paint = &record["paint"]["native"];
        // 실제 파일이 없거나 글리프가 없을 때는 이 사다리의 다음 후보로 넘어간다.
        assert_eq!(
            paint["candidates"][0], metric["aliasResolvedFace"],
            "{paint}"
        );
    }
}

#[test]
fn bold_decoration_uses_the_declared_malgun_symbol_supplier() {
    // 보통 글꼴만 제공한 경우와 실제 굵은 글리프를 제공한 경우를 분리한다.
    let regular_only = renderer(DISPLAY, true);
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
    let ink = std::fs::read(
        root.join("vendor/rhwp-pdf-import-backend/src/fonts/assets/DejaVuSans-Bold.ttf"),
    )
    .unwrap();
    let bold_face = ttf_parser::Face::parse(&ink, 0).unwrap();
    assert!(bold_face.is_bold());
    for c in ['▪', '‧'] {
        let glyph = bold_face.glyph_index(c).unwrap();
        assert!(bold_face.glyph_bounding_box(glyph).is_some());
    }
    let display = std::fs::read(root.join("ttfs/opensource/NotoSansSymbols2-Regular.ttf")).unwrap();
    let supplied = SkiaLayerRenderer::new()
        .try_with_font_data(&[display, ink])
        .unwrap()
        .with_font_family_alias("Pretendard-Regular", DISPLAY)
        .unwrap()
        .with_font_family_alias("HCR Dotum", "DejaVu Sans")
        .unwrap();
    for symbol in ["▪", "‧"] {
        let mut core = symbol_sample("맑은 고딕", false, false, false, symbol);
        let env = core.font_environment().cloned();
        let mut bold = core.document().clone();
        for shape in &mut bold.doc_info.char_shapes {
            shape.bold = true;
        }
        core.set_document(bold);
        core.set_font_environment(env).unwrap();
        let record = observed(&core, &supplied, symbol);
        assert_eq!(record["document"]["face"], "맑은 고딕");
        let id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        assert!(core.document().doc_info.char_shapes[id].bold);
        assert_eq!(
            record["paint"]["native"]["resolved"], "DejaVu Sans",
            "{record}"
        );
        if symbol == "▪" {
            assert_eq!(resolved(&core, &regular_only), DISPLAY);
        } else {
            assert_eq!(record["layoutMetric"]["aliasResolvedFace"], "HCR Dotum");
            assert_eq!(record["paint"]["native"]["candidates"][0], "HCR Dotum");
        }
    }
}
