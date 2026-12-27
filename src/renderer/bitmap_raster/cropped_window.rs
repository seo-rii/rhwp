// 원본 창의 면적 기여와 전체/부분 bitmap 공용 캐시. 출력 backend에 의존하지 않는다.
use std::{
    cell::RefCell,
    collections::HashMap,
    hash::{Hash, Hasher},
    io::Cursor,
    sync::Arc,
};
pub(super) const MAX_PIXELS: u64 = 67_108_864;
pub(super) const CACHE_BYTES: usize = 16 * 1024 * 1024;
pub(super) const CACHE_ENTRIES: usize = 64;
#[derive(Hash, PartialEq, Eq)]
pub(super) struct CacheKey {
    pub(super) source_hash: u64,
    pub(super) source_len: usize,
    pub(super) width: u32,
    pub(super) height: u32,
    pub(super) print: bool,
    pub(super) device_rect: [u64; 4],
    pub(super) source_window: Option<[u64; 4]>,
    pub(super) linear_reduction: bool,
}

#[derive(Default)]
pub(super) struct RasterCache {
    pub(super) entries: HashMap<CacheKey, Arc<Vec<u8>>>,
    pub(super) bytes: usize,
}

thread_local! {
    pub(super) static CACHE: RefCell<RasterCache> = RefCell::new(RasterCache::default());
}

pub(super) fn prepare(
    bytes: &[u8],
    width: u32,
    height: u32,
    device_rect: [f64; 4],
    source_window: [f64; 4],
    linear_reduction: bool,
) -> Option<Arc<Vec<u8>>> {
    let [sx, sy, sw, sh] = source_window;
    if width == 0
        || height == 0
        || u64::from(width) * u64::from(height) > MAX_PIXELS
        || !source_window
            .into_iter()
            .chain(device_rect)
            .all(f64::is_finite)
        || sx < 0.0
        || sy < 0.0
        || sw <= 0.0
        || sh <= 0.0
    {
        return None;
    }
    let dimensions = image::ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .ok()?
        .into_dimensions()
        .ok()?;
    if u64::from(dimensions.0) * u64::from(dimensions.1) > MAX_PIXELS
        || sx + sw > f64::from(dimensions.0)
        || sy + sh > f64::from(dimensions.1)
    {
        return None;
    }
    let mut hash = std::collections::hash_map::DefaultHasher::new();
    bytes.hash(&mut hash);
    let key = CacheKey {
        source_hash: hash.finish(),
        source_len: bytes.len(),
        width,
        height,
        print: true,
        device_rect: device_rect.map(f64::to_bits),
        source_window: Some(source_window.map(f64::to_bits)),
        linear_reduction,
    };
    let cached = CACHE.with(|cache| cache.borrow().entries.get(&key).cloned());
    let png = match cached {
        Some(png) => png,
        None => {
            let mut reader = image::ImageReader::new(Cursor::new(bytes))
                .with_guessed_format()
                .ok()?;
            let mut limits = image::Limits::default();
            limits.max_alloc = Some(MAX_PIXELS * 4);
            reader.limits(limits);
            let source = reader.decode().ok()?;
            if source.color().has_alpha() && source.to_rgba8().pixels().any(|p| p[3] != 255) {
                return None;
            }
            let rgb = source.to_rgb8();
            let result = if linear_reduction {
                linear_window_downsample(&rgb, width, height, device_rect, source_window)?
            } else {
                opaque_window_downsample(&rgb, width, height, source_window)
            };
            let mut output = Cursor::new(Vec::new());
            image::DynamicImage::ImageRgb8(result)
                .write_to(&mut output, image::ImageFormat::Png)
                .ok()?;
            let png = Arc::new(output.into_inner());
            if png.len() <= CACHE_BYTES {
                CACHE.with(|cache| {
                    let mut cache = cache.borrow_mut();
                    if cache.entries.len() >= CACHE_ENTRIES || cache.bytes + png.len() > CACHE_BYTES
                    {
                        cache.entries.clear();
                        cache.bytes = 0;
                    }
                    cache.bytes += png.len();
                    cache.entries.insert(key, png.clone());
                });
            }
            png
        }
    };
    Some(png)
}

/// 축소율로 넓힌 선형 커널을 실제 장치 픽셀 중심에서 평가한다.
fn linear_window_downsample(
    source: &image::RgbImage,
    width: u32,
    height: u32,
    device: [f64; 4],
    window: [f64; 4],
) -> Option<image::RgbImage> {
    let weights = |origin: f64, extent: f64, start: f64, size: f64, count: u32| {
        let radius = size / extent;
        let first = start.floor() as u32;
        let end = (start + size).ceil() as u32;
        (0..count)
            .map(|i| {
                let center = start + (f64::from(i) + 0.5 - origin) * radius - 0.5;
                let lo = ((center - radius).ceil() as u32).max(first);
                let hi = ((center + radius).floor() as u32 + 1).min(end);
                let mut span: Vec<_> = (lo..hi)
                    .map(|px| (px, 1.0 - (f64::from(px) - center).abs() / radius))
                    .collect();
                let sum = span.iter().map(|(_, weight)| weight).sum::<f64>();
                if sum <= 0.0 {
                    return None;
                }
                for (_, weight) in &mut span {
                    *weight /= sum;
                }
                Some(span)
            })
            .collect::<Option<Vec<_>>>()
    };
    let [dx, dy, dw, dh] = device;
    let [sx, sy, sw, sh] = window;
    let xs = weights(dx, dw, sx, sw, width)?;
    let ys = weights(dy, dh, sy, sh, height)?;
    Some(image::RgbImage::from_fn(width, height, |x, y| {
        let mut sum = [0.0; 3];
        for &(iy, wy) in &ys[y as usize] {
            for &(ix, wx) in &xs[x as usize] {
                let pixel = source.get_pixel(ix, iy);
                for channel in 0..3 {
                    sum[channel] += f64::from(pixel[channel]) * wx * wy;
                }
            }
        }
        image::Rgb(sum.map(|value| value.round() as u8))
    }))
}

/// 원본 창의 소수 경계를 두 축에 그대로 투영한다. 창 밖 픽셀은 평균에 넣지 않는다.
pub(super) fn opaque_window_downsample(
    source: &image::RgbImage,
    width: u32,
    height: u32,
    window: [f64; 4],
) -> image::RgbImage {
    let [sx, sy, sw, sh] = window;
    let spans = |origin: f64, extent: f64, count: u32, limit: u32| -> Vec<Vec<(u32, f64)>> {
        (0..count)
            .map(|i| {
                let first = origin + f64::from(i) * extent / f64::from(count);
                let end = origin + f64::from(i + 1) * extent / f64::from(count);
                (first.floor().clamp(0.0, f64::from(limit)) as u32
                    ..end.ceil().clamp(0.0, f64::from(limit)) as u32)
                    .filter_map(|pixel| {
                        let overlap =
                            (end.min(f64::from(pixel + 1)) - first.max(f64::from(pixel))).max(0.0);
                        (overlap > 0.0).then_some((pixel, overlap))
                    })
                    .collect()
            })
            .collect()
    };
    let xs = spans(sx, sw, width, source.width());
    let ys = spans(sy, sh, height, source.height());
    let first_y = sy.floor() as u32;
    let last_y = (sy + sh).ceil() as u32;
    let mut horizontal = image::RgbImage::new(width, last_y - first_y);
    for_each_rgb_row(horizontal.as_mut(), width, |row_index, row| {
        let y = first_y + row_index as u32;
        for (pixel, span) in row.chunks_exact_mut(3).zip(&xs) {
            let mut sum = [0.0; 3];
            for &(ix, weight) in span {
                let source_pixel = source.get_pixel(ix, y);
                for c in 0..3 {
                    sum[c] += f64::from(source_pixel[c]) * weight;
                }
            }
            pixel.copy_from_slice(
                &sum.map(|v| (v * f64::from(width) / sw).round().clamp(0.0, 255.0) as u8),
            );
        }
    });
    let mut result = image::RgbImage::new(width, height);
    for_each_rgb_row(result.as_mut(), width, |row_index, row| {
        let span = &ys[row_index];
        for (x, pixel) in row.chunks_exact_mut(3).enumerate() {
            let mut sum = [0.0; 3];
            for &(iy, weight) in span {
                let source_pixel = horizontal.get_pixel(x as u32, iy - first_y);
                for c in 0..3 {
                    sum[c] += f64::from(source_pixel[c]) * weight;
                }
            }
            pixel.copy_from_slice(
                &sum.map(|v| (v * f64::from(height) / sh).round().clamp(0.0, 255.0) as u8),
            );
        }
    });
    result
}

// A row owns a disjoint output slice. Keep the per-pixel accumulation order
// unchanged so splitting large print images across CPUs preserves exact pixels.
fn for_each_rgb_row(pixels: &mut [u8], width: u32, render: impl Fn(usize, &mut [u8]) + Sync) {
    if pixels.is_empty() {
        return;
    }
    let stride = width as usize * 3;
    #[cfg(not(target_arch = "wasm32"))]
    {
        use std::sync::{
            atomic::{AtomicUsize, Ordering},
            Mutex,
        };
        static ACTIVE_BACKGROUND_WORKERS: AtomicUsize = AtomicUsize::new(0);
        const PIXELS_PER_WORKER: usize = 262_144;
        let maximum = std::thread::available_parallelism().map_or(1, |count| count.get().min(8));
        let wanted = (pixels.len() / 3 / PIXELS_PER_WORKER)
            .min(maximum)
            .saturating_sub(1);
        if wanted > 0 {
            // Concurrent document workers share this budget. The calling worker
            // always drains work too, including when the OS declines a new thread.
            let previous = ACTIVE_BACKGROUND_WORKERS
                .fetch_update(Ordering::Relaxed, Ordering::Relaxed, |active| {
                    Some(active + wanted.min(maximum.saturating_sub(1).saturating_sub(active)))
                })
                .unwrap();
            let granted = wanted.min(maximum.saturating_sub(1).saturating_sub(previous));
            if granted > 0 {
                struct Permit(usize);
                impl Drop for Permit {
                    fn drop(&mut self) {
                        ACTIVE_BACKGROUND_WORKERS.fetch_sub(self.0, Ordering::Relaxed);
                    }
                }
                let _permit = Permit(granted);
                let rows = Mutex::new(pixels.chunks_exact_mut(stride).enumerate());
                let drain = || loop {
                    let next = rows.lock().unwrap().next();
                    let Some((index, row)) = next else { break };
                    render(index, row);
                };
                std::thread::scope(|scope| {
                    for _ in 0..granted {
                        let _ = std::thread::Builder::new()
                            .name("rhwp-image-scale".into())
                            .spawn_scoped(scope, &drain);
                    }
                    drain();
                });
                return;
            }
        }
    }
    for (index, row) in pixels.chunks_exact_mut(stride).enumerate() {
        render(index, row);
    }
}
