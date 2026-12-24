//! 관계형 · #10279. 쪽 트리의 재생과 완성된 타일 수를 별도로 대조한다.
//! 주석 갱신 2026-12-24. 합성 문서, 시간 임계값 없음.
#![cfg(all(feature = "native-skia", not(target_arch = "wasm32")))]

use rhwp::native_host::NativeDocumentSession;
use rhwp::renderer::raster_pixels::RasterRegion;
use rhwp::DocumentCore;

fn sample() -> NativeDocumentSession {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, "한글 문서의 페이지 타일")
        .unwrap();
    NativeDocumentSession::from_core(core)
}

fn pages_of_bold_text(pages: u32) -> NativeDocumentSession {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    for page in 0..pages as usize {
        core.insert_text_native(0, page, 0, "쪽마다 따로 기록하는 굵은 글자")
            .unwrap();
        core.apply_char_format_native(0, page, 0, 17, r#"{"bold":true}"#)
            .unwrap();
        if page + 1 < pages as usize {
            core.insert_page_break_native(0, page, 17).unwrap();
        }
    }
    assert_eq!(core.page_count(), pages);
    NativeDocumentSession::from_core(core)
}

fn window() -> RasterRegion {
    RasterRegion {
        x: 0.,
        y: 0.,
        width: 768.,
        height: 960.,
    }
}

#[test]
fn four_cold_tiles_use_one_tree_replay_and_warm_tiles_use_none() {
    let session = sample();
    let first = session.render_tiled_region(0, window(), 1.).unwrap();
    let cold = session.region_cache_stats();
    assert_eq!((cold.tile_tree_replays, cold.tile_replays), (1, 4));
    let second = session.render_tiled_region(0, window(), 1.).unwrap();
    assert!(first.pixels.bytes == second.pixels.bytes);
    let warm = session.region_cache_stats();
    assert_eq!(warm.tile_hits, 4);
    assert_eq!(warm.tile_tree_replays, cold.tile_tree_replays);
    assert_eq!(warm.tile_replays, cold.tile_replays);
}

#[test]
fn neighboring_requests_reuse_the_recording_until_clear_or_pressure() {
    let session = sample();
    let small = RasterRegion {
        width: 10.,
        height: 10.,
        ..window()
    };
    session.render_tiled_region(0, small, 1.).unwrap();
    let first = session.region_cache_stats();
    assert_eq!(first.tile_tree_replays, 1);
    assert!(first.picture_retained_bytes > 0);
    session
        .render_tiled_region(0, RasterRegion { x: 600., ..small }, 1.)
        .unwrap();
    let next = session.region_cache_stats();
    assert_eq!(
        (next.picture_hits, next.tile_tree_replays, next.tile_replays),
        (1, 1, 2)
    );
    assert!(
        next.retained_bytes + next.picture_retained_bytes
            <= rhwp::native_host::region_cache::DEFAULT_REGION_CACHE_BYTES
    );
    session.clear_caches();
    assert_eq!(session.region_cache_stats().picture_retained_bytes, 0);
    session
        .set_region_cache_limit(first.retained_bytes)
        .unwrap();
    session.render_tiled_region(0, small, 1.).unwrap();
    let limited = session.region_cache_stats();
    assert_eq!(limited.picture_retained_bytes, 0);
    assert_eq!(limited.tile_entries, 1);
    session.set_region_cache_limit(0).unwrap();
    session.render_tiled_region(0, window(), 1.).unwrap();
    let off = session.region_cache_stats();
    assert_eq!((off.retained_bytes, off.picture_retained_bytes), (0, 0));
    assert_eq!(off.tile_tree_replays, limited.tile_tree_replays + 1);
}

/// 앱처럼 표본 여백을 둔 타일 하나씩을 쪽 전체에 걸쳐 요청한다.
fn display_tiles(scale: f64) -> Vec<RasterRegion> {
    let step = 512. / scale;
    (0..(1100. / step) as usize)
        .flat_map(|row| (0..(780. / step) as usize).map(move |column| (column, row)))
        .map(|(column, row)| RasterRegion {
            x: column as f64 * step,
            y: row as f64 * step,
            width: step,
            height: step,
        })
        .collect()
}

#[test]
fn a_full_pixel_cache_keeps_the_recording_of_the_page_being_filled() {
    let session = pages_of_bold_text(1);
    let direct = pages_of_bold_text(1);
    direct.set_region_cache_limit(0).unwrap();
    // 한도를 온전한 타일 네 개에 꼭 맞춰, 기록이 남는 자리에 우연히 들어가지 못하게 한다.
    let probe = display_tiles(3.)[0];
    session
        .render_display_tile_cancellable(0, probe, 3., 2, || true)
        .unwrap();
    let limit = 4 * session.region_cache_stats().retained_bytes;
    session.set_region_cache_limit(limit).unwrap();
    let recorded = session.region_cache_stats().tile_tree_replays;
    // 굵은 글자는 배율마다 따로 기록되므로 확대할 때 한 번만 다시 기록해야 한다.
    for (index, scale) in [3., 3.75].into_iter().enumerate() {
        let tiles = display_tiles(scale);
        for tile in &tiles {
            let frame = session
                .render_display_tile_cancellable(0, *tile, scale, 2, || true)
                .unwrap()
                .unwrap();
            let expected = direct
                .render_display_tile_cancellable(0, *tile, scale, 2, || true)
                .unwrap()
                .unwrap();
            assert!(frame.pixels.bytes == expected.pixels.bytes, "{tile:?}");
            let stats = session.region_cache_stats();
            assert!(stats.retained_bytes + stats.picture_retained_bytes <= limit);
        }
        let stats = session.region_cache_stats();
        assert!(stats.tile_evictions > 0, "the request must overflow");
        assert_eq!(stats.tile_tree_replays - recorded, index as u64 + 1);
        assert!(stats.picture_retained_bytes > 0);
    }
}

#[test]
fn pages_shown_together_are_each_recorded_once() {
    let pages = 4;
    let session = pages_of_bold_text(pages);
    let tiles = display_tiles(2.);
    for tile in &tiles {
        for page in 0..pages {
            session
                .render_display_tile_cancellable(page, *tile, 2., 2, || true)
                .unwrap();
        }
    }
    let stats = session.region_cache_stats();
    assert!(stats.tile_evictions > 0, "the request must overflow");
    assert_eq!(stats.tile_tree_replays, u64::from(pages));
    assert_eq!(
        stats.picture_hits,
        (tiles.len() as u64 - 1) * u64::from(pages)
    );
}

#[test]
fn speculative_neighbor_is_not_admitted_after_cancel() {
    let session = sample();
    let mut polls = 0;
    let frame = session
        .render_tiled_region_cancellable(0, window(), 1., || {
            polls += 1;
            polls < 3
        })
        .unwrap();
    assert!(frame.is_none());
    let partial = session.region_cache_stats();
    assert_eq!(partial.tile_entries, 1);
    assert_eq!(partial.tile_replays, 1);
    assert_eq!(partial.tile_tree_replays, 1);
    let frame = session.render_tiled_region(0, window(), 1.).unwrap();
    let complete = session.region_cache_stats();
    assert_eq!(complete.tile_hits, 1);
    assert_eq!(complete.tile_replays, 4);
    assert_eq!(complete.tile_tree_replays, 1);
    assert!(complete.parallel_tile_pairs <= 2);
    let reference = sample().render_tiled_region(0, window(), 1.).unwrap();
    assert!(frame.pixels.bytes == reference.pixels.bytes);
    eprintln!(
        "speculative tile pairs before and after retry: {} -> {}",
        partial.parallel_tile_pairs, complete.parallel_tile_pairs
    );
}

#[test]
fn plain_text_picture_survives_zoom_and_preserves_direct_pixels() {
    use rhwp::paint::RenderProfile;
    use rhwp::renderer::layer_renderer::RasterRenderOptions;
    use rhwp::renderer::skia::SkiaLayerRenderer;

    let session = sample();
    let tree = session
        .document()
        .build_page_layer_tree_shared_with_profile(0, RenderProfile::Screen)
        .unwrap();
    let direct = SkiaLayerRenderer::new();
    for scale in [1.25, 0.75, 1.] {
        let frame = session.render_tiled_region(0, window(), scale).unwrap();
        let expected = direct
            .render_tiled_region_pixels_with_options(
                &tree,
                window(),
                RasterRenderOptions {
                    scale,
                    transparent: false,
                    ..Default::default()
                },
            )
            .unwrap();
        assert!(expected.pixels.bytes == frame.pixels.bytes, "zoom {scale}");
        assert_eq!(session.region_cache_stats().tile_tree_replays, 1);
    }
}

#[test]
fn preview_returns_only_a_fully_cached_lower_grid() {
    let session = sample();
    let small = RasterRegion {
        width: 32.,
        height: 32.,
        ..window()
    };
    assert!(session
        .cached_tiled_preview(0, window(), 2.)
        .unwrap()
        .is_none());
    let lower = session.render_tiled_region(0, window(), 0.5).unwrap();
    let higher = session.render_tiled_region(0, small, 1.).unwrap();
    let before = session.region_cache_stats();
    for (region, scale, reference) in [(window(), 0.5, lower), (small, 1., higher)] {
        let (actual, preview) = session
            .cached_tiled_preview(0, region, 2.)
            .unwrap()
            .unwrap();
        assert_eq!(actual, scale);
        assert_eq!(preview.revision, reference.revision);
        assert_eq!(preview.font_generation, reference.font_generation);
        assert!(preview.pixels.bytes == reference.pixels.bytes);
    }
    assert!(session
        .cached_tiled_preview(0, small, 0.5)
        .unwrap()
        .is_none());
    let after = session.region_cache_stats();
    assert_eq!(before.tile_replays, after.tile_replays);
    assert_eq!(before.tile_tree_replays, after.tile_tree_replays);
    session.clear_caches();
    assert!(session
        .cached_tiled_preview(0, small, 2.)
        .unwrap()
        .is_none());
}
