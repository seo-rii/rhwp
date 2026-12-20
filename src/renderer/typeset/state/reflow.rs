//! Exact, quiescent physical-page checkpoints. Unfinished line/object/note
//! ownership is rejected rather than approximated. Every StateView field must
//! appear in the destructure below so a new carry cannot silently bypass it.
use super::{data::StateView, TypesetState};
use crate::renderer::typeset::reflow::{Boundary, Words};
use crate::storage::Storage;

impl TypesetState {
    pub(in crate::renderer::typeset) fn record_reflow_boundary<S: Storage>(
        &mut self,
        storage: &S,
    ) -> Result<(), S::Error> {
        let Some(trace) = self.reflow.as_ref() else {
            return Ok(());
        };
        if !trace.can_record() {
            return Ok(());
        }
        let Some((paragraph, previous)) = trace.source else {
            return Ok(());
        };
        let StateView {
            empty_prefix_consumed_reset,
            current_bottom_fixed_band_bottom,
            pre_emitted_host_tails,
            prev_para_stored_end_vpos,
            deferred_table_successor_start,
            page_band_host_line,
            pending_table_terminal_gap,
            pages,
            current_items,
            stored_paragraph_boundary_carry,
            paragraph_fragment_content_bottoms,
            saved_empty_run,
            current_height,
            current_start_height,
            stored_initial_column_band,
            current_endnote_flow,
            column_had_compact_endnote_rewind,
            prev_body_bottom_vpos,
            flow_underrun,
            hangul2024_reclaimed,
            hangul2024_spill_para,
            stored_ladder_spacing_omitted,
            omit_fresh_recalc_doc,
            ladder_band_floor,
            block_table_growth_page,
            current_ladder_band_tables,
            current_column,
            col_count,
            layout,
            section_index,
            square_band_bottom,
            square_band_top,
            square_band_source_pen,
            current_footnote_height,
            footnote_placement,
            footnote_frames,
            deferred_body_footnotes,
            own_line_notes,
            note_refold,
            line_registered_notes,
            current_footnote_body_bottom_reserved,
            deferred_hwpx_note_body,
            current_bottom_fixed_exclusion,
            bottom_fixed_consumed_flow,
            page_has_page_abs_top_table,
            defer_host_line_item_para,
            is_first_footnote_on_page,
            current_page_has_footnote_separator,
            footnote_separator_overhead,
            footnote_between_notes_margin,
            current_zone_y_offset,
            current_zone_layout,
            on_first_multicolumn_page,
            pending_body_wide_top_reserve,
            stored_square_section_flow,
            visible_float_exclusions,
            page_anchored_bands,
            page_band_flow_starts,
            unstored_square_boxes,
            side_wrap_exclusions,
            unwitnessed_side_wraps,
            inline_placements,
            inline_flow_plans,
            computed_paragraphs,
            paragraph_origins,
            pending_paragraph_origins,
            host_compositions,
            stored_paragraph_flow_ends,
            stored_column_top_spacings,
            paragraph_float_placements,
            float_pushed_line_spacings,
            inline_box_flow_bottom,
            deferred_table_controls,
            deferred_column_shapes,
            deferred_next_page_square_pictures,
            stored_reset_note_fragments,
            deferred_next_page_stored_frames,
            deferred_next_column_stored_frames,
            deferred_source_frame_body_pages,
            page_start_stored_frames,
            page_start_square_pictures,
            cascaded_pile_pictures,
            page_start_pile_pictures,
            fragment_queued_table_footnotes,
            reset_vpos_after_queued_table_footnote_page,
            prefilled_paras,
            prefilled_line_prefixes,
            pre_emitted_host_paras,
            offset_spent_hosts,
            restart_block_table_para,
            pre_emitted_host_heights,
            pre_emitted_host_content_heights,
            skip_safety_margin_once,
            tail_saved_bounds_once,
            strict_plain_text_fit_after_empty_host_float_once,
            profile,
            has_stored_line_segs,
            hide_empty_line,
            hidden_empty_lines,
            hidden_line_reflow_active,
            hidden_empty_page_idx,
            hidden_empty_paras,
            page_tail_spilled_floats,
            endnotes,
            endnote_paragraphs,
            reissued_endnote_rows,
            endnote_para_sources,
            endnote_para_base,
            endnote_measured_tables,
            endnote_between_notes_hu,
            endnote_separator_above_hu,
            endnote_separator_below_hu,
            wrap_around_cs,
            wrap_synth_rects,
            wrap_around_sw,
            wrap_around_table_para,
            wrap_around_any_seg,
            wrap_around_stored_flow,
            stored_flow_wrap_host,
            wrap_around_derived_band,
            behind_float_table_para,
            next_para_first_stored_vpos,
            stored_ladder_keeps_empty_line,
            next_para_lane_probe,
            next_para_is_empty_float_table_anchor,
            next_para_is_plain_text,
            behind_pending_absorbs,
            overlay_shape_shortcut_para,
            pending_overlay_continuations,
            current_column_overlay_continuations,
            current_column_overlay_cuts,
            current_column_wrap_around_paras,
            current_column_wrap_anchors,
            current_zone_column_type,
            current_zone_design_spacing_px,
            current_zone_plain_text,
            vpos_page_base,
            vpos_lazy_base,
            vpos_stored_column_origin,
            vpos_page_base_stored,
            vpos_ladder_dirty,
            vpos_compacted_stored_delta,
            vpos_snapped_flow_start,
            vpos_snapped_flow_page,
            rejected_stored_forward_origin,
            vpos_rejected_gap_hu,
            synthetic_forward_rejected_hu,
            vpos_rebased_after_unstored_forward,
            vpos_prev_layout_para,
            vpos_prev_partial_table,
            vpos_col_anchor,
            skip_spacing_before_prededuct,
            vpos_prev_trimmed_sb_px,
        } = &*self.data;
        // A whole paragraph must start here; a table or line continuation may
        // create the same empty page but still owes source units from its host.
        if pages.len() < 2
            || pages
                .last()
                .is_some_and(|p| !p.column_contents.is_empty() || !p.footnotes.is_empty())
        {
            self.reflow.as_mut().unwrap().reject("openPage");
            return Ok(());
        }
        if pages[..pages.len() - 1]
            .iter()
            .flat_map(|p| &p.column_contents)
            .flat_map(|c| &c.items)
            .any(|item| item.para_index() >= paragraph)
        {
            self.reflow
                .as_mut()
                .unwrap()
                .reject("paragraphContinuation");
            return Ok(());
        }
        macro_rules! empty { ($($field:ident),* $(,)?) => { $(
            if !$field.is_empty() {
                self.reflow.as_mut().unwrap().reject(stringify!($field));
                return Ok(());
            }
        )* }; }
        macro_rules! absent { ($($field:ident),* $(,)?) => { $(
            if $field.is_some() {
                self.reflow.as_mut().unwrap().reject(stringify!($field));
                return Ok(());
            }
        )* }; }
        empty!(
            pre_emitted_host_tails,
            behind_pending_absorbs,
            cascaded_pile_pictures,
            computed_paragraphs,
            current_column_overlay_continuations,
            current_column_overlay_cuts,
            current_column_wrap_anchors,
            current_column_wrap_around_paras,
            current_items,
            current_ladder_band_tables,
            deferred_body_footnotes,
            deferred_column_shapes,
            deferred_next_column_stored_frames,
            deferred_next_page_square_pictures,
            deferred_next_page_stored_frames,
            deferred_table_controls,
            endnote_measured_tables,
            endnote_para_sources,
            endnote_paragraphs,
            endnotes,
            float_pushed_line_spacings,
            footnote_frames,
            host_compositions,
            inline_flow_plans,
            inline_placements,
            own_line_notes,
            page_anchored_bands,
            page_band_flow_starts,
            page_start_pile_pictures,
            page_start_square_pictures,
            page_start_stored_frames,
            paragraph_float_placements,
            paragraph_origins,
            pending_overlay_continuations,
            pending_paragraph_origins,
            reissued_endnote_rows,
            side_wrap_exclusions,
            stored_column_top_spacings,
            stored_paragraph_flow_ends,
            unwitnessed_side_wraps,
            visible_float_exclusions,
            wrap_synth_rects,
        );
        absent!(endnote_para_base, note_refold, saved_empty_run);
        let mut key = storage.vec(128)?;
        // IEEE bits are retained, including signed zero. No hash or coordinate
        // tolerance can turn different fit/placement states into convergence.
        // Past host fragments and source-frame destinations live for the whole
        // section, even after their table/float has finished. Compare their exact
        // addresses and accepted geometry; emptiness would disable every later
        // page of an ordinary document whose cover contains a table.
        empty_prefix_consumed_reset.append(&mut key, storage)?;
        current_bottom_fixed_band_bottom.append(&mut key, storage)?;
        prev_para_stored_end_vpos.append(&mut key, storage)?;
        paragraph_fragment_content_bottoms.append(&mut key, storage)?;
        deferred_source_frame_body_pages.append(&mut key, storage)?;
        unstored_square_boxes.append(&mut key, storage)?;
        stored_paragraph_boundary_carry.append(&mut key, storage)?;
        pending_table_terminal_gap.append(&mut key, storage)?;
        deferred_table_successor_start.append(&mut key, storage)?;
        page_band_host_line.append(&mut key, storage)?;
        current_height.append(&mut key, storage)?;
        current_start_height.append(&mut key, storage)?;
        stored_initial_column_band.append(&mut key, storage)?;
        current_endnote_flow.append(&mut key, storage)?;
        column_had_compact_endnote_rewind.append(&mut key, storage)?;
        prev_body_bottom_vpos.append(&mut key, storage)?;
        flow_underrun.append(&mut key, storage)?;
        hangul2024_reclaimed.append(&mut key, storage)?;
        hangul2024_spill_para.append(&mut key, storage)?;
        stored_ladder_spacing_omitted.append(&mut key, storage)?;
        omit_fresh_recalc_doc.append(&mut key, storage)?;
        ladder_band_floor.append(&mut key, storage)?;
        block_table_growth_page.append(&mut key, storage)?;
        current_column.append(&mut key, storage)?;
        col_count.append(&mut key, storage)?;
        section_index.append(&mut key, storage)?;
        square_band_bottom.append(&mut key, storage)?;
        square_band_top.append(&mut key, storage)?;
        square_band_source_pen.append(&mut key, storage)?;
        current_footnote_height.append(&mut key, storage)?;
        footnote_placement.append(&mut key, storage)?;
        line_registered_notes.append(&mut key, storage)?;
        current_footnote_body_bottom_reserved.append(&mut key, storage)?;
        deferred_hwpx_note_body.append(&mut key, storage)?;
        current_bottom_fixed_exclusion.append(&mut key, storage)?;
        bottom_fixed_consumed_flow.append(&mut key, storage)?;
        page_has_page_abs_top_table.append(&mut key, storage)?;
        defer_host_line_item_para.append(&mut key, storage)?;
        is_first_footnote_on_page.append(&mut key, storage)?;
        current_page_has_footnote_separator.append(&mut key, storage)?;
        footnote_separator_overhead.append(&mut key, storage)?;
        footnote_between_notes_margin.append(&mut key, storage)?;
        current_zone_y_offset.append(&mut key, storage)?;
        on_first_multicolumn_page.append(&mut key, storage)?;
        pending_body_wide_top_reserve.append(&mut key, storage)?;
        stored_square_section_flow.append(&mut key, storage)?;
        inline_box_flow_bottom.append(&mut key, storage)?;
        stored_reset_note_fragments.append(&mut key, storage)?;
        fragment_queued_table_footnotes.append(&mut key, storage)?;
        reset_vpos_after_queued_table_footnote_page.append(&mut key, storage)?;
        prefilled_paras.append(&mut key, storage)?;
        prefilled_line_prefixes.append(&mut key, storage)?;
        pre_emitted_host_paras.append(&mut key, storage)?;
        offset_spent_hosts.append(&mut key, storage)?;
        restart_block_table_para.append(&mut key, storage)?;
        pre_emitted_host_heights.append(&mut key, storage)?;
        pre_emitted_host_content_heights.append(&mut key, storage)?;
        skip_safety_margin_once.append(&mut key, storage)?;
        tail_saved_bounds_once.append(&mut key, storage)?;
        strict_plain_text_fit_after_empty_host_float_once.append(&mut key, storage)?;
        has_stored_line_segs.append(&mut key, storage)?;
        hide_empty_line.append(&mut key, storage)?;
        hidden_empty_lines.append(&mut key, storage)?;
        hidden_line_reflow_active.append(&mut key, storage)?;
        hidden_empty_page_idx.append(&mut key, storage)?;
        hidden_empty_paras.append(&mut key, storage)?;
        page_tail_spilled_floats.append(&mut key, storage)?;
        endnote_between_notes_hu.append(&mut key, storage)?;
        endnote_separator_above_hu.append(&mut key, storage)?;
        endnote_separator_below_hu.append(&mut key, storage)?;
        wrap_around_cs.append(&mut key, storage)?;
        wrap_around_sw.append(&mut key, storage)?;
        wrap_around_table_para.append(&mut key, storage)?;
        wrap_around_any_seg.append(&mut key, storage)?;
        wrap_around_stored_flow.append(&mut key, storage)?;
        stored_flow_wrap_host.append(&mut key, storage)?;
        wrap_around_derived_band.append(&mut key, storage)?;
        behind_float_table_para.append(&mut key, storage)?;
        next_para_first_stored_vpos.append(&mut key, storage)?;
        stored_ladder_keeps_empty_line.append(&mut key, storage)?;
        next_para_is_empty_float_table_anchor.append(&mut key, storage)?;
        next_para_is_plain_text.append(&mut key, storage)?;
        overlay_shape_shortcut_para.append(&mut key, storage)?;
        current_zone_column_type.append(&mut key, storage)?;
        current_zone_design_spacing_px.append(&mut key, storage)?;
        current_zone_plain_text.append(&mut key, storage)?;
        vpos_page_base.append(&mut key, storage)?;
        vpos_lazy_base.append(&mut key, storage)?;
        vpos_stored_column_origin.append(&mut key, storage)?;
        vpos_page_base_stored.append(&mut key, storage)?;
        vpos_ladder_dirty.append(&mut key, storage)?;
        vpos_compacted_stored_delta.append(&mut key, storage)?;
        vpos_snapped_flow_start.append(&mut key, storage)?;
        vpos_snapped_flow_page.append(&mut key, storage)?;
        rejected_stored_forward_origin.append(&mut key, storage)?;
        vpos_rejected_gap_hu.append(&mut key, storage)?;
        synthetic_forward_rejected_hu.append(&mut key, storage)?;
        vpos_rebased_after_unstored_forward.append(&mut key, storage)?;
        vpos_prev_layout_para.append(&mut key, storage)?;
        vpos_prev_partial_table.append(&mut key, storage)?;
        vpos_col_anchor.append(&mut key, storage)?;
        skip_spacing_before_prededuct.append(&mut key, storage)?;
        vpos_prev_trimmed_sb_px.append(&mut key, storage)?;
        layout.append(&mut key, storage)?;
        current_zone_layout.append(&mut key, storage)?;
        // The previous physical page is still queried by stored table-entry
        // rules. Keep its source tail, column cursor and accepted item cuts.
        let previous_page = &pages[pages.len() - 2];
        previous_page.page_index.append(&mut key, storage)?;
        previous_page.footnotes.append(&mut key, storage)?;
        previous_page
            .column_contents
            .len()
            .append(&mut key, storage)?;
        for column in &previous_page.column_contents {
            column.column_index.append(&mut key, storage)?;
            column.used_height.append(&mut key, storage)?;
            column.start_height.append(&mut key, storage)?;
            storage.push(&mut key, column.items.len() as u64)?;
            for item in &column.items {
                item.append(&mut key, storage)?;
            }
        }
        let point = Boundary {
            paragraph,
            previous,
            page: pages.len() - 1,
            key,
            previous_page_first: previous_page
                .column_contents
                .iter()
                .flat_map(|c| &c.items)
                .map(|item| item.para_index())
                .min()
                .unwrap_or(usize::MAX),
            profile: *profile,
            next_lane: *next_para_lane_probe,
        };
        self.reflow.as_mut().unwrap().push(point, storage)
    }
}

impl TypesetState {
    pub(in crate::renderer::typeset) fn enable_reflow(&mut self, diagnostics: bool) {
        self.reflow = Some(crate::renderer::typeset::reflow::Trace {
            diagnostics,
            ..Default::default()
        });
    }
    pub(in crate::renderer::typeset) fn begin_reflow_paragraph(
        &mut self,
        paragraph: usize,
        previous: Option<usize>,
    ) {
        if let Some(trace) = self.reflow.as_mut() {
            trace.source = Some((paragraph, previous));
            trace.visited += 1;
        }
    }
    pub(in crate::renderer::typeset) fn matching_reflow_boundary(
        &self,
        run: &crate::renderer::typeset::reflow::Run<'_>,
        checked: &mut usize,
    ) -> Option<(usize, usize)> {
        let trace = self.reflow.as_ref()?;
        let (cache, old, last_dirty) = run.previous?;
        for point in trace.boundaries.iter().skip(*checked) {
            *checked += 1;
            // Previous-page queries must also read unchanged source. Recompute
            // one complete clean page after the edit before considering reuse.
            if point.paragraph <= last_dirty
                || point.previous_page_first <= last_dirty
                || point.page >= old.pages.len()
            {
                continue;
            }
            if cache.boundaries.iter().any(|old| old == point) {
                return Some((point.page, point.paragraph));
            }
            #[cfg(not(target_arch = "wasm32"))]
            if trace.diagnostics && !trace.mismatch_logged.replace(true) {
                let old = cache
                    .boundaries
                    .iter()
                    .find(|old| old.paragraph == point.paragraph && old.page == point.page);
                let difference =
                    old.and_then(|old| old.key.iter().zip(&point.key).position(|(a, b)| a != b));
                eprintln!("RHWP_REFLOW_MISMATCH page={} source={} cached={} profile={} lane={} words={}/{} first_word={:?} old={:?} new={:?}",
                    point.page, point.paragraph, old.is_some(), old.is_some_and(|old| old.profile == point.profile),
                    old.is_some_and(|old| old.next_lane == point.next_lane),
                    old.map_or(0, |old| old.key.len()), point.key.len(), difference,
                    difference.and_then(|i| old.and_then(|old| old.key.get(i))), difference.and_then(|i| point.key.get(i)));
            }
        }
        None
    }
    pub(in crate::renderer::typeset) fn take_reflow_trace(
        &mut self,
    ) -> Option<crate::renderer::typeset::reflow::Trace> {
        self.reflow.take()
    }
}

impl Words for super::paragraph_fragment::ParagraphFragmentBounds {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            content_bottom,
            flow_end,
            last_line_spacing,
            stored_frame,
        } = self;
        content_bottom.append(into, storage)?;
        flow_end.append(into, storage)?;
        last_line_spacing.append(into, storage)?;
        stored_frame.append(into, storage)
    }
}
impl Words for crate::renderer::float_placement::StoredColumnFrame {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            source_origin_hu,
            column_anchor_y,
        } = self;
        source_origin_hu.append(into, storage)?;
        column_anchor_y.append(into, storage)
    }
}
impl Words for super::data::DeferredTableTerminalGap {
    fn append<S: Storage>(&self, into: &mut Vec<u64>, storage: &S) -> Result<(), S::Error> {
        let Self {
            para_index,
            control_index,
            flow_end,
            page_index,
            column_index,
        } = self;
        para_index.append(into, storage)?;
        control_index.append(into, storage)?;
        flow_end.append(into, storage)?;
        page_index.append(into, storage)?;
        column_index.append(into, storage)
    }
}
