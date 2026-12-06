//! Bounded print export of the worker's current in-memory document.

use std::cell::Cell;
use std::io::{self, Write};
use std::sync::Arc;

use super::render_snapshot::{NativeRenderSnapshotLimits, MAX_SNAPSHOT_PAYLOAD_BYTES};
use super::{NativeDocumentSession, NativeHostError};
use crate::paint::{PageLayerTree, RenderProfile};
use crate::renderer::hyperlinks::{PdfLink, PdfNamedDestination};
use crate::renderer::pdf::{
    check_complete_pdf, pdf_word_document, write_pdf_pages, DirectPdfExportOptions,
};
use crate::HwpError;

type PreparedPdfPage = (Arc<PageLayerTree>, Vec<PdfLink>, Vec<PdfNamedDestination>);

impl NativeDocumentSession {
    pub(super) fn export_pdf(
        &self,
        first_page: u32,
        page_count: u32,
        max_output_bytes: usize,
        is_active: impl Fn() -> bool,
        mut progress: impl FnMut(u32, u32),
    ) -> Result<Option<Box<[u8]>>, NativeHostError> {
        let end = first_page
            .checked_add(page_count)
            .filter(|end| *end <= self.document().page_count())
            .ok_or_else(|| {
                NativeHostError::InvalidArgument("PDF page range is out of bounds".into())
            })?;

        let renderer = crate::renderer::skia::SkiaLayerRenderer::new()
            .with_cache_limits(
                super::MAX_RENDER_CACHE_ENTRIES,
                super::MAX_RENDER_CACHE_BYTES,
            )
            .try_with_font_data(&self.font_data)?;
        let failed = Cell::new(false);
        let mut output = PdfOutput {
            max_bytes: max_output_bytes,
            bytes: Vec::new(),
            failed: &failed,
        };
        // Replay bounded snapshots one at a time into the same PDF document.
        let pages = (first_page..end)
            .map_while(|page| (is_active() && !failed.get()).then(|| self.prepare_pdf_page(page)));
        let mut completed = 0;
        progress(completed, page_count);
        let result = write_pdf_pages(
            pages,
            &DirectPdfExportOptions::default(),
            &mut output,
            || renderer,
            |error| HwpError::RenderError(error).into(),
            || {
                if !failed.get() && is_active() {
                    completed += 1;
                    progress(completed, page_count);
                }
            },
        );
        if !is_active() {
            return Ok(None);
        }
        // Skia can close the document even if its stream rejected a write.
        // Never hand a caller the prefix produced before that failure.
        if failed.get() {
            return Err(NativeHostError::LimitExceeded(
                "PDF output exceeds its reserved byte limit or could not be allocated".into(),
            ));
        }
        let words = result?;
        pdf_word_document::preserve_words(&mut output.bytes, &words, max_output_bytes, &is_active)
            .map_err(|error| match error {
                pdf_word_document::Error::Structure(message) => {
                    NativeHostError::from(HwpError::RenderError(message.into()))
                }
                pdf_word_document::Error::OutputLimit => NativeHostError::LimitExceeded(
                    "PDF word data exceeds the reserved output byte limit".into(),
                ),
            })?;
        if !is_active() {
            return Ok(None);
        }
        check_complete_pdf(&output.bytes).map_err(HwpError::RenderError)?;
        Ok(Some(output.bytes.into_boxed_slice()))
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
