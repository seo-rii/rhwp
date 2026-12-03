//! 관계형·고정형 검사. 스타일별 캐시 결과를 직접 너비 측정값과 대조하고 캐시의 항목 수 상한을 확인한다.
//! 주석 갱신 2026-12-01T03:31:37+09:00. 직전 파일 변경 2026-12-01T00:49:24+09:00 (f51ebb85ba58dcc5f0f7cfb6b46b7eb0cbefdaf9).
//! 한글·라틴·탭을 포함한 합성 문자열에서 서체·크기·탭 폭 및 글꼴 세대가 바뀔 때마다 캐시를 우회한
//! `EmbeddedTextMeasurer` 결과와 비교한다. 서로 다른 두 문서는 단독 편집과 교차 편집 후 커서 간격을 비교한다.
//! 8192개 너비 항목에서 적중은 기록을 보존하고 새 키는 캐시를 교체해야 한다. 근거는
//! `src/renderer/composer/composed_run_widths.inc.rs`다. 합성 폭·캐시 계약의 한컴 PDF 페이지 일치율은 비해당이다.
use rhwp::renderer::composer::ComposedTextRun;
use rhwp::renderer::layout::{EmbeddedTextMeasurer, TextMeasurer};
use rhwp::renderer::supplemental_metrics::{
    MetricBackend, MetricContext, SupplementalMetric, SupplementalMetricStore,
};
use rhwp::renderer::TextStyle;

fn estimate_text_width(text: &str, style: &TextStyle) -> f64 {
    EmbeddedTextMeasurer.estimate_text_width(text, style)
}

include!(concat!(
    env!("CARGO_MANIFEST_DIR"),
    "/src/renderer/composer/composed_run_widths.inc.rs"
));

#[test]
fn same_run_slot_tracks_resolved_font_and_tab_geometry() {
    let run = ComposedTextRun::default();
    let base = TextStyle {
        font_family: "HCR Batang".into(),
        font_size: 20.0,
        default_tab_width: 36.0,
        ..Default::default()
    };
    let larger = TextStyle {
        font_family: "Arial".into(),
        font_size: 35.0,
        ratio: 1.25,
        ..base.clone()
    };
    let new_tab = TextStyle {
        default_tab_width: 149.0,
        ..base.clone()
    };
    let mut cache = ComposedRunWidths::default();
    let text = "한 A\tW";
    let ordinary = estimate_text_width(text, &base);
    assert_ne!(ordinary, estimate_text_width(text, &larger));
    assert_ne!(ordinary, estimate_text_width(text, &new_tab));
    for style in [&base, &base, &larger, &new_tab, &base] {
        assert_eq!(
            cache.measure(&run, text, style.clone()),
            estimate_text_width(text, style)
        );
    }
}

#[test]
fn alternating_styles_and_source_slots_keep_distinct_widths() {
    let run = ComposedTextRun::default();
    // These two source IDs collided in the old fixed set of style slots.
    let other = ComposedTextRun {
        char_style_id: 64,
        ..Default::default()
    };
    let plain = TextStyle {
        font_size: 13.0,
        ..Default::default()
    };
    let larger = TextStyle {
        font_size: 23.0,
        ..plain.clone()
    };
    let mut cache = ComposedRunWidths::default();
    for _ in 0..2 {
        for (run, style) in [(&run, &plain), (&run, &larger), (&other, &plain)] {
            for text in ["한 글", "한글"] {
                assert_eq!(
                    cache.measure(run, text, style.clone()),
                    estimate_text_width(text, style)
                );
            }
        }
    }
    assert_eq!(cache.style_count, 3);
    assert_eq!(cache.width_count, 6);
}

#[test]
fn full_cache_keeps_hits_and_rotates_before_storing_a_miss() {
    let style = TextStyle {
        font_size: 14.0,
        ..Default::default()
    };
    let mut cache = ComposedRunWidths::default();
    let run = ComposedTextRun::default();
    for i in 0..8192 {
        cache.measure(&run, &i.to_string(), style.clone());
    }
    assert_eq!(cache.width_count, 8192);
    assert_eq!(
        cache.measure(&run, "0", style.clone()),
        estimate_text_width("0", &style)
    );
    assert_eq!(cache.width_count, 8192);
    cache.measure(&run, "다음", style.clone());
    assert_eq!(cache.width_count, 1);
    for id in 1..=256 {
        let distinct = ComposedTextRun {
            char_style_id: id,
            ..Default::default()
        };
        cache.measure(&distinct, "다음", style.clone());
    }
    assert_eq!(cache.style_count, 1);
    assert_eq!(cache.width_count, 1);
}

#[test]
fn independent_documents_resolve_the_same_run_against_their_own_styles() {
    fn document(size: u32) -> rhwp::DocumentCore {
        let mut core = rhwp::DocumentCore::new_empty();
        core.create_blank_document_native().unwrap();
        core.insert_text_native(0, 0, 0, "ABC한글").unwrap();
        core.apply_char_format_native(0, 0, 0, 5, &format!(r#"{{"fontSize":{size}}}"#))
            .unwrap();
        core
    }
    fn width(core: &rhwp::DocumentCore) -> f64 {
        let x = |offset| {
            let cursor = core.get_cursor_rect_native(0, 0, offset).unwrap();
            serde_json::from_str::<serde_json::Value>(&cursor).unwrap()["x"]
                .as_f64()
                .unwrap()
        };
        x(5) - x(0)
    }
    fn cycle(core: &mut rhwp::DocumentCore) {
        // Editing between two equally formatted characters preserves the active style.
        core.replace_body_text_local_native(0, 0, 2, 1, "Z")
            .unwrap();
        core.replace_body_text_local_native(0, 0, 2, 1, "C")
            .unwrap();
    }
    let expected = |size| {
        let mut isolated = document(size);
        cycle(&mut isolated);
        width(&isolated)
    };
    let expected_first = expected(1200);
    let expected_second = expected(3300);
    assert!(expected_first < expected_second);
    let mut first = document(1200);
    let mut second = document(3300);
    for _ in 0..2 {
        for (core, expected) in [(&mut first, expected_first), (&mut second, expected_second)] {
            cycle(core);
            assert_eq!(width(core), expected);
        }
    }
}

#[test]
fn prepared_glyph_width_follows_snapshot_deactivation() {
    let context = MetricContext {
        document_generation: 1,
        font_generation: 2,
        backend: MetricBackend::Canvas2d,
    };
    let mut style = TextStyle {
        font_family: "HCR Batang".into(),
        font_size: 20.0,
        ..Default::default()
    };
    let text = "😀";
    let fallback = estimate_text_width(text, &style);
    let measurement = SupplementalMetric::backend_measured(
        &style,
        text,
        "20px test-provider".into(),
        fallback + 11.0,
    )
    .unwrap();
    let mut store = SupplementalMetricStore::new(context);
    store.replace(context, vec![measurement]).unwrap();
    store.bind_style(context, &mut style).unwrap();
    let run = ComposedTextRun::default();
    let mut cache = ComposedRunWidths::default();
    let prepared = cache.measure(&run, text, style.clone());
    assert_ne!(fallback, prepared);
    assert_eq!(prepared, estimate_text_width(text, &style));
    store.reset_context(MetricContext {
        font_generation: 3,
        ..context
    });
    assert_eq!(cache.measure(&run, text, style), fallback);
}
