//! Native history retention is measured through edits, undo, redo and saves.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::{NativeTextPosition, NativeTextSelection};
use rhwp::native_host::commands::{NativeCharacterFormatting, NativeEditCommand};
use rhwp::native_host::editor::NativeEditor;
use rhwp::native_host::{NativeDocumentSession, NativeHostError};
use rhwp::DocumentCore;

fn editor() -> NativeEditor {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, "앞😀뒤").unwrap();
    core.split_paragraph_native(0, 0, 3, None).unwrap();
    core.insert_text_native(0, 1, 0, "다음 문단").unwrap();
    let mut document = core.document().clone();
    // An untouched, owned source stream must not be copied for every keypress.
    document
        .extra_streams
        .push(("/HistoryPreservation".into(), vec![73; 8 * 1024 * 1024]));
    core.set_document(document);
    let position = NativeTextPosition {
        section: 0,
        paragraph: 0,
        scalar_offset: 1,
        cell_path: Vec::new(),
        inline_affinity: 0,
    };
    NativeEditor::new(
        NativeDocumentSession::from_core(core),
        NativeTextSelection {
            anchor: position.clone(),
            focus: position,
        },
    )
    .unwrap()
}

fn revision(editor: &NativeEditor) -> u64 {
    editor.session().revision()
}
fn text(editor: &NativeEditor) -> &str {
    &editor.session().document().document().sections[0].paragraphs[0].text
}

#[test]
fn typing_journal_preserves_unicode_tail_raw_and_two_roundtrip_saves() {
    let mut editor = editor();
    let baseline = editor.session().document().document().clone();
    let selection = editor.selection().clone();
    editor.replace_selection(0, "한").unwrap();
    assert_eq!(text(&editor), "앞한😀뒤");
    assert!(
        editor.history_payload_bytes() < 512 * 1024,
        "an eight-megabyte unrelated stream must not enter a local text journal"
    );
    let changed =
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap();
    editor.undo(revision(&editor)).unwrap();
    assert_eq!(editor.selection(), &selection);
    let restored = editor.session().document().document();
    assert_eq!(
        serde_json::to_value(&restored.sections[0].paragraphs).unwrap(),
        serde_json::to_value(&baseline.sections[0].paragraphs).unwrap()
    );
    assert_eq!(
        restored.sections[0].raw_stream,
        baseline.sections[0].raw_stream
    );
    assert_eq!(
        restored.sections[0].raw_provenance,
        baseline.sections[0].raw_provenance
    );
    assert_eq!(
        serde_json::to_value(&restored.doc_properties).unwrap(),
        serde_json::to_value(&baseline.doc_properties).unwrap()
    );
    editor.redo(revision(&editor)).unwrap();
    assert_eq!(
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap(),
        changed
    );
    for format in [
        rhwp::native_host::save::NativeSaveFormat::Hwp,
        rhwp::native_host::save::NativeSaveFormat::Hwpx,
    ] {
        let prepared = editor.prepare_save(format).unwrap();
        let mut reopened = NativeDocumentSession::open_bytes(prepared.bytes(), None).unwrap();
        assert_eq!(
            reopened.document().document().sections[0].paragraphs[0].text,
            "앞한😀뒤"
        );
        let saved_again = reopened.prepare_save(format).unwrap();
        let twice = NativeDocumentSession::open_bytes(saved_again.bytes(), None).unwrap();
        assert_eq!(
            twice.document().document().sections[0].paragraphs[0].text,
            "앞한😀뒤"
        );
        assert_eq!(
            twice.document().document().sections[0].paragraphs[1].text,
            "다음 문단"
        );
    }
}

#[test]
fn byte_budget_evicts_old_actions_and_never_undoes_across_an_unrecorded_edit() {
    let mut editor = editor();
    editor.replace_selection(0, "가").unwrap();
    let one_action = editor.history_payload_bytes();
    assert!(one_action > 0);
    editor
        .set_history_byte_budget(revision(&editor), one_action * 3)
        .unwrap();
    for _ in 0..12 {
        editor.replace_selection(revision(&editor), "나").unwrap();
        assert!(editor.history_payload_bytes() <= editor.history_byte_budget());
    }
    let current = text(&editor).to_owned();
    let mut undone = 0;
    while editor.can_undo() {
        editor.undo(revision(&editor)).unwrap();
        undone += 1;
    }
    assert!(undone > 0 && undone < 12);
    while editor.can_redo() {
        editor.redo(revision(&editor)).unwrap();
    }
    assert_eq!(text(&editor), current);
    editor
        .set_history_byte_budget(revision(&editor), 0)
        .unwrap();
    assert_eq!(editor.history_payload_bytes(), 0);
    assert!(!editor.can_undo() && !editor.can_redo());
    editor.replace_selection(revision(&editor), "끝").unwrap();
    assert_eq!(editor.history_payload_bytes(), 0);
    assert!(!editor.can_undo() && !editor.can_redo());
    let after = text(&editor).to_owned();
    editor.undo(revision(&editor)).unwrap();
    assert_eq!(text(&editor), after);
}

#[test]
fn full_format_snapshots_and_local_text_journals_share_one_ordered_history() {
    let mut editor = editor();
    editor.replace_selection(0, "한").unwrap();
    let mut range = editor.selection().clone();
    range.anchor.scalar_offset = 0;
    range.focus.scalar_offset = 2;
    editor.set_selection(revision(&editor), range).unwrap();
    editor
        .execute_command(
            revision(&editor),
            NativeEditCommand::FormatCharacters(NativeCharacterFormatting {
                bold: Some(true),
                ..Default::default()
            }),
        )
        .unwrap();
    let formatted =
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap();
    let mut caret = editor.selection().focus.clone();
    caret.scalar_offset = 2;
    editor
        .set_selection(
            revision(&editor),
            NativeTextSelection {
                anchor: caret.clone(),
                focus: caret,
            },
        )
        .unwrap();
    editor.replace_selection(revision(&editor), "글").unwrap();
    let final_value =
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap();
    editor.undo(revision(&editor)).unwrap();
    assert_eq!(
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap(),
        formatted
    );
    editor.undo(revision(&editor)).unwrap();
    editor.undo(revision(&editor)).unwrap();
    assert_eq!(text(&editor), "앞😀뒤");
    for _ in 0..3 {
        editor.redo(revision(&editor)).unwrap();
    }
    assert_eq!(
        serde_json::to_value(&editor.session().document().document().sections[0].paragraphs)
            .unwrap(),
        final_value
    );
    assert!(matches!(
        editor.set_history_byte_budget(0, 1024),
        Err(NativeHostError::StaleRevision { .. })
    ));
}
