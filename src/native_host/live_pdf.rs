//! Bounded print export of the worker's current in-memory document.

use std::cell::Cell;
use std::io::{self, Write};
use std::mem::size_of;
use std::sync::Arc;

use super::render_snapshot::{NativeRenderSnapshotLimits, MAX_SNAPSHOT_PAYLOAD_BYTES};
use super::{NativeDocumentSession, NativeHostError};
use crate::document_core::queries::page_text::PdfStructureBuilder;
use crate::paint::{PageLayerTree, RenderProfile};
use crate::renderer::hyperlinks::{PdfLink, PdfNamedDestination};
use crate::renderer::pdf::{
    check_complete_pdf, pdf_word_document, write_layer_trees_pdf_with_progress, write_pdf_pages,
    DirectPdfExportOptions, DirectPdfFailure, DirectPdfFailureStage, DirectPdfNavigation,
    PdfOutlineEntry,
};
use crate::renderer::pdf_outline::structure::PdfStructure;

/// All document queries run on the session owner. The export thread only
/// receives immutable print inputs and creates its own Skia objects.
pub(super) struct PdfSnapshot {
    trees: Vec<Arc<PageLayerTree>>,
    links: Vec<Vec<PdfLink>>,
    destinations: Vec<Vec<PdfNamedDestination>>,
    source_pages: Vec<u32>,
    outline: Vec<PdfOutlineEntry>,
    structure: Option<PdfStructure>,
    font_data: Arc<[Vec<u8>]>,
}

const _: fn() = || {
    fn assert_send<T: Send>() {}
    assert_send::<PdfSnapshot>();
};

type PreparedPdfPage = (Arc<PageLayerTree>, Vec<PdfLink>, Vec<PdfNamedDestination>);

impl NativeDocumentSession {
    pub(super) fn export_pdf(
        &self,
        first_page: u32,
        page_count: u32,
        tagged: bool,
        max_output_bytes: usize,
        is_active: impl Fn() -> bool,
        mut progress: impl FnMut(u32, u32),
    ) -> Result<Option<Box<[u8]>>, NativeHostError> {
        if tagged {
            return self
                .pdf_snapshot(first_page, page_count, true, &is_active)?
                .export(max_output_bytes, is_active, progress);
        }
        let end = first_page
            .checked_add(page_count)
            .filter(|end| page_count > 0 && *end <= self.document().page_count())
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
        let pages = (first_page..end).map_while(|page| {
            (is_active() && !failed.get()).then(|| {
                self.prepare_pdf_page(page, MAX_SNAPSHOT_PAYLOAD_BYTES)
                    .map(|(inputs, _)| inputs)
            })
        });
        let mut completed = 0;
        progress(completed, page_count);
        let result = write_pdf_pages(
            pages,
            first_page..end,
            &DirectPdfExportOptions::default(),
            &mut output,
            || renderer,
            NativeHostError::DirectPdf,
            || {
                if !failed.get() && is_active() {
                    completed += 1;
                    progress(completed, page_count);
                }
            },
        );

        output.finish(result.map(Some), is_active)
    }

    /// Charge the explicit fonts once across a retained job. A synchronous
    /// whole-document export drops each tree before preparing the next page.
    fn prepare_pdf_page(
        &self,
        page: u32,
        remaining_payload: usize,
    ) -> Result<(PreparedPdfPage, usize), NativeHostError> {
        let snapshot = self.render_snapshot_with_limits(
            page,
            RenderProfile::Print,
            NativeRenderSnapshotLimits {
                max_payload_bytes: remaining_payload,
                ..Default::default()
            },
        )?;
        let usage = snapshot.usage();
        let remaining_payload = remaining_payload - usage.estimated_bytes;
        let tree = snapshot.tree();
        let page_links = self.document().pdf_links_in_layer_tree(tree)?;
        let page_destinations = self.document().bookmarks_in_layer_tree(tree)?;
        let remaining_payload = [
            page_links.capacity() * size_of::<PdfLink>(),
            page_destinations.capacity() * size_of::<PdfNamedDestination>(),
        ]
        .into_iter()
        .chain(page_links.iter().map(|link| link.uri.capacity()))
        .chain(
            page_destinations
                .iter()
                .map(|destination| destination.name.capacity()),
        )
        .try_fold(remaining_payload, usize::checked_sub)
        .ok_or_else(|| {
            NativeHostError::LimitExceeded(
                "PDF annotations exceed the retained print input limit".into(),
            )
        })?;
        // The next page's admission counts the same explicit fonts again.
        // Keep them charged until this page's annotations have also fit.
        let remaining_payload = remaining_payload + usage.explicit_font_bytes;
        Ok((
            (Arc::clone(tree), page_links, page_destinations),
            remaining_payload,
        ))
    }

    pub(super) fn pdf_snapshot(
        &self,
        first_page: u32,
        page_count: u32,
        tagged: bool,
        is_active: impl Fn() -> bool,
    ) -> Result<PdfSnapshot, NativeHostError> {
        let end = first_page
            .checked_add(page_count)
            .filter(|end| page_count > 0 && *end <= self.document().page_count())
            .ok_or_else(|| {
                NativeHostError::InvalidArgument("PDF page range is out of bounds".into())
            })?;

        // Check the per-page vectors before allocating a whole-document range.
        let per_page = size_of::<u32>()
            + size_of::<Arc<PageLayerTree>>()
            + size_of::<Vec<PdfLink>>()
            + size_of::<Vec<PdfNamedDestination>>();
        let budget = per_page
            .checked_mul(page_count as usize)
            .and_then(|bytes| MAX_SNAPSHOT_PAYLOAD_BYTES.checked_sub(bytes))
            .ok_or_else(|| {
                NativeHostError::LimitExceeded(
                    "PDF page list exceeds the retained print input limit".into(),
                )
            })?;
        let source_pages: Vec<_> = (first_page..end).collect();
        let outline = self.document().pdf_outline_for_pages(&source_pages);
        let mut remaining_payload =
            std::iter::once(outline.capacity() * size_of::<PdfOutlineEntry>())
                .chain(outline.iter().map(|entry| {
                    entry.title.capacity()
                        + entry.cell_path.as_ref().map_or(0, |path| {
                            path.capacity() * size_of::<(usize, usize, usize)>()
                        })
                }))
                .try_fold(budget, usize::checked_sub)
                .ok_or_else(|| {
                    NativeHostError::LimitExceeded(
                        "PDF outline exceeds the retained print input limit".into(),
                    )
                })?;
        let mut trees = Vec::with_capacity(source_pages.len());
        let mut links = Vec::with_capacity(source_pages.len());
        let mut destinations = Vec::with_capacity(source_pages.len());
        let mut tags =
            tagged.then(|| PdfStructureBuilder::new(self.document(), RenderProfile::Print));
        for &page in &source_pages {
            if !is_active() {
                // The owner converts a cancelled phase into a cancelled completion.
                return Err(NativeHostError::InvalidArgument(
                    "cancelled PDF preparation".into(),
                ));
            }
            let ((tree, page_links, page_destinations), next_budget) =
                self.prepare_pdf_page(page, remaining_payload)?;
            remaining_payload = next_budget;
            if let Some(tags) = &mut tags {
                tags.page(page, &page_links)?;
            }
            links.push(page_links);
            destinations.push(page_destinations);
            trees.push(tree);
        }

        let structure = tags.map(|tags| tags.finish(&outline, &destinations));
        if structure
            .as_ref()
            .is_some_and(|structure| structure.estimated_bytes() > remaining_payload)
        {
            return Err(NativeHostError::LimitExceeded(
                "PDF structure tags exceed the retained print input limit".into(),
            ));
        }

        Ok(PdfSnapshot {
            trees,
            links,
            destinations,
            source_pages,
            outline,
            structure,
            font_data: Arc::clone(&self.font_data),
        })
    }
}

impl PdfSnapshot {
    pub(super) fn export(
        self,
        max_output_bytes: usize,
        is_active: impl Fn() -> bool,
        mut progress: impl FnMut(u32, u32),
    ) -> Result<Option<Box<[u8]>>, NativeHostError> {
        if !(1..=super::runtime::MAX_LIVE_PDF_BYTES).contains(&max_output_bytes) {
            return Err(NativeHostError::InvalidArgument(
                "invalid PDF output byte limit".into(),
            ));
        }
        if !is_active() {
            return Ok(None);
        }
        let Self {
            trees,
            links,
            destinations,
            source_pages,
            outline,
            structure,
            font_data,
        } = self;
        let total = source_pages.len() as u32;
        progress(0, total);
        if !is_active() {
            return Ok(None);
        }
        let renderer = crate::renderer::skia::SkiaLayerRenderer::new()
            .with_cache_limits(
                super::MAX_RENDER_CACHE_ENTRIES,
                super::MAX_RENDER_CACHE_BYTES,
            )
            .try_with_font_data(&font_data)?;
        let failed = Cell::new(false);
        let mut output = PdfOutput {
            max_bytes: max_output_bytes,
            bytes: Vec::new(),
            failed: &failed,
        };
        let result = write_layer_trees_pdf_with_progress(
            &trees,
            &links,
            DirectPdfNavigation {
                destinations: &destinations,
                outline: &outline,
                source_pages: &source_pages,
                structure: structure.as_ref(),
            },
            &DirectPdfExportOptions::default(),
            &mut output,
            || renderer,
            |completed| {
                if failed.get() || !is_active() {
                    return false;
                }
                // Preflight reports zero repeatedly. Reserve the last step
                // for a closed, validated stream within the output budget.
                if completed > 0 && completed < source_pages.len() {
                    progress(completed as u32, total);
                    return is_active();
                }
                true
            },
        );
        let Some(bytes) = output.finish(result.map_err(NativeHostError::DirectPdf), &is_active)?
        else {
            return Ok(None);
        };
        progress(total, total);
        Ok(is_active().then_some(bytes))
    }
}

impl PdfOutput<'_> {
    fn finish(
        mut self,
        result: Result<Option<Vec<Vec<String>>>, NativeHostError>,
        is_active: impl Fn() -> bool,
    ) -> Result<Option<Box<[u8]>>, NativeHostError> {
        if !is_active() {
            return Ok(None);
        }
        // Skia can close the document even if its stream rejected a write.
        // Never hand a caller the prefix produced before that failure.
        if self.failed.get() {
            return Err(NativeHostError::LimitExceeded(
                "PDF output exceeds its reserved byte limit or could not be allocated".into(),
            ));
        }
        let Some(words) = result? else {
            return Ok(None);
        };
        pdf_word_document::preserve_words(&mut self.bytes, &words, self.max_bytes, &is_active)
            .map_err(|error| match error {
                pdf_word_document::Error::Structure(message) => NativeHostError::DirectPdf(
                    DirectPdfFailure::new(DirectPdfFailureStage::Output, message),
                ),
                pdf_word_document::Error::OutputLimit => NativeHostError::LimitExceeded(
                    "PDF word data exceeds the reserved output byte limit".into(),
                ),
            })?;
        if !is_active() {
            return Ok(None);
        }
        check_complete_pdf(&self.bytes).map_err(|error| {
            NativeHostError::DirectPdf(DirectPdfFailure::new(DirectPdfFailureStage::Output, error))
        })?;
        Ok(Some(self.bytes.into_boxed_slice()))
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
