//! A retained PDF rule inside a nested table coexists with independent parent-cell paint.
//! The source HWPX retains the imported native-pen-blue.pdf crops used by native_nested_border_contract.py.
#![cfg(not(target_arch = "wasm32"))]
use rhwp::document_core::native_interaction::{
    NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
};
use rhwp::model::control::Control;
use rhwp::native_host::{
    commands::{NativeEditCommand, NativeTableGridAction},
    editor::NativeEditor,
    save::NativeSaveFormat,
    NativeDocumentSession,
};
use rhwp::DocumentCore;

const SOURCE: &[u8] =
    include_bytes!("../../bindings/Native/tests/fixtures/nested-cell-retained-rule.hwpx");
const FRAME_ID: u32 = 888_000;

fn fixture(x: u32) -> (NativeEditor, NativeTextSelection) {
    let mut core = DocumentCore::from_bytes(SOURCE).unwrap();
    let mut model = core.document().clone();
    let (pi, ti) = model.sections[0]
        .paragraphs
        .iter()
        .enumerate()
        .find_map(|(pi, p)| {
            p.controls
                .iter()
                .position(|v| matches!(v, Control::Table(_)))
                .map(|ti| (pi, ti))
        })
        .unwrap();
    let Control::Table(outer) = &mut model.sections[0].paragraphs[pi].controls[ti] else {
        unreachable!()
    };
    let (cp, child_slot) = outer.cells[0]
        .paragraphs
        .iter()
        .enumerate()
        .find_map(|(cp, p)| {
            p.controls
                .iter()
                .position(|v| matches!(v, Control::Table(_)))
                .map(|slot| (cp, slot))
        })
        .unwrap();
    let host = &mut outer.cells[0].paragraphs[cp];
    let Control::Table(inner) = &host.controls[child_slot] else {
        unreachable!()
    };
    let mut picture = inner.cells[0].paragraphs[0]
        .controls
        .iter()
        .find_map(|v| {
            if let Control::Picture(p) = v {
                Some(p.clone())
            } else {
                None
            }
        })
        .unwrap();
    picture.common.instance_id = FRAME_ID;
    picture.common.horizontal_offset = x;
    picture.common.vertical_offset = 200;
    picture.common.cell_border_paint = None;
    picture.common.cell_frame_paint = true;
    picture.border_paint_fingerprint = None;
    host.controls.push(Control::Picture(picture));
    core.set_document(model);
    // Exercise the importer/sidecar's restored frame role before editing.
    let bytes = core.export_hwpx_native().unwrap();
    let session = NativeDocumentSession::open_bytes(&bytes, None).unwrap();
    let point = NativeTextPosition {
        section: 0,
        paragraph: pi as u32,
        scalar_offset: 0,
        inline_affinity: 0,
        cell_path: vec![
            NativeCellPathEntry {
                control: ti as u32,
                cell: 0,
                paragraph: cp as u32,
            },
            NativeCellPathEntry {
                control: child_slot as u32,
                cell: 0,
                paragraph: 0,
            },
        ],
    };
    let selection = NativeTextSelection {
        anchor: point.clone(),
        focus: point,
    };
    (
        NativeEditor::new(session, selection.clone()).unwrap(),
        selection,
    )
}

fn state(core: &DocumentCore, pos: &NativeTextPosition) -> (u16, u16, u32, u32, bool, String) {
    let Control::Table(outer) = &core.document().sections[0].paragraphs[pos.paragraph as usize]
        .controls[pos.cell_path[0].control as usize]
    else {
        unreachable!()
    };
    let host = &outer.cells[0].paragraphs[pos.cell_path[0].paragraph as usize];
    let Control::Table(inner) = &host.controls[pos.cell_path[1].control as usize] else {
        unreachable!()
    };
    let frame = host
        .controls
        .iter()
        .find_map(|v| match v {
            Control::Picture(p) if p.common.instance_id == FRAME_ID => Some(p),
            _ => None,
        })
        .unwrap();
    (
        inner.row_count,
        inner.col_count,
        frame.common.horizontal_offset,
        frame.common.vertical_offset,
        frame.common.cell_frame_paint,
        outer.cells[1]
            .paragraphs
            .iter()
            .map(|p| p.text.as_str())
            .collect(),
    )
}

#[test]
fn grid_edits_preserve_disjoint_parent_frame_with_undo_and_both_file_formats() {
    let (mut editor, selection) = fixture(39_000);
    let original = state(editor.session().document(), &selection.focus);
    assert_eq!(original, (2, 2, 39_000, 200, true, "sibling".into()));
    let edit = NativeEditCommand::EditTableGrid {
        selection: selection.clone(),
        all: false,
        cells: vec![],
        action: NativeTableGridAction::DeleteRow {},
    };
    let result = editor.execute_command(0, edit).unwrap().outcome;
    assert!(result.document_changed && result.history_changed);
    let expected = (1, 2, 39_000, 200, true, "sibling".into());
    assert_eq!(
        state(editor.session().document(), &selection.focus),
        expected
    );
    for fmt in [NativeSaveFormat::Hwp, NativeSaveFormat::Hwpx] {
        let prepared = editor.prepare_save(fmt).unwrap();
        let reopened = NativeDocumentSession::open_bytes(prepared.bytes(), None).unwrap();
        assert_eq!(state(reopened.document(), &selection.focus), expected);
    }
    let undone = editor.undo(result.revision).unwrap();
    assert_eq!(
        state(editor.session().document(), &selection.focus),
        original
    );
    editor.redo(undone.revision).unwrap();
    assert_eq!(
        state(editor.session().document(), &selection.focus),
        expected
    );
}

#[test]
fn unassigned_paint_overlapping_the_child_keeps_the_document_and_undo_stack_intact() {
    let (mut editor, selection) = fixture(18_000);
    let before = state(editor.session().document(), &selection.focus);
    assert!(before.4);
    assert!(editor
        .execute_command(
            0,
            NativeEditCommand::EditTableGrid {
                selection: selection.clone(),
                all: false,
                cells: vec![],
                action: NativeTableGridAction::DeleteRow {}
            }
        )
        .is_err());
    assert_eq!(state(editor.session().document(), &selection.focus), before);
    assert_eq!(editor.selection(), &selection);
    assert!(!editor.can_undo());
    assert_eq!(editor.session().revision(), 0);
}
