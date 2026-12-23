//! Drives the document worker the way the window does. Needs a real library.

use super::actions::{ActionForm, ActionRequest, ActionStart};
use super::features::SearchOptions;
use super::*;
use crate::native::actions::{Form, catalog, evaluate};
use std::path::Path;

static STOP: AtomicBool = AtomicBool::new(false);

/// Opens a blank document with the caret at its start.
pub(super) fn open_blank(worker: &mut Worker) -> Result<EditReceipt> {
    let page = worker.new_blank(&STOP)?;
    let start = json!({"section": 0, "paragraph": 0, "scalarOffset": 0, "cellPath": []});
    let start = serde_json::from_value(json!({"anchor": start, "focus": start}))?;
    worker.edit(Edit::Accessible(page, start), 0, &STOP)
}

struct Editor {
    worker: Worker,
    page: Page,
    view: EditorView,
}

impl Editor {
    fn new() -> Result<Self> {
        let mut worker = Worker::create()?;
        let opened = open_blank(&mut worker)?;
        let mut editor = Self {
            worker,
            page: opened.page,
            view: EditorView::default(),
        };
        editor.adopt(opened);
        Ok(editor)
    }

    fn adopt(&mut self, receipt: EditReceipt) -> Option<Copied> {
        assert_eq!(receipt.error, None);
        self.page = receipt.page;
        self.view = receipt.editor;
        receipt.clipboard
    }

    fn edit(&mut self, edit: Edit) -> Option<Copied> {
        let receipt = self.worker.edit(edit, self.page.index, &STOP).unwrap();
        self.adopt(receipt)
    }

    fn insert(&mut self, text: &str) {
        self.edit(Edit::Insert(text.into()));
    }

    fn command(&mut self, command: Value) {
        self.edit(Edit::Command(command));
    }

    fn start(&mut self, request: ActionRequest) -> Option<ActionForm> {
        match self.worker.start_action(self.page, request, &STOP).unwrap() {
            ActionStart::Form(form) => Some(*form),
            ActionStart::Done(receipt) => {
                self.adopt(*receipt);
                None
            }
        }
    }

    fn request(name: &str) -> ActionRequest {
        ActionRequest {
            name: name.into(),
            object: None,
            objects: Vec::new(),
            row: None,
        }
    }

    /// Runs an entry, typing `texts` into its fields by label.
    fn run(&mut self, name: &str, texts: &[(&str, &str)]) {
        let Some(form) = self.start(Self::request(name)) else {
            return;
        };
        self.fill(form, None, texts);
    }

    fn fill(&mut self, opened: ActionForm, button: Option<&str>, texts: &[(&str, &str)]) {
        let action = catalog().action(&opened.request.name).unwrap();
        let mut form = Form::new(&action.inputs, &catalog().choices, opened.scope);
        for (label, text) in texts {
            let at = form.fields.iter().position(|field| field.label == *label);
            form.texts[at.unwrap_or_else(|| panic!("{label}"))] = (*text).into();
        }
        let scope = form.result().unwrap();
        let send = match button {
            Some(label) => {
                let mut buttons = action.buttons.iter();
                &buttons.find(|button| button.label == label).unwrap().send
            }
            None => action.send.as_ref().unwrap(),
        };
        let request = evaluate(send, &scope).unwrap();
        let receipt = self
            .worker
            .send_action(opened.page, request, &STOP)
            .unwrap();
        self.adopt(receipt);
    }

    fn click(&mut self, x: f64, y: f64, mode: PointSelection) {
        self.edit(Edit::Point { x, y, mode });
    }

    fn caret(&self) -> (f64, f64) {
        let caret = self.view.overlay.caret.expect("a caret on the page");
        (caret.x + 1.0, caret.y + caret.height / 2.0)
    }

    fn text(&mut self) -> String {
        self.worker
            .accessibility_page(self.page, &STOP)
            .unwrap()
            .description()
    }
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_types_by_words_and_over_text() -> Result<()> {
    let mut editor = Editor::new()?;
    editor.insert("하나 둘 셋");
    editor.command(json!({"command": "moveWordLeft", "extendSelection": false}));
    editor.edit(Edit::ToggleOverwrite);
    assert!(editor.view.overwrite);
    editor.insert("넷");
    editor.edit(Edit::ToggleOverwrite);
    assert!(!editor.view.overwrite);
    editor.command(json!({"command": "deleteWordBackward"}));
    editor.insert("다섯");
    let text = editor.text();
    assert!(text.contains("하나 둘 다섯"), "{text}");
    editor.run("lineBreak", &[]);
    editor.insert("아래");
    editor.run("fixedSpace", &[]);
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_enters_and_leaves_a_header_and_a_note() -> Result<()> {
    let mut editor = Editor::new()?;
    editor.insert("본문");
    editor.run("header", &[]);
    assert!(
        editor
            .view
            .story
            .as_ref()
            .is_some_and(Story::is_header_footer)
    );
    editor.insert("머리글");
    let header = editor.caret();
    editor.run("leaveStory", &[]);
    assert!(editor.view.story.is_none());
    // A double click on the header edits it again.
    editor.click(header.0, header.1, PointSelection::Word);
    assert_eq!(editor.view.story.as_ref().map(Story::label), Some("머리말"));
    editor.run("leaveStory", &[]);
    editor.run("footnote", &[]);
    assert_eq!(editor.view.story.as_ref().map(Story::label), Some("각주"));
    editor.insert("풀이");
    editor.run("leaveStory", &[]);
    assert!(editor.view.story.is_none() && editor.view.has_selection);
    for (stories, found) in [(true, true), (false, false)] {
        let options = SearchOptions {
            stories,
            ..Default::default()
        };
        for text in ["머리글", "풀이"] {
            let hits = editor.worker.search(
                editor.page,
                text,
                options,
                Default::default(),
                false,
                &STOP,
            )?;
            assert_eq!(hits.is_empty(), !found, "{text}");
        }
    }
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_drags_over_cells_and_changes_them_together() -> Result<()> {
    let mut editor = Editor::new()?;
    editor.command(json!({"command": "createTable", "rows": 3, "columns": 3}));
    assert!(editor.view.in_cell);
    let first = editor.caret();
    editor.insert("1");
    editor.command(json!({"command": "navigateTableCell", "direction": "next"}));
    let second = editor.caret();
    editor.insert("2");
    editor.command(json!({"command": "navigateTableCell", "direction": "next"}));
    let third = editor.caret();

    editor.click(first.0, first.1, PointSelection::Caret);
    editor.click(second.0, second.1, PointSelection::Extend);
    assert_eq!(editor.view.cells.as_ref().map(|cells| cells.count), Some(2));
    assert_eq!(editor.view.overlay.rects.len(), 2);
    // Copying the caret's own text would lose the block, so it is refused.
    let refused = editor
        .worker
        .edit(Edit::Clipboard { cut: false }, editor.page.index, &STOP)?;
    assert!(refused.error.is_some());

    editor.click(first.0, first.1, PointSelection::Caret);
    assert!(editor.view.cells.is_none());
    editor.click(second.0, second.1, PointSelection::Extend);
    editor.run("mergeCells", &[]);
    let merged = editor.text();
    assert!(merged.contains('1') && merged.contains('2'), "{merged}");

    editor.click(third.0, third.1, PointSelection::Caret);
    editor.command(json!({"command": "advanceTableCell"}));
    editor.run("cellShape", &[("배경색", "#FFEECC")]);
    let source = editor.view.selection.as_ref().unwrap().table_source();
    let copied = editor.worker.copy_object(source, &STOP)?;
    let bytes = copied.fragment.expect("a table fragment");

    // The copy goes into another document.
    let mut other = Editor::new()?;
    let target = (other.page, other.view.selection.clone().unwrap());
    other.edit(Edit::Paste {
        target,
        content: Pasted::Fragment(bytes),
    });
    let text = other.text();
    assert!(text.contains('2'), "{text}");
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_opens_forms_with_the_current_values() -> Result<()> {
    let mut editor = Editor::new()?;
    editor.run("pageSetup", &[("왼쪽 여백 (mm)", "25")]);
    let form = editor.start(Editor::request("pageSetup")).unwrap();
    let action = catalog().action("pageSetup").unwrap();
    let form = Form::new(&action.inputs, &catalog().choices, form.scope);
    let left = form.fields.iter().position(|f| f.label == "왼쪽 여백 (mm)");
    assert_eq!(form.texts[left.unwrap()], "25");

    editor.insert("메모할 글");
    editor.command(json!({"command": "moveWordLeft", "extendSelection": true}));
    editor.run("memo", &[("메모", "확인")]);
    let listed = editor.start(Editor::request("memos")).unwrap();
    let rows = listed.rows.expect("a list to choose from");
    assert_eq!(rows.len(), 1);
    let request = ActionRequest {
        row: Some(rows[0].clone()),
        ..listed.request
    };
    let form = editor.start(request).unwrap();
    editor.fill(form, Some("메모 글 바꾸기"), &[("메모", "고침")]);
    let listed = editor.start(Editor::request("memos")).unwrap();
    assert!(json!(listed.rows).to_string().contains("고침"));
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_moves_and_groups_shapes_under_the_pointer() -> Result<()> {
    let mut editor = Editor::new()?;
    editor.insert("도형");
    for size in ["20", "30"] {
        editor.run("shape", &[("너비 (mm)", size), ("높이 (mm)", "10")]);
        editor.command(json!({"command": "splitParagraph"}));
        editor.command(json!({"command": "splitParagraph"}));
        editor.command(json!({"command": "splitParagraph"}));
    }
    let mut objects: Vec<super::actions::ObjectTarget> = Vec::new();
    for y in (60..500).step_by(12) {
        for x in (80..400).step_by(12) {
            let found = editor
                .worker
                .object_target(editor.page, 0, x.into(), y.into(), &STOP)?;
            if let Some(found) = found
                && objects.iter().all(|other| other.address != found.address)
            {
                objects.push(found);
            }
        }
    }
    assert_eq!(objects.len(), 2);
    let request = ActionRequest {
        name: "group".into(),
        object: Some(objects[0].clone()),
        objects,
        row: None,
    };
    assert!(editor.start(request).is_none());
    Ok(())
}

#[test]
#[ignore = "requires RHWP_NATIVE_LIBRARY"]
fn editing_worker_pastes_html_tables_and_exports_the_document() -> Result<()> {
    let mut editor = Editor::new()?;
    let target = (editor.page, editor.view.selection.clone().unwrap());
    let html = "<p>앞</p><table><tr><td>가</td><td>나</td></tr></table>";
    editor.edit(Edit::Paste {
        target,
        content: Pasted::Html(html.into()),
    });
    let features = editor.worker.features()?;
    assert!(features.contains("maxDocumentMarkupBytes") && features.contains("documentDocxExport"));
    let directory = tempfile::tempdir()?;
    for format in ["html", "docx"] {
        let path = directory.path().join("문서").with_extension(format);
        editor
            .worker
            .export_markup(editor.page, format, &path, &STOP)?;
        assert!(path.metadata()?.len() > 100);
        // An export never replaces a file.
        assert!(
            editor
                .worker
                .export_markup(editor.page, format, &path, &STOP)
                .is_err()
        );
    }
    let html = std::fs::read_to_string(directory.path().join("문서.html"))?;
    assert!(html.contains("<table") && html.contains('나'));
    assert!(Path::new(directory.path()).join("문서.docx").exists());
    Ok(())
}
