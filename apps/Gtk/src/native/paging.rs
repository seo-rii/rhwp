//! The GTK owner submits one request at a time. Only closed pages of an
//! unfinished document can be measured and painted.
use super::{Document, Frame, FrameInfo, Page, PageSize, Target, Worker};
use crate::viewport::Viewport;
use anyhow::{Context, Result, ensure};
use serde_json::{Value, json};
use std::sync::atomic::{AtomicBool, Ordering};

// An older ABI 1 library has only synchronous opens.
pub(super) fn complete() -> bool {
    true
}

const MAX_BATCH: u32 = 16;

#[derive(Clone, Copy)]
pub(super) struct Paging {
    viewport: bool,
    preview: bool,
    batch: u32,
}

impl Paging {
    pub(super) fn from_reply(reply: &Value) -> Self {
        let batch = if reply["pageSizes"] == true {
            reply["maxPageSizes"]
                .as_u64()
                .and_then(|n| u32::try_from(n).ok())
                .unwrap_or(1)
                .clamp(1, MAX_BATCH)
        } else {
            1
        };
        Self {
            viewport: reply["workerOpenViewport"] == true,
            preview: reply["cachedTiledPreview"] == true,
            batch,
        }
    }

    pub(super) fn open_op(self, viewport: bool) -> &'static str {
        if self.viewport && viewport {
            "workerOpenViewport"
        } else {
            "workerOpen"
        }
    }

    fn batch_count(self, first: u32, last_visible: u32, ready: u32) -> u32 {
        // Include the next sheet to avoid another round trip on a short scroll.
        last_visible
            .saturating_sub(first)
            .saturating_add(2)
            .min(self.batch)
            .min(ready.saturating_sub(first))
    }
}

impl Document {
    pub(super) fn from_open(info: Value, viewport: bool) -> Result<Self> {
        if viewport {
            ensure!(
                info["pageCountComplete"].is_boolean() && info["layoutGeneration"].is_u64(),
                "문서 조판 진행 정보가 없습니다."
            );
        }
        let document: Document = serde_json::from_value(info)?;
        ensure!(
            document.page_count > 0 && (viewport || document.page_count_complete),
            "표시할 쪽이 없습니다."
        );
        Ok(document)
    }

    pub(super) fn same_source(self, other: Self) -> bool {
        self.target == other.target && self.font_generation == other.font_generation
    }

    fn accepts(self, next: Self) -> bool {
        self.same_source(next)
            && (self == next
                || (!self.page_count_complete
                    && (next.layout_generation > self.layout_generation
                        || (next.layout_generation == self.layout_generation
                            && !next.page_count_complete
                            && next.page_count >= self.page_count))))
    }
}

impl Page {
    pub fn complete(self) -> bool {
        self.document.page_count_complete
    }

    pub fn count_label(self, index: u32) -> String {
        if self.complete() {
            format!("{} / {}", index + 1, self.count())
        } else {
            format!("{} / {}+", index + 1, self.count())
        }
    }

    pub fn accessible_label(self, index: u32) -> String {
        if self.complete() {
            format!("문서 {}쪽, 전체 {}쪽", index + 1, self.count())
        } else {
            format!(
                "문서 {}쪽, {}쪽까지 준비됨. 전체 쪽수 계산 중",
                index + 1,
                self.count()
            )
        }
    }

    pub fn accepts_progress(self, next: Self) -> bool {
        !self.complete() && self.document.accepts(next.document)
    }

    pub fn with_progress(self, next: Self) -> Self {
        // A scroll can change the current page while an info request is pending.
        if self.same_document_revision(next) {
            Self {
                document: next.document,
                ..self
            }
        } else {
            next
        }
    }
}

impl FrameInfo {
    pub(super) fn matches(&self, page: Page) -> bool {
        self.target == page.document.target
            && self.font_generation == page.document.font_generation
            && match self.layout_generation {
                Some(generation) => generation == page.document.layout_generation,
                None => page.complete() && page.document.layout_generation == 0,
            }
    }
}

impl PageSize {
    pub(super) fn parse(value: Value) -> Result<Self> {
        let size: Self = serde_json::from_value(value)?;
        ensure!(
            size.width > 0.0
                && size.width <= 1_000_000.0
                && size.height > 0.0
                && size.height <= 1_000_000.0,
            "쪽 크기가 올바르지 않습니다."
        );
        Ok(size)
    }
}

fn parse_batch(mut response: Value, page: Page, first: u32, count: u32) -> Result<Vec<Page>> {
    ensure!(
        response["kind"] == "pageSizes"
            && serde_json::from_value::<Target>(response["target"].take())? == page.document.target
            && response["firstPage"].as_u64() == Some(u64::from(first))
            && (1..=MAX_BATCH).contains(&count)
            && count <= page.count().saturating_sub(first),
        "쪽 크기 응답이 요청과 일치하지 않습니다."
    );
    let sizes = response["sizes"]
        .as_array_mut()
        .context("쪽 크기 목록이 없습니다.")?;
    ensure!(
        sizes.len() == count as usize,
        "쪽 크기 응답의 길이가 다릅니다."
    );
    sizes
        .iter_mut()
        .enumerate()
        .map(|(offset, size)| Ok(page.at(first + offset as u32, PageSize::parse(size.take())?)))
        .collect()
}

fn retry_first_size(
    page: Page,
    first: u32,
    current: Document,
    read: impl FnOnce(u32) -> Result<Page>,
) -> Result<Vec<Page>> {
    ensure!(
        page.document.accepts(current)
            && page.document.layout_generation == current.layout_generation
            && first < page.count(),
        "쪽 배치가 변경되었습니다."
    );
    Ok(vec![read(first)?])
}

fn preview_view(response: &Value, page: Page, requested: Viewport) -> Result<Viewport> {
    let scale = response["scale"]
        .as_f64()
        .context("타일 원본 배율이 없습니다.")?;
    ensure!(
        response["kind"] == "cachedTiledPreview"
            && response["hit"] == true
            && response["page"].as_u64() == Some(u64::from(page.index))
            && response["layoutGeneration"].as_u64() == Some(page.document.layout_generation)
            && response["requestedScale"].as_f64() == Some(requested.scale)
            && scale > 0.
            && scale < requested.scale,
        "타일 미리보기가 요청과 일치하지 않습니다."
    );
    Ok(Viewport { scale, ..requested })
}

impl Worker {
    pub fn cached_preview(
        &self,
        page: Page,
        requested: Viewport,
        previous: Viewport,
        stop: &AtomicBool,
    ) -> Result<Option<(Frame, Viewport)>> {
        if !self.paging.preview || !page.complete() || self.active != Some(page.document) {
            return Ok(None);
        }
        let response = self.submit(
            json!({
                "op": "cachedTiledPreview", "target": page.document.target,
                "fontGeneration": page.document.font_generation, "page": page.index,
                "layoutGeneration": page.document.layout_generation,
                "region": requested.region, "scale": requested.scale,
            }),
            stop,
        )?;
        if response["hit"] == false && response.get("buffer").is_none() {
            return Ok(None);
        }
        self.with_frame_buffer(response, |buffer, response| {
            let source = preview_view(&response, page, requested)?;
            // A jump can hit the scale already visible in GTK. Avoid both
            // copying those pixels and a round trip through the main loop.
            if !source.improves(previous) {
                return Ok(None);
            }
            let frame = self.copy_frame(buffer, response, page, source)?;
            Ok(Some((frame, source)))
        })
    }

    fn read_layout(&self, document: Document, stop: &AtomicBool) -> Result<Document> {
        let mut response = self.submit(json!({"op": "info"}), stop)?;
        let next = Document::from_open(response["info"].take(), self.paging.viewport)?;
        ensure!(
            document.accepts(next),
            "문서 조판 응답이 현재 문서와 일치하지 않습니다."
        );
        Ok(next)
    }

    pub fn layout_progress(&mut self, page: Page, stop: &AtomicBool) -> Result<Page> {
        let current = self.active.context("열린 문서가 없습니다.")?;
        ensure!(
            page.document.accepts(current),
            "다른 문서의 조판 요청입니다."
        );
        let next = self.read_layout(current, stop)?;
        self.active = Some(next);
        if next.layout_generation == page.document.layout_generation {
            return Ok(Page {
                document: next,
                ..page
            });
        }
        // Retraction and final field resolution invalidate even the first page.
        self.scenes = Default::default();
        self.page(page.index.min(next.page_count - 1), stop)
    }

    pub fn visible_sizes(
        &self,
        page: Page,
        first: u32,
        last_visible: u32,
        stop: &AtomicBool,
    ) -> Result<Vec<Page>> {
        ensure!(
            self.active == Some(page.document),
            "다른 문서의 쪽 크기 요청입니다."
        );
        let count = self.paging.batch_count(first, last_visible, page.count());
        ensure!(count > 0, "표시할 쪽이 없습니다.");
        let pages = if count == 1 {
            vec![self.page(first, stop)?]
        } else {
            self.submit(
                json!({
                    "op": "pageSizes", "target": page.document.target,
                    "firstPage": first, "pageCount": count
                }),
                stop,
            )
            .and_then(|response| parse_batch(response, page, first, count))
            .or_else(|error| {
                if stop.load(Ordering::Relaxed) {
                    return Err(error);
                }
                // A bad prefetched sheet must not blacklist the visible one.
                // Only try the single-page operation once, on a fresh layout stamp.
                let current = self.read_layout(page.document, stop)?;
                retry_first_size(page, first, current, |index| self.page(index, stop))
            })?
        };
        // Neither pageSize nor pageSizes carries a layout generation.
        if !page.complete() {
            let next = self.read_layout(page.document, stop)?;
            ensure!(
                next.layout_generation == page.document.layout_generation,
                "쪽 배치가 변경되었습니다."
            );
        }
        Ok(pages)
    }
}

#[cfg(test)]
impl Page {
    pub fn fixture(id: u64, count: u32, generation: u64, complete: bool) -> Self {
        Self {
            document: Document {
                target: Target {
                    document_id: id,
                    revision: 0,
                },
                font_generation: 0,
                page_count: count,
                page_count_complete: complete,
                layout_generation: generation,
            },
            size: PageSize {
                width: 600.,
                height: 800.,
            },
            index: 0,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_workers_and_headless_requests_keep_the_full_open() {
        let legacy = Paging::from_reply(&json!({}));
        assert!(!legacy.preview);
        assert!(Paging::from_reply(&json!({"cachedTiledPreview":true})).preview);
        assert_eq!(legacy.open_op(true), "workerOpen");
        assert_eq!(legacy.batch_count(1, 20, 40), 1);
        let info = json!({"documentId": 9, "revision": 1, "fontGeneration": 0, "pageCount": 12});
        assert!(
            Document::from_open(info.clone(), false)
                .unwrap()
                .page_count_complete
        );
        assert!(Document::from_open(info, true).is_err());
        let current = Paging::from_reply(&json!({"workerOpenViewport": true}));
        assert_eq!(current.open_op(false), "workerOpen");
        assert_eq!(current.open_op(true), "workerOpenViewport");
        assert_eq!(current.batch_count(0, 2, 4), 1);
    }

    #[test]
    fn previews_validate_both_scales_and_the_requested_page() {
        let page = Page::fixture(8, 4, 3, true);
        let requested = Viewport {
            region: crate::viewport::Rect {
                x: 1.,
                y: 2.,
                width: 5.,
                height: 3.,
            },
            scale: 2.,
            zoom: 2.,
        };
        let hit = json!({"kind":"cachedTiledPreview","hit":true,"page":0,
            "layoutGeneration":3,"scale":0.75,"requestedScale":2.0});
        let source = preview_view(&hit, page, requested).unwrap();
        assert!(source.matches_pixels(0, 1, 5, 3));
        assert!(!requested.matches_pixels(0, 1, 5, 3));
        assert_eq!(source.zoom, requested.zoom);
        assert!(source != requested);
        for (field, invalid) in [
            ("kind", json!("frame")),
            ("hit", json!(false)),
            ("page", json!(2)),
            ("layoutGeneration", json!(2)),
            ("layoutGeneration", Value::Null),
            ("requestedScale", json!(1.)),
            ("scale", json!(2.)),
            ("scale", json!(0.)),
            ("scale", json!(3.)),
            ("scale", Value::Null),
        ] {
            let mut wrong = hit.clone();
            wrong[field] = invalid;
            assert!(preview_view(&wrong, page, requested).is_err(), "{field}");
        }
    }

    #[test]
    fn batches_are_bounded_by_the_ready_prefix_and_host_limits() {
        let paging = Paging::from_reply(&json!({"pageSizes": true, "maxPageSizes": 256}));
        assert_eq!(paging.batch_count(2, 20, 5), 3);
        assert_eq!(paging.batch_count(5, 9, 5), 0);
        assert_eq!(paging.batch_count(10, 10, 15), 2);
        assert_eq!(paging.batch_count(0, u32::MAX, u32::MAX), MAX_BATCH);
        let small = Paging::from_reply(&json!({"pageSizes": true, "maxPageSizes": 3}));
        assert_eq!(small.batch_count(0, 20, 20), 3);

        let page = Page::fixture(7, 5, 0, false);
        let reply = json!({"kind":"pageSizes","target":page.document.target, "firstPage": 3,
            "sizes": [{"width":600, "height":800}, {"width":800, "height":600}]});
        let pages = parse_batch(reply.clone(), page, 3, 2).unwrap();
        assert_eq!(pages[1].index, 4);
        assert_eq!(pages[1].size.height, 600.);
        assert!(parse_batch(reply.clone(), page, 3, 1).is_err());
        assert!(parse_batch(reply.clone(), page, 2, 2).is_err());
        assert!(parse_batch(reply.clone(), Page::fixture(8, 5, 0, false), 3, 2).is_err());
        let mut invalid = reply;
        invalid["sizes"][1]["width"] = json!(0);
        assert!(parse_batch(invalid, page, 3, 2).is_err());
    }

    #[test]
    fn a_bad_prefetch_can_only_retry_the_first_page_of_the_same_layout() {
        let page = Page::fixture(7, 5, 1, false);
        let invalid = json!({"kind":"pageSizes","target":page.document.target, "firstPage": 3,
            "sizes": [{"width":600, "height":800}, {"width":0, "height":600}]});
        let pages = parse_batch(invalid, page, 3, 2)
            .or_else(|_| {
                retry_first_size(page, 3, Page::fixture(7, 6, 1, false).document, |index| {
                    assert_eq!(index, 3);
                    Ok(page.at(index, page.size))
                })
            })
            .unwrap();
        assert_eq!(pages.len(), 1);
        assert_eq!(pages[0].index, 3);
        for other in [Page::fixture(8, 5, 1, false), Page::fixture(7, 5, 2, true)] {
            assert!(retry_first_size(page, 3, other.document, |_| panic!("stale retry")).is_err());
        }
        assert!(retry_first_size(page, 3, page.document, |_| anyhow::bail!("failed")).is_err());
    }

    #[test]
    fn prefix_growth_keeps_frames_but_a_new_generation_retires_them() {
        let first = Page::fixture(7, 1, 0, false);
        let prefix = Page::fixture(7, 4, 0, false);
        let final_page = Page::fixture(7, 4, 1, true);
        assert!(first.same_content(prefix));
        assert!(!prefix.same_content(final_page));
        assert!(prefix.accepts_progress(final_page));
        assert!(!final_page.accepts_progress(prefix));
        assert!(!prefix.accepts_progress(first));
        assert!(!prefix.accepts_progress(Page::fixture(7, 4, 0, true)));
        assert!(!prefix.accepts_progress(Page::fixture(8, 5, 0, false)));
        let mut revised = prefix;
        revised.document.target.revision += 1;
        assert!(!prefix.accepts_progress(revised));
        let mut changed_fonts = prefix;
        changed_fonts.document.font_generation += 1;
        assert!(!prefix.accepts_progress(changed_fonts));
        assert_eq!(prefix.count_label(2), "3 / 4+");
        assert!(!prefix.accessible_label(2).contains("전체 4쪽"));
        assert_eq!(final_page.count_label(2), "3 / 4");

        let mut frame: FrameInfo = serde_json::from_value(json!({
            "documentId":7, "revision":0, "fontGeneration":0, "pixelFormat":"rgba8Premultiplied",
            "colorSpace":"srgb", "width":1, "height":1, "stride":4, "byteLength":4,
            "originX":0, "originY":0
        }))
        .unwrap();
        assert!(frame.matches(Page::fixture(7, 4, 0, true)));
        assert!(!frame.matches(prefix));
        frame.layout_generation = Some(0);
        assert!(frame.matches(prefix));
        assert!(!frame.matches(final_page));
        frame.layout_generation = Some(1);
        assert!(frame.matches(final_page));
    }

    #[test]
    #[ignore = "requires RHWP_NATIVE_LIBRARY with workerOpenViewport and repository samples"]
    fn viewport_worker_reaches_the_synchronous_page_count() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../samples/hwp3-sample14-hwp5.hwpx");
        let stop = AtomicBool::new(false);
        let mut worker = Worker::create().unwrap();
        let expected = worker.open(&path, &stop).unwrap().count();
        let mut page = worker.open_file(&path, false, true, &stop).unwrap().page;
        assert!(!page.complete() && page.count() < expected);
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(45);
        while !page.complete() {
            assert!(std::time::Instant::now() < deadline);
            std::thread::sleep(std::time::Duration::from_millis(50));
            let next = worker.layout_progress(page, &stop).unwrap();
            assert!(page.accepts_progress(next));
            page = next;
        }
        assert_eq!(page.count(), expected);
        let sizes = worker
            .visible_sizes(page, expected - 2, expected - 1, &stop)
            .unwrap();
        assert_eq!(sizes.len(), 2);
        assert_eq!(
            sizes[1].size,
            worker.page(expected - 1, &stop).unwrap().size
        );
    }

    #[test]
    #[ignore = "requires RHWP_NATIVE_LIBRARY with cachedTiledPreview and repository samples"]
    fn preview_worker_preserves_source_pixels_then_renders_at_target_scale() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../samples/hwpx/basic-table-01.hwpx");
        let stop = AtomicBool::new(false);
        let mut worker = Worker::create().unwrap();
        let page = worker.open(&path, &stop).unwrap();
        let source = Viewport {
            region: crate::viewport::Rect {
                x: 5.25,
                y: 7.5,
                width: 224.,
                height: 176.,
            },
            scale: 0.75,
            zoom: 0.75,
        };
        let target = Viewport {
            scale: 1.5,
            zoom: 1.5,
            ..source
        };
        let prior = Viewport {
            scale: 0.5,
            zoom: 0.5,
            ..source
        };
        assert!(
            worker
                .cached_preview(page, target, prior, &stop)
                .unwrap()
                .is_none()
        );
        let old = worker.render(page, source, &stop).unwrap();
        assert!(
            worker
                .cached_preview(page, target, source, &stop)
                .unwrap()
                .is_none()
        );
        let (preview, observed) = worker
            .cached_preview(page, target, prior, &stop)
            .unwrap()
            .unwrap();
        assert_eq!(observed.scale, source.scale);
        assert_eq!(observed.pixel_bounds(), source.pixel_bounds());
        assert_eq!(old.pixels, preview.pixels);
        let exact = worker.render(page, target, &stop).unwrap();
        assert!(target.matches_pixels(exact.origin_x, exact.origin_y, exact.width, exact.height));
    }
}
