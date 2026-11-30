//! Public native editing commands must preserve the body selection and apply an entire header/footer change atomically.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::NativeTextSelection;
use rhwp::native_host::editor::{NativeEditOutcome, NativeEditor};
use rhwp::native_host::{NativeDocumentSession, NativeHostError};
use rhwp::DocumentCore;
use serde_json::{json, Value};

fn editor(session: NativeDocumentSession) -> NativeEditor {
    let start = session
        .page_setup(0, Some(0), None)
        .unwrap()
        .start_position
        .unwrap();
    NativeEditor::new(
        session,
        NativeTextSelection {
            anchor: start.clone(),
            focus: start,
        },
    )
    .unwrap()
}

fn edit(
    editor: &mut NativeEditor,
    revision: u64,
    is_header: bool,
    paragraphs: Value,
) -> Result<NativeEditOutcome, NativeHostError> {
    let command = serde_json::from_value(json!({
        "command": "setHeaderFooterText", "section": 0, "isHeader": is_header, "applyTo": 0,
        "paragraphs": paragraphs
    }))
    .unwrap();
    editor
        .execute_command(revision, command)
        .map(|result| result.outcome)
}

fn paragraphs(editor: &NativeEditor, revision: u64, is_header: bool) -> Value {
    serde_json::to_value(
        editor
            .session()
            .header_footer(revision, 0, is_header)
            .unwrap(),
    )
    .unwrap()["paragraphs"]
        .clone()
}

#[test]
fn creates_edits_and_undoes_footer_paragraphs_in_one_transaction() {
    let mut editor = editor(NativeDocumentSession::new_blank().unwrap());
    let first = edit(
        &mut editor,
        0,
        false,
        json!([{"paragraph":0, "text":"왼쪽 😀\r\n기존"}]),
    )
    .unwrap();
    let changed = edit(
        &mut editor,
        first.revision,
        false,
        json!([
            {"paragraph":0, "text":"왼쪽\n줄 😀"}, {"paragraph":1, "text":"새 끝"}
        ]),
    )
    .unwrap();
    let expected = |texts: &[&str]| {
        Value::Array(
            texts
                .iter()
                .map(|text| json!({"editable":true,"text":text}))
                .collect(),
        )
    };
    assert_eq!(
        paragraphs(&editor, changed.revision, false),
        expected(&["왼쪽", "줄 😀", "새 끝"])
    );
    assert_eq!(changed.selection, first.selection);
    let undone = editor.undo(changed.revision).unwrap();
    assert_eq!(
        paragraphs(&editor, undone.revision, false),
        expected(&["왼쪽 😀", "기존"])
    );
}

#[test]
fn protects_document_fields_before_mutating_any_paragraph() {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.create_header_footer_native(0, true, 0).unwrap();
    core.replace_range_in_header_footer_native(0, true, 0, 0, 0, 0, 0, "앞\n쪽 번호 ")
        .unwrap();
    core.insert_field_in_hf_native(0, true, 0, 1, 5, 1).unwrap();
    let mut editor = editor(NativeDocumentSession::from_core(core));
    let before = paragraphs(&editor, 0, true);
    assert_eq!(before[0]["editable"], true);
    assert_eq!(before[0]["text"], "앞");
    assert_eq!(before[1]["editable"], false);
    let result = edit(
        &mut editor,
        0,
        true,
        json!([
            {"paragraph":0, "text":"뒤"}, {"paragraph":1, "text":""}
        ]),
    );
    assert!(matches!(result, Err(NativeHostError::Unsupported(_))));
    assert!(!editor.can_undo());
    assert_eq!(paragraphs(&editor, 0, true), before);
}
