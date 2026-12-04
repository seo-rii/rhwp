//! Native history owns a bounded logical payload, separate from render caches.
//! Small unformatted body edits retain their changed paragraph and the exact
//! following stored line coordinates instead of two complete document models.

use std::sync::Arc;

use super::{DocumentCore, HistoryEntry, NativeEditor, NativeHostError};
use crate::document_core::native_interaction::NativeTextSelection;
use crate::model::document::DocProperties;
use crate::model::paragraph::{LineSeg, Paragraph};
use crate::model::raw_provenance::SectionSeal;
use crate::renderer::render_normalization::RenderPath;

pub(super) const DEFAULT_HISTORY_BYTES: usize = 128 * 1024 * 1024;

#[derive(Clone)]
pub(super) enum HistoryState {
    Snapshots {
        before: u32,
        after: u32,
        bytes: usize,
    },
    Paragraphs {
        before: Arc<BodyParagraphCheckpoint>,
        after: Arc<BodyParagraphCheckpoint>,
        bytes: usize,
    },
}

impl HistoryState {
    pub(super) fn bytes(&self) -> usize {
        match self {
            Self::Snapshots { bytes, .. } | Self::Paragraphs { bytes, .. } => *bytes,
        }
    }

    pub(super) fn restore(
        &self,
        core: &mut DocumentCore,
        after: bool,
    ) -> Result<(), NativeHostError> {
        match self {
            Self::Snapshots {
                before,
                after: next,
                ..
            } => {
                core.restore_snapshot_native(if after { *next } else { *before })?;
                Ok(())
            }
            Self::Paragraphs {
                before,
                after: next,
                ..
            } => if after { next } else { before }.restore(core),
        }
    }

    pub(super) fn discard(self, core: &mut DocumentCore) {
        if let Self::Snapshots { before, after, .. } = self {
            core.discard_snapshot_native(before);
            core.discard_snapshot_native(after);
        }
    }
}

/// Only local text replacement uses this journal. Structural edits and changes
/// to styles/resources retain the existing complete-snapshot transaction.
pub(super) struct BodyParagraphCheckpoint {
    section: usize,
    paragraph: usize,
    paragraph_count: usize,
    value: Paragraph,
    tail_line_segs: Vec<Vec<LineSeg>>,
    raw_stream: Option<Vec<u8>>,
    raw_provenance: Option<SectionSeal>,
    doc_properties: DocProperties,
    reflowed_tables: std::collections::HashSet<RenderPath>,
    bytes: usize,
}

impl BodyParagraphCheckpoint {
    fn capture(core: &DocumentCore, section: usize, paragraph: usize) -> Self {
        let source = &core.document.sections[section];
        let value = source.paragraphs[paragraph].clone();
        let tail_line_segs: Vec<Vec<LineSeg>> = source.paragraphs[paragraph + 1..]
            .iter()
            .map(|paragraph| paragraph.line_segs.clone())
            .collect();
        let raw_stream = source.raw_stream.clone();
        let doc_properties = core.document.doc_properties.clone();
        let reflowed_tables = core.text_reflowed_table_paths_for_snapshot();
        let skipped = crate::model::owned_work::paragraph_runtime_bytes(
            std::slice::from_ref(&value),
            usize::MAX,
        )
        .unwrap_or(usize::MAX);
        let bytes = crate::model::owned_work::measure(
            &(&value, &tail_line_segs, &doc_properties),
            usize::MAX,
            skipped.saturating_add(raw_stream.as_ref().map_or(0, Vec::capacity)),
        )
        .unwrap_or(usize::MAX)
        .saturating_add(
            reflowed_tables
                .iter()
                .map(|path| {
                    std::mem::size_of_val(path)
                        .saturating_add(std::mem::size_of_val(path.entries.as_slice()))
                })
                .sum::<usize>(),
        )
        .saturating_add(std::mem::size_of::<Self>());
        Self {
            section,
            paragraph,
            paragraph_count: source.paragraphs.len(),
            value,
            tail_line_segs,
            raw_stream,
            raw_provenance: source.raw_provenance.clone(),
            doc_properties,
            reflowed_tables,
            bytes,
        }
    }

    fn restore(&self, core: &mut DocumentCore) -> Result<(), NativeHostError> {
        let section = core
            .document
            .sections
            .get_mut(self.section)
            .filter(|section| section.paragraphs.len() == self.paragraph_count)
            .ok_or_else(|| {
                NativeHostError::InvalidArgument("history paragraph structure changed".into())
            })?;
        if self.paragraph >= section.paragraphs.len()
            || self.tail_line_segs.len() != section.paragraphs.len() - self.paragraph - 1
        {
            return Err(NativeHostError::InvalidArgument(
                "history paragraph address changed".into(),
            ));
        }
        let text_only = self.value.controls.is_empty()
            && section.paragraphs[self.paragraph].controls.is_empty();
        section.paragraphs[self.paragraph] = self.value.clone();
        for (paragraph, lines) in section.paragraphs[self.paragraph + 1..]
            .iter_mut()
            .zip(&self.tail_line_segs)
        {
            paragraph.line_segs.clone_from(lines);
        }
        section.raw_stream.clone_from(&self.raw_stream);
        section.raw_provenance.clone_from(&self.raw_provenance);
        core.document
            .doc_properties
            .clone_from(&self.doc_properties);
        core.restore_text_reflowed_tables_from_snapshot(&self.reflowed_tables);
        if text_only && self.reflowed_tables.is_empty() {
            core.rebuild_after_body_text_restore(self.section);
        } else {
            core.rebuild_derived_state();
        }
        Ok(())
    }
}

impl NativeEditor {
    /// Logical retained model payload, including both undo and redo. This is
    /// not process RSS: renderer/layout state and allocator overhead are separate.
    pub fn history_payload_bytes(&self) -> usize {
        self.undo
            .iter()
            .chain(&self.redo)
            .fold(0usize, |total, entry| {
                total.saturating_add(entry.state.bytes())
            })
    }

    pub fn history_byte_budget(&self) -> usize {
        self.history_byte_budget
    }

    /// A zero budget disables retained undo. Oversize edits still succeed but
    /// discard all preceding history, so an older action can never undo across
    /// an unrecorded edit. An active composition must finish first.
    pub fn set_history_byte_budget(
        &mut self,
        revision: u64,
        bytes: usize,
    ) -> Result<(), NativeHostError> {
        self.session.check_revision(revision)?;
        self.require_no_composition()?;
        self.history_byte_budget = bytes;
        while self.history_payload_bytes() > bytes {
            // Old undo entries are furthest from the current document. Redo
            // entries must instead leave from its far end (the vector front).
            let entry = self
                .undo
                .pop_front()
                .or_else(|| (!self.redo.is_empty()).then(|| self.redo.remove(0)));
            let Some(entry) = entry else {
                break;
            };
            self.discard_entry(entry);
        }
        Ok(())
    }

    pub(super) fn snapshot_history_state(&self, before: u32, after: u32) -> HistoryState {
        let charge = |id| {
            self.session
                .core
                .snapshot_store
                .iter()
                .find(|entry| entry.0 == id)
                .and_then(|(_, document, _)| {
                    crate::model::owned_work::document_retained_bytes(
                        document,
                        self.history_byte_budget,
                    )
                    .ok()
                })
                .unwrap_or(usize::MAX)
        };
        HistoryState::Snapshots {
            before,
            after,
            bytes: charge(before).saturating_add(charge(after)),
        }
    }

    pub(super) fn edit_body_paragraph(
        &mut self,
        revision: u64,
        selection: &NativeTextSelection,
        selection_after: NativeTextSelection,
        text: &str,
    ) -> Result<super::NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        Self::check_editable_text_span(&self.session.core, selection)?;
        self.check_mutation_capacity()?;
        let position = selection.ordered().0;
        let before = Arc::new(BodyParagraphCheckpoint::capture(
            &self.session.core,
            position.section as usize,
            position.paragraph as usize,
        ));
        let selection_before = self.selection.clone();
        let event_count = self.session.core.event_log.len();
        let edited = Self::apply_replacement(&mut self.session.core, selection, text)
            .and_then(|_| Self::validate_selection(&self.session.core, &selection_after));
        if let Err(error) = edited {
            let restored = before.restore(&mut self.session.core);
            self.session.core.event_log.truncate(event_count);
            restored?;
            return Err(error);
        }
        self.session.did_mutate()?;
        let after = Arc::new(BodyParagraphCheckpoint::capture(
            &self.session.core,
            position.section as usize,
            position.paragraph as usize,
        ));
        let bytes = before.bytes.saturating_add(after.bytes);
        self.adopt_non_typing_selection(selection_after.clone());
        self.record(HistoryEntry {
            state: HistoryState::Paragraphs {
                before,
                after,
                bytes,
            },
            selection_before,
            selection_after,
        });
        Ok(self.outcome(true, true))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::document_core::native_interaction::NativeTextPosition;
    use crate::native_host::NativeDocumentSession;

    #[test]
    fn paragraph_checkpoint_matches_full_layout_across_sections() {
        let mut core = DocumentCore::new_empty();
        core.create_blank_document_native().unwrap();
        core.insert_text_native(0, 0, 0, "First paragraph").unwrap();
        core.split_paragraph_native(0, 0, 15, None).unwrap();
        core.insert_text_native(0, 1, 0, "본문").unwrap();
        let mut document = core.document().clone();
        let section = &document.sections[0];
        document.sections = vec![section.clone(), section.clone(), section.clone()];
        document.doc_properties.section_count = 3;
        document.sections[2].section_def.page_num_type = 1;
        core.set_document(document);

        let position = NativeTextPosition {
            section: 1,
            paragraph: 1,
            scalar_offset: 2,
            cell_path: Vec::new(),
            inline_affinity: 0,
        };
        let initial_selection = NativeTextSelection {
            anchor: position.clone(),
            focus: position,
        };
        let mut editor = NativeEditor::new(
            NativeDocumentSession::from_core(core),
            initial_selection.clone(),
        )
        .unwrap();
        editor.replace_selection(0, "한😀").unwrap();

        let layout = |core: &DocumentCore| {
            (0..core.page_count())
                .map(|page| core.render_page_svg_native(page).unwrap())
                .collect::<Vec<_>>()
        };
        for redo in [false, true] {
            let revision = editor.session().revision();
            if redo {
                editor.redo(revision).unwrap();
            } else {
                editor.undo(revision).unwrap();
                assert_eq!(editor.selection(), &initial_selection);
            }
            let core = &mut editor.session.core;
            let incremental = layout(core);
            core.rebuild_derived_state();
            assert_eq!(incremental.len(), 3);
            assert_eq!(incremental, layout(core));
        }
    }
}
