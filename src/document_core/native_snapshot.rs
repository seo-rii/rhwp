//! Portable owned inputs for a native document fork. No layout/renderer owner crosses threads.

use std::collections::HashSet;
use std::sync::Arc;

use super::{
    table_reflow_owners::TableReflowSnapshot, BinDataRetention, DocumentCore, PrintJobContext,
};
use crate::model::document::Document;
use crate::renderer::render_normalization::RenderPath;

pub(crate) struct NativeCoreSnapshot {
    document: Document,
    reflowed: TableReflowSnapshot,
    source_format: crate::parser::FileFormat,
    font_environment: Option<crate::renderer::font_environment::FontEnvironment>,
    host_font_environment: Option<super::host_font_environment::HostFontEnvironment>,
    native_pua_fonts: Arc<crate::renderer::native_pua_fonts::NativePuaFonts>,
    legacy_font_outlines: crate::renderer::legacy_font_outline::HftOutlineFonts,
    metafile_fonts: crate::paint::metafile_fonts::MetafileFonts,
    exact_fonts: crate::renderer::kerning::ExactFontSourceRegistry,
    shaping: crate::renderer::shaping_context::HorizontalShapingInstanceRequestRegistry,
    loaded_frames: Option<super::loaded_frame_restore::LoadedFrames>,
    loaded_unreferenced_bin_data: BinDataRetention,
    dpi: f64,
    layout_dpi: f64,
    fallback_font: String,
    file_name: String,
    hidden_header_footer: HashSet<(u32, bool)>,
    active_field: Option<super::ActiveFieldInfo>,
    view: [bool; 10],
    print_png_rgb555: Option<bool>,
    print_bmp_full_color: bool,
    print_job_context: Option<PrintJobContext>,
    hml_metadata: Option<crate::parser::HmlImportMetadata>,
    #[cfg(feature = "pdf-import")]
    pdf_metadata: Option<crate::parser::pdf::PdfImportMetadata>,
    validation_report: super::validation::ValidationReport,
    bytes: usize,
}

const _: fn() = || {
    fn assert_send_sync<T: Send + Sync>() {}
    assert_send_sync::<NativeCoreSnapshot>();
};

impl NativeCoreSnapshot {
    pub(crate) fn bytes(&self) -> usize {
        self.bytes
    }

    pub(crate) fn create_core(&self) -> DocumentCore {
        let mut core = DocumentCore::new_empty();
        core.document = self.document.clone();
        core.source_format = self.source_format;
        core.font_environment = self.font_environment.clone();
        core.host_font_environment = self.host_font_environment.clone();
        core.native_pua_fonts = self.native_pua_fonts.clone();
        core.legacy_font_outlines = self.legacy_font_outlines.clone();
        core.metafile_fonts = self.metafile_fonts.clone();
        core.layout_engine = crate::renderer::layout::LayoutEngine::new(self.layout_dpi);
        core.layout_engine
            .restore_native_font_inputs(self.exact_fonts.clone(), self.shaping.clone());
        core.loaded_unreferenced_bin_data = self.loaded_unreferenced_bin_data.clone();
        core.dpi = self.dpi;
        core.fallback_font = self.fallback_font.clone();
        core.file_name = self.file_name.clone();
        core.hidden_header_footer = self.hidden_header_footer.clone();
        core.active_field = self.active_field.clone();
        [
            core.show_paragraph_marks,
            core.annotate_metric_font,
            core.show_control_codes,
            core.show_transparent_borders,
            core.show_pictures,
            core.dim_master_pages,
            core.clip_enabled,
            core.debug_overlay,
            core.respect_vpos_reset,
            core.hangul2024_compat,
        ] = self.view;
        core.print_png_rgb555 = self.print_png_rgb555;
        core.print_bmp_full_color = self.print_bmp_full_color;
        core.print_job_context = self.print_job_context.clone();
        core.hml_metadata = self.hml_metadata.clone();
        #[cfg(feature = "pdf-import")]
        {
            core.pdf_metadata = self.pdf_metadata.clone();
        }
        core.validation_report = self.validation_report.clone();
        core.restore_text_reflowed_tables_from_snapshot(&self.reflowed);
        core.render_normalization.loaded_frames = self.loaded_frames.clone();
        core.rebuild_derived_state();
        core
    }
}

impl DocumentCore {
    pub(crate) fn native_core_snapshot(
        &self,
        limit: usize,
    ) -> Result<NativeCoreSnapshot, crate::HwpError> {
        if self.batch_mode
            || self.canvas_metrics.is_some()
            || self.pending_pagination_job.is_some()
            || self.viewport_layout.is_some()
        {
            return Err(crate::HwpError::RenderError(
                "finish document layout/metric batch before taking a native snapshot".into(),
            ));
        }
        // This exhaustive model walk includes raw source/provenance fields skipped by serde.
        let mut bytes = crate::model::owned_work::document_retained_bytes(&self.document, limit)
            .map_err(|error| {
                crate::HwpError::RenderError(format!("native snapshot model budget: {error:?}"))
            })?;
        let (exact_fonts, shaping, layout_dpi) = self.layout_engine.native_font_inputs();
        let reflowed = self.text_reflowed_table_paths_for_snapshot();
        let path_bytes = reflowed
            .capacity()
            .saturating_mul(std::mem::size_of::<(RenderPath, bool)>())
            .saturating_add(reflowed.keys().fold(0usize, |bytes, path| {
                bytes.saturating_add(path.entries.capacity().saturating_mul(std::mem::size_of::<
                    crate::renderer::render_normalization::RenderPathEntry,
                >()))
            }));
        let font_bytes = self.layout_engine.exact_font_source_registry_counts().2;
        let frame_bytes = self
            .render_normalization
            .loaded_frames
            .as_ref()
            .map_or(0, |frames| frames.retained_bytes());
        bytes = bytes
            .checked_add(font_bytes)
            .and_then(|n| n.checked_add(frame_bytes))
            .and_then(|n| n.checked_add(path_bytes))
            .and_then(|n| n.checked_add(self.fallback_font.len()))
            .and_then(|n| n.checked_add(self.file_name.len()))
            .ok_or_else(|| {
                crate::HwpError::RenderError("native snapshot input accounting overflow".into())
            })?;
        if bytes > limit {
            return Err(crate::HwpError::RenderError(
                "native snapshot exceeds its input budget".into(),
            ));
        }
        Ok(NativeCoreSnapshot {
            document: self.document.clone(),
            reflowed,
            source_format: self.source_format,
            font_environment: self.font_environment.clone(),
            host_font_environment: self.host_font_environment.clone(),
            native_pua_fonts: self.native_pua_fonts.clone(),
            legacy_font_outlines: self.legacy_font_outlines.clone(),
            metafile_fonts: self.metafile_fonts.clone(),
            exact_fonts,
            shaping,
            loaded_frames: self.render_normalization.loaded_frames.clone(),
            loaded_unreferenced_bin_data: self.loaded_unreferenced_bin_data.clone(),
            dpi: self.dpi,
            layout_dpi,
            fallback_font: self.fallback_font.clone(),
            file_name: self.file_name.clone(),
            hidden_header_footer: self.hidden_header_footer.clone(),
            active_field: self.active_field.clone(),
            view: [
                self.show_paragraph_marks,
                self.annotate_metric_font,
                self.show_control_codes,
                self.show_transparent_borders,
                self.show_pictures,
                self.dim_master_pages,
                self.clip_enabled,
                self.debug_overlay,
                self.respect_vpos_reset,
                self.hangul2024_compat,
            ],
            print_png_rgb555: self.print_png_rgb555,
            print_bmp_full_color: self.print_bmp_full_color,
            print_job_context: self.print_job_context.clone(),
            hml_metadata: self.hml_metadata.clone(),
            #[cfg(feature = "pdf-import")]
            pdf_metadata: self.pdf_metadata.clone(),
            validation_report: self.validation_report.clone(),
            bytes,
        })
    }

    // Only the edited model and reflow ownership are adopted. Live display settings,
    // source/save identity, loaded-source baseline, fonts, and undo stores stay owned here.
    pub(crate) fn adopt_native_snapshot_model(&mut self, prepared: &DocumentCore) {
        let reflowed = prepared.text_reflowed_table_paths_for_snapshot();
        self.document = prepared.document.clone();
        self.restore_text_reflowed_tables_from_snapshot(&reflowed);
        self.bump_bin_data_epoch();
        self.rebuild_derived_state();
    }
}
