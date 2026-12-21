//! 관계형·고정형 검사. 그림문자 대체 전진폭과 가운데 정렬 및 집·축구공 기호의 글꼴 단위 폭.
//! 주석 갱신 2026-12-21T11:29:02+09:00. 직전 파일 커밋 2026-12-20T09:05:34+09:00 (9013b756472be8f7562ac31e36f546c68f95a875).
//! 이전 단독 수정본의 측정 완료일(KST) Native 2026-12-13, fresh WASM 2026-12-13.
//! PDFium 96 DPI 인쇄 비교. 색상 경계 보정 전 2px 실루엣 raw (`silhouette_raw_match_percent`).
//! `regional-school-symbol.hwpx` (`moe-regional-education-brief-2026` 원본 9쪽 발췌), 한컴 2020 Print 기준, 2022 호환.
//! 1쪽 Native 92.39309% / fresh WASM 92.35417%.
//! 전 1쪽 최저 Native 92.39309% / fresh WASM 92.35417%.
//! 당시 근거 `38f82efd994:mydocs/pr/assets/institution-095/metrics.json` 및 같은 폴더의 `native.tsv`, `wasm.tsv`, `images/regional-school-symbol/`.
//! 시각 수치는 원본 9쪽의 세 셀을 남긴 발췌본의 결과다. 합성 그림문자의 가운데 정렬은 별도로 검사한다.
//! 한컴 2020 Print의 한 학교의 세 셀 발췌와 원본 9쪽에 공통으로 나타난 단색 그림문자 전진.
//! 실제 공급한 프로그램의 전진과 인쇄용 대체 전진을 구분한다.
use rhwp::{
    renderer::{
        font_environment::FontEnvironment,
        font_metrics_data::find_metric,
        layout::{EmbeddedTextMeasurer, TextMeasurer},
        native_pua_fonts::NativePuaFonts,
        TextStyle,
    },
    DocumentCore,
};

#[test]
fn print_pictograph_metric_keeps_the_house_advance_after_display_substitution() {
    let bytes = include_bytes!("../fixtures/institution-rendering/regional-school-symbol.hwpx");
    // 한컴 Print의 SegoeUIEmoji CID 3과 기존 프로그램 표의 hmtx가 일치한다.
    let metric = find_metric("Segoe UI Emoji", false, false).unwrap().metric;
    assert_eq!((metric.get_width('🏠'), metric.em_size), (Some(2525), 2048));
    let mut core = DocumentCore::from_bytes(bytes).unwrap();
    core.set_hangul2024_compat(false);
    let environment = FontEnvironment::from_json(
        r#"{
        "id":"display", "preserveSourceMetrics":true,
        "substitutions":{"+mn-ea":"NotoSansKR-Regular"},
        "glyphFallbacks":{"NotoSansKR-Regular":["HCR Batang"]}
    }"#,
    )
    .unwrap();
    for env in [None, Some(environment)] {
        core.set_font_environment(env).unwrap();
        let trace: serde_json::Value = serde_json::from_str(
            &core
                .get_font_decision_trace_native(0, r#"{"maxCharacters":64}"#)
                .unwrap(),
        )
        .unwrap();
        let record = trace["records"]
            .as_array()
            .unwrap()
            .iter()
            .find(|r| r["source"]["character"] == "🏠")
            .unwrap();
        assert_eq!(record["document"]["face"], "+mn-ea");
        let shape_id = record["source"]["charShapeId"].as_u64().unwrap() as usize;
        let size = f64::from(core.document().doc_info.char_shapes[shape_id].base_size);
        let layout = &record["layoutMetric"];
        assert_eq!(layout["widthSource"], "declaredGlyphFallbackMetric");
        let actual = layout["finalAdvanceHwpunit"].as_f64().unwrap();
        // 인쇄 장치 한 눈금은 4 HWPUNIT이다.
        assert!((actual - size * 2525.0 / 2048.0).abs() <= 4.0);
    }
}

#[test]
fn print_pictograph_metric_defers_to_an_actual_truetype_supplier() {
    let style = TextStyle {
        font_family: "Pretendard-Regular".into(),
        metric_font_family: Some("맑은 고딕".into()),
        source_font_is_ttf: true,
        font_size: 25.0 * 96.0 / 72.0,
        ..Default::default()
    };
    let measure = |s: &TextStyle| EmbeddedTextMeasurer.compute_char_positions("🏫", s)[1];
    // 한컴 Print 원본의 SegoeUIEmoji CID 4.
    assert!((measure(&style) - style.font_size * 2741.0 / 2048.0).abs() <= 96.0 / 1800.0);
    let program = include_bytes!("../fixtures/fonts/last-resort/LastResortHE-Regular.ttf");
    let face = ttf_parser::Face::parse(program, 0).unwrap();
    let glyph = face.glyph_index('🏫').unwrap();
    let em = f64::from(face.glyph_hor_advance(glyph).unwrap()) / f64::from(face.units_per_em());
    let mut fonts = NativePuaFonts::default();
    fonts
        .register_otf_for_source(&style.font_family, false, false, true, program, 0)
        .unwrap();
    let supplied = TextStyle {
        native_otf_metrics: fonts.get_otf_for_source(&style.font_family, false, false, true),
        ..style
    };
    assert!((measure(&supplied) - supplied.font_size * em).abs() <= 96.0 / 1800.0);
}

#[test]
fn print_keeps_the_verified_soccer_ball_advance_for_the_theme_symbol_slot() {
    // 한컴 2020 Print의 원본과 발췌에서 SegoeUIEmoji CID 9의 hmtx가 일치한다.
    let metric = find_metric("Segoe UI Emoji", false, false).unwrap().metric;
    assert_eq!((metric.get_width('⚽'), metric.em_size), (Some(2812), 2048));
    let measure = |style: &TextStyle| EmbeddedTextMeasurer.compute_char_positions("⚽", style)[1];
    for family in ["+mn-ea,한컴바탕", "NotoSansKR-Regular,HCR Batang,한컴바탕"] {
        let style = TextStyle {
            font_family: family.into(),
            source_font_is_ttf: true,
            font_size: 40.0 * 96.0 / 72.0,
            ..Default::default()
        };
        let em = style.font_size;
        assert!((measure(&style) - em * 2812.0 / 2048.0).abs() <= 96.0 / 1800.0);

        // 명시한 프로그램의 자연 전진을 요청하면 인쇄용 표로 덮어쓰지 않는다.
        let natural = TextStyle {
            natural_program_metrics: true,
            ..style
        };
        assert!((measure(&natural) - em).abs() <= 96.0 / 1800.0);
    }
}

// 동일한 한컴 2020 Print의 축구공과 집은 기본·보충 평면에 걸친 예다.
// 공개 프로그램을 좁은 표시 대체로 직접 공급해 OS별 글꼴에 의존하지 않는다.
#[cfg(all(feature = "native-skia", not(target_arch = "wasm32")))]
#[test]
fn print_keeps_the_narrow_display_pictograph_centered_without_stretching() {
    use rhwp::{
        paint::{LayerNode, PageLayerTree, PaintOp},
        renderer::{
            render_tree::{BoundingBox, TextRunNode},
            skia::SkiaLayerRenderer,
        },
    };

    let bytes = include_bytes!("../../ttfs/opensource/NotoSansSymbols2-Regular.ttf");
    let font = ttf_parser::Face::parse(bytes, 0).unwrap();
    let renderer = SkiaLayerRenderer::new()
        .try_with_font_data(&[bytes.to_vec()])
        .unwrap()
        .with_font_family_alias("한컴바탕", "Noto Sans Symbols2")
        .unwrap();
    let paint = |text: &str, style: TextStyle, advance: f64| {
        let em = style.font_size;
        let bounds = BoundingBox::new(0.0, 0.0, 2.0 * em, 2.0 * em);
        let run = TextRunNode {
            text: text.into(),
            style,
            char_shape_id: None,
            para_shape_id: None,
            section_index: None,
            para_index: None,
            char_start: None,
            cell_context: None,
            is_para_end: false,
            is_line_break_end: false,
            rotation: 0.0,
            is_vertical: false,
            char_overlap: None,
            border_fill_id: 0,
            baseline: em,
            field_marker: Default::default(),
            layout_positions: Some(vec![0.0, advance]),
            display_text: None,
        };
        let tree = PageLayerTree::new(
            bounds.width,
            bounds.height,
            LayerNode::leaf(bounds, None, vec![PaintOp::text_run(bounds, run)]),
        );
        let result = renderer
            .render_raster_with_options(&tree, Default::default())
            .unwrap();
        let image = image::load_from_memory(&result.bytes).unwrap().to_rgba8();
        let mut columns = (0..image.width())
            .filter(|&x| (0..image.height()).any(|y| image.get_pixel(x, y)[3] > 32));
        (
            f64::from(columns.next().unwrap()),
            f64::from(columns.next_back().unwrap() + 1),
        )
    };

    for ch in ['⚽', '🏠'] {
        let text = ch.to_string();
        let style = TextStyle {
            font_family: "+mn-ea,한컴바탕".into(),
            source_font_is_ttf: true,
            font_size: 40.0 * 96.0 / 72.0,
            ..Default::default()
        };
        let advance = EmbeddedTextMeasurer.compute_char_positions(&text, &style)[1];
        let glyph = font.glyph_index(ch).unwrap();
        let scale = style.font_size / f64::from(font.units_per_em());
        let display = scale * f64::from(font.glyph_hor_advance(glyph).unwrap());
        let dx = (advance - display) / 2.0;
        assert!(dx > 1.0);

        // 같은 글꼴과 칸 폭을 유지하고 자연 전진을 요청한 대조군은 이동하지 않는다.
        let natural = TextStyle {
            natural_program_metrics: true,
            ..style.clone()
        };
        let (left, right) = paint(&text, natural, advance);
        let (start, end) = paint(&text, style.clone(), advance);
        assert!((start - left - dx).abs() <= 1.0, "{ch} left");
        assert!((end - right - dx).abs() <= 1.0, "{ch} right");

        // 배분으로 추가된 원점 간격을 잉크 맞춤에 포함하지 않는다.
        let gap = style.font_size / 4.0;
        assert_eq!(paint(&text, style.clone(), advance + gap), (left, right));
        let spaced = TextStyle {
            extra_char_spacing: gap,
            ..style
        };
        assert_eq!(paint(&text, spaced, advance + gap), (start, end));
    }
}

#[test]
fn theme_font_references_keep_source_metrics_when_a_substitute_is_available() {
    let doc = DocumentCore::from_bytes(include_bytes!(
        "../fixtures/institution-rendering/regional-school-symbol.hwpx"
    ))
    .unwrap();
    let programs = serde_json::json!([
        {"query":"한컴바탕", "family":"Haansoft Batang", "programId":"01".repeat(32), "trueType":true},
        {"query":"함초롬바탕", "family":"HCR Batang", "programId":"02".repeat(32), "trueType":true}
    ])
    .to_string();
    // 원본의 테마 이름만 바꾼다. 같은 접두사가 붙은 일반 서체에는
    // #9707의 누락된 TrueType 글꼴에 대한 조판 규칙을 그대로 적용한다.
    for source in [
        "+mn-ea",
        "+mj-ea",
        "+mn-lt",
        "+mj-lt",
        "+mn-cs",
        "+mj-cs",
        "+mn-ea-local",
    ] {
        let mut info = doc.document().doc_info.clone();
        for font in info.font_faces.iter_mut().flatten() {
            if font.name == "+mn-ea" {
                font.name = source.to_owned();
            }
        }
        let environment = FontEnvironment::from_available_programs(&info, &programs)
            .unwrap()
            .unwrap();
        let env = serde_json::to_value(environment).unwrap();
        assert!(
            env["substitutions"].get(source).is_some()
                || env["documentSubstitutions"]
                    .as_array()
                    .is_some_and(|entries| {
                        entries.iter().any(|entry| entry["source"] == source)
                    }),
            "대체 프로그램 선택 {source}"
        );
        let natural = env["replaceSourceMetricsFor"]
            .as_array()
            .is_some_and(|faces| faces.iter().any(|face| face == source));
        assert_eq!(natural, source == "+mn-ea-local", "자연 전진 {source}");
    }
}
