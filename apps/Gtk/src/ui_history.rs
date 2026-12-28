//! The window for recording versions of the document and comparing them.

use super::{Viewer, Work};
use crate::native::{Difference, EditReceipt, History, MAX_LABEL_CHARS, Page, Version, Worker};
use crate::ui_features::{Feature, FeatureReply};
use anyhow::{Result, ensure};
use gtk::{gio, glib, prelude::*};
use std::cell::{Cell, RefCell};
use std::rc::Rc;
use std::sync::atomic::AtomicBool;

#[derive(Clone)]
pub enum HistoryAction {
    Record {
        label: String,
        source: String,
    },
    Compare(Version),
    Show {
        compared: Page,
        difference: Difference,
    },
}

pub enum HistoryReply {
    Recorded,
    Compared(Page, Vec<Difference>),
    Shown(Box<EditReceipt>),
}

pub fn run(
    worker: &mut Worker,
    page: Page,
    action: HistoryAction,
    stop: &AtomicBool,
) -> Result<FeatureReply> {
    let reply = match action {
        HistoryAction::Record { label, source } => {
            worker.record_version(page, &label, &source, stop)?;
            HistoryReply::Recorded
        }
        HistoryAction::Compare(version) => {
            HistoryReply::Compared(page, worker.compare_version(page, &version, stop)?)
        }
        HistoryAction::Show {
            compared,
            difference,
        } => {
            ensure!(
                page.same_document_revision(compared),
                "비교한 뒤 문서가 바뀌었습니다. 다시 비교해 주세요."
            );
            HistoryReply::Shown(Box::new(worker.show_difference(page, &difference, stop)?))
        }
    };
    Ok(FeatureReply::History(reply))
}

/// The open history window. Replies of the document worker arrive here.
pub struct HistoryWindow {
    window: gtk::Window,
    versions: RefCell<Vec<Version>>,
    list: gtk::ListBox,
    label: gtk::Entry,
    actions: gtk::Box,
    compared: Cell<Option<Page>>,
    differences: RefCell<Vec<Difference>>,
    changes: gtk::ListBox,
    status: gtk::Label,
}

impl HistoryWindow {
    fn selected(&self) -> Option<Version> {
        let row = self.list.selected_row()?;
        self.versions
            .borrow()
            .get(usize::try_from(row.index()).ok()?)
            .cloned()
    }

    fn refresh(&self) -> Result<()> {
        let versions = History::open()?.versions()?;
        self.show_changes(None, Vec::new());
        clear(&self.list);
        for version in &versions {
            self.list.append(&text_row(&describe(version)));
        }
        self.actions.set_sensitive(!versions.is_empty());
        self.status.set_text(&if versions.is_empty() {
            "기록한 버전이 없습니다.".to_owned()
        } else {
            format!("저장한 버전 {}개", versions.len())
        });
        self.versions.replace(versions);
        self.list.select_row(self.list.row_at_index(0).as_ref());
        Ok(())
    }

    fn show_changes(&self, compared: Option<Page>, differences: Vec<Difference>) {
        self.compared.set(None);
        clear(&self.changes);
        for difference in &differences {
            self.changes.append(&text_row(&explain(difference)));
        }
        self.differences.replace(differences);
        self.compared.set(compared);
    }
}

fn describe(version: &Version) -> String {
    let created = glib::DateTime::from_unix_local(version.created())
        .and_then(|date| date.format("%Y-%m-%d %H:%M"))
        .unwrap_or_default();
    format!(
        "{} · {} · {created} · {:.1} KB",
        version.label(),
        version.source(),
        version.document_bytes() as f64 / 1024.0
    )
}

fn explain(difference: &Difference) -> String {
    let mut text = format!("{} {}", difference.what, difference.change);
    if let Some((section, paragraph, _)) = difference.place {
        text += &format!(" · {}구역 {}문단", section + 1, paragraph + 1);
    }
    for (name, content) in [("이전", &difference.before), ("현재", &difference.after)] {
        if !content.is_empty() {
            text += &format!("\n{name}  {content}");
        }
    }
    text
}

fn clear(list: &gtk::ListBox) {
    while let Some(row) = list.first_child() {
        list.remove(&row);
    }
}

fn text_row(text: &str) -> gtk::Label {
    gtk::Label::builder()
        .label(text)
        .xalign(0.0)
        .wrap(true)
        .wrap_mode(gtk::pango::WrapMode::WordChar)
        .lines(5)
        .ellipsize(gtk::pango::EllipsizeMode::End)
        .margin_top(6)
        .margin_bottom(6)
        .margin_start(6)
        .margin_end(6)
        .build()
}

fn scrolled(list: &gtk::ListBox, name: &str) -> gtk::ScrolledWindow {
    list.update_property(&[gtk::accessible::Property::Label(name)]);
    gtk::ScrolledWindow::builder()
        .hscrollbar_policy(gtk::PolicyType::Never)
        .vexpand(true)
        .min_content_height(120)
        .has_frame(true)
        .child(list)
        .build()
}

impl Viewer {
    pub(super) fn attach_history(self: &Rc<Self>, app: &gtk::Application, menu: &gio::Menu) {
        self.action(app, "document-history", &[], Self::show_history);
        menu.append(Some("문서 이력…"), Some("win.document-history"));
    }

    fn show_history(self: &Rc<Self>) {
        if let Some(open) = self.history.borrow().as_ref() {
            open.window.present();
            return;
        }
        if self.state.borrow().page.is_none() {
            self.show_status("이력을 볼 문서를 열어 주세요.");
            return;
        }
        if !self.state.borrow().features.contains("documentHistory") {
            self.show_status("이 Native 라이브러리는 문서 이력을 지원하지 않습니다.");
            return;
        }
        let content = gtk::Box::new(gtk::Orientation::Vertical, 8);
        content.set_margin_top(12);
        content.set_margin_bottom(12);
        content.set_margin_start(12);
        content.set_margin_end(12);
        let label = gtk::Entry::builder()
            .placeholder_text("이력 이름 (예: 제출 전 검토본)")
            .max_length(MAX_LABEL_CHARS as i32)
            .hexpand(true)
            .build();
        let button = |text: &str, act: fn(&Rc<Viewer>, &HistoryWindow)| {
            let button = gtk::Button::with_label(text);
            let weak = Rc::downgrade(self);
            button.connect_clicked(move |_| {
                let Some(ui) = weak.upgrade() else { return };
                // The borrow ends here: closing the window takes it out of the viewer.
                let window = ui.history.borrow().clone();
                if let Some(window) = window {
                    act(&ui, &window);
                }
            });
            button
        };
        let top = gtk::Box::new(gtk::Orientation::Horizontal, 8);
        top.append(&label);
        top.append(&button("현재 버전 기록", Self::record_version));
        content.append(&top);
        let list = gtk::ListBox::new();
        content.append(&scrolled(&list, "저장한 문서 이력"));
        let actions = gtk::Box::new(gtk::Orientation::Horizontal, 6);
        actions.append(&button("현재 문서와 비교", Self::compare_version));
        actions.append(&button("복원해서 열기", Self::restore_version));
        actions.append(&button("선택 삭제", |_, window| {
            if let Some(version) = window.selected() {
                window.change(|history| history.delete(&version));
            }
        }));
        actions.append(&button("전체 비우기…", |_, window| {
            window.confirm_clear()
        }));
        content.append(&actions);
        let changes = gtk::ListBox::new();
        content.append(&scrolled(&changes, "변경 목록"));
        let status = gtk::Label::builder().xalign(0.0).wrap(true).build();
        content.append(&status);
        let window = gtk::Window::builder()
            .title("문서 이력 관리")
            .transient_for(&self.window)
            .default_width(560)
            .default_height(620)
            .child(&content)
            .build();
        let history = Rc::new(HistoryWindow {
            window: window.clone(),
            versions: RefCell::default(),
            list: list.clone(),
            label,
            actions,
            compared: Cell::default(),
            differences: RefCell::default(),
            changes: changes.clone(),
            status,
        });
        self.history.replace(Some(history.clone()));

        let stale = Rc::downgrade(&history);
        list.connect_row_selected(move |_, _| {
            if let Some(window) = stale.upgrade() {
                window.show_changes(None, Vec::new());
            }
        });
        let weak = Rc::downgrade(self);
        changes.connect_row_selected(move |_, row| {
            let Some(ui) = weak.upgrade() else { return };
            let Some(window) = ui.history.borrow().clone() else {
                return;
            };
            if let (Some(row), Some(compared)) = (row, window.compared.get())
                && let Some(difference) = usize::try_from(row.index())
                    .ok()
                    .and_then(|at| window.differences.borrow().get(at).cloned())
                && difference.place.is_some()
            {
                ui.queue_feature(Feature::History(HistoryAction::Show {
                    compared,
                    difference,
                }));
            }
        });
        let weak = Rc::downgrade(self);
        window.connect_close_request(move |_| {
            if let Some(ui) = weak.upgrade() {
                ui.history.take();
            }
            glib::Propagation::Proceed
        });
        if let Err(error) = history.refresh() {
            history.status.set_text(&format!("{error:#}"));
        }
        window.present();
    }

    fn record_version(self: &Rc<Self>, window: &HistoryWindow) {
        let source = self
            .state
            .borrow()
            .source
            .as_deref()
            .and_then(|path| path.file_name())
            .map_or_else(
                || "새 문서.hwpx".into(),
                |name| name.to_string_lossy().into(),
            );
        self.run_history(
            window,
            "현재 버전을 기록하는 중…",
            HistoryAction::Record {
                label: window.label.text().into(),
                source,
            },
        );
    }

    fn compare_version(self: &Rc<Self>, window: &HistoryWindow) {
        if let Some(version) = window.selected() {
            self.run_history(
                window,
                "현재 문서와 비교하는 중…",
                HistoryAction::Compare(version),
            );
        }
    }

    fn run_history(self: &Rc<Self>, window: &HistoryWindow, status: &str, action: HistoryAction) {
        if self.can_queue_feature() {
            window.status.set_text(status);
            self.queue_feature(Feature::History(action));
        } else {
            window
                .status
                .set_text("진행 중인 작업이 끝난 뒤 다시 눌러 주세요.");
        }
    }

    fn restore_version(self: &Rc<Self>, window: &HistoryWindow) {
        if let Some(version) = window.selected() {
            // The current document is asked about first when it has unsaved changes.
            self.file_action(Work::OpenVersion(Box::new(version)));
            window.window.close();
        }
    }

    pub(super) fn apply_history_reply(self: &Rc<Self>, reply: HistoryReply) {
        let window = self.history.borrow().clone();
        match (reply, window) {
            (HistoryReply::Shown(receipt), _) => self.apply_edit_receipt(*receipt),
            (HistoryReply::Recorded, Some(window)) => {
                window.label.set_text("");
                if let Err(error) = window.refresh() {
                    window.status.set_text(&format!("{error:#}"));
                }
            }
            (HistoryReply::Compared(page, differences), Some(window)) => {
                window.status.set_text(&if differences.is_empty() {
                    "변경 내용이 없습니다.".to_owned()
                } else {
                    format!(
                        "변경 {}건 · 항목을 고르면 문서에서 위치를 표시합니다.",
                        differences.len()
                    )
                });
                window.show_changes(Some(page), differences);
            }
            (_, None) => {}
        }
    }

    /// Shows why a request of the history window failed.
    pub(super) fn show_history_error(&self, error: &str) {
        if let Some(window) = self.history.borrow().as_ref() {
            window.status.set_text(error);
        }
    }

    pub(super) fn close_history(&self) {
        let window = self.history.take();
        if let Some(window) = window {
            window.window.destroy();
        }
    }
}

impl HistoryWindow {
    fn change(&self, change: impl FnOnce(&History) -> Result<()>) {
        let result = History::open().and_then(|history| change(&history));
        if let Err(error) = result.and_then(|()| self.refresh()) {
            self.status.set_text(&format!("{error:#}"));
        }
    }

    fn confirm_clear(&self) {
        let dialog = gtk::MessageDialog::builder()
            .transient_for(&self.window)
            .modal(true)
            .message_type(gtk::MessageType::Warning)
            .text("문서 이력을 모두 지울까요?")
            .secondary_text("기록해 둔 모든 문서의 버전을 지웁니다. 되돌릴 수 없습니다.")
            .build();
        dialog.add_button("취소", gtk::ResponseType::Cancel);
        dialog
            .add_button("모두 지우기", gtk::ResponseType::Accept)
            .add_css_class("destructive-action");
        dialog.set_default_response(gtk::ResponseType::Cancel);
        let window = self.window.clone();
        let status = self.status.clone();
        dialog.connect_response(move |dialog, response| {
            dialog.close();
            if response == gtk::ResponseType::Accept {
                match History::open().and_then(|history| history.clear()) {
                    Ok(()) => window.close(),
                    Err(error) => status.set_text(&format!("{error:#}")),
                }
            }
        });
        dialog.present();
    }
}
