//! 관계형 검사. 안쪽 표 편집·저장·실행 취소 전후에 바깥 셀의 그림과 옆 셀의 소유·내용을 대조한다.
//! 주석 갱신 2026-12-20T08:03:06+09:00. 직전 파일 변경 2026-12-18T02:55:30+09:00 (36108e5c8de126b2af80e90c523b923caa06604b).
//! `bindings/Native/tests/fixtures/nested-cell-retained-rule.hwpx`의 안쪽 그림을 바깥 셀에도 배치한다.
//! 합성한 부모 줄을 셀 폭에 맞춘 뒤, 편집 전에 실제 안쪽 표와 바깥 그림의 교집합도 확인한다.
//! 서로 떨어진 경우 안쪽 표의 행만 줄고 HWP·HWPX 재열기 후에도 지정한 그림의 HWPUNIT 위치가 유지된다.
//! 겹친 경우 문서·선택·이력의 원자적 보존을 검사한다. 별도 실물 PDF 선과의 대조는
//! `bindings/Native/tests/native_nested_border_contract.py`에 있다. 이 검사는 모델 소유권과 저장값을
//! 비교하므로 독립 한컴 Print PDF의 페이지 픽셀 일치율은 비해당이다.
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
use rhwp::renderer::render_tree::RenderNodeType;
use rhwp::DocumentCore;

const SOURCE: &[u8] =
    include_bytes!("../../bindings/Native/tests/fixtures/nested-cell-retained-rule.hwpx");
const FRAME_ID: u32 = 888_000;

fn fixture(x: u32, short_prefix: bool) -> (NativeEditor, NativeTextSelection) {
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
    let parent_width = outer.cells[0].width;
    let host = &mut outer.cells[0].paragraphs[cp];
    // 원본의 16,000 HU짜리 줄에는 36,000 HU인 자식 표만으로도 폭을 초과한다.
    // 합성한 한 줄에서 앞 글자와 표가 같은 줄을 소유하도록 부모 칸의 폭을 준다.
    let [line] = host.line_segs.as_mut_slice() else {
        panic!("부모 표의 단일 저장 줄");
    };
    line.segment_width = i32::try_from(parent_width).unwrap();
    if short_prefix {
        // "before" 6자와 문단 여백이 4,000 HU를 차지하면 36,000 HU짜리
        // 인라인 표가 칸의 오른쪽 끝까지 닿는다. 분리 사례만 앞 글자를
        // 하나 남겨 표와 x=39,000의 그림 사이에 빈 공간을 확보한다.
        assert_eq!(host.text, "before");
        assert_eq!(host.delete_text_at(1, 5), 5);
    }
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
    // 보호 코드가 다른 사유로 편집을 거절해도 겹침 검사가 통과하지 않도록
    // 재열기 직후의 표와 그림을 각각 한 번만 찾아 실제 배치부터 대조한다.
    let tree = session.document().build_page_render_tree(0).unwrap();
    let mut pending = vec![&tree.root];
    let (mut child, mut drawing) = (None, None);
    while let Some(node) = pending.pop() {
        pending.extend(&node.children);
        match &node.node_type {
            RenderNodeType::Table(t) if t.cell_context.is_some() => {
                assert!(child.replace(node.bbox).is_none());
            }
            RenderNodeType::Image(i)
                if i.cell_context.as_ref().is_some_and(|c| c.path.len() == 1) =>
            {
                assert!(drawing.replace(node.bbox).is_none());
            }
            _ => {}
        }
    }
    assert_eq!(
        child.unwrap().intersects(&drawing.unwrap()),
        !short_prefix,
        "그림 x={x}, 짧은 앞 글자={short_prefix}"
    );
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
    let (mut editor, selection) = fixture(39_000, true);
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
    assert_overlap_rejected(18_000);
    // 앞 글자가 여섯 자인 원래 셀에서는 오른쪽 끝의 그림도 표와 겹친다.
    assert_overlap_rejected(39_000);
}

fn assert_overlap_rejected(x: u32) {
    let (mut editor, selection) = fixture(x, false);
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
