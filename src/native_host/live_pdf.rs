//! Bounded print export of the worker's current in-memory document.

use std::cell::Cell;
use std::io::{self, Write};
use std::sync::{mpsc, Arc};

use super::render_snapshot::{NativeRenderSnapshotLimits, MAX_SNAPSHOT_PAYLOAD_BYTES};
use super::{NativeDocumentSession, NativeHostError};
use crate::paint::{PageLayerTree, RenderProfile};
use crate::renderer::hyperlinks::{PdfLink, PdfNamedDestination};
use crate::renderer::pdf::{check_complete_pdf, write_pdf_pages, DirectPdfExportOptions};
use crate::HwpError;

type PreparedPdfPage = (Arc<PageLayerTree>, Vec<PdfLink>, Vec<PdfNamedDestination>);

impl NativeDocumentSession {
    pub(super) fn export_pdf(
        &self,
        first_page: u32,
        page_count: u32,
        max_output_bytes: usize,
        is_active: impl Fn() -> bool + Sync,
        mut progress: impl FnMut(u32, u32) + Send,
    ) -> Result<Option<Box<[u8]>>, NativeHostError> {
        let end = first_page
            .checked_add(page_count)
            .filter(|end| *end <= self.document().page_count())
            .ok_or_else(|| {
                NativeHostError::InvalidArgument("PDF page range is out of bounds".into())
            })?;

        let pages = || (first_page..end).map(|page| self.prepare_pdf_page(page));
        let font_data = &self.font_data;
        progress(0, page_count);

        if page_count >= 8 && std::thread::available_parallelism().is_ok_and(|n| n.get() > 1) {
            let pipelined = std::thread::scope(|scope| {
                // Keep the layout caches on the document owner. While Skia writes
                // one page, the owner prepares the next and waits for the writer.
                // No queues of completed pages or duplicate PDF renderers accumulate.
                let (send, receive) = mpsc::sync_channel(0);
                let active = &is_active;
                let report = &mut progress;
                let writer = std::thread::Builder::new()
                    .name("rhwp-pdf-writer".into())
                    .spawn_scoped(scope, move || {
                        write_prepared_pdf(
                            receive.into_iter(),
                            font_data,
                            max_output_bytes,
                            page_count,
                            active,
                            report,
                        )
                    })
                    .ok()?;
                for prepared in (first_page..end)
                    .take_while(|_| active())
                    .map(|page| self.prepare_pdf_page(page))
                {
                    let last = prepared.is_err();
                    if send.send(prepared).is_err() || last {
                        break;
                    }
                }
                drop(send);
                Some(writer.join().unwrap_or_else(|_| {
                    Err(HwpError::RenderError("the PDF writer thread failed".into()).into())
                }))
            });
            if let Some(result) = pipelined {
                return result;
            }
        }
        write_prepared_pdf(
            pages(),
            font_data,
            max_output_bytes,
            page_count,
            &is_active,
            &mut progress,
        )
    }

    fn prepare_pdf_page(&self, page: u32) -> Result<PreparedPdfPage, NativeHostError> {
        let snapshot = self.render_snapshot_with_limits(
            page,
            RenderProfile::Print,
            NativeRenderSnapshotLimits::default(),
        )?;
        let tree = snapshot.tree();
        let links: Vec<PdfLink> = self
            .document()
            .hyperlinks_in_layer_tree(tree)?
            .iter()
            .map(|link| link.pdf_link())
            .collect();
        let destinations = self.document().bookmarks_in_layer_tree(tree)?;
        let remaining_payload = MAX_SNAPSHOT_PAYLOAD_BYTES - snapshot.usage().estimated_bytes;
        links
            .iter()
            .map(|link| std::mem::size_of::<PdfLink>() + link.uri.capacity())
            .chain(destinations.iter().map(|destination| {
                std::mem::size_of::<PdfNamedDestination>() + destination.name.capacity()
            }))
            .try_fold(remaining_payload, usize::checked_sub)
            .ok_or_else(|| {
                NativeHostError::LimitExceeded(
                    "PDF annotations exceed the retained print input limit".into(),
                )
            })?;
        Ok((Arc::clone(tree), links, destinations))
    }
}

fn write_prepared_pdf(
    mut pages: impl Iterator<Item = Result<PreparedPdfPage, NativeHostError>>,
    font_data: &[Vec<u8>],
    max_output_bytes: usize,
    page_count: u32,
    is_active: &impl Fn() -> bool,
    progress: &mut impl FnMut(u32, u32),
) -> Result<Option<Box<[u8]>>, NativeHostError> {
    if !is_active() {
        return Ok(None);
    }
    let renderer = crate::renderer::skia::SkiaLayerRenderer::new()
        .with_cache_limits(
            super::MAX_RENDER_CACHE_ENTRIES,
            super::MAX_RENDER_CACHE_BYTES,
        )
        .try_with_font_data(font_data)?;
    let failed = Cell::new(false);
    let mut output = PdfOutput {
        max_bytes: max_output_bytes,
        bytes: Vec::new(),
        failed: &failed,
    };
    let active = || !failed.get() && is_active();
    let pages = std::iter::from_fn(|| active().then(|| pages.next()).flatten());
    let mut completed = 0;
    let result = write_pdf_pages(
        pages,
        &DirectPdfExportOptions::default(),
        &mut output,
        || renderer,
        |error| HwpError::RenderError(error).into(),
        || {
            if active() {
                completed += 1;
                progress(completed, page_count);
            }
        },
    );
    if !is_active() {
        return Ok(None);
    }
    // Skia may close the document even if its stream rejected a write.
    if failed.get() {
        return Err(NativeHostError::LimitExceeded(
            "PDF output exceeds its reserved byte limit or could not be allocated".into(),
        ));
    }
    result?;
    check_complete_pdf(&output.bytes).map_err(HwpError::RenderError)?;
    Ok(Some(output.bytes.into_boxed_slice()))
}

struct PdfOutput<'a> {
    max_bytes: usize,
    bytes: Vec<u8>,
    failed: &'a Cell<bool>,
}

impl Write for PdfOutput<'_> {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        if self.failed.get() || data.len() > self.max_bytes - self.bytes.len() {
            self.failed.set(true);
            return Err(io::Error::other(
                "bounded PDF stream has no remaining capacity",
            ));
        }
        let needed = self.bytes.len() + data.len();
        if needed > self.bytes.capacity() {
            let capacity = needed
                .max(self.bytes.capacity().saturating_mul(2))
                .min(self.max_bytes);
            if self
                .bytes
                .try_reserve_exact(capacity - self.bytes.len())
                .is_err()
            {
                self.failed.set(true);
                return Err(io::Error::other(
                    "could not allocate the bounded PDF stream",
                ));
            }
        }
        self.bytes.extend_from_slice(data);
        Ok(data.len())
    }

    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}
