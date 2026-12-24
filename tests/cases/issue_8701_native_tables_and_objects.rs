//! 관계형. 표 도구·계산식의 칸 내용과 개체 묶기·순서·캡션·차트 값의 소속을 검사한다.
//! 주석 갱신 2026-12-24T00:13:00+09:00.
//! 합성 문서와 공개 차트 표본의 글·컨트롤 소속만 본다. 절대 좌표·쪽수를 고정하지 않으므로
//! 한컴 PDF 대비 Native·fresh WASM raw 시각 측정은 비해당이다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::{
    NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
};
use rhwp::model::control::Control;
use rhwp::model::shape::ShapeObject;
use rhwp::model::table::Table;
use rhwp::native_host::commands::NativeEditCommand;
use rhwp::native_host::document_query::NativeDocumentQuery;
use rhwp::native_host::editor::NativeEditor;
use rhwp::native_host::picture_object::NativePictureObjectAddress;
use rhwp::native_host::save::NativeSaveFormat;
use rhwp::native_host::{NativeDocumentSession, NativeHostError};
use rhwp::renderer::render_tree::{BoundingBox, RenderNode, RenderNodeType};
use rhwp::DocumentCore;
use serde_json::{json, Value};

const CHART: &[u8] = include_bytes!("../../samples/chart/세로막대형/묶은세로막대형.hwpx");

fn at(paragraph: u32, scalar_offset: u32) -> NativeTextPosition {
    NativeTextPosition {
        section: 0,
        paragraph,
        scalar_offset,
        cell_path: Vec::new(),
        inline_affinity: 0,
    }
}

fn range(anchor: NativeTextPosition, focus: NativeTextPosition) -> NativeTextSelection {
    NativeTextSelection { anchor, focus }
}

fn caret(position: NativeTextPosition) -> NativeTextSelection {
    range(position.clone(), position)
}

fn open(core: DocumentCore) -> NativeEditor {
    NativeEditor::new(NativeDocumentSession::from_core(core), caret(at(0, 0))).unwrap()
}

fn blank() -> NativeEditor {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    open(core)
}

fn attempt(
    editor: &mut NativeEditor,
    command: Value,
) -> Result<Option<NativePictureObjectAddress>, NativeHostError> {
    let revision = editor.session().revision();
    let command: NativeEditCommand = serde_json::from_value(command).unwrap();
    editor
        .execute_command_with_picture(revision, command)
        .map(|(_, moved)| moved)
}

fn run(editor: &mut NativeEditor, command: Value) {
    attempt(editor, command).unwrap();
}

fn query(editor: &NativeEditor, query: Value) -> Value {
    let query: NativeDocumentQuery = serde_json::from_value(query).unwrap();
    let session = editor.session();
    serde_json::from_str(&session.document_query(session.revision(), query).unwrap()).unwrap()
}

fn select(editor: &mut NativeEditor, selection: NativeTextSelection) {
    let revision = editor.session().revision();
    editor.set_selection(revision, selection).unwrap();
}

fn type_text(editor: &mut NativeEditor, text: &str) {
    let revision = editor.session().revision();
    editor.replace_selection(revision, text).unwrap();
}

fn undo(editor: &mut NativeEditor) {
    let revision = editor.session().revision();
    editor.undo(revision).unwrap();
}

/// 문서의 표를 (문단, 컨트롤, 표)로 차례대로 모은다.
fn tables(editor: &NativeEditor) -> Vec<(u32, u32, &Table)> {
    let paragraphs = &editor.session().document().document().sections[0].paragraphs;
    paragraphs
        .iter()
        .enumerate()
        .flat_map(|(paragraph, owner)| {
            owner
                .controls
                .iter()
                .enumerate()
                .filter_map(move |(control, item)| match item {
                    Control::Table(table) => {
                        Some((paragraph as u32, control as u32, table.as_ref()))
                    }
                    _ => None,
                })
        })
        .collect()
}

/// 줄마다 칸 글을 모은다.
fn grid(editor: &NativeEditor, table: usize) -> Vec<Vec<String>> {
    let table = tables(editor)[table].2;
    (0..table.row_count)
        .map(|row| {
            (0..table.col_count)
                .map(|column| {
                    let cell = table.cell_index_at(row, column).unwrap();
                    table.cells[cell].paragraphs[0].text.clone()
                })
                .collect()
        })
        .collect()
}

fn cell(editor: &NativeEditor, table: usize, row: u16, column: u16) -> NativeTextPosition {
    let (paragraph, control, table) = tables(editor)[table];
    NativeTextPosition {
        cell_path: vec![NativeCellPathEntry {
            control,
            cell: table.cell_index_at(row, column).unwrap() as u32,
            paragraph: 0,
        }],
        ..at(paragraph, 0)
    }
}

fn block(editor: &NativeEditor, from: (u16, u16), to: (u16, u16)) -> NativeTextSelection {
    range(cell(editor, 0, from.0, from.1), cell(editor, 0, to.0, to.1))
}

fn tool(selection: NativeTextSelection, action: Value) -> Value {
    json!({ "command": "editTableTools", "selection": selection, "action": action })
}

fn table_editor(rows: &[&[&str]]) -> NativeEditor {
    let mut editor = blank();
    run(
        &mut editor,
        json!({ "command": "createTable", "rows": rows.len(), "columns": rows[0].len() }),
    );
    for (row, texts) in rows.iter().enumerate() {
        for (column, text) in texts.iter().enumerate() {
            let position = caret(cell(&editor, 0, row as u16, column as u16));
            select(&mut editor, position);
            type_text(&mut editor, text);
        }
    }
    editor
}

/// 저장한 바이트로 다시 연 편집기.
fn reopened(editor: &mut NativeEditor, format: NativeSaveFormat) -> NativeEditor {
    let saved = editor.prepare_save(format).unwrap();
    open(DocumentCore::from_bytes(saved.bytes()).unwrap())
}

#[test]
fn a_table_is_split_at_the_caret_row_and_joined_again() {
    let mut editor = table_editor(&[&["1", "2"], &["3", "4"], &["5", "6"]]);
    let top = caret(cell(&editor, 0, 0, 1));
    assert!(attempt(&mut editor, tool(top, json!({ "kind": "split" }))).is_err());
    let second = caret(cell(&editor, 0, 1, 1));
    run(&mut editor, tool(second, json!({ "kind": "split" })));
    assert_eq!(tables(&editor).len(), 2);
    assert_eq!(grid(&editor, 0), [["1", "2"]]);
    assert_eq!(grid(&editor, 1), [["3", "4"], ["5", "6"]]);
    // 커서는 나누기 전에 있던 칸을 따라간다.
    assert_eq!(editor.selection().focus, cell(&editor, 1, 0, 1));

    let first = caret(cell(&editor, 0, 0, 0));
    run(&mut editor, tool(first, json!({ "kind": "joinNext" })));
    assert_eq!(tables(&editor).len(), 1);
    assert_eq!(grid(&editor, 0), [["1", "2"], ["3", "4"], ["5", "6"]]);
    let alone = caret(cell(&editor, 0, 0, 0));
    assert!(attempt(&mut editor, tool(alone, json!({ "kind": "joinNext" }))).is_err());
    undo(&mut editor);
    undo(&mut editor);
    assert_eq!(grid(&editor, 0), [["1", "2"], ["3", "4"], ["5", "6"]]);
}

#[test]
fn a_nested_table_is_split_inside_its_cell() {
    let mut editor = table_editor(&[&["", ""]]);
    let inside = caret(cell(&editor, 0, 0, 1));
    select(&mut editor, inside.clone());
    run(
        &mut editor,
        json!({ "command": "createTable", "rows": 2, "columns": 1 }),
    );
    let nested = |editor: &NativeEditor| {
        let owner = &tables(editor)[0].2.cells[1];
        owner
            .paragraphs
            .iter()
            .flat_map(|paragraph| &paragraph.controls)
            .filter(|control| matches!(control, Control::Table(_)))
            .count()
    };
    assert_eq!(nested(&editor), 1);
    let (host, control) = tables(&editor)[0].2.cells[1]
        .paragraphs
        .iter()
        .enumerate()
        .find_map(|(host, paragraph)| {
            let control = paragraph
                .controls
                .iter()
                .position(|control| matches!(control, Control::Table(_)))?;
            Some((host as u32, control as u32))
        })
        .unwrap();
    let mut lower = inside.focus;
    lower.cell_path[0].paragraph = host;
    lower.cell_path.push(NativeCellPathEntry {
        control,
        cell: 1,
        paragraph: 0,
    });
    let split = tool(caret(lower.clone()), json!({ "kind": "split" }));
    run(&mut editor, split);
    assert_eq!(nested(&editor), 2);
    let moved = &editor.selection().focus;
    assert_eq!(moved.cell_path.len(), 2);
    assert!(moved.cell_path[0].paragraph > host);
    assert_eq!(moved.cell_path[1].cell, 0);
    // 표 안의 표에는 계산식을 넣지 않는다.
    let formula = json!({ "kind": "setFormula", "formula": "=1+2", "format": "%g" });
    let nested_caret = caret(moved.clone());
    assert!(matches!(
        attempt(&mut editor, tool(nested_caret, formula)),
        Err(NativeHostError::Unsupported(_))
    ));
}

#[test]
fn cells_get_equal_sizes_without_empty_history() {
    let mut editor = table_editor(&[&["1", "2"], &["3", "4"]]);
    let first = caret(cell(&editor, 0, 0, 0));
    let session = editor.session();
    let page = session
        .document()
        .native_caret_rect(&first.focus)
        .unwrap()
        .page;
    let resize = json!({
        "command": "resizeTableEdge", "page": page, "position": first.focus, "axis": "column",
        "fontGeneration": session.font_generation(), "boundary": 1, "delta": 1500,
    });
    run(&mut editor, resize);
    let widths = |editor: &NativeEditor| -> Vec<u32> {
        let table = tables(editor)[0].2;
        (0..2)
            .map(|column| table.cells[table.cell_index_at(0, column).unwrap()].width)
            .collect()
    };
    let before = widths(&editor);
    assert_ne!(before[0], before[1]);
    let all = json!({
        "command": "editTableTools", "selection": first, "all": true,
        "action": { "kind": "equalizeWidths" },
    });
    run(&mut editor, all.clone());
    let equal = widths(&editor);
    assert!(equal[0].abs_diff(equal[1]) <= 1);
    assert!((equal[0] + equal[1]).abs_diff(before[0] + before[1]) <= 1);
    let revision = editor.session().revision();
    run(&mut editor, all);
    assert_eq!(editor.session().revision(), revision);
    undo(&mut editor);
    assert_eq!(widths(&editor), before);
}

#[test]
fn rows_and_columns_are_swapped_into_cells_or_a_new_table() {
    let mut editor = table_editor(&[&["1", "2", "3"], &["4", "5", "6"], &["", "", ""]]);
    let swap_paste = json!({ "kind": "pasteTransposed" });
    let first = caret(cell(&editor, 0, 0, 0));
    assert!(attempt(&mut editor, tool(first.clone(), swap_paste.clone())).is_err());
    let copied = block(&editor, (0, 0), (1, 2));
    let revision = editor.session().revision();
    run(
        &mut editor,
        tool(copied, json!({ "kind": "copyTransposed" })),
    );
    assert_eq!(editor.session().revision(), revision);
    run(&mut editor, tool(first, swap_paste.clone()));
    assert_eq!(
        grid(&editor, 0),
        [["1", "4", "3"], ["2", "5", "6"], ["3", "6", ""]]
    );
    undo(&mut editor);

    let paragraphs = editor.session().document().document().sections[0]
        .paragraphs
        .len() as u32;
    run(&mut editor, tool(caret(at(paragraphs - 1, 0)), swap_paste));
    assert_eq!(tables(&editor).len(), 2);
    assert_eq!(grid(&editor, 1), [["1", "4"], ["2", "5"], ["3", "6"]]);
    assert_eq!(editor.selection().focus, cell(&editor, 1, 0, 0));
    undo(&mut editor);

    let corner = caret(cell(&editor, 0, 0, 2));
    run(&mut editor, tool(corner, json!({ "kind": "transpose" })));
    assert_eq!(
        grid(&editor, 0),
        [["1", "4", ""], ["2", "5", ""], ["3", "6", ""]]
    );
    assert_eq!(editor.selection().focus, cell(&editor, 0, 2, 0));
}

#[test]
fn a_formula_follows_the_cells_it_reads() {
    let mut editor = table_editor(&[&["10", "20", ""], &["1", "2", "3"]]);
    let total = cell(&editor, 0, 0, 2);
    let preview = |editor: &NativeEditor, formula: &str| {
        query(
            editor,
            json!({
                "kind": "formulaPreview", "position": total, "formula": formula, "format": "%.1f",
            }),
        )
    };
    assert_eq!(preview(&editor, "=A1+B1")["text"], "30.0");
    assert!(preview(&editor, "=A1+(")["error"].is_string());
    let set = |formula: &str| json!({ "kind": "setFormula", "formula": formula, "format": "%g" });
    let own_cell = tool(caret(total.clone()), set("=C1+1"));
    assert!(attempt(&mut editor, own_cell).is_err());
    run(&mut editor, tool(caret(total.clone()), set("=A1+B1")));
    assert_eq!(grid(&editor, 0)[0], ["10", "20", "30"]);
    let formula = |editor: &NativeEditor, position: &NativeTextPosition| {
        query(
            editor,
            json!({ "kind": "cellFormula", "position": position }),
        )["formula"]
            .clone()
    };
    assert_eq!(
        formula(&editor, &total),
        json!({ "formula": "=A1+B1", "format": "%g", "text": "30" })
    );
    let source = cell(&editor, 0, 0, 0);
    assert_eq!(formula(&editor, &source), Value::Null);

    // 칸을 고치면 되돌리기 한 번에 결과까지 함께 바뀐다.
    select(&mut editor, caret(source.clone()));
    type_text(&mut editor, "1");
    assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"]);
    undo(&mut editor);
    assert_eq!(grid(&editor, 0)[0], ["10", "20", "30"]);
    let revision = editor.session().revision();
    editor.redo(revision).unwrap();
    assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"]);

    // 조합한 글도 같다. 취소하면 결과도 돌아온다.
    select(&mut editor, caret(source.clone()));
    let revision = editor.session().revision();
    let id = editor
        .begin_composition(revision)
        .unwrap()
        .composition_id
        .unwrap();
    let preview = editor.update_composition(revision, id, "2").unwrap();
    assert_eq!(grid(&editor, 0)[0], ["2110", "20", "2130"]);
    editor.cancel_composition(preview.revision, id).unwrap();
    assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"]);
    let revision = editor.session().revision();
    let id = editor
        .begin_composition(revision)
        .unwrap()
        .composition_id
        .unwrap();
    let preview = editor.update_composition(revision, id, "3").unwrap();
    editor.commit_composition(preview.revision, id).unwrap();
    assert_eq!(grid(&editor, 0)[0], ["3110", "20", "3130"]);
    undo(&mut editor);
    assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"]);

    // 모바일 입력기가 보내는 편집도 같다.
    let ime = |editor: &mut NativeEditor, edit: Value| {
        let revision = editor.session().revision();
        let context = editor.ime_edit_context(revision).unwrap();
        let edit = serde_json::from_value(edit).unwrap();
        editor.apply_ime_edit(revision, &context, edit).unwrap();
    };
    let first = |text: &str| json!({ "range": { "start": 0, "end": 1 }, "text": text });
    for edit in [
        json!({ "kind": "commit", "replacement": first("7") }),
        json!({ "kind": "commitBatch", "replacements": [first("7")] }),
    ] {
        select(&mut editor, caret(source.clone()));
        ime(&mut editor, edit.clone());
        assert_eq!(grid(&editor, 0)[0], ["710", "20", "730"], "{edit}");
        undo(&mut editor);
        assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"], "{edit}");
    }

    for format in [NativeSaveFormat::Hwp, NativeSaveFormat::Hwpx] {
        let mut saved = reopened(&mut editor, format);
        assert_eq!(formula(&saved, &total)["formula"], "=A1+B1");
        select(&mut saved, caret(source.clone()));
        type_text(&mut saved, "9");
        assert_eq!(grid(&saved, 0)[0], ["9110", "20", "9130"]);
    }

    let remove = tool(caret(total.clone()), json!({ "kind": "removeFormula" }));
    run(&mut editor, remove.clone());
    assert_eq!(grid(&editor, 0)[0], ["110", "20", "130"]);
    assert_eq!(formula(&editor, &total), Value::Null);
    let revision = editor.session().revision();
    run(&mut editor, remove);
    assert_eq!(editor.session().revision(), revision);
}

#[test]
fn a_block_formula_fills_the_empty_edge() {
    let mut editor = table_editor(&[&["1", "2", ""], &["3", "4", ""], &["", "", ""]]);
    let sum = |function: &str| json!({ "kind": "blockFormula", "function": function });
    let ambiguous = block(&editor, (0, 0), (2, 2));
    assert!(attempt(&mut editor, tool(ambiguous, sum("sum"))).is_err());
    let rows = block(&editor, (0, 0), (1, 2));
    run(&mut editor, tool(rows, sum("sum")));
    assert_eq!(
        grid(&editor, 0),
        [["1", "2", "3"], ["3", "4", "7"], ["", "", ""]]
    );
    let columns = block(&editor, (0, 0), (2, 1));
    run(&mut editor, tool(columns, sum("product")));
    assert_eq!(grid(&editor, 0)[2], ["3", "8", ""]);
    undo(&mut editor);
    assert_eq!(grid(&editor, 0)[2], ["", "", ""]);
}

#[test]
fn number_shapes_change_text_and_formula_formats() {
    let mut editor = table_editor(&[&["-1234567", "이름", ""], &["1.5", "", ""]]);
    let formula = json!({ "kind": "setFormula", "formula": "=A1*2", "format": "%g" });
    let total = caret(cell(&editor, 0, 0, 2));
    run(&mut editor, tool(total, formula));
    let all = |change: &str, editor: &NativeEditor| {
        json!({
            "command": "editTableTools", "all": true, "selection": caret(cell(editor, 0, 0, 0)),
            "action": { "kind": "numberFormat", "change": change },
        })
    };
    let command = all("toggleThousands", &editor);
    run(&mut editor, command.clone());
    assert_eq!(grid(&editor, 0)[0], ["-1,234,567", "이름", "-2,469,134"]);
    run(&mut editor, command);
    assert_eq!(grid(&editor, 0)[0], ["-1234567", "이름", "-2469134"]);
    let command = all("addDecimal", &editor);
    run(&mut editor, command);
    assert_eq!(grid(&editor, 0)[0], ["-1234567.0", "이름", "-2469134.0"]);
    assert_eq!(grid(&editor, 0)[1][0], "1.50");
    let command = all("removeDecimal", &editor);
    run(&mut editor, command);
    assert_eq!(grid(&editor, 0)[0], ["-1234567", "이름", "-2469134"]);
    assert_eq!(grid(&editor, 0)[1][0], "1.5");
}

fn shape(editor: &mut NativeEditor, kind: &str) {
    let last = editor.session().document().document().sections[0]
        .paragraphs
        .len() as u32
        - 1;
    select(editor, caret(at(last, 0)));
    insert_shape(editor, kind);
}

fn insert_shape(editor: &mut NativeEditor, kind: &str) {
    run(
        editor,
        json!({ "command": "insertShape", "shape": kind, "width": 7200, "height": 3600 }),
    );
}

/// 문서의 도형 주소를 차례대로 모은다.
fn shapes(editor: &NativeEditor) -> Vec<NativePictureObjectAddress> {
    let paragraphs = &editor.session().document().document().sections[0].paragraphs;
    let mut found = Vec::new();
    for (paragraph, owner) in paragraphs.iter().enumerate() {
        for (control, item) in owner.controls.iter().enumerate() {
            if matches!(item, Control::Shape(_)) {
                found.push(NativePictureObjectAddress {
                    section: 0,
                    paragraph: paragraph as u32,
                    control: control as u32,
                    cell_path: Vec::new(),
                });
            }
        }
    }
    found
}

fn shape_at<'a>(editor: &'a NativeEditor, object: &NativePictureObjectAddress) -> &'a ShapeObject {
    let owner =
        &editor.session().document().document().sections[0].paragraphs[object.paragraph as usize];
    match &owner.controls[object.control as usize] {
        Control::Shape(shape) => shape,
        _ => panic!("도형이 아니다"),
    }
}

fn arrange(action: Value) -> Value {
    json!({ "command": "arrangeObjects", "action": action })
}

fn state(editor: &NativeEditor, object: &NativePictureObjectAddress) -> Value {
    query(editor, json!({ "kind": "objectState", "object": object }))
}

/// 그려진 사각형·타원의 자리. 그리는 차례대로다.
fn drawn(editor: &NativeEditor) -> Vec<BoundingBox> {
    fn collect(node: &RenderNode, found: &mut Vec<BoundingBox>) {
        let shape = match &node.node_type {
            RenderNodeType::Rectangle(shape) => shape.control_index,
            RenderNodeType::Ellipse(shape) => shape.control_index,
            _ => None,
        };
        if shape.is_some() {
            found.push(node.bbox);
        }
        node.children.iter().for_each(|child| collect(child, found));
    }
    let tree = editor
        .session()
        .document()
        .build_page_render_tree(0)
        .unwrap();
    let mut found = Vec::new();
    collect(&tree.root, &mut found);
    found
}

fn line_heights(editor: &NativeEditor) -> Vec<i32> {
    let paragraphs = &editor.session().document().document().sections[0].paragraphs;
    paragraphs
        .iter()
        .map(|paragraph| {
            paragraph
                .line_segs
                .iter()
                .map(|line| line.line_height)
                .sum()
        })
        .collect()
}

/// 글자처럼 취급하는 도형을 묶으면 줄이 묶음 높이를 따라야 한다. 이전 줄 높이가 남으면
/// 묶음이 줄 위로 밀려 앞 글과 겹치거나 쪽 밖으로 나간다.
#[test]
fn grouping_inline_shapes_keeps_them_where_they_were() {
    let mut editor = blank();
    type_text(&mut editor, "앞 글");
    shape(&mut editor, "rectangle");
    shape(&mut editor, "ellipse");
    let (before, heights) = (drawn(&editor), line_heights(&editor));
    assert_eq!(before.len(), 2);
    let near = |a: f64, b: f64| (a - b).abs() < 1.0;

    let objects = shapes(&editor);
    let group = arrange(json!({ "kind": "group", "objects": objects }));
    let grouped = attempt(&mut editor, group).unwrap().unwrap();
    let after = drawn(&editor);
    assert_eq!(after.len(), 2);
    for (was, is) in before.iter().zip(&after) {
        assert!(near(was.x, is.x) && near(was.y, is.y), "{was:?} → {is:?}");
    }
    let height = shape_at(&editor, &grouped).common().height as i32;
    let grown = line_heights(&editor);
    assert!(grown[grouped.paragraph as usize] >= height, "{grown:?}");
    // 도형이 빠진 문단의 줄은 도형 높이를 더는 차지하지 않는다.
    let left = objects.iter().map(|object| object.paragraph as usize);
    for paragraph in left.filter(|&paragraph| paragraph != grouped.paragraph as usize) {
        assert!(grown[paragraph] < heights[paragraph], "{grown:?}");
    }

    run(
        &mut editor,
        arrange(json!({ "kind": "ungroup", "object": grouped })),
    );
    let parts = drawn(&editor);
    assert_eq!(parts.len(), 2);
    assert!(
        parts.iter().all(|part| part.y >= before[0].y - 1.0),
        "{parts:?}"
    );
    undo(&mut editor);
    undo(&mut editor);
    assert_eq!(line_heights(&editor), heights);
}

#[test]
fn shapes_are_grouped_reordered_and_ungrouped() {
    let mut editor = blank();
    shape(&mut editor, "rectangle");
    shape(&mut editor, "ellipse");
    let before = shapes(&editor);
    assert_eq!(before.len(), 2);
    let order = |editor: &NativeEditor, object| shape_at(editor, object).z_order();
    let to = |object: &NativePictureObjectAddress, to: &str| {
        arrange(json!({ "kind": "order", "object": object, "to": to }))
    };
    run(&mut editor, to(&before[0], "front"));
    assert!(order(&editor, &before[0]) > order(&editor, &before[1]));
    let revision = editor.session().revision();
    run(&mut editor, to(&before[0], "front"));
    assert_eq!(editor.session().revision(), revision);
    run(&mut editor, to(&before[0], "backward"));
    assert!(order(&editor, &before[0]) < order(&editor, &before[1]));

    let one = arrange(json!({ "kind": "group", "objects": [before[0]] }));
    assert!(attempt(&mut editor, one).is_err());
    let group = arrange(json!({ "kind": "group", "objects": before }));
    let grouped = attempt(&mut editor, group).unwrap().unwrap();
    assert_eq!(shapes(&editor), std::slice::from_ref(&grouped));
    let ShapeObject::Group(group) = shape_at(&editor, &grouped) else {
        panic!("묶은 개체가 아니다");
    };
    assert_eq!(group.children.len(), 2);
    let found = state(&editor, &grouped);
    assert_eq!(found["canUngroup"], true);
    assert_eq!(found["canCaption"], false);

    let mut saved = reopened(&mut editor, NativeSaveFormat::Hwpx);
    let address = shapes(&saved).remove(0);
    run(
        &mut saved,
        arrange(json!({ "kind": "ungroup", "object": address })),
    );
    assert_eq!(shapes(&saved).len(), 2);
    run(
        &mut editor,
        arrange(json!({ "kind": "ungroup", "object": grouped })),
    );
    let after = shapes(&editor);
    assert_eq!(after.len(), 2);
    let again = arrange(json!({ "kind": "ungroup", "object": after[0] }));
    assert!(attempt(&mut editor, again).is_err());
    undo(&mut editor);
    undo(&mut editor);
    assert_eq!(shapes(&editor), before);
}

/// 개체 하나가 없어지고 글은 남으며, 되돌리면 같은 자리에 돌아온다.
fn check_delete(editor: &mut NativeEditor, object: &NativePictureObjectAddress) {
    let host = |editor: &NativeEditor| {
        let document = editor.session().document().document();
        let paragraph = &document.sections[0].paragraphs[object.paragraph as usize];
        let paragraph = match object.cell_path.first() {
            None => paragraph,
            Some(step) => match &paragraph.controls[step.control as usize] {
                Control::Table(table) => {
                    &table.cells[step.cell as usize].paragraphs[step.paragraph as usize]
                }
                _ => panic!("표 안의 개체가 아니다"),
            },
        };
        (paragraph.text.clone(), paragraph.controls.len())
    };
    let (text, controls) = host(editor);
    assert_eq!(state(editor, object)["canDelete"], true);
    run(
        editor,
        arrange(json!({ "kind": "delete", "object": object })),
    );
    assert_eq!(host(editor), (text.clone(), controls - 1));
    type_text(editor, "자리");
    undo(editor);
    undo(editor);
    assert_eq!(host(editor), (text, controls));
    assert_eq!(state(editor, object)["canDelete"], true);
}

#[test]
fn shapes_equations_and_charts_are_deleted() {
    let mut editor = surrounded();
    select(&mut editor, caret(at(0, 1)));
    run(
        &mut editor,
        json!({ "command": "insertEquation", "script": "x over 2", "inline": true }),
    );
    let equation = NativePictureObjectAddress {
        section: 0,
        paragraph: 0,
        control: editor.session().document().document().sections[0].paragraphs[0]
            .controls
            .iter()
            .position(|control| matches!(control, Control::Equation(_)))
            .unwrap() as u32,
        cell_path: Vec::new(),
    };
    check_delete(&mut editor, &equation);

    let mut editor = blank();
    shape(&mut editor, "rectangle");
    shape(&mut editor, "ellipse");
    let kept = shapes(&editor);
    check_delete(&mut editor, &kept[0]);
    assert_eq!(shapes(&editor), kept);

    let mut editor = open(DocumentCore::from_bytes(CHART).unwrap());
    let chart = first_object(&editor);
    assert_eq!(state(&editor, &chart)["chart"], 0);
    check_delete(&mut editor, &chart);
}

#[test]
fn shapes_and_equations_inside_a_cell_are_deleted() {
    let mut source = blank();
    run(
        &mut source,
        json!({ "command": "insertEquation", "script": "x over 2" }),
    );
    shape(&mut source, "rectangle");
    let drawings: Vec<_> = source.session().document().document().sections[0]
        .paragraphs
        .iter()
        .filter(|paragraph| {
            paragraph
                .controls
                .iter()
                .any(|control| matches!(control, Control::Equation(_) | Control::Shape(_)))
        })
        .cloned()
        .collect();
    assert_eq!(drawings.len(), 2);
    for drawing in drawings {
        let editor = table_editor(&[&["가", "나"]]);
        let table = first_object(&editor);
        let mut document = editor.session().document().document().clone();
        let host = &mut document.sections[0].paragraphs[table.paragraph as usize];
        let Control::Table(cells) = &mut host.controls[table.control as usize] else {
            panic!("표가 아니다");
        };
        let control = drawing
            .controls
            .iter()
            .position(|control| matches!(control, Control::Equation(_) | Control::Shape(_)))
            .unwrap() as u32;
        cells.cells[1].paragraphs[0] = drawing;
        let mut core = DocumentCore::new_empty();
        core.set_document(document);
        let mut editor = open(core);
        let object = NativePictureObjectAddress {
            section: 0,
            paragraph: table.paragraph,
            control,
            cell_path: vec![NativeCellPathEntry {
                control: table.control,
                cell: 1,
                paragraph: 0,
            }],
        };
        check_delete(&mut editor, &object);
    }
}

/// 표는 표 지우기 명령이 지우고, 고정한 개체는 지우지 않는다.
#[test]
fn a_locked_drawing_or_a_table_is_not_deleted_as_a_drawing() {
    let mut editor = table_editor(&[&["가"]]);
    let table = first_object(&editor);
    assert_eq!(state(&editor, &table)["canDelete"], false);
    let delete = arrange(json!({ "kind": "delete", "object": table }));
    assert!(attempt(&mut editor, delete).is_err());

    let mut core = DocumentCore::from_bytes(CHART).unwrap();
    let address = first_object(&open(DocumentCore::from_bytes(CHART).unwrap()));
    let mut document = core.document().clone();
    let host = &mut document.sections[0].paragraphs[address.paragraph as usize];
    match &mut host.controls[address.control as usize] {
        Control::Shape(shape) => shape.common_mut().locked = true,
        _ => panic!("차트가 도형이 아니다"),
    }
    core.set_document(document);
    let mut editor = open(core);
    assert_eq!(state(&editor, &address)["canDelete"], false);
    let delete = arrange(json!({ "kind": "delete", "object": address }));
    assert!(attempt(&mut editor, delete).is_err());
    assert_eq!(first_object(&editor), address);
}

fn caption_text(editor: &NativeEditor, object: &NativePictureObjectAddress) -> String {
    state(editor, object)["caption"]["text"]
        .as_str()
        .unwrap()
        .to_string()
}

/// 캡션을 만들고 그 안에서 바로 글을 쓴 뒤 자리를 바꾸고 지운다.
fn check_caption(editor: &mut NativeEditor, object: &NativePictureObjectAddress) {
    assert_eq!(state(editor, object)["caption"], Value::Null);
    assert_eq!(state(editor, object)["canCaption"], true);
    let set = |layout: Value| {
        let mut action = json!({ "kind": "setCaption", "object": object });
        if !layout.is_null() {
            action["layout"] = layout;
        }
        arrange(action)
    };
    run(editor, set(Value::Null));
    let inside = editor.selection().focus.clone();
    assert_eq!(inside.cell_path.len(), object.cell_path.len() + 1);
    assert_eq!(state(editor, object)["caption"]["layout"]["side"], "bottom");
    let number = caption_text(editor, object);
    type_text(editor, "설명");
    assert_eq!(caption_text(editor, object), format!("{number}설명"));
    // 커서와 클릭이 캡션 글을 찾는다.
    let rect = editor
        .session()
        .document()
        .native_caret_rect(&editor.selection().focus)
        .unwrap();
    let hit = editor
        .session()
        .document()
        .native_hit_test(rect.page, rect.x + 1.0, rect.y + rect.height / 2.0)
        .unwrap();
    assert_eq!(hit.position.cell_path, inside.cell_path, "{rect:?} {hit:?}");
    run(editor, json!({ "command": "splitParagraph" }));
    type_text(editor, "둘째 줄");
    assert_eq!(
        caption_text(editor, object),
        format!("{number}설명\n둘째 줄")
    );
    run(editor, json!({ "command": "joinPreviousParagraph" }));
    assert_eq!(caption_text(editor, object), format!("{number}설명둘째 줄"));

    let top = json!({ "side": "top", "align": "top", "width": 9000, "spacing": 500 });
    run(editor, set(top.clone()));
    assert_eq!(state(editor, object)["caption"]["layout"], top);
    assert_eq!(caption_text(editor, object), format!("{number}설명둘째 줄"));
    // 이미 있는 캡션은 커서만 옮긴다.
    let revision = editor.session().revision();
    run(editor, set(Value::Null));
    assert_eq!(editor.session().revision(), revision);
    assert_eq!(
        editor.selection().focus.cell_path.last().unwrap().control,
        object.control
    );
    let remove = arrange(json!({ "kind": "removeCaption", "object": object }));
    run(editor, remove.clone());
    assert_eq!(state(editor, object)["caption"], Value::Null);
    assert_eq!(editor.selection().focus.cell_path, object.cell_path);
    let revision = editor.session().revision();
    run(editor, remove);
    assert_eq!(editor.session().revision(), revision);
    undo(editor);
    assert_eq!(caption_text(editor, object), format!("{number}설명둘째 줄"));
}

#[test]
fn a_shape_caption_is_typed_on_the_page() {
    let mut editor = blank();
    shape(&mut editor, "rectangle");
    let object = shapes(&editor).remove(0);
    check_caption(&mut editor, &object);
    for format in [NativeSaveFormat::Hwp, NativeSaveFormat::Hwpx] {
        let saved = reopened(&mut editor, format);
        let object = shapes(&saved).remove(0);
        assert!(caption_text(&saved, &object).ends_with("설명둘째 줄"));
    }
}

#[test]
fn a_table_caption_is_typed_on_the_page() {
    let mut editor = table_editor(&[&["1", "2"]]);
    let (paragraph, control, _) = tables(&editor)[0];
    let object = NativePictureObjectAddress {
        section: 0,
        paragraph,
        control,
        cell_path: Vec::new(),
    };
    check_caption(&mut editor, &object);
    // 캡션에서는 칸을 옮기거나 표를 고치지 않는다.
    let start: NativeTextPosition =
        serde_json::from_value(state(&editor, &object)["caption"]["start"].clone()).unwrap();
    select(&mut editor, caret(start.clone()));
    let text = json!({ "anchor": start, "focus": start });
    let revision = editor.session().revision();
    for command in [
        json!({ "command": "navigateTableCell", "direction": "next" }),
        json!({ "command": "advanceTableCell" }),
        tool(caret(start.clone()), json!({ "kind": "recalculate" })),
        tool(caret(start.clone()), json!({ "kind": "split" })),
        json!({ "command": "editTableGrid", "selection": text, "action": { "kind": "deleteRow" } }),
        json!({ "command": "editTableGrid", "selection": text, "action": { "kind": "merge" } }),
        json!({ "command": "formatTableCells", "selection": text, "properties": { "paddingLeft": 300 } }),
        json!({ "command": "formatTableCellText", "selection": text, "alignment": "center" }),
        json!({ "command": "editAddressedTable", "position": start, "action": { "kind": "setText", "row": 0, "column": 0, "text": "글" } }),
    ] {
        assert!(attempt(&mut editor, command.clone()).is_err(), "{command}");
        assert_eq!(editor.session().revision(), revision, "{command}");
    }
}

/// 위아래 화살표는 글상자와 캡션 안의 문단을 차례로 지나 본문으로 나간다.
fn check_arrows_leave(editor: &mut NativeEditor, start: &NativeTextPosition, lines: usize) {
    for (command, outside) in [("moveUp", "앞 문단"), ("moveDown", "뒤 문단")] {
        select(editor, caret(start.clone()));
        let mut visited = vec![start.clone()];
        for _ in 0..lines + 2 {
            run(editor, json!({ "command": command }));
            visited.push(editor.selection().focus.clone());
        }
        let last = visited.last().unwrap();
        assert!(last.cell_path.is_empty(), "{command}: {visited:?}");
        let text = &editor.session().document().document().sections[0].paragraphs
            [last.paragraph as usize]
            .text;
        assert_eq!(text, outside, "{command}: {visited:?}");
        if command == "moveDown" {
            let inside: Vec<_> = visited
                .iter()
                .filter(|position| position.cell_path == start.cell_path)
                .collect();
            assert_eq!(inside.len(), 1, "{visited:?}");
            assert!(visited[1].cell_path.len() == start.cell_path.len());
        }
    }
}

#[test]
fn arrows_cross_the_paragraphs_of_a_caption_and_a_text_box() {
    for kind in ["textBox", "rectangle", "table"] {
        let mut editor = surrounded();
        select(&mut editor, caret(at(1, 0)));
        if kind == "table" {
            run(
                &mut editor,
                json!({ "command": "createTable", "rows": 1, "columns": 2 }),
            );
        } else {
            insert_shape(&mut editor, kind);
        }
        let object = first_object(&editor);
        if kind != "textBox" {
            run(
                &mut editor,
                arrange(json!({ "kind": "setCaption", "object": object })),
            );
        } else {
            let mut inside = at(object.paragraph, 0);
            inside.cell_path.push(NativeCellPathEntry {
                control: object.control,
                cell: 0,
                paragraph: 0,
            });
            select(&mut editor, caret(inside));
        }
        let start = editor.selection().focus.clone();
        type_text(&mut editor, "첫째");
        run(&mut editor, json!({ "command": "splitParagraph" }));
        type_text(&mut editor, "둘째");
        assert_ne!(editor.selection().focus.cell_path, start.cell_path);
        check_arrows_leave(&mut editor, &start, 2);
    }
}

/// `앞 문단`, 빈 문단, `뒤 문단`.
fn surrounded() -> NativeEditor {
    let mut editor = blank();
    type_text(&mut editor, "앞 문단");
    run(&mut editor, json!({ "command": "splitParagraph" }));
    run(&mut editor, json!({ "command": "splitParagraph" }));
    type_text(&mut editor, "뒤 문단");
    editor
}

/// 첫 그림·표·도형의 자리.
fn first_object(editor: &NativeEditor) -> NativePictureObjectAddress {
    let paragraphs = &editor.session().document().document().sections[0].paragraphs;
    paragraphs
        .iter()
        .enumerate()
        .find_map(|(paragraph, owner)| {
            let control = owner.controls.iter().position(|control| {
                matches!(
                    control,
                    Control::Picture(_) | Control::Table(_) | Control::Shape(_)
                )
            })?;
            Some(NativePictureObjectAddress {
                section: 0,
                paragraph: paragraph as u32,
                control: control as u32,
                cell_path: Vec::new(),
            })
        })
        .unwrap()
}

#[test]
fn a_picture_caption_is_typed_on_the_page() {
    let mut image = std::io::Cursor::new(Vec::new());
    image::DynamicImage::new_rgb8(40, 30)
        .write_to(&mut image, image::ImageFormat::Png)
        .unwrap();
    let mut editor = blank();
    editor.insert_picture(0, image.get_ref()).unwrap();
    let paragraphs = &editor.session().document().document().sections[0].paragraphs;
    let object = paragraphs
        .iter()
        .enumerate()
        .find_map(|(paragraph, owner)| {
            let control = owner
                .controls
                .iter()
                .position(|control| matches!(control, Control::Picture(_)))?;
            Some(NativePictureObjectAddress {
                section: 0,
                paragraph: paragraph as u32,
                control: control as u32,
                cell_path: Vec::new(),
            })
        })
        .unwrap();
    check_caption(&mut editor, &object);
}

#[test]
fn chart_values_and_names_are_edited() {
    let mut editor = open(DocumentCore::from_bytes(CHART).unwrap());
    let object = editor.session().document().document().sections[0]
        .paragraphs
        .iter()
        .enumerate()
        .flat_map(|(paragraph, owner)| {
            (0..owner.controls.len()).map(move |control| NativePictureObjectAddress {
                section: 0,
                paragraph: paragraph as u32,
                control: control as u32,
                cell_path: Vec::new(),
            })
        })
        .find(|object| {
            let session = editor.session();
            session
                .object_state(session.revision(), object)
                .is_ok_and(|state| state.chart.is_some())
        })
        .expect("표본의 차트");
    assert_eq!(state(&editor, &object)["chart"], 0);
    let before = query(&editor, json!({ "kind": "chartData", "chart": 0 }));
    let labels = before["labels"].as_array().unwrap().clone();
    let series = before["series"].as_array().unwrap().clone();
    assert!(labels.len() > 1 && !series.is_empty());
    let mut names: Vec<String> = labels
        .iter()
        .map(|label| label.as_str().unwrap().to_string())
        .collect();
    let mut data: Vec<Value> = series
        .iter()
        .map(|item| {
            let values: Vec<String> = item["values"]
                .as_array()
                .unwrap()
                .iter()
                .map(|value| match value {
                    Value::Null => String::new(),
                    Value::String(text) => text.clone(),
                    other => other.to_string(),
                })
                .collect();
            json!({ "name": item["name"], "values": values })
        })
        .collect();
    let edit = |labels: &[String], series: &[Value]| {
        arrange(json!({
            "kind": "setChartData", "chart": 0, "data": { "labels": labels, "series": series },
        }))
    };
    let revision = editor.session().revision();
    run(&mut editor, edit(&names, &data));
    assert_eq!(editor.session().revision(), revision);

    names[0] = "바뀐 항목".into();
    data[0]["name"] = "바뀐 계열".into();
    data[0]["values"][0] = "42.5".into();
    run(&mut editor, edit(&names, &data));
    let check = |editor: &NativeEditor| {
        let after = query(editor, json!({ "kind": "chartData", "chart": 0 }));
        assert_eq!(after["labels"][0], "바뀐 항목");
        assert_eq!(after["series"][0]["name"], "바뀐 계열");
        let value = &after["series"][0]["values"][0];
        assert!(value == "42.5" || value == 42.5, "{value}");
    };
    check(&editor);
    check(&reopened(&mut editor, NativeSaveFormat::Hwpx));
    // 항목을 고칠 수 없는 차트처럼 항목 없이 주면 값과 계열 이름만 바뀐다.
    let values = |series: &[Value]| {
        arrange(json!({ "kind": "setChartData", "chart": 0, "data": { "series": series } }))
    };
    data[0]["values"][0] = "7".into();
    run(&mut editor, values(&data));
    let after = query(&editor, json!({ "kind": "chartData", "chart": 0 }));
    let value = &after["series"][0]["values"][0];
    assert!(value == "7" || value == 7, "{value}");
    assert_eq!(after["labels"][0], "바뀐 항목");
    let mut longer = data.clone();
    longer[0]["values"].as_array_mut().unwrap().push("1".into());
    assert!(attempt(&mut editor, values(&longer)).is_err());
    undo(&mut editor);
    names.pop();
    assert!(matches!(
        attempt(&mut editor, edit(&names, &data)),
        Err(NativeHostError::InvalidArgument(_))
    ));
    data[0]["values"] = json!(vec!["글자"; labels.len()]);
    names.push("끝".into());
    assert!(attempt(&mut editor, edit(&names, &data)).is_err());
    undo(&mut editor);
    assert_eq!(
        query(&editor, json!({ "kind": "chartData", "chart": 0 })),
        before
    );
}

/// 문단마다 저장 줄의 (위치, 높이).
fn stored_lines(editor: &NativeEditor) -> Vec<Vec<(i32, i32)>> {
    editor.session().document().document().sections[0]
        .paragraphs
        .iter()
        .map(|paragraph| {
            let lines = paragraph.line_segs.iter();
            lines
                .map(|line| (line.vertical_pos, line.line_height))
                .collect()
        })
        .collect()
}

/// 캡션이 여러 줄로 늘면 개체는 앞 문단 아래에 남고 뒤 문단은 캡션 아래로 밀린다.
fn check_growing_caption(kind: &str, treat_table_as_char: bool) {
    let mut editor = surrounded();
    select(&mut editor, caret(at(1, 0)));
    match kind {
        "table" => run(
            &mut editor,
            json!({ "command": "createTable", "rows": 1, "columns": 2 }),
        ),
        "picture" => {
            let mut image = std::io::Cursor::new(Vec::new());
            image::DynamicImage::new_rgb8(120, 60)
                .write_to(&mut image, image::ImageFormat::Png)
                .unwrap();
            let revision = editor.session().revision();
            editor.insert_picture(revision, image.get_ref()).unwrap();
        }
        _ => insert_shape(&mut editor, kind),
    }
    let mut object = first_object(&editor);
    if treat_table_as_char {
        let saved = editor.prepare_save(NativeSaveFormat::Hwp).unwrap();
        let mut core = DocumentCore::from_bytes(saved.bytes()).unwrap();
        core.set_table_properties_native(
            0,
            object.paragraph as usize,
            object.control as usize,
            r#"{"treatAsChar":true}"#,
        )
        .unwrap();
        editor = open(core);
        object = first_object(&editor);
    }
    run(
        &mut editor,
        arrange(json!({ "kind": "setCaption", "object": object })),
    );
    let before = stored_lines(&editor);
    let start = editor.selection().focus.clone();
    type_text(
        &mut editor,
        &"개체 너비보다 훨씬 긴 설명을 이어 쓴다. ".repeat(8),
    );
    let after = stored_lines(&editor);

    let core = editor.session().document();
    let rect = |position: &NativeTextPosition| core.native_caret_rect(position).unwrap();
    let (first, last) = (rect(&start), rect(&editor.selection().focus));
    assert!(last.y > first.y, "{kind}: 캡션이 한 줄이다");
    let controls: Value =
        serde_json::from_str(&core.get_page_control_layout_native(0).unwrap()).unwrap();
    let top = controls["controls"]
        .as_array()
        .unwrap()
        .iter()
        .filter(|item| item["paraIdx"] == object.paragraph && item["controlIdx"] == object.control)
        .map(|item| item["y"].as_f64().unwrap())
        .fold(f64::INFINITY, f64::min);
    let above = rect(&at(0, 0));
    assert!(
        above.y + above.height <= top + 1.0,
        "{kind}: 앞 문단을 덮는다"
    );
    assert!(top < first.y, "{kind}: 캡션이 개체 위에 있다");
    let paragraphs = core.document().sections[0].paragraphs.len() as u32;
    let below = rect(&at(paragraphs - 1, 0));
    assert_eq!(
        core.document().sections[0].paragraphs[paragraphs as usize - 1].text,
        "뒤 문단"
    );
    assert!(
        last.y + last.height <= below.y + 1.0,
        "{kind}: 뒤 문단이 캡션에 겹친다"
    );
    // 캡션 글 오른쪽 빈자리도 그 캡션이다.
    let hit = core
        .native_hit_test(last.page, last.x + 3.0, last.y + last.height / 2.0)
        .unwrap();
    assert_eq!(hit.position.cell_path, start.cell_path, "{kind}");

    undo(&mut editor);
    assert_eq!(stored_lines(&editor), before, "{kind}");
    let revision = editor.session().revision();
    editor.redo(revision).unwrap();
    assert_eq!(stored_lines(&editor), after, "{kind}");
}

#[test]
fn a_growing_caption_pushes_the_lines_around_it() {
    check_growing_caption("rectangle", false);
    check_growing_caption("picture", false);
    check_growing_caption("table", false);
    check_growing_caption("table", true);
}
