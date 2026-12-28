//! 관계형. 한컴바탕 대체가 선언된 반각 가운뎃점의 잉크 소유와 검색 원문을 대조한다.
//! 2026-12-20T07:33:59+09:00 갱신. 이전 주석은 397fad8991b (2026-12-20T07:14:12+09:00), 07:10:54 작성.
//! 합성 글꼴 조합의 관계만 검사하므로 Native·WASM raw 비교는 해당하지 않는다.
//! 독립 근거는 pdf/2025 행정업무운영 편람(최종)-hwpx-kopub-2024.pdf 258쪽의
//! Haansoft Batang 글리프 5다. 반각 전진의 중심과 굵기별 크기를 절대 페이지 좌표와 구분한다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{
    model::style::{Font, SubstFont},
    renderer::font_environment::FontEnvironment,
    DocumentCore,
};

fn document(primary: &str, substitute: &str, kind: u8, embedded: bool, bold: bool) -> DocumentCore {
    let mut core = DocumentCore::from_bytes(include_bytes!("../../saved/blank2010.hwp")).unwrap();
    let mut doc = core.document().clone();
    for font in doc.doc_info.font_faces.iter_mut().flatten() {
        *font = Font {
            name: primary.into(),
            alt_type: 1,
            subst_font: Some(SubstFont {
                face: substitute.into(),
                font_type: kind,
                is_embedded: embedded,
                ..Default::default()
            }),
            ..Default::default()
        };
    }
    for style in &mut doc.doc_info.char_shapes {
        style.bold = bold;
        style.font_ids = [0; 7];
    }
    core.set_document(doc);
    core.set_hangul2024_compat(true);
    if !primary.contains(',') {
        let config = serde_json::json!({
            "id": "point-coverage",
            "preserveSourceMetrics": true,
            "substitutions": {},
            "documentGlyphFallbacks": [{
                "source": primary,
                "languageSlot": 5,
                "fontId": 0,
                "faces": ["HCRBatang"],
            }]
        });
        let environment = FontEnvironment::from_json(&config.to_string()).unwrap();
        core.set_font_environment(Some(environment)).unwrap();
    }
    core.insert_text_native(0, 0, 0, "가･나").unwrap();
    core
}

#[test]
fn halfwidth_point_requires_the_recorded_substitute_and_keeps_the_original_text() {
    let primary = "KoPub돋움체 Light";
    for (face, substitute, kind, embedded, owns_ink) in [
        (primary, "다른 글꼴", 1, false, false),
        (primary, "한컴바탕", 2, false, false),
        (primary, "한컴바탕", 1, true, false),
        ("KoPub돋움체 Light,한컴바탕", "다른 글꼴", 1, false, false),
        ("KoPubWorld돋움체 Light", "한컴바탕", 1, false, false),
        (primary, "한컴바탕", 1, false, true),
        ("KoPubDotumLight", "Haansoft Batang", 1, false, true),
    ] {
        for bold in [false, true] {
            let core = document(face, substitute, kind, embedded, bold);
            let svg = core.render_page_svg_native(0).unwrap();
            assert_eq!(svg.matches('･').count(), 1);
            assert_eq!(
                svg.contains("<ellipse "),
                owns_ink,
                "{face} {substitute} {kind} {embedded} {bold}"
            );
        }
    }
}

#[test]
fn a_supplied_primary_only_yields_the_point_to_the_recorded_fallback_on_a_cmap_miss() {
    use rhwp::renderer::{
        native_pua_fonts::NativePuaFonts,
        render_tree::{RenderNode, RenderNodeType},
        svg::SvgRenderer,
        Renderer, TextStyle,
    };

    fn point_style(node: &RenderNode) -> Option<&TextStyle> {
        if let RenderNodeType::TextRun(run) = &node.node_type {
            if run.text == "･" {
                return Some(&run.style);
            }
        }
        node.children.iter().find_map(point_style)
    }

    // 동일한 스타일에 U+FF65의 유무가 다른 프로그램을 주입한다.
    // 설치된 폰트에 의존하지 않고 실제 cmap 판정 전후의 잉크 소유를 비교한다.
    let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
    for bold in [false, true] {
        let doc = document("KoPub돋움체 Light", "한컴바탕", 1, false, bold);
        let page = doc.build_page_render_tree(0).unwrap();
        for (path, has_glyph) in [
            ("tests/fixtures/fonts/RHWPHostFixture-Regular.ttf", false),
            ("ttfs/opensource/NotoSansKR-ExtraLight.ttf", true),
        ] {
            let mut style = point_style(&page.root).unwrap().clone();
            let mut fonts = NativePuaFonts::default();
            let bytes = std::fs::read(root.join(path)).unwrap();
            fonts
                .register_otf_for_source("test", bold, false, true, &bytes, 0)
                .unwrap();
            let metrics = fonts.get_otf_for_source("test", bold, false, true).unwrap();
            assert_eq!(metrics.has_glyph('･'), has_glyph);
            style.source_font_is_ttf = true;
            style.native_otf_metrics = Some(metrics);
            let mut renderer = SvgRenderer::new();
            renderer.draw_text_positioned("･", 100.0, 100.0, &style, None);
            let svg = renderer.output();
            assert_eq!(svg.matches('･').count(), 1);
            assert_eq!(
                svg.contains("<ellipse "),
                !has_glyph,
                "{path} bold={bold}: {svg}"
            );
        }
    }
}

#[cfg(all(feature = "native-skia", feature = "pdf-import"))]
#[test]
fn halfwidth_point_stays_searchable_as_the_source_character_in_direct_pdf() {
    for bold in [false, true] {
        let doc = document("KoPub돋움체 Light", "한컴바탕", 1, false, bold);
        let mut options = rhwp::renderer::pdf::DirectPdfExportOptions::default();
        options.font_paths.push(
            std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("ttfs/opensource/NotoSansKR-ExtraLight.ttf"),
        );
        let data = doc
            .render_pages_pdf_direct_native_with_options(&[0], &options)
            .unwrap();
        let pdf = pdf_oxide::PdfDocument::from_bytes_with_limits(data, Default::default()).unwrap();
        let raw = pdf.extract_text(0).unwrap();
        assert_eq!(raw.matches('･').count(), 1, "{raw}");
        assert!(!raw.contains('·'), "{raw}");
    }
}
