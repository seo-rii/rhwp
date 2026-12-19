//! 관계형 검사. 글자처럼 취급한 표의 앞·뒤, 연속한 두 표 사이의 입력 위치를 키 이동 및 IME와 대조한다.
//! 주석 갱신 2026-12-01T03:31:37+09:00. 직전 파일 변경 2026-11-30T19:16:48+09:00 (b71997ae8108a0d9ab7f07adcbb1d2faf4d58e9e).
//! 본문과 바깥 표 셀에 만든 표에서 ㅎ→하→한 조합·취소와 Undo 후의 본문 및 위치를 비교한다.
//! 같은 스칼라 오프셋에서 객체를 하나씩 지나갈 때 inline affinity만 바뀌어야 한다.
//! 근거는 `src/document_core/native_interaction.rs`의 위치 표현 및 `bindings/README.md`의 IME 문맥이다.
//! 문자열과 논리 위치의 대응을 검사하므로 독립 한컴 Print PDF의 페이지 픽셀 일치율은 비해당이다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::{
    NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
};
use rhwp::model::control::Control;
use rhwp::native_host::commands::NativeEditCommand;
use rhwp::native_host::editor::NativeEditor;
use rhwp::native_host::{NativeDocumentSession, NativeHostError};
use rhwp::DocumentCore;

fn fixture(nested: bool, adjacent: bool) -> NativeEditor {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    let mut position = NativeTextPosition {
        section: 0,
        paragraph: 0,
        scalar_offset: 0,
        cell_path: Vec::new(),
        inline_affinity: 0,
    };
    if nested {
        core.paste_html_native(0, 0, 0,
            "<table><tr><td><table><tr><td>inner</td></tr></table></td><td>neighbor</td></tr></table>").unwrap();
    } else {
        core.create_table_native(0, 0, 0, 1, 1).unwrap();
    }
    let mut document = core.document().clone();
    let (paragraph, control) = document.sections[0]
        .paragraphs
        .iter()
        .enumerate()
        .find_map(|(p, paragraph)| {
            paragraph
                .controls
                .iter()
                .position(|control| matches!(control, Control::Table(_)))
                .map(|c| (p, c))
        })
        .unwrap();
    position.paragraph = paragraph as u32;
    let host = if nested {
        let Control::Table(outer) =
            &mut document.sections[0].paragraphs[paragraph].controls[control]
        else {
            unreachable!()
        };
        let inner_paragraph = outer.cells[0]
            .paragraphs
            .iter()
            .position(|paragraph| {
                paragraph
                    .controls
                    .iter()
                    .any(|control| matches!(control, Control::Table(_)))
            })
            .unwrap();
        position.cell_path.push(NativeCellPathEntry {
            control: control as u32,
            cell: 0,
            paragraph: inner_paragraph as u32,
        });
        &mut outer.cells[0].paragraphs[inner_paragraph]
    } else {
        &mut document.sections[0].paragraphs[paragraph]
    };
    for control in &mut host.controls {
        if let Control::Table(table) = control {
            table.common.treat_as_char = true;
        }
    }
    if adjacent {
        let item = host
            .controls
            .iter()
            .find(|control| matches!(control, Control::Table(_)))
            .unwrap()
            .clone();
        host.controls.push(item);
    }
    core.set_document(document);
    NativeEditor::new(
        NativeDocumentSession::from_core(core),
        NativeTextSelection {
            anchor: position.clone(),
            focus: position,
        },
    )
    .unwrap()
}

fn command(editor: &mut NativeEditor, command: NativeEditCommand) {
    editor
        .execute_command(editor.session().revision(), command)
        .unwrap();
}
fn right(editor: &mut NativeEditor) {
    command(
        editor,
        NativeEditCommand::MoveRight {
            extend_selection: false,
        },
    );
}
fn left(editor: &mut NativeEditor) {
    command(
        editor,
        NativeEditCommand::MoveLeft {
            extend_selection: false,
        },
    );
}
fn text(editor: &NativeEditor) -> String {
    editor
        .ime_context(editor.session().revision())
        .unwrap()
        .text
}

#[test]
fn body_and_nested_cell_typing_ime_and_delete_preserve_the_same_object_boundary() {
    for nested in [false, true] {
        let mut editor = fixture(nested, false);
        editor.replace_selection(0, "앞").unwrap();
        assert_eq!(editor.selection().focus.scalar_offset, 1);
        assert_eq!(editor.selection().focus.inline_affinity, 0);
        right(&mut editor);
        assert_eq!(editor.selection().focus.inline_affinity, 1);
        let after_object = editor.selection().clone();
        let context = editor.ime_context(editor.session().revision()).unwrap();
        assert_eq!(context.start_inline_affinity, 1);
        assert!(
            context.text.is_empty(),
            "surrounding text must stop at the preceding object"
        );
        let id = editor
            .begin_composition(editor.session().revision())
            .unwrap()
            .composition_id
            .unwrap();
        for syllable in ["ㅎ", "하", "한"] {
            editor
                .update_composition(editor.session().revision(), id, syllable)
                .unwrap();
            assert_eq!(text(&editor), syllable);
        }
        editor
            .cancel_composition(editor.session().revision(), id)
            .unwrap();
        assert_eq!(editor.selection(), &after_object);
        assert!(text(&editor).is_empty());
        editor
            .replace_selection(editor.session().revision(), "😀나")
            .unwrap();
        assert_eq!(text(&editor), "😀나");
        left(&mut editor);
        left(&mut editor);
        assert_eq!(editor.selection().focus.scalar_offset, 1);
        assert_eq!(editor.selection().focus.inline_affinity, 1);
        command(&mut editor, NativeEditCommand::DeleteBackward {});
        assert_eq!(text(&editor), "앞😀나");
        editor.undo(editor.session().revision()).unwrap();
        assert_eq!(editor.selection(), &after_object);
        assert_eq!(text(&editor), "😀나");
        let mut invalid = editor.selection().clone();
        invalid.focus.inline_affinity = 2;
        let revision = editor.session().revision();
        assert!(matches!(
            editor.set_selection(revision, invalid),
            Err(NativeHostError::InvalidArgument(_))
        ));
        assert_eq!(editor.session().revision(), revision);
    }
}

#[test]
fn adjacent_inline_slots_keep_a_distinct_gap_for_text_and_selection() {
    let mut editor = fixture(false, true);
    right(&mut editor);
    assert_eq!(editor.selection().focus.scalar_offset, 0);
    assert_eq!(editor.selection().focus.inline_affinity, 1);
    let before = editor.selection().clone();
    editor.replace_selection(0, "사이").unwrap();
    assert_eq!(text(&editor), "사이");
    editor.undo(editor.session().revision()).unwrap();
    assert_eq!(editor.selection(), &before);
    assert!(text(&editor).is_empty());
    right(&mut editor);
    assert_eq!(editor.selection().focus.inline_affinity, 2);
    left(&mut editor);
    assert_eq!(editor.selection().focus.inline_affinity, 1);
    command(&mut editor, NativeEditCommand::DeleteForward {});
    editor.undo(editor.session().revision()).unwrap();
    assert_eq!(editor.selection().focus.inline_affinity, 1);
}

#[test]
fn hwp_save_preserves_all_three_caret_positions_around_adjacent_inline_tables() {
    use rhwp::model::control::CTRL_CHAR_CODE_UNITS;
    use rhwp::native_host::save::NativeSaveFormat;

    let mut editor = fixture(false, true);
    let paragraph = editor.selection().focus.paragraph;
    let host = &editor.session().document().document().sections[0].paragraphs[paragraph as usize];
    assert!(host.text.is_empty());
    assert!(host.char_offsets.is_empty());
    // The blank document can have section controls before the two inline tables.
    let first_table = host
        .controls
        .iter()
        .position(|control| matches!(control, Control::Table(_)))
        .unwrap() as u32;

    for affinity in 0..=2 {
        if affinity > 0 {
            right(&mut editor);
        }
        assert_eq!(editor.selection().focus.scalar_offset, 0);
        assert_eq!(editor.selection().focus.inline_affinity, affinity);
        let save = editor.prepare_save(NativeSaveFormat::Hwp).unwrap();
        assert!(save.caret_saved());
        let reopened = DocumentCore::from_bytes(save.bytes()).unwrap();
        let properties = &reopened.document().doc_properties;
        assert_eq!(properties.caret_para_id, paragraph);
        assert_eq!(
            properties.caret_char_pos,
            (first_table + affinity) * CTRL_CHAR_CODE_UNITS,
            "inline affinity {affinity}"
        );
        editor.cancel_save(save.token()).unwrap();
    }
}
