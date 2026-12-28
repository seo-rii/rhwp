use super::{DocumentTransition, Viewer, Work};
use crate::native::{
    Copied, Edit, EditReceipt, MAX_FRAGMENT_BYTES, ObjectContext, ObjectTarget, Pasted,
    PointSelection,
};
use gtk::gdk;
use gtk::glib;
use gtk::prelude::*;
use serde_json::json;
use std::path::PathBuf;
use std::rc::Rc;

#[derive(Clone, Copy)]
pub struct ContextPoint {
    pub source: crate::native::Page,
    pub sheet: u32,
    pub x: f64,
    pub y: f64,
    screen_x: f64,
    screen_y: f64,
    word: bool,
}

const MAX_EDIT_QUEUE: usize = 64;
const MAX_INPUT_BYTES: usize = 1024 * 1024;
/// Carries tables, pictures and styles between windows of this app.
const FRAGMENT_TYPE: &str = "application/x-rhwp-fragment";

async fn read_clipboard(clipboard: &gdk::Clipboard, kind: &str) -> anyhow::Result<Vec<u8>> {
    const CHUNK: usize = 64 * 1024;
    let (stream, _) = clipboard
        .read_future(&[kind], glib::Priority::DEFAULT)
        .await?;
    let mut content = Vec::new();
    loop {
        let bytes = stream
            .read_bytes_future(CHUNK, glib::Priority::DEFAULT)
            .await?;
        if bytes.is_empty() {
            return Ok(content);
        }
        anyhow::ensure!(
            content.len() + bytes.len() <= MAX_FRAGMENT_BYTES,
            "내용이 16 MiB를 넘습니다."
        );
        content.extend_from_slice(&bytes);
    }
}

/// `None` leaves the paste to plain text.
fn pasted(kind: &str, bytes: Vec<u8>) -> Option<Pasted> {
    if bytes.is_empty() {
        return None;
    }
    match kind {
        FRAGMENT_TYPE => Some(Pasted::Fragment(bytes.into())),
        // Some programs end the text with a zero byte.
        "text/html" => String::from_utf8(bytes)
            .ok()
            .map(|html| html.trim_end_matches('\0').to_owned())
            .filter(|html| !html.trim().is_empty())
            .map(Pasted::Html),
        _ => Some(Pasted::Picture(bytes.into())),
    }
}

impl Viewer {
    pub(super) fn attach_editing(self: &Rc<Self>, app: &gtk::Application, menu: &gio::Menu) {
        menu.append(Some("저장"), Some("win.save"));
        menu.append(Some("다른 이름으로 저장…"), Some("win.save-as"));
        let edit_menu = gio::Menu::new();
        for (title, action) in [
            ("실행 취소", "undo"),
            ("다시 실행", "redo"),
            ("잘라내기", "cut"),
            ("복사", "copy"),
            ("붙여넣기", "paste"),
            ("텍스트만 붙여넣기", "paste-text"),
        ] {
            edit_menu.append(Some(title), Some(&format!("win.{action}")));
        }
        self.append_shared_menu("edit", &edit_menu);
        menu.append_section(Some("편집"), &edit_menu);
        self.action(app, "save", &["<Primary>s"], |ui| {
            ui.save_document(None, None)
        });
        self.action(app, "save-as", &["<Primary><Shift>s"], |ui| {
            ui.choose_save(None)
        });
        self.action(app, "undo", &["<Primary>z"], |ui| {
            ui.reset_ime();
            ui.queue_edit(Edit::Undo);
        });
        self.action(app, "redo", &["<Primary><Shift>z", "<Primary>y"], |ui| {
            ui.reset_ime();
            ui.queue_edit(Edit::Redo);
        });
        self.action(app, "copy", &["<Primary>c"], |ui| {
            ui.queue_edit(Edit::Clipboard { cut: false })
        });
        self.action(app, "cut", &["<Primary>x"], |ui| {
            ui.queue_edit(Edit::Clipboard { cut: true })
        });
        self.action(app, "paste", &["<Primary>v"], |ui| ui.paste(false));
        self.action(app, "paste-text", &["<Primary><Shift>v"], |ui| {
            ui.paste(true)
        });
        self.action(app, "select-all", &["<Primary>a"], |ui| {
            ui.queue_edit(Edit::Command(json!({"command": "selectAll"})));
        });

        self.im.set_client_widget(Some(&self.canvas));
        let weak = Rc::downgrade(self);
        self.im.connect_commit(move |_, text| {
            if let Some(viewer) = weak.upgrade().filter(|ui| !ui.resetting_ime.get()) {
                viewer.queue_edit(Edit::Insert(text.into()));
            }
        });
        let weak = Rc::downgrade(self);
        self.im.connect_preedit_changed(move |im| {
            if let Some(viewer) = weak.upgrade().filter(|ui| !ui.resetting_ime.get()) {
                let (text, _, _) = im.preedit_string();
                viewer.queue_edit(Edit::Preedit(text.into()));
            }
        });

        let focus = gtk::EventControllerFocus::new();
        let weak = Rc::downgrade(self);
        focus.connect_enter(move |_| {
            if let Some(viewer) = weak.upgrade() {
                viewer.im.focus_in();
                viewer.update_ime_location();
            }
        });
        let weak = Rc::downgrade(self);
        focus.connect_leave(move |_| {
            if let Some(viewer) = weak.upgrade() {
                viewer.resetting_ime.set(true);
                viewer.im.focus_out();
                viewer.resetting_ime.set(false);
                if viewer.maybe_composing() {
                    viewer.queue_edit(Edit::FinishComposition { commit: true });
                }
            }
        });
        self.canvas.add_controller(focus);

        let pointer = gtk::GestureDrag::new();
        pointer.set_button(gdk::BUTTON_PRIMARY);
        let weak = Rc::downgrade(self);
        pointer.connect_drag_begin(move |gesture, x, y| {
            if gesture
                .current_event_device()
                .is_some_and(|d| d.source() == gdk::InputSource::Touchscreen)
            {
                gesture.set_state(gtk::EventSequenceState::Denied);
                return;
            }
            if let Some(viewer) = weak.upgrade() {
                viewer.canvas.grab_focus();
                let extend = gesture
                    .current_event_state()
                    .contains(gdk::ModifierType::SHIFT_MASK);
                viewer.place_caret(
                    x,
                    y,
                    if extend {
                        PointSelection::Extend
                    } else {
                        PointSelection::Caret
                    },
                );
            }
        });
        let weak = Rc::downgrade(self);
        pointer.connect_drag_update(move |gesture, dx, dy| {
            if let (Some(viewer), Some((x, y))) = (weak.upgrade(), gesture.start_point()) {
                viewer.place_caret(x + dx, y + dy, PointSelection::Extend);
            }
        });
        self.canvas.add_controller(pointer);
        let tap = gtk::GestureClick::new();
        tap.set_button(gdk::BUTTON_PRIMARY);
        let weak = Rc::downgrade(self);
        tap.connect_released(move |gesture, count, x, y| {
            let Some(viewer) = weak.upgrade() else { return };
            if count == 2 {
                viewer.canvas.grab_focus();
                viewer.place_caret(x, y, PointSelection::Word);
            } else if count == 1
                && gesture
                    .current_event_device()
                    .is_some_and(|d| d.source() == gdk::InputSource::Touchscreen)
            {
                viewer.canvas.grab_focus();
                viewer.place_caret(x, y, PointSelection::Caret);
            }
        });
        self.canvas.add_controller(tap);

        let hold = gtk::GestureLongPress::new();
        hold.set_touch_only(true);
        let weak = Rc::downgrade(self);
        hold.connect_pressed(move |gesture, x, y| {
            if let Some(viewer) = weak.upgrade() {
                gesture.set_state(gtk::EventSequenceState::Claimed);
                viewer.canvas.grab_focus();
                viewer.request_context_menu(x, y, true);
            }
        });
        self.canvas.add_controller(hold);
        let context_click = gtk::GestureClick::new();
        context_click.set_button(gdk::BUTTON_SECONDARY);
        let weak = Rc::downgrade(self);
        context_click.connect_pressed(move |_, _, x, y| {
            if let Some(viewer) = weak.upgrade() {
                viewer.canvas.grab_focus();
                viewer.request_context_menu(x, y, false);
            }
        });
        self.canvas.add_controller(context_click);

        let keys = gtk::EventControllerKey::new();
        let weak = Rc::downgrade(self);
        keys.connect_key_pressed(move |controller, key, _, modifiers| {
            weak.upgrade().map_or(glib::Propagation::Proceed, |viewer| {
                viewer.key_pressed(controller, key, modifiers)
            })
        });
        let weak = Rc::downgrade(self);
        keys.connect_key_released(move |controller, _, _, modifiers| {
            if let Some(viewer) = weak.upgrade().filter(|ui| ui.accept_editor_input())
                && !modifiers.intersects(
                    gdk::ModifierType::CONTROL_MASK
                        | gdk::ModifierType::ALT_MASK
                        | gdk::ModifierType::SUPER_MASK,
                )
                && let Some(event) = controller.current_event()
            {
                viewer.im.filter_keypress(&event);
            }
        });
        self.canvas.add_controller(keys);

        let weak = Rc::downgrade(self);
        self.window.connect_close_request(move |_| {
            let Some(viewer) = weak.upgrade() else {
                return glib::Propagation::Proceed;
            };
            if viewer.close_approved.get() {
                return glib::Propagation::Proceed;
            }
            if viewer.file_request_blocked() {
                viewer.show_status("현재 문서 작업이 끝난 뒤 창을 닫아 주세요.");
                return glib::Propagation::Stop;
            }
            if viewer.has_unsaved_edits() {
                viewer.confirm_transition(DocumentTransition::CloseWindow);
                return glib::Propagation::Stop;
            }
            glib::Propagation::Proceed
        });
    }

    fn request_context_menu(self: &Rc<Self>, x: f64, y: f64, word: bool) {
        if !self.require_complete_layout() {
            return;
        }
        let Some(source) = self.state.borrow().page else {
            return;
        };
        let Some((sheet, px, py)) = self.canvas.page_point(x, y) else {
            self.edit_menu(x, y, None, None);
            return;
        };
        let point = ContextPoint {
            source,
            sheet,
            x: px,
            y: py,
            screen_x: x,
            screen_y: y,
            word,
        };
        let capabilities = self.state.borrow().object_capabilities;
        if (capabilities.picture_object_properties || capabilities.editable_object_at)
            && self.can_queue_feature()
        {
            self.queue_feature(crate::ui_features::Feature::Object(
                crate::ui_objects::ObjectFeature::ObjectAt(point, capabilities),
            ));
        } else {
            self.show_context_menu(point, None, None);
        }
    }

    pub(super) fn show_context_menu(
        self: &Rc<Self>,
        point: ContextPoint,
        object: Option<ObjectContext>,
        target: Option<ObjectTarget>,
    ) {
        let (x, y) = (point.screen_x, point.screen_y);
        if !self
            .state
            .borrow()
            .page
            .is_some_and(|p| p.same_document_revision(point.source))
            || !self.canvas.page_point(x, y).is_some_and(|(sheet, px, py)| {
                sheet == point.sheet && (px - point.x).abs() < 0.01 && (py - point.y).abs() < 0.01
            })
        {
            return;
        }
        if object.is_none() && target.is_none() {
            let selected = self.state.borrow().editor.overlay.rects.iter().any(|r| {
                let b = r.bounds;
                r.page == point.sheet
                    && point.x >= b.x
                    && point.y >= b.y
                    && point.x <= b.x + b.width
                    && point.y <= b.y + b.height
            });
            if point.word || !selected {
                self.place_caret(
                    x,
                    y,
                    if point.word {
                        PointSelection::Word
                    } else {
                        PointSelection::Caret
                    },
                );
            }
        }
        self.edit_menu(x, y, object, target);
    }

    fn edit_menu(
        self: &Rc<Self>,
        x: f64,
        y: f64,
        object: Option<ObjectContext>,
        target: Option<ObjectTarget>,
    ) {
        let menu = gio::Menu::new();
        for (label, id) in [
            ("잘라내기", "cut"),
            ("복사", "copy"),
            ("붙여넣기", "paste"),
            ("모두 선택", "select-all"),
        ] {
            menu.append(Some(label), Some(&format!("win.{id}")));
        }
        if self.state.borrow().editor.story.is_some() {
            menu.append(Some("본문으로 돌아가기"), Some("win.shared-leaveStory"));
        }
        let popover = gtk::PopoverMenu::from_model(Some(&menu));
        let actions = gio::SimpleActionGroup::new();
        if let Some(target) = &target {
            if let Some(source) = target.picture_source()
                && self
                    .state
                    .borrow()
                    .features
                    .contains("richClipboardFragments")
            {
                let copy = gio::SimpleAction::new("copy", None);
                let weak = Rc::downgrade(self);
                copy.connect_activate(move |_, _| {
                    if let Some(ui) = weak.upgrade() {
                        ui.queue_feature(crate::ui_features::Feature::Object(
                            crate::ui_objects::ObjectFeature::Copy(source.clone()),
                        ));
                    }
                });
                actions.add_action(&copy);
                menu.append(Some("그림 복사"), Some("object.copy"));
            }
            self.append_object_menu(&menu, &actions, target);
        }
        if let Some(context) = object {
            let label = context.menu_label();
            if let ObjectContext::Picture(picture) = &context {
                use crate::ui_features::Feature;
                use crate::ui_objects::ObjectFeature;
                let caps = self.state.borrow().object_capabilities;
                for (name, title, supported, action) in [
                    (
                        "export-original",
                        "그림 원본 저장…",
                        caps.export_picture_original,
                        ObjectFeature::ExportOriginal as fn(_) -> _,
                    ),
                    (
                        "delete",
                        "그림 삭제",
                        // The shared entries delete every kind of object.
                        target.is_none()
                            && caps.delete_table_and_picture_objects
                            && picture.picture.can_delete,
                        ObjectFeature::DeletePicture as fn(_) -> _,
                    ),
                ] {
                    if supported {
                        let command = gio::SimpleAction::new(name, None);
                        let weak = Rc::downgrade(self);
                        let picture = picture.clone();
                        command.connect_activate(move |_, _| {
                            if let Some(ui) = weak.upgrade() {
                                ui.queue_feature(Feature::Object(action(picture.clone())));
                            }
                        });
                        actions.add_action(&command);
                        menu.prepend(Some(title), Some(&format!("object.{name}")));
                    }
                }
            }
            let properties = gio::SimpleAction::new("properties", None);
            let weak = Rc::downgrade(self);
            properties.connect_activate(move |_, _| {
                if let Some(ui) = weak.upgrade() {
                    match context.clone() {
                        ObjectContext::Picture(context) => ui.show_picture_properties(context),
                        ObjectContext::Body(context) => ui.show_body_object(context),
                    }
                }
            });
            actions.add_action(&properties);
            menu.prepend(Some(label), Some("object.properties"));
        }
        popover.insert_action_group("object", Some(&actions));
        popover.set_parent(&self.canvas);
        popover.set_pointing_to(Some(&gdk::Rectangle::new(x as i32, y as i32, 1, 1)));
        // A menu button may close the popover before dispatching its action.
        // Keep its local action group alive until that dispatch has finished.
        popover.connect_closed(|p| {
            let popover = p.clone();
            glib::idle_add_local_once(move || popover.unparent());
        });
        popover.popup();
    }

    fn accept_editor_input(&self) -> bool {
        let state = self.state.borrow();
        state.page.is_some()
            && !state.file_busy()
            && (state.editor.has_selection || state.placing_caret())
    }

    pub(super) fn maybe_composing(&self) -> bool {
        let state = self.state.borrow();
        state.editor.composing || state.has_pending_composition()
    }

    fn key_pressed(
        self: &Rc<Self>,
        controller: &gtk::EventControllerKey,
        key: gdk::Key,
        modifiers: gdk::ModifierType,
    ) -> glib::Propagation {
        // All keys are handled on the main thread. The closure queues owned strings and
        // document commands on the worker when one of the input-method signals fires.
        if key == gdk::Key::Menu
            || (key == gdk::Key::F10 && modifiers.contains(gdk::ModifierType::SHIFT_MASK))
        {
            let point = self.canvas.caret_location();
            self.edit_menu(
                point.map_or(self.scroller.hadjustment().value() + 24., |r| {
                    f64::from(r.x())
                }),
                point.map_or(self.scroller.vadjustment().value() + 24., |r| {
                    f64::from(r.y() + r.height())
                }),
                None,
                None,
            );
            return glib::Propagation::Stop;
        }
        if let Some(command) = self.word_command(key, modifiers) {
            if self.maybe_composing() {
                self.reset_ime();
            }
            self.enqueue_without_schedule(Edit::Command(command));
            return glib::Propagation::Stop;
        }
        if !self.accept_editor_input()
            || modifiers.intersects(
                gdk::ModifierType::CONTROL_MASK
                    | gdk::ModifierType::ALT_MASK
                    | gdk::ModifierType::SUPER_MASK,
            )
        {
            return glib::Propagation::Proceed;
        }
        if key == gdk::Key::Escape && self.maybe_composing() {
            self.reset_ime();
            self.enqueue_without_schedule(Edit::FinishComposition { commit: false });
            return glib::Propagation::Stop;
        }
        if let Some(event) = controller.current_event()
            && self.im.filter_keypress(&event)
        {
            return glib::Propagation::Stop;
        }
        let extend = modifiers.contains(gdk::ModifierType::SHIFT_MASK);
        if key == gdk::Key::Escape && self.state.borrow().editor.story.is_some() {
            let _ = gtk::prelude::WidgetExt::activate_action(
                &self.window,
                "win.shared-leaveStory",
                None,
            );
            return glib::Propagation::Stop;
        }
        let (in_cell, features) = {
            let state = self.state.borrow();
            (state.editor.in_cell, state.features.clone())
        };
        if key == gdk::Key::Insert && !extend && features.contains("overwriteTyping") {
            self.enqueue_without_schedule(Edit::ToggleOverwrite);
            return glib::Propagation::Stop;
        }
        let back = extend || key == gdk::Key::ISO_Left_Tab;
        let command = match key {
            gdk::Key::Left => json!({"command": "moveLeft", "extendSelection": extend}),
            gdk::Key::Right => json!({"command": "moveRight", "extendSelection": extend}),
            gdk::Key::Up => json!({"command": "moveUp", "extendSelection": extend}),
            gdk::Key::Down => json!({"command": "moveDown", "extendSelection": extend}),
            gdk::Key::Home => json!({"command": "home", "extendSelection": extend}),
            gdk::Key::End => json!({"command": "end", "extendSelection": extend}),
            gdk::Key::Tab if in_cell && !back && features.contains("tabKeyCommands") => {
                json!({"command": "advanceTableCell"})
            }
            gdk::Key::Tab | gdk::Key::ISO_Left_Tab if in_cell => {
                json!({"command": "navigateTableCell",
                    "direction": if back { "previous" } else { "next" }})
            }
            gdk::Key::Tab | gdk::Key::ISO_Left_Tab
                if back && features.contains("tabKeyCommands") =>
            {
                json!({"command": "setHangingIndent"})
            }
            gdk::Key::Tab if !back && features.contains("insertTextControls") => {
                json!({"command": "insertTextControl", "control": "tab"})
            }
            gdk::Key::BackSpace => json!({"command": "deleteBackward"}),
            gdk::Key::Delete => json!({"command": "deleteForward"}),
            gdk::Key::Return | gdk::Key::KP_Enter
                if extend && features.contains("insertTextControls") =>
            {
                json!({"command": "insertTextControl", "control": "lineBreak"})
            }
            gdk::Key::Return | gdk::Key::KP_Enter => json!({"command": "splitParagraph"}),
            _ => {
                return if let Some(ch) = key.to_unicode().filter(|ch| !ch.is_control()) {
                    self.enqueue_without_schedule(Edit::Insert(ch.to_string()));
                    glib::Propagation::Stop
                } else {
                    glib::Propagation::Proceed
                };
            }
        };
        if self.maybe_composing() {
            self.reset_ime();
        }
        self.enqueue_without_schedule(Edit::Command(command));
        glib::Propagation::Stop
    }

    /// Ctrl moves or deletes by whole words, or goes to an end of the document.
    fn word_command(
        &self,
        key: gdk::Key,
        modifiers: gdk::ModifierType,
    ) -> Option<serde_json::Value> {
        if !modifiers.contains(gdk::ModifierType::CONTROL_MASK)
            || modifiers.intersects(gdk::ModifierType::ALT_MASK | gdk::ModifierType::SUPER_MASK)
            || !self.accept_editor_input()
        {
            return None;
        }
        let capability = match key {
            gdk::Key::Home | gdk::Key::End => "documentEdgeMovement",
            _ => "wordEditing",
        };
        if !self.state.borrow().features.contains(capability) {
            return None;
        }
        let extend = modifiers.contains(gdk::ModifierType::SHIFT_MASK);
        match key {
            gdk::Key::Home => {
                Some(json!({"command": "moveDocumentStart", "extendSelection": extend}))
            }
            gdk::Key::End => Some(json!({"command": "moveDocumentEnd", "extendSelection": extend})),
            gdk::Key::Left => Some(json!({"command": "moveWordLeft", "extendSelection": extend})),
            gdk::Key::Right => Some(json!({"command": "moveWordRight", "extendSelection": extend})),
            gdk::Key::BackSpace if !extend => Some(json!({"command": "deleteWordBackward"})),
            gdk::Key::Delete if !extend => Some(json!({"command": "deleteWordForward"})),
            _ => None,
        }
    }

    pub(super) fn queue_edit(self: &Rc<Self>, edit: Edit) {
        if self.reader.has_focus()
            && !matches!(
                &edit,
                Edit::Accessible(..) | Edit::Form(..) | Edit::Clipboard { cut: false }
            )
        {
            return;
        }
        self.enqueue_without_schedule(edit);
    }

    fn enqueue_without_schedule(&self, edit: Edit) {
        let Some(page) = self.state.borrow().page else {
            return;
        };
        self.enqueue_edit(page.index, edit);
    }

    fn enqueue_edit(&self, page: u32, edit: Edit) {
        // Never replay a provisional hit target after a table has repaginated.
        if !self.require_complete_layout() {
            return;
        }
        let mut state = self.state.borrow_mut();
        if state.file_busy() {
            return;
        }
        let too_long = match &edit {
            Edit::Insert(text) | Edit::Preedit(text) => text.len() > MAX_INPUT_BYTES,
            Edit::Paste { content, .. } => content.is_large_text(MAX_INPUT_BYTES),
            _ => false,
        };
        if too_long {
            drop(state);
            self.show_status("한 번에 입력할 수 있는 텍스트가 너무 깁니다.");
            return;
        }
        let replace_drag = matches!(
            edit,
            Edit::Point {
                mode: PointSelection::Extend,
                ..
            }
        ) && state.edits.back().is_some_and(|(_, edit)| {
            matches!(
                edit,
                Edit::Point {
                    mode: PointSelection::Extend,
                    ..
                }
            )
        });
        let replace_marks = matches!(&edit, Edit::Accessible(..))
            && state.edits.back().is_some_and(|(previous_page, previous)| {
                *previous_page == page && matches!(previous, Edit::Accessible(..))
            });
        if replace_drag || replace_marks {
            state.edits.pop_back();
        }
        if state.edits.len() >= MAX_EDIT_QUEUE {
            if let Edit::Accessible(_, selection) = &edit {
                self.reader.acknowledged(selection);
            }
            drop(state);
            self.show_status("입력이 밀려 있습니다. 문서가 그려진 뒤 다시 시도해 주세요.");
            return;
        }
        state.edits.push_back((page, edit));
        drop(state);
        self.refresh();
    }

    fn place_caret(self: &Rc<Self>, x: f64, y: f64, mode: PointSelection) {
        if let Some((index, x, y)) = self.canvas.page_point(x, y) {
            self.reset_ime();
            self.enqueue_edit(index, Edit::Point { x, y, mode });
        }
    }

    /// Reads the richest content on the clipboard: a document fragment of this app,
    /// then HTML, a picture and plain text.
    fn paste(self: &Rc<Self>, text_only: bool) {
        let Some(target) = self.insertion_target() else {
            return;
        };
        if self.maybe_composing() || self.state.borrow().requested_page != target.0.index {
            return;
        }
        let clipboard = self.window.clipboard();
        let formats = clipboard.formats();
        let features = self.state.borrow().features.clone();
        let offered = [
            (FRAGMENT_TYPE, "richClipboardFragments"),
            ("text/html", "htmlObjectPaste"),
            ("image/png", "insertPicture"),
            ("image/jpeg", "insertPicture"),
        ]
        .into_iter()
        .filter(|(kind, feature)| {
            !text_only && features.contains(*feature) && formats.contain_mime_type(kind)
        })
        // A picture copied beside text is a preview of that text.
        .find(|(kind, _)| {
            !kind.starts_with("image/") || !formats.contains_type(glib::Type::STRING)
        });
        let weak = Rc::downgrade(self);
        glib::spawn_future_local(async move {
            let content = match offered {
                Some((kind, _)) => match read_clipboard(&clipboard, kind).await {
                    Ok(bytes) => pasted(kind, bytes),
                    Err(error) => {
                        if let Some(ui) = weak.upgrade() {
                            ui.show_status(&format!("클립보드를 읽을 수 없습니다: {error:#}"));
                        }
                        return;
                    }
                },
                None => None,
            };
            let content = match content {
                Some(content) => content,
                None => match clipboard.read_text_future().await {
                    Ok(Some(text)) if !text.is_empty() => Pasted::Text(text.into()),
                    _ => return,
                },
            };
            let Some(viewer) = weak.upgrade() else { return };
            if !viewer.insert_target_matches(&target)
                || viewer.maybe_composing()
                || viewer.state.borrow().requested_page != target.0.index
            {
                viewer.show_status("붙여넣을 위치가 변경되었습니다. 다시 시도해 주세요.");
                return;
            }
            viewer.queue_edit(Edit::Paste { target, content });
        });
    }

    pub(super) fn publish_copy(&self, copied: Copied) {
        let mut offers = Vec::new();
        if let Some(fragment) = &copied.fragment {
            let bytes = glib::Bytes::from(fragment.as_slice());
            offers.push(gdk::ContentProvider::for_bytes(FRAGMENT_TYPE, &bytes));
        }
        if let Some(html) = &copied.html {
            let bytes = glib::Bytes::from(html.as_bytes());
            offers.push(gdk::ContentProvider::for_bytes("text/html", &bytes));
        }
        if !copied.text.is_empty() {
            offers.push(gdk::ContentProvider::for_value(&copied.text.to_value()));
        }
        if offers.is_empty() {
            return;
        }
        let content = gdk::ContentProvider::new_union(&offers);
        if self.window.clipboard().set_content(Some(&content)).is_err() {
            self.show_status("클립보드에 복사하지 못했습니다.");
        }
    }

    fn choose_save(self: &Rc<Self>, then: Option<DocumentTransition>) {
        if self.save_blocked() {
            return;
        }
        let Some(source) = self.state.borrow().source.clone() else {
            return;
        };
        let chooser = gtk::FileChooserNative::builder()
            .title("다른 이름으로 저장")
            .transient_for(&self.window)
            .modal(true)
            .action(gtk::FileChooserAction::Save)
            .accept_label("저장")
            .cancel_label("취소")
            .build();
        // An imported PDF or a recovered copy of one is saved as a new HWPX.
        let suffix = source
            .extension()
            .and_then(|ext| ext.to_str())
            .filter(|ext| ext.eq_ignore_ascii_case("hwp") || ext.eq_ignore_ascii_case("hwpx"))
            .unwrap_or("hwpx");
        let stem = source
            .file_stem()
            .and_then(|stem| stem.to_str())
            .unwrap_or("문서");
        let filename = if self.state.borrow().needs_save_as {
            format!("{stem}.{suffix}")
        } else {
            format!("{stem} 사본.{suffix}")
        };
        chooser.set_current_name(&filename);
        if let Some(parent) = source.parent().filter(|path| !path.as_os_str().is_empty()) {
            let _ = chooser.set_current_folder(Some(&gio::File::for_path(parent)));
        }
        let weak = Rc::downgrade(self);
        let then = std::cell::RefCell::new(then);
        chooser.connect_response(move |dialog, response| {
            let Some(viewer) = weak.upgrade() else { return };
            viewer.chooser.take();
            let then = then.take();
            if response == gtk::ResponseType::Accept {
                if let Some(path) = dialog.file().and_then(|file| file.path()) {
                    viewer.save_document(Some(path), then);
                } else {
                    viewer.show_status("로컬 저장 경로를 확인할 수 없습니다.");
                }
            }
        });
        self.chooser.replace(Some(chooser.clone()));
        chooser.show();
    }

    fn save_document(self: &Rc<Self>, path: Option<PathBuf>, then: Option<DocumentTransition>) {
        if self.save_blocked() {
            return;
        }
        if path.is_none() && self.state.borrow().needs_save_as {
            self.choose_save(then);
            return;
        }
        let state = self.state.borrow();
        let Some(page) = state.page else {
            return;
        };
        if then.is_none()
            && path.is_none()
            && !state.editor.dirty
            && !state.editor.composing
            && !state.edit_busy()
        {
            return;
        }
        drop(state);
        self.reset_ime();
        self.begin_file_action(Work::Save {
            path,
            then,
            page: page.index,
        });
    }

    pub(super) fn reset_ime(&self) {
        self.resetting_ime.set(true);
        self.im.reset();
        self.resetting_ime.set(false);
    }

    pub(super) fn update_ime_location(&self) {
        if let Some(area) = self.canvas.caret_location() {
            self.im.set_cursor_location(&area);
        }
    }

    pub(super) fn has_unsaved_edits(&self) -> bool {
        let state = self.state.borrow();
        state.editor.dirty || state.editor.composing || state.edit_busy()
    }

    fn file_dialog_open(&self) -> bool {
        self.confirming_transition.get() || self.chooser.borrow().is_some()
    }

    pub(super) fn file_request_blocked(&self) -> bool {
        let state = self.state.borrow();
        // An in-flight open can still be superseded or cancelled.
        self.file_dialog_open() || (state.file_busy() && !state.opening())
    }

    fn save_blocked(&self) -> bool {
        self.file_dialog_open()
            || !self.require_complete_layout()
            || self.state.borrow().file_busy()
    }

    pub(super) fn confirm_transition(self: &Rc<Self>, transition: DocumentTransition) {
        if self.confirming_transition.replace(true) {
            return;
        }
        let dialog = gtk::MessageDialog::builder()
            .modal(true)
            .transient_for(&self.window)
            .message_type(gtk::MessageType::Warning)
            .text("저장하지 않은 편집 내용이 있습니다.")
            .secondary_text("계속하기 전에 현재 문서를 저장하시겠습니까?")
            .build();
        dialog.add_button("취소", gtk::ResponseType::Cancel);
        dialog.add_button("저장하지 않음", gtk::ResponseType::Reject);
        dialog.add_button("저장", gtk::ResponseType::Accept);
        dialog.set_default_response(gtk::ResponseType::Cancel);
        let weak = Rc::downgrade(self);
        let transition = std::cell::RefCell::new(Some(transition));
        dialog.connect_response(move |dialog, response| {
            let Some(transition) = transition.take() else {
                return;
            };
            dialog.close();
            if let Some(viewer) = weak.upgrade() {
                viewer.confirming_transition.set(false);
                match response {
                    gtk::ResponseType::Accept => viewer.save_document(None, Some(transition)),
                    gtk::ResponseType::Reject => viewer.complete_transition(transition),
                    _ => {}
                }
            }
        });
        dialog.present();
    }

    pub(super) fn complete_transition(self: &Rc<Self>, transition: DocumentTransition) {
        match transition {
            DocumentTransition::File(work) => self.begin_file_action(*work),
            DocumentTransition::CloseWindow => {
                self.clear_recovery();
                self.close_approved.set(true);
                self.window.close();
            }
        }
    }

    pub(super) fn apply_edit_receipt(&self, receipt: EditReceipt) {
        self.update_edit_receipt(receipt, false, true);
    }

    pub(super) fn update_edit_receipt(
        &self,
        receipt: EditReceipt,
        typing: bool,
        follow_caret: bool,
    ) {
        let page = receipt.page;
        let (repaint, keep_frame) = {
            let mut state = self.state.borrow_mut();
            let repaint = state
                .page
                .is_none_or(|old| !old.same_document_revision(page));
            let keep_frame = repaint
                && typing
                && receipt.error.is_none()
                && state.editor.collapsed_caret
                && receipt
                    .editor
                    .overlay
                    .caret
                    .is_some_and(|caret| caret.page == page.index)
                && self.canvas.measured(page.index) == Some(page.size)
                && self.canvas.has_frame(page.index);
            if repaint {
                self.canvas.invalidate_layout(page);
                state.needs_typing_band = keep_frame;
            }
            state.page = Some(page);

            state.editor = receipt.editor;
            (repaint, keep_frame)
        };
        if self.state.borrow().editor.composing {
            self.state.borrow_mut().accessibility_page = None;
            self.reader.clear();
        } else {
            self.reader.invalidate(Some(page));
        }
        self.reader
            .update(self.state.borrow().editor.selection.as_ref(), true);
        self.canvas.set_geometry(page, self.state.borrow().scale());
        if keep_frame {
            self.canvas.set_accessible_page(Some(page), "");
            // Paint the new caret with its text, keeping the existing canvas
            // snapshot intact while the worker draws the line.
            self.update_overlay(Some(page));
        } else if repaint {
            self.set_canvas_page(Some(page));
        } else {
            self.refresh_overlay(Some(page));
        }
        if let Some(copied) = receipt.clipboard {
            self.publish_copy(copied);
        }
        if let Some(error) = receipt.error {
            self.show_status(&error);
        } else {
            self.show_status("");
        }
        if follow_caret {
            self.follow_caret();
        }
        self.track_viewport(false);
        if keep_frame {
            // Start the edited line on the worker before GTK paints the old pixels.
            self.refresh();
        }
        self.update_document_title();
    }

    pub(super) fn refresh_overlay(&self, page: Option<crate::native::Page>) {
        self.update_overlay(page);
        self.canvas.queue_draw();
    }

    fn update_overlay(&self, page: Option<crate::native::Page>) {
        let state = self.state.borrow();
        let preview = state
            .cell_preview
            .as_ref()
            .filter(|(source, _)| page.is_some_and(|page| page.same_document_revision(*source)));
        let overlay = preview.map_or(&state.editor.overlay, |(_, overlay)| overlay);
        self.canvas.set_overlay(overlay.clone());
        self.update_ime_location();
    }

    fn follow_caret(&self) {
        let Some(caret) = self.canvas.caret_location() else {
            return;
        };
        // The canvas uses content coordinates. A small padding keeps the cursor
        // away from an overlaid status message or scroll edge.
        let x = f64::from(caret.x());
        let y = f64::from(caret.y());
        self.with_fixed_scroll(|| {
            for (adj, origin, length) in [
                (self.scroller.hadjustment(), x, f64::from(caret.width())),
                (self.scroller.vadjustment(), y, f64::from(caret.height())),
            ] {
                if origin < adj.value() || origin + length > adj.value() + adj.page_size() {
                    adj.clamp_page(origin - 12., origin + length + 12.);
                }
            }
        });
    }

    pub(super) fn update_document_title(&self) {
        let state = self.state.borrow();
        if let Some(path) = &state.source {
            let name = path
                .file_name()
                .unwrap_or(path.as_os_str())
                .to_string_lossy();
            let marker = if state.editor.dirty { " *" } else { "" };
            let mode = state
                .pdf
                .map(|layout| format!(" [{}]", layout.label()))
                .unwrap_or_default();
            self.window
                .set_title(Some(&format!("{name}{mode}{marker} — RHWP")));
        } else {
            self.window.set_title(Some("RHWP"));
        }
    }
}

use gtk::gio;
