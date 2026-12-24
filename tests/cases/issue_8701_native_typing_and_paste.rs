//! 관계형. 탭·줄 바꿈·낱말 이동·덮어쓰기와 표·그림이 든 붙여넣기, 개체가 낀 삭제의 글 순서와
//! 소속을 검사한다.
//! 주석 갱신 2026-12-24T06:54:39+09:00.
//! 합성 문서의 글과 컨트롤 소속만 본다. 절대 좌표·쪽수를 고정하지 않으므로 한컴 PDF 대비
//! Native·fresh WASM raw 시각 측정은 비해당이다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::native_interaction::{
    NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
};
use rhwp::model::control::Control;
use rhwp::model::paragraph::Paragraph;
use rhwp::model::table::Table;
use rhwp::native_host::clipboard::NativeClipboardSource;
use rhwp::native_host::commands::NativeEditCommand as Command;
use rhwp::native_host::editor::NativeEditor;
use rhwp::native_host::save::NativeSaveFormat;
use rhwp::native_host::typing_edit::NativeTextControl;
use rhwp::native_host::{NativeDocumentSession, NativeHostError};
use rhwp::DocumentCore;

/// 1×1 PNG.
const PIXEL: &str =
    "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk\
                     +M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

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

/// 빈 문서에 글을 붙여 만든 편집기. 캐럿은 글 끝에 있다.
fn editor(text: &str) -> NativeEditor {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    let mut editor =
        NativeEditor::new(NativeDocumentSession::from_core(core), caret(at(0, 0))).unwrap();
    editor.paste_text(0, text).unwrap();
    editor
}

fn run(editor: &mut NativeEditor, command: Command) {
    let revision = editor.session().revision();
    editor.execute_command(revision, command).unwrap();
}

fn select(editor: &mut NativeEditor, selection: NativeTextSelection) {
    let revision = editor.session().revision();
    editor.set_selection(revision, selection).unwrap();
}

fn paste_objects(editor: &mut NativeEditor, html: &str) {
    let revision = editor.session().revision();
    editor.paste_html_objects(revision, html).unwrap();
}

fn undo(editor: &mut NativeEditor) {
    let revision = editor.session().revision();
    editor.undo(revision).unwrap();
}

fn paragraphs(editor: &NativeEditor) -> &[Paragraph] {
    &editor.session().document().document().sections[0].paragraphs
}

fn texts(editor: &NativeEditor) -> Vec<&str> {
    paragraphs(editor).iter().map(|p| p.text.as_str()).collect()
}

fn tables(paragraphs: &[Paragraph]) -> Vec<&Table> {
    paragraphs
        .iter()
        .flat_map(|paragraph| &paragraph.controls)
        .filter_map(|control| match control {
            Control::Table(table) => Some(table.as_ref()),
            _ => None,
        })
        .collect()
}

fn pictures(paragraphs: &[Paragraph]) -> usize {
    paragraphs
        .iter()
        .flat_map(|paragraph| &paragraph.controls)
        .filter(|control| matches!(control, Control::Picture(_)))
        .count()
}

fn cell_texts(table: &Table) -> Vec<String> {
    table
        .cells
        .iter()
        .map(|cell| {
            let texts: Vec<_> = cell.paragraphs.iter().map(|p| p.text.as_str()).collect();
            texts.join("/")
        })
        .collect()
}

/// 첫 표의 `cell`번째 칸 첫 문단.
fn in_cell(editor: &NativeEditor, cell: u32, scalar_offset: u32) -> NativeTextPosition {
    let (paragraph, control) = paragraphs(editor)
        .iter()
        .enumerate()
        .find_map(|(index, paragraph)| {
            let control = paragraph
                .controls
                .iter()
                .position(|control| matches!(control, Control::Table(_)))?;
            Some((index as u32, control as u32))
        })
        .unwrap();
    NativeTextPosition {
        cell_path: vec![NativeCellPathEntry {
            control,
            cell,
            paragraph: 0,
        }],
        ..at(paragraph, scalar_offset)
    }
}

/// 저장하고 다시 열기를 두 번 되풀이한 편집기.
fn reopened(editor: &mut NativeEditor, format: NativeSaveFormat) -> NativeEditor {
    let again = |editor: &mut NativeEditor| {
        let saved = editor.prepare_save(format).unwrap();
        let core = DocumentCore::from_bytes(saved.bytes()).unwrap();
        NativeEditor::new(NativeDocumentSession::from_core(core), caret(at(0, 0))).unwrap()
    };
    again(&mut again(editor))
}

const TABLE: &str = "<table><tr><td>하나 둘</td><td>셋</td></tr></table>";

#[test]
fn tabs_breaks_and_special_spaces_stay_inside_their_paragraph() {
    let mut editor = editor("가나");
    select(&mut editor, caret(at(0, 1)));
    for control in [
        NativeTextControl::Tab,
        NativeTextControl::LineBreak,
        NativeTextControl::NonBreakingSpace,
        NativeTextControl::FixedWidthSpace,
    ] {
        run(&mut editor, Command::InsertTextControl { control });
    }
    assert_eq!(texts(&editor), ["가\t\n\u{a0}\u{2007}나"]);
    assert_eq!(editor.selection().focus, at(0, 5));
    // 저장본에서도 한 문단 안의 같은 글이다.
    let saved = editor.prepare_save(NativeSaveFormat::Hwp).unwrap();
    let reopened = DocumentCore::from_bytes(saved.bytes()).unwrap();
    assert_eq!(
        reopened.document().sections[0].paragraphs[0].text,
        "가\t\n\u{a0}\u{2007}나"
    );
    for _ in 0..4 {
        undo(&mut editor);
    }
    assert_eq!(texts(&editor), ["가나"]);
    // 그냥 넣는 글에는 여전히 제어 문자를 받지 않는다.
    let revision = editor.session().revision();
    assert!(matches!(
        editor.replace_selection(revision, "\t"),
        Err(NativeHostError::Unsupported(_))
    ));
}

#[test]
fn a_tab_beside_an_inline_picture_keeps_the_picture() {
    let mut editor = editor("");
    paste_objects(&mut editor, &format!("<p>앞<img src=\"{PIXEL}\">뒤</p>"));
    assert_eq!(
        (texts(&editor), pictures(paragraphs(&editor))),
        (vec!["앞뒤"], 1)
    );
    select(&mut editor, caret(at(0, 2)));
    for control in [NativeTextControl::Tab, NativeTextControl::LineBreak] {
        run(&mut editor, Command::InsertTextControl { control });
    }
    assert_eq!(texts(&editor), ["앞뒤\t\n"]);
    assert_eq!(pictures(paragraphs(&editor)), 1);
}

#[test]
fn word_moves_stop_at_word_starts_and_cross_paragraphs() {
    let mut editor = editor("한글 문서\nend 끝");
    select(&mut editor, caret(at(0, 0)));
    let mut stops = Vec::new();
    for _ in 0..5 {
        run(
            &mut editor,
            Command::MoveWordRight {
                extend_selection: false,
            },
        );
        let focus = &editor.selection().focus;
        stops.push((focus.paragraph, focus.scalar_offset));
    }
    assert_eq!(stops, [(0, 3), (0, 5), (1, 0), (1, 4), (1, 5)]);
    for _ in 0..2 {
        run(
            &mut editor,
            Command::MoveWordLeft {
                extend_selection: true,
            },
        );
    }
    assert_eq!(*editor.selection(), range(at(1, 5), at(1, 0)));
}

#[test]
fn word_moves_follow_script_changes_and_trailing_spaces() {
    // 글자 종류가 바뀌는 곳에서 멈추고, 낱말 뒤의 공백과 탭은 앞 낱말에 붙는다.
    // 마지막 글의 결합 문자는 앞 글자와 함께 움직인다.
    for (text, expected) in [
        ("한글 문서v2, end\t끝", &[3, 5, 6, 7, 9, 13, 14][..]),
        ("e\u{301}a b", &[4, 5]),
        ("   ", &[3]),
    ] {
        let mut editor = editor(text);
        for forward in [true, false] {
            let last = text.chars().count() as u32;
            let mut offset = if forward { 0 } else { last };
            select(&mut editor, caret(at(0, offset)));
            let mut stops = Vec::new();
            while offset != if forward { last } else { 0 } {
                let extend_selection = false;
                run(
                    &mut editor,
                    if forward {
                        Command::MoveWordRight { extend_selection }
                    } else {
                        Command::MoveWordLeft { extend_selection }
                    },
                );
                let next = editor.selection().focus.scalar_offset;
                assert_ne!(next, offset, "{text:?}");
                offset = next;
                stops.push(offset);
            }
            // 거꾸로 가면 같은 곳을 되짚어 0에서 끝난다.
            let mut expected = expected.to_vec();
            if !forward {
                expected.pop();
                expected.insert(0, 0);
                expected.reverse();
            }
            assert_eq!(stops, expected, "{text:?}");
        }
    }
}

#[test]
fn document_edges_leave_a_cell_but_not_a_selection() {
    let mut editor = editor("첫 줄\n둘째 줄");
    select(&mut editor, caret(at(0, 2)));
    let end = Command::MoveDocumentEnd {
        extend_selection: false,
    };
    let extend = Command::MoveDocumentStart {
        extend_selection: true,
    };
    run(&mut editor, end.clone());
    assert_eq!(*editor.selection(), caret(at(1, 4)));
    run(&mut editor, extend.clone());
    assert_eq!(*editor.selection(), range(at(1, 4), at(0, 0)));

    select(&mut editor, caret(at(1, 4)));
    paste_objects(&mut editor, TABLE);
    let inside = in_cell(&editor, 0, 3);
    select(&mut editor, caret(inside.clone()));
    run(&mut editor, extend);
    let start = in_cell(&editor, 0, 0);
    assert_eq!(*editor.selection(), range(inside, start));
    run(
        &mut editor,
        Command::MoveDocumentStart {
            extend_selection: false,
        },
    );
    assert_eq!(*editor.selection(), caret(at(0, 0)));
    run(&mut editor, end);
    let focus = editor.selection().focus.clone();
    let last = paragraphs(&editor).len() as u32 - 1;
    assert_eq!((focus.cell_path.len(), focus.paragraph), (0, last));
}

#[test]
fn word_deletion_is_one_undo_and_joins_at_paragraph_edges() {
    let mut editor = editor("한글 문서\nend 끝");
    select(&mut editor, caret(at(1, 4)));
    run(&mut editor, Command::DeleteWordBackward {});
    assert_eq!(texts(&editor), ["한글 문서", "끝"]);
    run(&mut editor, Command::DeleteWordBackward {});
    assert_eq!(texts(&editor), ["한글 문서끝"]);
    undo(&mut editor);
    undo(&mut editor);
    assert_eq!(texts(&editor), ["한글 문서", "end 끝"]);
    select(&mut editor, caret(at(0, 0)));
    run(&mut editor, Command::DeleteWordForward {});
    assert_eq!(texts(&editor), ["문서", "end 끝"]);
}

#[test]
fn overwriting_replaces_as_many_characters_and_stops_at_the_paragraph_end() {
    let mut editor = editor("가나다\n라");
    select(&mut editor, caret(at(0, 1)));
    run(&mut editor, Command::OverwriteText { text: "A".into() });
    assert_eq!(texts(&editor), ["가A다", "라"]);
    run(
        &mut editor,
        Command::OverwriteText {
            text: "👍🏽BC".into(),
        },
    );
    // 살색을 붙인 그림 문자도 한 글자다. 남은 두 글자는 문단 끝에 넣는다.
    assert_eq!(texts(&editor), ["가A👍🏽BC", "라"]);
    undo(&mut editor);
    assert_eq!(texts(&editor), ["가A다", "라"]);
    // 탭은 덮어쓰지 않는다.
    select(&mut editor, caret(at(0, 2)));
    run(
        &mut editor,
        Command::InsertTextControl {
            control: NativeTextControl::Tab,
        },
    );
    select(&mut editor, caret(at(0, 2)));
    run(&mut editor, Command::OverwriteText { text: "x".into() });
    assert_eq!(texts(&editor), ["가Ax\t다", "라"]);
}

#[test]
fn overwrite_composition_restores_the_character_unless_text_is_committed() {
    let mut editor = editor("가나다");
    select(&mut editor, caret(at(0, 1)));
    let compose = |editor: &mut NativeEditor, text: &str| {
        let revision = editor.session().revision();
        let begun = editor.begin_overwrite_composition(revision).unwrap();
        let id = begun.composition_id.unwrap();
        editor.update_composition(begun.revision, id, text).unwrap();
        id
    };
    let id = compose(&mut editor, "하");
    assert_eq!(texts(&editor), ["가하다"]);
    let revision = editor.session().revision();
    editor.cancel_composition(revision, id).unwrap();
    assert_eq!(texts(&editor), ["가나다"]);
    assert_eq!(*editor.selection(), caret(at(0, 1)));

    let id = compose(&mut editor, "");
    let revision = editor.session().revision();
    editor.commit_composition(revision, id).unwrap();
    assert_eq!(texts(&editor), ["가나다"]);

    let id = compose(&mut editor, "한");
    let revision = editor.session().revision();
    editor.commit_composition(revision, id).unwrap();
    assert_eq!(texts(&editor), ["가한다"]);
    undo(&mut editor);
    assert_eq!(texts(&editor), ["가나다"]);
}

#[test]
fn pasted_tables_and_pictures_keep_their_place_and_undo_together() {
    let mut editor = editor("앞뒤");
    select(&mut editor, caret(at(0, 1)));
    let html = format!(
        "<html><style>p{{color:red}}</style><body><!--StartFragment--><p>처음</p>{TABLE}\
         <p>그림<img src=\"{PIXEL}\"></p><!--EndFragment--></body></html>"
    );
    paste_objects(&mut editor, &html);
    let all = texts(&editor).concat();
    assert_eq!(all, "앞처음그림뒤");
    assert_eq!(
        cell_texts(tables(paragraphs(&editor))[0]),
        ["하나 둘", "셋"]
    );
    assert_eq!(pictures(paragraphs(&editor)), 1);
    let owner = |pick: fn(&Control) -> bool| {
        paragraphs(&editor)
            .iter()
            .position(|p| p.controls.iter().any(pick))
            .unwrap()
    };
    assert!(
        owner(|c| matches!(c, Control::Table(_))) < owner(|c| matches!(c, Control::Picture(_)))
    );
    undo(&mut editor);
    assert_eq!(texts(&editor), ["앞뒤"]);
    assert!(tables(paragraphs(&editor)).is_empty());
    assert!(editor
        .session()
        .document()
        .document()
        .bin_data_content
        .is_empty());

    // 보이는 내용이 없으면 문서와 다시 실행 이력을 그대로 둔다.
    let revision = editor.session().revision();
    let empty = editor
        .paste_html_objects(revision, "<style>p{}</style><!-- 없음 -->")
        .unwrap();
    assert!(!empty.document_changed && !empty.history_changed);
}

#[test]
fn office_markup_pastes_only_the_visible_fragment() {
    // Word가 싣는 조건부 주석·스타일·스크립트와 조각 밖의 글은 문서에 들어오지 않는다.
    let mut editor = editor("");
    paste_objects(
        &mut editor,
        &format!(
            "<html><style>p{{}}</style><body>앞<!--StartFragment--><!--[if gte mso 9]><xml>\
             <w:A>1</w:A></xml><![endif]--><p>가<![if !vml]><img src=\"{PIXEL}\"><![endif]>나</p>\
             <STYLE type='a'>b</STYLE><script/><p>1 &lt; 2 <b>굵게</b></p><!--EndFragment-->뒤\
             </body></html>"
        ),
    );
    assert_eq!(texts(&editor), ["가나", "1 < 2 굵게"]);
    assert_eq!(pictures(paragraphs(&editor)), 1);
}

#[test]
fn a_table_pasted_from_html_can_be_copied_again() {
    let mut editor = editor("앞");
    paste_objects(&mut editor, TABLE);
    let mut documents = vec![reopened(&mut editor, NativeSaveFormat::Hwp)];
    documents.push(reopened(&mut editor, NativeSaveFormat::Hwpx));
    documents.push(editor);
    for mut editor in documents {
        let before = texts(&editor).join("|");
        run(&mut editor, Command::SelectAll {});
        let all = editor.selection().clone();
        let source = NativeClipboardSource::Text {
            selection: all.clone(),
        };
        let revision = editor.session().revision();
        let (_, bytes) = editor.session().copy_fragment(revision, &source).unwrap();
        select(&mut editor, caret(all.focus));
        let revision = editor.session().revision();
        editor.paste_fragment(revision, &bytes).unwrap();
        let tables = tables(paragraphs(&editor));
        assert_eq!(tables.len(), 2);
        assert_eq!(cell_texts(tables[0]), ["하나 둘", "셋"]);
        assert_eq!(cell_texts(tables[1]), ["하나 둘", "셋"]);
        undo(&mut editor);
        assert_eq!(texts(&editor).join("|"), before);
    }
}

#[test]
fn a_table_pasted_into_a_cell_belongs_to_that_cell() {
    let mut editor = editor("본문");
    paste_objects(&mut editor, TABLE);
    let position = in_cell(&editor, 1, 1);
    select(&mut editor, caret(position));
    paste_objects(&mut editor, "<p>넷</p><table><tr><td>안</td></tr></table>");
    let outer = tables(paragraphs(&editor))[0].clone();
    assert_eq!(cell_texts(&outer)[0], "하나 둘");
    assert!(cell_texts(&outer)[1].starts_with("셋넷"));
    let inner = tables(&outer.cells[1].paragraphs);
    assert_eq!(cell_texts(inner[0]), ["안"]);
    undo(&mut editor);
    assert_eq!(
        cell_texts(tables(paragraphs(&editor))[0]),
        ["하나 둘", "셋"]
    );
}

#[test]
fn several_lines_with_tabs_paste_at_the_caret_of_a_cell() {
    let mut editor = editor("본문");
    paste_objects(&mut editor, TABLE);
    let position = in_cell(&editor, 0, 2);
    select(&mut editor, caret(position));
    let revision = editor.session().revision();
    editor.paste_text(revision, "가\t나\r\n다").unwrap();
    assert_eq!(
        cell_texts(tables(paragraphs(&editor))[0]),
        ["하나가\t나/다 둘", "셋"]
    );
    let focus = &editor.selection().focus;
    assert_eq!((focus.cell_path[0].paragraph, focus.scalar_offset), (1, 1));
    undo(&mut editor);
    assert_eq!(
        cell_texts(tables(paragraphs(&editor))[0]),
        ["하나 둘", "셋"]
    );
}

#[test]
fn deleting_across_objects_removes_them_and_keeps_both_edges() {
    let mut editor = editor("앞쪽");
    paste_objects(
        &mut editor,
        &format!("<p>가</p>{TABLE}<p><img src=\"{PIXEL}\">나</p><p>뒤쪽</p>"),
    );
    let before: Vec<String> = texts(&editor).iter().map(|text| text.to_string()).collect();
    let last = paragraphs(&editor).len() as u32 - 1;
    assert_eq!(before.last().unwrap(), "뒤쪽");
    select(&mut editor, range(at(0, 1), at(last, 1)));
    let revision = editor.session().revision();
    editor.replace_selection(revision, "새").unwrap();
    assert_eq!(texts(&editor), ["앞새쪽"]);
    assert!(tables(paragraphs(&editor)).is_empty());
    assert_eq!(pictures(paragraphs(&editor)), 0);
    assert_eq!(*editor.selection(), caret(at(0, 2)));
    undo(&mut editor);
    assert_eq!(texts(&editor), before);
    assert_eq!(
        cell_texts(tables(paragraphs(&editor))[0]),
        ["하나 둘", "셋"]
    );
    assert_eq!(pictures(paragraphs(&editor)), 1);

    // 모두 지워도 구역과 단 정의는 남는다.
    run(&mut editor, Command::SelectAll {});
    let revision = editor.session().revision();
    editor.replace_selection(revision, "").unwrap();
    assert_eq!(texts(&editor), [""]);
    let left = &paragraphs(&editor)[0].controls;
    assert!(left.iter().any(|c| matches!(c, Control::SectionDef(_))));
    assert!(left
        .iter()
        .all(|c| matches!(c, Control::SectionDef(_) | Control::ColumnDef(_))));
    undo(&mut editor);
    assert_eq!(texts(&editor), before);
}

#[test]
fn cell_lines_join_around_an_object_and_notes_leave_with_their_text() {
    let mut editor = editor("본문");
    paste_objects(&mut editor, TABLE);
    let position = in_cell(&editor, 0, 4);
    select(&mut editor, caret(position));
    paste_objects(
        &mut editor,
        &format!("<p>가</p><p><img src=\"{PIXEL}\">나</p><p>다</p>"),
    );
    let cell = |editor: &NativeEditor| tables(paragraphs(editor))[0].cells[0].clone();
    assert_eq!(pictures(&cell(&editor).paragraphs), 1);
    // 그림이 든 줄을 앞줄에 붙여도 그림은 그 칸에 남는다.
    let mut start = in_cell(&editor, 0, 0);
    start.cell_path[0].paragraph = 1;
    select(&mut editor, caret(start.clone()));
    run(&mut editor, Command::DeleteBackward {});
    assert_eq!(pictures(&cell(&editor).paragraphs), 1);
    let joined = cell(&editor).paragraphs.len();
    undo(&mut editor);
    assert_eq!(cell(&editor).paragraphs.len(), joined + 1);
    // 여러 줄을 골라 지우면 그림도 함께 지운다.
    let mut end = start.clone();
    end.cell_path[0].paragraph = joined as u32;
    let mut first = start;
    first.cell_path[0].paragraph = 0;
    select(&mut editor, range(first, end));
    let revision = editor.session().revision();
    editor.replace_selection(revision, "").unwrap();
    assert_eq!(cell_texts(tables(paragraphs(&editor))[0])[0], "다");
    assert_eq!(pictures(&cell(&editor).paragraphs), 0);
    undo(&mut editor);
    assert_eq!(pictures(&cell(&editor).paragraphs), 1);
}

#[test]
fn tab_in_the_last_cell_adds_a_row_and_shift_tab_hangs_the_paragraph() {
    let mut editor = editor("본문");
    paste_objects(&mut editor, TABLE);
    let grid = |editor: &NativeEditor| {
        let table = tables(paragraphs(editor))[0];
        (table.row_count, table.col_count, table.cells.len())
    };
    let before = grid(&editor);
    let cell = |editor: &NativeEditor| {
        let table = tables(paragraphs(editor))[0];
        let leaf = &editor.selection().focus.cell_path[0];
        (
            table.cells[leaf.cell as usize].row,
            table.cells[leaf.cell as usize].col,
        )
    };
    let first = in_cell(&editor, 0, 0);
    select(&mut editor, caret(first));
    let mut visited = vec![cell(&editor)];
    for _ in 1..before.2 {
        run(&mut editor, Command::AdvanceTableCell {});
        visited.push(cell(&editor));
    }
    assert!(visited.windows(2).all(|pair| pair[0] < pair[1]));
    assert_eq!(grid(&editor), before);
    run(&mut editor, Command::AdvanceTableCell {});
    assert_eq!(
        grid(&editor),
        (before.0 + 1, before.1, before.2 + before.1 as usize)
    );
    assert_eq!(cell(&editor), (before.0, 0));
    undo(&mut editor);
    assert_eq!(grid(&editor), before);

    // 둘째 줄부터 캐럿 자리에서 시작하므로 내어쓰기 값은 첫 줄 시작부터 캐럿까지의 너비다.
    let indent = |editor: &NativeEditor| {
        let core = editor.session().document();
        let shape = core.document().sections[0].paragraphs[0].para_shape_id;
        core.document().doc_info.para_shapes[shape as usize].indent
    };
    select(&mut editor, caret(at(0, 1)));
    let core = editor.session().document();
    let width =
        core.native_caret_rect(&at(0, 1)).unwrap().x - core.native_caret_rect(&at(0, 0)).unwrap().x;
    assert!(width > 0.0);
    run(&mut editor, Command::SetHangingIndent {});
    assert_eq!(indent(&editor), -((width * 75.0).round() as i32 * 2));
    undo(&mut editor);
    assert_eq!(indent(&editor), 0);
}
