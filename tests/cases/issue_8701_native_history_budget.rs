//! 문서 비교에서는 개체 앵커·글상자 방향·글머리표 글자 모양을 구분한다. 한글 3.0의 조합 취소는 저장 줄과 공백 보정을 원문과 대조한다.
//! 관계형·고정형 검사. 바이트 상한과 실행 취소 가능 여부를 대조하고 한글·이모지 편집을 왕복한다.
//! 주석 갱신 2026-12-28 11:11 KST. 직전 변경 e2221a16c1c (2026-12-28 10:59 KST).
//! 합성 문서의 별도 8 MiB 스트림을 유지하면서 한 글자를 입력하면 이력이 512 KiB 미만이어야 한다.
//! Undo·Redo의 문단, 원시 스트림과 선택을 편집 전후 상태와 비교하고 HWP·HWPX로 두 번 저장해 다시 연다.
//! 근거는 `src/native_host/history.rs`와 `bindings/README.md`의 본문 편집·Undo 계약이다.
//! 바이트 예산과 문서 상태를 검사하므로 독립 한컴 Print PDF의 페이지 픽셀 일치율은 비해당이다.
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

#[test]
fn document_history_separates_anchor_direction_and_bullet_style_changes() {
    use rhwp::model::control::Control;
    use rhwp::model::shape::{RectangleShape, ShapeObject, TextBox};
    use rhwp::model::style::{Bullet, HeadType};

    let snapshot = |anchor: usize, direction: u32, reference: u32, size: i32| {
        let mut core = DocumentCore::new_empty();
        core.create_blank_document_native().unwrap();
        core.insert_text_native(0, 0, 0, "가나").unwrap();
        let mut doc = core.document().clone();
        let info = &mut doc.doc_info;
        let mut bullet_style = info.char_shapes[0].clone();
        bullet_style.base_size = size;
        info.char_shapes.push(bullet_style);
        let id = (info.char_shapes.len() - 1) as u32;
        info.bullets.push(Bullet {
            bullet_char: '●',
            char_shape_id: if reference == 0 { id } else { reference },
            ..Bullet::default()
        });
        let p = &mut doc.sections[0].paragraphs[0];
        let ps = &mut info.para_shapes[p.para_shape_id as usize];
        ps.head_type = HeadType::Bullet;
        ps.numbering_id = info.bullets.len() as u16;
        let mut rect = RectangleShape::default();
        rect.common.treat_as_char = true;
        rect.drawing.text_box = Some(TextBox {
            list_attr: direction,
            ..TextBox::default()
        });
        p.controls
            .push(Control::Shape(Box::new(ShapeObject::Rectangle(rect))));
        for offset in &mut p.char_offsets[anchor..] {
            *offset += 8;
        }
        // Resolve the newly added character style just as loading the document would.
        core.set_document(doc);
        let session = NativeDocumentSession::from_core(core);
        let mut chunk = session.document_history(session.revision(), 0, 0).unwrap();
        let row = chunk.paragraphs.remove(0);
        (row.controls.last().unwrap().hash.clone(), row.format_hash)
    };
    let original = snapshot(0, 0, 0, 1100);
    assert_ne!(original.0, snapshot(1, 0, 0, 1100).0);
    assert_ne!(original.0, snapshot(0, 1, 0, 1100).0);
    assert_eq!(original.0, snapshot(0, 8, 0, 1100).0);
    assert_ne!(original.1, snapshot(0, 0, 0, 1300).1);
    assert_ne!(original.1, snapshot(0, 0, u32::MAX, 1100).1);
}

#[test]
fn cancelled_preedit_restores_hwp3_saved_lines_and_space_corrections() {
    let core = DocumentCore::from_bytes(include_bytes!("../../samples/hwp3-sample10.hwp")).unwrap();
    // Same paragraph and saved correction slots as issue_8371_hwp3_stored_space_correction.
    let p = &core.document().sections[0].paragraphs[7414];
    assert!(p
        .hwp3_saved_space_corrections
        .iter()
        .any(|&(_, correction)| correction != 0));
    let before = (
        p.text.clone(),
        p.hwp3_saved_space_corrections.clone(),
        serde_json::to_value(&p.line_segs).unwrap(),
    );
    let caret = NativeTextPosition {
        section: 0,
        paragraph: 7414,
        scalar_offset: 1,
        inline_affinity: 0,
        cell_path: vec![],
    };
    let selection = NativeTextSelection {
        anchor: caret.clone(),
        focus: caret,
    };
    let mut editor =
        NativeEditor::new(NativeDocumentSession::from_core(core), selection.clone()).unwrap();
    let id = editor.begin_composition(0).unwrap().composition_id.unwrap();
    let rev = editor.update_composition(0, id, "ㅎ").unwrap().revision;
    editor.cancel_composition(rev, id).unwrap();
    let p = &editor.session().document().document().sections[0].paragraphs[7414];
    assert_eq!(editor.selection(), &selection);
    assert_eq!(p.text, before.0);
    assert_eq!(p.hwp3_saved_space_corrections, before.1);
    assert_eq!(serde_json::to_value(&p.line_segs).unwrap(), before.2);
}
