//! Menus and dialogs of the shared editing menu. `native::actions` decides what
//! to ask and what to send, so nothing here knows a single entry by meaning.

use super::Viewer;
use crate::native::actions::{Action, Field, FieldKind, Form, Needs, Repeat, catalog};
use crate::native::actions::{accelerator, evaluate, walk};
use crate::native::{ActionForm, ActionRequest, ActionStart, ObjectTarget, Page, Worker};
use crate::ui_features::{Feature, FeatureReply};
use anyhow::{Result, ensure};
use gtk::{gio, prelude::*};
use serde_json::{Value, json};
use std::cell::RefCell;
use std::rc::Rc;
use std::sync::atomic::AtomicBool;

/// Entries that this app already has in its own menus, with previews or templates.
const OWN: [&str; 9] = [
    "table",
    "equation",
    "rowAbove",
    "rowBelow",
    "columnLeft",
    "columnRight",
    "deleteRow",
    "deleteColumn",
    "deleteTable",
];

#[derive(Clone)]
pub enum SharedAction {
    Start(ActionRequest),
    Send {
        name: String,
        opened: Page,
        request: Value,
    },
}

pub fn run(
    worker: &mut Worker,
    page: Page,
    action: SharedAction,
    stop: &AtomicBool,
) -> Result<FeatureReply> {
    let (name, edit) = match action {
        SharedAction::Start(request) => {
            let name = request.name.clone();
            match worker.start_action(page, request, stop)? {
                ActionStart::Form(form) => return Ok(FeatureReply::ActionForm(form)),
                ActionStart::Done(edit) => (name, *edit),
            }
        }
        SharedAction::Send {
            name,
            opened,
            request,
        } => {
            ensure!(
                page.same_document_revision(opened),
                "창을 연 뒤 문서가 바뀌었습니다. 다시 열어 주세요."
            );
            (name, worker.send_action(page, request, stop)?)
        }
    };
    let message = catalog()
        .action(&name)
        .and_then(|action| action.done.as_deref());
    Ok(FeatureReply::ActionDone(edit, message))
}

enum Input {
    Entry(gtk::Entry),
    Lines(gtk::TextView),
    Check(gtk::CheckButton),
    Choice(gtk::DropDown),
}

impl Input {
    fn new(field: &Field, text: &str) -> Self {
        match field.kind {
            FieldKind::Text | FieldKind::Color => Self::Entry(
                gtk::Entry::builder()
                    .text(text)
                    .hexpand(true)
                    .activates_default(true)
                    .build(),
            ),
            FieldKind::Number => Self::Entry(
                gtk::Entry::builder()
                    .text(text)
                    .input_purpose(gtk::InputPurpose::Number)
                    .activates_default(true)
                    .build(),
            ),
            FieldKind::Lines | FieldKind::Chart => {
                let view = gtk::TextView::builder()
                    .wrap_mode(gtk::WrapMode::WordChar)
                    .monospace(field.kind == FieldKind::Chart)
                    .accepts_tab(field.kind == FieldKind::Chart)
                    .build();
                view.buffer().set_text(text);
                Self::Lines(view)
            }
            FieldKind::Check => {
                let check = gtk::CheckButton::builder()
                    .label(&field.label)
                    .active(text == "true")
                    .inconsistent(text.is_empty())
                    .build();
                check.connect_toggled(|check| check.set_inconsistent(false));
                Self::Check(check)
            }
            FieldKind::Choice => {
                let items: Vec<_> = field
                    .items(&catalog().choices)
                    .into_iter()
                    .map(|(_, label)| label)
                    .collect();
                let choice = gtk::DropDown::from_strings(&items);
                choice.set_selected(text.parse().unwrap_or(gtk::INVALID_LIST_POSITION));
                Self::Choice(choice)
            }
        }
    }

    fn widget(&self) -> &gtk::Widget {
        match self {
            Self::Entry(entry) => entry.upcast_ref(),
            Self::Lines(view) => view.upcast_ref(),
            Self::Check(check) => check.upcast_ref(),
            Self::Choice(choice) => choice.upcast_ref(),
        }
    }

    /// The text `Form` reads. Empty means that nothing is set, as for a mixed selection.
    fn text(&self) -> String {
        match self {
            Self::Entry(entry) => entry.text().into(),
            Self::Lines(view) => {
                let (start, end) = view.buffer().bounds();
                view.buffer().text(&start, &end, true).into()
            }
            Self::Check(check) if check.is_inconsistent() => String::new(),
            Self::Check(check) => check.is_active().to_string(),
            Self::Choice(choice) if choice.selected() == gtk::INVALID_LIST_POSITION => {
                String::new()
            }
            Self::Choice(choice) => choice.selected().to_string(),
        }
    }
}

/// Text of a listed row, such as "작성자 · 메모".
fn row_label(row: &Value, paths: &[String]) -> String {
    let parts: Vec<_> = paths
        .iter()
        .filter_map(|path| match walk(row, path)? {
            Value::Null => None,
            Value::String(text) => Some(text.trim().replace('\n', " ")),
            value => Some(value.to_string()),
        })
        .filter(|text| !text.is_empty())
        .collect();
    if parts.is_empty() {
        "이름 없음".into()
    } else {
        parts.join(" · ")
    }
}

/// Only the changed rows are sent.
fn filled_rows(repeat: &Repeat, rows: &[Value], texts: &[String]) -> Value {
    rows.iter()
        .zip(texts)
        .filter(|(row, text)| {
            walk(row, &repeat.value)
                .and_then(Value::as_str)
                .unwrap_or("")
                != text.as_str()
        })
        .map(|(row, text)| json!({&repeat.id: walk(row, &repeat.id), "value": text}))
        .collect()
}

impl Viewer {
    pub(super) fn attach_shared_actions(self: &Rc<Self>, app: &gtk::Application) {
        for (name, action) in catalog().iter() {
            if OWN.contains(&name) || matches!(action.needs, Needs::Object | Needs::Objects) {
                continue;
            }
            let command = gio::SimpleAction::new(&format!("shared-{name}"), None);
            command.set_enabled(false);
            let weak = Rc::downgrade(self);
            command.connect_activate(move |_, _| {
                if let Some(ui) = weak.upgrade() {
                    ui.start_shared_action(name, None, Vec::new());
                }
            });
            self.window.add_action(&command);
            let keys: Vec<_> = action
                .keys
                .iter()
                // The canvas handles these itself: they mean something else in a table cell.
                .filter(|keys| !matches!(keys.as_str(), "Shift+Tab" | "Shift+Enter"))
                .map(|keys| accelerator(keys))
                .filter(|keys| app.actions_for_accel(keys).is_empty())
                .collect();
            let keys: Vec<_> = keys.iter().map(String::as_str).collect();
            app.set_accels_for_action(&format!("win.shared-{name}"), &keys);
        }
    }

    /// Adds the shared entries of one menu after this app's own ones.
    pub(super) fn append_shared_menu(&self, id: &str, menu: &gio::Menu) {
        self.append_shared_entries(id, menu, "win", |_, _| true);
    }

    fn append_shared_entries(
        &self,
        id: &str,
        menu: &gio::Menu,
        group: &str,
        offered: impl Fn(&str, &Action) -> bool,
    ) {
        let Some(shared) = catalog().menus.iter().find(|menu| menu.id == id) else {
            return;
        };
        let mut section = gio::Menu::new();
        for entry in shared.actions.iter().chain([&None]) {
            match entry {
                Some(name) => {
                    if let Some(action) = catalog().action(name)
                        && !OWN.contains(&name.as_str())
                        && offered(name, action)
                    {
                        section
                            .append(Some(&action.label), Some(&format!("{group}.shared-{name}")));
                    }
                }
                None if section.n_items() > 0 => {
                    menu.append_section(None, &section);
                    section = gio::Menu::new();
                }
                None => {}
            }
        }
    }

    pub(super) fn refresh_shared_actions(&self) {
        let state = self.state.borrow();
        let editor = &state.editor;
        let available = state.page.is_some() && !state.file_busy();
        for (name, action) in catalog().iter() {
            let Some(command) = self
                .window
                .lookup_action(&format!("shared-{name}"))
                .and_downcast::<gio::SimpleAction>()
            else {
                continue;
            };
            let ready = match action.needs {
                Needs::Page => true,
                Needs::Caret => editor.has_selection,
                Needs::Selection => editor.has_selection && !editor.collapsed_caret,
                Needs::Cell => editor.in_cell,
                Needs::Body => editor.has_selection && !editor.in_cell && editor.story.is_none(),
                Needs::Story => editor.story.is_some(),
                Needs::Object | Needs::Objects => false,
            };
            command.set_enabled(available && ready && state.features.contains(&action.capability));
        }
    }

    /// The entries for an object that was right-clicked, in the popover's own action group.
    pub(super) fn append_object_menu(
        self: &Rc<Self>,
        menu: &gio::Menu,
        group: &gio::SimpleActionGroup,
        target: &ObjectTarget,
    ) {
        let mut chosen = self.grouped.borrow().clone();
        chosen.retain(|object| object.belongs_to_same_document(target));
        let is_chosen = chosen.iter().any(|object| object.address == target.address);
        let mut objects = chosen.clone();
        if !is_chosen {
            objects.push(target.clone());
        }
        let features = self.state.borrow().features.clone();
        let offered = |action: &Action| {
            features.contains(&action.capability)
                && target.accepts(action)
                && (action.needs != Needs::Objects || objects.len() > 1)
        };
        for (name, action) in catalog().iter() {
            if !matches!(action.needs, Needs::Object | Needs::Objects) || !offered(action) {
                continue;
            }
            let command = gio::SimpleAction::new(&format!("shared-{name}"), None);
            let weak = Rc::downgrade(self);
            let (target, objects) = (target.clone(), objects.clone());
            command.connect_activate(move |_, _| {
                if let Some(ui) = weak.upgrade() {
                    ui.start_shared_action(name, Some(target.clone()), objects.clone());
                }
            });
            group.add_action(&command);
        }
        self.append_shared_entries("object", menu, "object", |_, action| offered(action));

        if features.contains("objectArrange") {
            let command = gio::SimpleAction::new("choose-for-group", None);
            let weak = Rc::downgrade(self);
            let target = target.clone();
            command.connect_activate(move |_, _| {
                let Some(ui) = weak.upgrade() else { return };
                let mut chosen = chosen.clone();
                if is_chosen {
                    chosen.retain(|object| object.address != target.address);
                } else {
                    chosen.push(target.clone());
                }
                ui.show_status(&format!(
                    "묶을 개체를 {}개 골랐습니다. 다른 개체를 오른쪽 클릭해 묶을 수 있습니다.",
                    chosen.len()
                ));
                ui.grouped.replace(chosen);
            });
            group.add_action(&command);
            menu.append(
                Some(if is_chosen {
                    "묶을 개체에서 빼기"
                } else {
                    "묶을 개체로 고르기"
                }),
                Some("object.choose-for-group"),
            );
        }
    }

    fn start_shared_action(
        self: &Rc<Self>,
        name: &str,
        object: Option<ObjectTarget>,
        objects: Vec<ObjectTarget>,
    ) {
        self.queue_feature(Feature::Shared(SharedAction::Start(ActionRequest {
            name: name.into(),
            object,
            objects,
            row: None,
        })));
    }

    pub(super) fn show_action_form(self: &Rc<Self>, opened: ActionForm) {
        let Some(action) = catalog().action(&opened.request.name) else {
            return;
        };
        match opened.rows {
            Some(rows) => self.choose_action_row(action, opened.request, rows),
            None => self.fill_action_form(action, opened),
        }
    }

    fn choose_action_row(
        self: &Rc<Self>,
        action: &'static Action,
        request: ActionRequest,
        rows: Vec<Value>,
    ) {
        let Some(pick) = &action.pick else { return };
        let title = action.label.trim_end_matches('…');
        let dialog = self.input_dialog(title, "고르기");
        dialog.set_default_width(340);
        let list = gtk::ListBox::new();
        for row in &rows {
            let label = gtk::Label::builder()
                .label(row_label(row, &pick.label))
                .xalign(0.0)
                .ellipsize(gtk::pango::EllipsizeMode::End)
                .max_width_chars(48)
                .margin_top(6)
                .margin_bottom(6)
                .build();
            list.append(&label);
        }
        list.select_row(list.row_at_index(0).as_ref());
        let chosen = dialog.clone();
        list.connect_row_activated(move |_, _| chosen.response(gtk::ResponseType::Accept));
        dialog.content_area().append(&scrolled(&list));
        let weak = Rc::downgrade(self);
        dialog.connect_response(move |dialog, response| {
            if response == gtk::ResponseType::Accept
                && let Some(ui) = weak.upgrade()
                && let Some(row) = list
                    .selected_row()
                    .and_then(|row| rows.get(usize::try_from(row.index()).ok()?))
            {
                ui.queue_feature(Feature::Shared(SharedAction::Start(ActionRequest {
                    row: Some(row.clone()),
                    ..request.clone()
                })));
            }
            dialog.close();
        });
        dialog.present();
    }

    fn fill_action_form(self: &Rc<Self>, action: &'static Action, opened: ActionForm) {
        let title = action.label.trim_end_matches('…');
        let dialog = self.input_dialog(title, "확인");
        if action.send.is_none() {
            // Each button of the entry does one thing; there is no single confirmation.
            if let Some(confirm) = dialog.widget_for_response(gtk::ResponseType::Accept) {
                confirm.set_visible(false);
            }
            for (at, button) in (0u16..).zip(&action.buttons) {
                let widget = dialog.add_button(&button.label, gtk::ResponseType::Other(at));
                if button.destructive {
                    widget.add_css_class("destructive-action");
                }
            }
            dialog.set_default_response(gtk::ResponseType::Other(0));
        }
        let rows = opened.scope["rows"].as_array().cloned().unwrap_or_default();
        let form = Form::new(&action.inputs, &catalog().choices, opened.scope);
        let grid = gtk::Grid::builder()
            .column_spacing(12)
            .row_spacing(6)
            // Room for the scroll bar that floats over a long form.
            .margin_end(10)
            .build();
        let mut line = 0;
        let mut attach = |label: Option<&str>, widget: &gtk::Widget| {
            if let Some(label) = label {
                let label = gtk::Label::builder().label(label).xalign(0.0).build();
                label.set_mnemonic_widget(Some(widget));
                grid.attach(&label, 0, line, 1, 1);
                grid.attach(widget, 1, line, 1, 1);
            } else {
                grid.attach(widget, 0, line, 2, 1);
            }
            line += 1;
        };
        let inputs: Vec<_> = form
            .fields
            .iter()
            .zip(&form.texts)
            .map(|(field, text)| {
                let input = Input::new(field, text);
                match (&input, field.kind) {
                    (Input::Check(_), _) => attach(None, input.widget()),
                    (Input::Lines(view), _) => {
                        let scroll = gtk::ScrolledWindow::builder()
                            .min_content_width(320)
                            .min_content_height(90)
                            .has_frame(true)
                            .child(view)
                            .build();
                        attach(Some(&field.label), scroll.upcast_ref());
                    }
                    (Input::Entry(entry), FieldKind::Color) => {
                        attach(Some(&field.label), self.color_input(entry).upcast_ref());
                    }
                    _ => attach(Some(&field.label), input.widget()),
                }
                input
            })
            .collect();
        let entries: Vec<_> = action
            .repeat
            .iter()
            .flat_map(|repeat| rows.iter().map(move |row| (repeat, row)))
            .map(|(repeat, row)| {
                let entry = gtk::Entry::builder().hexpand(true).build();
                entry.set_text(
                    walk(row, &repeat.value)
                        .and_then(Value::as_str)
                        .unwrap_or(""),
                );
                attach(
                    Some(&row_label(row, std::slice::from_ref(&repeat.label))),
                    entry.upcast_ref(),
                );
                entry
            })
            .collect();
        dialog.content_area().append(&scrolled(&grid));
        let error = gtk::Label::builder()
            .xalign(0.0)
            .wrap(true)
            .visible(false)
            .css_classes(["error"])
            .build();
        dialog.content_area().append(&error);

        let form = RefCell::new(form);
        let (page, name) = (opened.page, opened.request.name);
        let weak = Rc::downgrade(self);
        dialog.connect_response(move |dialog, response| {
            let send = match response {
                gtk::ResponseType::Accept => action.send.as_ref(),
                gtk::ResponseType::Other(at) => action
                    .buttons
                    .get(usize::from(at))
                    .map(|button| &button.send),
                _ => None,
            };
            let (Some(send), Some(ui)) = (send, weak.upgrade()) else {
                dialog.close();
                return;
            };
            let request = {
                let mut form = form.borrow_mut();
                form.texts = inputs.iter().map(Input::text).collect();
                form.result()
                    .map_err(|label| {
                        let range = form.fields.iter().find(|field| field.label == label);
                        match range.and_then(|field| field.min.zip(field.max)) {
                            Some((min, max)) => {
                                format!("‘{label}’에는 {min}~{max} 사이의 수를 넣어 주세요.")
                            }
                            None => format!("‘{label}’의 값을 확인해 주세요."),
                        }
                    })
                    .and_then(|mut scope| {
                        if let Some(repeat) = &action.repeat {
                            let texts: Vec<_> =
                                entries.iter().map(|entry| entry.text().into()).collect();
                            scope["filled"] = filled_rows(repeat, &rows, &texts);
                        }
                        evaluate(send, &scope).map_err(|_| "바꾼 내용이 없습니다.".to_owned())
                    })
            };
            let request = match request {
                Ok(request) if ui.can_queue_feature() => request,
                Ok(_) => {
                    error.set_text("진행 중인 작업이 끝난 뒤 다시 눌러 주세요.");
                    error.set_visible(true);
                    return;
                }
                Err(message) => {
                    error.set_text(&message);
                    error.set_visible(true);
                    return;
                }
            };
            ui.queue_feature(Feature::Shared(SharedAction::Send {
                name: name.clone(),
                opened: page,
                request,
            }));
            dialog.close();
        });
        dialog.present();
    }

    fn color_input(self: &Rc<Self>, entry: &gtk::Entry) -> gtk::Box {
        entry.set_placeholder_text(Some("#RRGGBB"));
        let choose = gtk::Button::with_label("고르기…");
        let weak = Rc::downgrade(self);
        let field = entry.clone();
        choose.connect_clicked(move |button| {
            let parent = button.root().and_downcast::<gtk::Window>();
            if let (Some(ui), Some(parent)) = (weak.upgrade(), parent) {
                let field = field.clone();
                ui.choose_rgb("색", &parent, move |rgb| field.set_text(&rgb));
            }
        });
        let row = gtk::Box::new(gtk::Orientation::Horizontal, 6);
        row.append(entry);
        row.append(&choose);
        row
    }
}

fn scrolled(child: &impl IsA<gtk::Widget>) -> gtk::ScrolledWindow {
    gtk::ScrolledWindow::builder()
        .hscrollbar_policy(gtk::PolicyType::Never)
        .propagate_natural_width(true)
        .propagate_natural_height(true)
        .max_content_height(520)
        .child(child)
        .build()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_changed_form_fields_are_filled() {
        let repeat = catalog()
            .action("fillFields")
            .unwrap()
            .repeat
            .as_ref()
            .unwrap();
        let rows = [
            json!({"fieldId": 3, "name": "이름", "value": "홍길동"}),
            json!({"fieldId": 4, "name": "", "value": ""}),
        ];
        let texts = ["홍길동".to_owned(), "서울".to_owned()];
        assert_eq!(
            filled_rows(repeat, &rows, &texts),
            json!([{"fieldId": 4, "value": "서울"}])
        );
        assert_eq!(row_label(&rows[0], &["name".into()]), "이름");
        assert_eq!(row_label(&rows[1], &["name".into()]), "이름 없음");
    }

    #[test]
    fn entries_with_an_own_menu_exist() {
        for name in OWN {
            assert!(catalog().action(name).is_some(), "{name}");
        }
    }
}
