use super::{Viewer, Work};
use crate::native::{
    Edit, EditReceipt, FormattingValue, ObjectCapabilities, Page, ParagraphAlignment,
    SearchOptions, SearchResult, Worker,
};
use anyhow::Result;
use gtk::{gio, prelude::*};
use std::cell::RefCell;
use std::collections::HashSet;
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

#[derive(Clone)]
pub enum Feature {
    Find {
        query: String,
        options: SearchOptions,
        cancelled: Arc<AtomicBool>,
        previous: Option<SearchResult>,
        backwards: bool,
    },
    Replace {
        result: SearchResult,
        index: usize,
        text: String,
    },
    ReplaceAll {
        result: SearchResult,
        text: String,
    },
    Bold,
    FontSize(i32),
    Alignment(ParagraphAlignment),
    InspectStyle,
    Object(crate::ui_objects::ObjectFeature),
    Shared(crate::ui_actions::SharedAction),
    History(crate::ui_history::HistoryAction),
    ExportMarkup {
        path: PathBuf,
        format: &'static str,
    },
    Print {
        path: PathBuf,
        whole_document: bool,
    },
    Export {
        path: PathBuf,
        whole_document: bool,
    },
}

pub enum FeatureReply {
    Edit(EditReceipt),
    ObjectEditInPlace(EditReceipt),
    CellRange(crate::native::CellBlockContext),
    CellAppearance(
        crate::native::CellBlockContext,
        crate::native::CellAppearance,
    ),
    OriginalPicture(crate::native::OriginalPicture),
    Find {
        result: SearchResult,
        edit: Option<EditReceipt>,
    },
    SearchCancelled,
    Replaced {
        edit: EditReceipt,
        message: String,
    },
    Status(String),
    ActionForm(Box<crate::native::ActionForm>),
    ActionDone(EditReceipt, Option<&'static str>),
    Copied(crate::native::Copied),
    History(crate::ui_history::HistoryReply),
    ObjectMenu(
        crate::ui_editing::ContextPoint,
        Option<crate::native::ObjectContext>,
        Option<crate::native::ObjectTarget>,
    ),
    Capabilities(ObjectCapabilities, HashSet<String>),
    PrintPrepared(PathBuf),
}

pub fn execute(
    worker: &mut Worker,
    page: Page,
    feature: Feature,
    stop: &AtomicBool,
) -> Result<FeatureReply> {
    match feature {
        Feature::Find {
            query,
            options,
            cancelled,
            previous,
            backwards,
        } => {
            let result = if let Some(mut previous) = previous {
                worker
                    .advance_search(page, &mut previous, backwards, stop)
                    .map(|()| previous)
            } else {
                worker.search(page, &query, options, cancelled.clone(), backwards, stop)
            };
            if cancelled.load(Ordering::Acquire) {
                return Ok(FeatureReply::SearchCancelled);
            }
            let result = result?;
            let edit = result
                .current
                .map(|index| worker.select_match(page, &result, index, stop))
                .transpose()?;
            Ok(FeatureReply::Find { result, edit })
        }
        Feature::Replace {
            result,
            index,
            text,
        } => Ok(FeatureReply::Replaced {
            edit: worker.replace_match(page, &result, index, &text, stop)?,
            message: "현재 결과를 바꿨습니다. 다시 찾기를 실행해 주세요.".into(),
        }),
        Feature::ReplaceAll { result, text } => {
            let result = worker.replace_all(page, &result, &text, stop)?;
            let mut message = format!("{}개를 바꿨습니다.", result.replaced_count);
            if result.skipped_read_only != 0 {
                message.push_str(&format!(
                    " 편집할 수 없는 {}개를 건너뛰었습니다.",
                    result.skipped_read_only
                ));
            }
            if result.omitted_content {
                message.push_str(" 검색 범위에 포함되지 않은 내용이 있습니다.");
            }
            Ok(FeatureReply::Replaced {
                edit: result.edit,
                message,
            })
        }
        Feature::Bold => {
            let previous = worker.formatting(page, stop)?;
            let bold = previous.bold != FormattingValue::Uniform(true);
            worker
                .format_characters(page, Some(bold), None, stop)
                .map(FeatureReply::Edit)
        }
        Feature::FontSize(size) => worker
            .format_characters(page, None, Some(size), stop)
            .map(FeatureReply::Edit),
        Feature::Alignment(alignment) => worker
            .set_alignment(page, alignment, stop)
            .map(FeatureReply::Edit),
        Feature::InspectStyle => {
            let style = worker.formatting(page, stop)?;
            let weight = match style.bold {
                FormattingValue::Uniform(true) => "굵게",
                FormattingValue::Uniform(false) => "보통",
                FormattingValue::Mixed => "혼합 굵기",
            };
            let size = match style.font_size {
                FormattingValue::Uniform(size) => format!("{}pt", f64::from(size) / 100.0),
                FormattingValue::Mixed => "혼합 크기".into(),
            };
            let alignment = match style.alignment {
                ParagraphAlignment::Justify => "양쪽 맞춤",
                ParagraphAlignment::Left => "왼쪽 맞춤",
                ParagraphAlignment::Right => "오른쪽 맞춤",
                ParagraphAlignment::Center => "가운데 맞춤",
                ParagraphAlignment::Distribute => "배분 정렬",
                ParagraphAlignment::Split => "나눔 정렬",
            };
            Ok(FeatureReply::Status(format!(
                "{weight}, {size}, {alignment}"
            )))
        }
        Feature::Object(action) => action.execute(worker, page, stop),
        Feature::Print {
            path,
            whole_document,
        } => {
            worker.export_pdf(page, whole_document, &path, stop)?;
            Ok(FeatureReply::PrintPrepared(path))
        }
        Feature::Shared(action) => crate::ui_actions::run(worker, page, action, stop),
        Feature::History(action) => crate::ui_history::run(worker, page, action, stop),
        Feature::ExportMarkup { path, format } => {
            worker.export_markup(page, format, &path, stop)?;
            Ok(FeatureReply::Status(format!(
                "문서를 내보냈습니다: {}",
                path.display()
            )))
        }
        Feature::Export {
            path,
            whole_document,
        } => {
            worker.export_pdf(page, whole_document, &path, stop)?;
            Ok(FeatureReply::Status("PDF를 저장했습니다.".into()))
        }
    }
}

pub struct FindPanel {
    panel: gtk::Revealer,
    query: gtk::Entry,
    replacement: gtk::Entry,
    case_sensitive: gtk::CheckButton,
    /// Shown only when the library can search headers, footers and notes.
    stories: gtk::CheckButton,
    count: gtk::Label,
    cache: RefCell<Option<SearchResult>>,
    cancelled: RefCell<Arc<AtomicBool>>,
}

impl FindPanel {
    pub fn new() -> Self {
        let count = gtk::Label::new(None);
        count.set_wrap(true);
        Self {
            panel: gtk::Revealer::new(),
            query: gtk::Entry::builder()
                .placeholder_text("찾을 내용")
                .hexpand(true)
                .build(),
            replacement: gtk::Entry::builder()
                .placeholder_text("바꿀 내용")
                .hexpand(true)
                .build(),
            case_sensitive: gtk::CheckButton::with_label("대소문자 구분"),
            stories: gtk::CheckButton::builder()
                .label("머리말·주석 포함")
                .active(true)
                .visible(false)
                .build(),
            count,
            cache: RefCell::new(None),
            cancelled: RefCell::default(),
        }
    }

    pub fn widget(&self) -> &gtk::Revealer {
        &self.panel
    }

    pub fn clear(&self) {
        // Invalidate queued work even if the user re-enters the same query.
        self.cancelled.take().store(true, Ordering::Release);
        self.cache.take();
        self.count.set_text("");
    }

    fn accepts(&self, page: Option<Page>, result: &SearchResult) -> bool {
        page.is_some_and(|page| {
            result.matches_query(page, self.query.text().as_str(), self.options())
        })
    }

    fn options(&self) -> SearchOptions {
        SearchOptions {
            case_sensitive: self.case_sensitive.is_active(),
            stories: self.stories.is_visible() && self.stories.is_active(),
        }
    }

    fn button(text: &str, action: &str) -> gtk::Button {
        gtk::Button::builder()
            .label(text)
            .action_name(action)
            .build()
    }
}

impl Viewer {
    pub(super) fn attach_features(self: &Rc<Self>, app: &gtk::Application, menu: &gio::Menu) {
        let pane = &self.find_panel;
        let layout = gtk::Box::new(gtk::Orientation::Vertical, 6);
        layout.set_margin_start(12);
        layout.set_margin_end(12);
        layout.set_margin_top(6);
        layout.set_margin_bottom(6);
        let search = gtk::Box::new(gtk::Orientation::Horizontal, 6);
        search.append(&pane.query);
        search.append(&pane.case_sensitive);
        search.append(&pane.stories);
        search.append(&FindPanel::button("찾기", "win.find-start"));
        search.append(&FindPanel::button("이전", "win.find-previous"));
        search.append(&FindPanel::button("다음", "win.find-next"));
        search.append(&FindPanel::button("닫기", "win.find-close"));
        layout.append(&search);
        let replace = gtk::Box::new(gtk::Orientation::Horizontal, 6);
        replace.append(&pane.replacement);
        replace.append(&FindPanel::button("바꾸기", "win.replace-match"));
        replace.append(&FindPanel::button("모두 바꾸기", "win.replace-all"));
        layout.append(&replace);
        layout.append(&pane.count);
        pane.panel.set_child(Some(&layout));

        let weak = Rc::downgrade(self);
        pane.query.connect_activate(move |_| {
            if let Some(viewer) = weak.upgrade() {
                viewer.step_search(0);
            }
        });
        let weak = Rc::downgrade(self);
        pane.query.connect_changed(move |_| {
            if let Some(viewer) = weak.upgrade() {
                viewer.find_panel.clear();
            }
        });
        for option in [&pane.case_sensitive, &pane.stories] {
            let weak = Rc::downgrade(self);
            option.connect_toggled(move |_| {
                if let Some(viewer) = weak.upgrade() {
                    viewer.find_panel.clear();
                }
            });
        }

        self.action(app, "find", &["<Primary>f"], |ui| ui.show_find(false));
        self.action(app, "replace", &["<Primary>h"], |ui| ui.show_find(true));
        self.action(app, "find-start", &[], |ui| ui.step_search(0));
        self.action(app, "find-previous", &[], |ui| ui.step_search(-1));
        self.action(app, "find-next", &[], |ui| ui.step_search(1));
        self.action(app, "find-close", &[], |ui| {
            ui.find_panel.clear();
            ui.find_panel.panel.set_reveal_child(false);
            ui.canvas.grab_focus();
        });
        self.action(app, "replace-match", &[], |ui| ui.replace_search(false));
        self.action(app, "replace-all", &[], |ui| ui.replace_search(true));
        let search_menu = gio::Menu::new();
        search_menu.append(Some("찾기…"), Some("win.find"));
        search_menu.append(Some("찾기 및 바꾸기…"), Some("win.replace"));
        menu.append_section(None, &search_menu);

        self.action(app, "bold", &["<Primary>b"], |ui| {
            ui.queue_feature(Feature::Bold)
        });
        self.action(app, "font-size", &[], Self::choose_font_size);
        self.action(app, "style-status", &[], |ui| {
            ui.queue_feature(Feature::InspectStyle)
        });
        self.action(app, "align-left", &[], |ui| {
            ui.queue_feature(Feature::Alignment(ParagraphAlignment::Left))
        });
        self.action(app, "align-center", &[], |ui| {
            ui.queue_feature(Feature::Alignment(ParagraphAlignment::Center))
        });
        self.action(app, "align-right", &[], |ui| {
            ui.queue_feature(Feature::Alignment(ParagraphAlignment::Right))
        });
        self.action(app, "align-justify", &[], |ui| {
            ui.queue_feature(Feature::Alignment(ParagraphAlignment::Justify))
        });
        let style_menu = gio::Menu::new();
        for (title, action) in [
            ("굵게 전환", "bold"),
            ("글자 크기…", "font-size"),
            ("왼쪽 맞춤", "align-left"),
            ("가운데 맞춤", "align-center"),
            ("오른쪽 맞춤", "align-right"),
            ("양쪽 맞춤", "align-justify"),
            ("현재 서식 확인", "style-status"),
        ] {
            style_menu.append(Some(title), Some(&format!("win.{action}")));
        }
        self.append_shared_menu("format", &style_menu);
        menu.append_submenu(Some("서식"), &style_menu);
        let page_menu = gio::Menu::new();
        self.append_shared_menu("page", &page_menu);
        menu.append_submenu(Some("쪽"), &page_menu);

        self.action(app, "pdf-page", &[], |ui| ui.choose_pdf(false));
        self.action(app, "pdf-document", &[], |ui| ui.choose_pdf(true));
        self.action(app, "export-html", &[], |ui| {
            ui.choose_markup("HTML", "html");
        });
        self.action(app, "export-docx", &[], |ui| {
            ui.choose_markup("Word", "docx");
        });
        let export_menu = gio::Menu::new();
        export_menu.append(Some("현재 쪽 PDF…"), Some("win.pdf-page"));
        export_menu.append(Some("문서 전체 PDF…"), Some("win.pdf-document"));
        export_menu.append(Some("HTML…"), Some("win.export-html"));
        export_menu.append(Some("Word(.docx)…"), Some("win.export-docx"));
        menu.append_submenu(Some("내보내기"), &export_menu);
    }

    fn show_find(&self, replacement: bool) {
        if self.state.borrow().page.is_some() {
            self.find_panel.panel.set_reveal_child(true);
            if replacement {
                self.find_panel.replacement.grab_focus();
            } else {
                self.find_panel.query.grab_focus();
            }
        }
    }

    fn step_search(self: &Rc<Self>, direction: i32) {
        let query = self.find_panel.query.text().to_string();
        if query.is_empty() {
            return;
        }
        let previous = if direction == 0 {
            None
        } else {
            self.find_panel.cache.borrow().clone()
        };
        if previous
            .as_ref()
            .is_some_and(|result| !self.find_panel.accepts(self.state.borrow().page, result))
        {
            self.show_status("문서나 검색 조건이 바뀌었습니다. 다시 검색해 주세요.");
            return;
        }
        self.queue_feature(Feature::Find {
            query,
            options: self.find_panel.options(),
            cancelled: self.find_panel.cancelled.borrow().clone(),
            previous,
            backwards: direction < 0,
        });
    }

    fn replace_search(self: &Rc<Self>, all: bool) {
        let cache = self.find_panel.cache.borrow();
        let Some(cache) = cache.as_ref() else {
            self.show_status("바꿀 내용을 먼저 찾아 주세요.");
            return;
        };
        if !self.find_panel.accepts(self.state.borrow().page, cache) {
            self.show_status("문서나 검색 조건이 바뀌었습니다. 다시 검색해 주세요.");
            return;
        }
        let text = self.find_panel.replacement.text().to_string();
        if all {
            self.queue_feature(Feature::ReplaceAll {
                result: cache.clone(),
                text,
            });
        } else if let Some(index) = cache.current {
            self.queue_feature(Feature::Replace {
                result: cache.clone(),
                index,
                text,
            });
        } else if cache.is_empty() {
            self.show_status("바꿀 내용을 찾지 못했습니다.");
        } else {
            // Positioned PDF text, object captions and protected cells are found but not edited.
            self.show_status(
                "찾은 내용이 편집할 수 없는 영역에 있어 바꿀 수 없습니다. PDF는 ‘PDF 편집용으로 열기…’에서 본문으로 인식된 문단만 고칠 수 있습니다.",
            );
        }
    }

    fn choose_font_size(self: &Rc<Self>) {
        if self.state.borrow().page.is_none() {
            return;
        }
        let dialog = gtk::Dialog::builder()
            .title("글자 크기")
            .modal(true)
            .transient_for(&self.window)
            .build();
        let spin = gtk::SpinButton::with_range(1.0, 4096.0, 0.5);
        spin.set_digits(2);
        spin.set_value(11.0);
        let row = gtk::Box::new(gtk::Orientation::Horizontal, 6);
        row.set_margin_start(16);
        row.set_margin_end(16);
        row.set_margin_top(12);
        row.set_margin_bottom(12);
        row.append(&gtk::Label::new(Some("글자 크기 (pt)")));
        row.append(&spin);
        dialog.content_area().append(&row);
        dialog.add_button("취소", gtk::ResponseType::Cancel);
        dialog.add_button("적용", gtk::ResponseType::Accept);
        let weak = Rc::downgrade(self);
        dialog.connect_response(move |dialog, response| {
            if let Some(viewer) = weak.upgrade()
                && response == gtk::ResponseType::Accept
            {
                viewer.queue_feature(Feature::FontSize((spin.value() * 100.0).round() as i32));
            }
            dialog.close();
        });
        dialog.present();
    }

    fn choose_pdf(self: &Rc<Self>, whole_document: bool) {
        self.choose_export("PDF", "pdf", move |path| Feature::Export {
            path,
            whole_document,
        });
    }

    fn choose_markup(self: &Rc<Self>, name: &'static str, extension: &'static str) {
        self.choose_export(name, extension, move |path| Feature::ExportMarkup {
            path,
            format: extension,
        });
    }

    fn choose_export(
        self: &Rc<Self>,
        name: &'static str,
        extension: &'static str,
        feature: impl Fn(PathBuf) -> Feature + 'static,
    ) {
        if self.chooser.borrow().is_some() || !self.can_queue_feature() {
            return;
        }
        let Some(source) = self.state.borrow().source.clone() else {
            return;
        };
        let chooser = gtk::FileChooserNative::builder()
            .title(format!("{name} 내보내기"))
            .transient_for(&self.window)
            .modal(true)
            .action(gtk::FileChooserAction::Save)
            .accept_label("저장")
            .cancel_label("취소")
            .build();
        let stem = source
            .file_stem()
            .and_then(|stem| stem.to_str())
            .unwrap_or("문서");
        // The export is always a new file; an imported PDF keeps its own name.
        let imported = extension == "pdf" && self.state.borrow().pdf.is_some();
        let suffix = if imported { " 수정본" } else { "" };
        chooser.set_current_name(&format!("{stem}{suffix}.{extension}"));
        if let Some(parent) = source.parent().filter(|path| !path.as_os_str().is_empty()) {
            let _ = chooser.set_current_folder(Some(&gio::File::for_path(parent)));
        }
        let weak = Rc::downgrade(self);
        chooser.connect_response(move |dialog, response| {
            let Some(viewer) = weak.upgrade() else { return };
            viewer.chooser.take();
            if response == gtk::ResponseType::Accept
                && let Some(path) = dialog.file().and_then(|file| file.path())
            {
                if path
                    .extension()
                    .and_then(|ext| ext.to_str())
                    .is_some_and(|ext| ext.eq_ignore_ascii_case(extension))
                {
                    viewer.queue_feature(feature(path));
                } else {
                    viewer
                        .show_status(&format!("{name} 파일 이름은 .{extension}로 끝나야 합니다."));
                }
            }
        });
        self.chooser.replace(Some(chooser.clone()));
        chooser.show();
    }

    pub(super) fn can_queue_feature(&self) -> bool {
        let state = self.state.borrow();
        !state.file_busy()
            && self.require_complete_layout()
            && state.feature.is_none()
            && state.page.is_some()
            && !matches!(state.pending, Some(Work::Feature { .. }))
    }

    pub(super) fn queue_feature(self: &Rc<Self>, feature: Feature) {
        if !self.can_queue_feature() {
            return;
        }
        let composing = self.maybe_composing();
        self.reset_ime();
        if composing {
            self.queue_edit(Edit::FinishComposition { commit: true });
        }
        self.state.borrow_mut().feature = Some(feature);
        self.queue_refresh();
    }

    pub(super) fn apply_feature_reply(self: &Rc<Self>, reply: FeatureReply) {
        match reply {
            FeatureReply::OriginalPicture(original) => self.choose_original_destination(original),
            FeatureReply::ObjectEditInPlace(edit) => {
                self.find_panel.clear();
                self.update_edit_receipt(edit, false, false);
            }
            FeatureReply::Edit(edit) => {
                self.find_panel.clear();
                self.apply_edit_receipt(edit);
            }
            FeatureReply::SearchCancelled => {}
            FeatureReply::Find { result, edit } => {
                if !self.find_panel.accepts(self.state.borrow().page, &result) {
                    // Selection may have committed before the query changed.
                    // Keep editor state in sync without scrolling or enabling replacement.
                    if let Some(edit) = edit {
                        self.update_edit_receipt(edit, false, false);
                    }
                    return;
                }
                if let Some(edit) = edit {
                    self.apply_edit_receipt(edit);
                }
                let mut message = result.summary();
                if result.omitted_content {
                    // A PDF opened with its page layout keeps the body in
                    // positioned text boxes, which the search does not reach.
                    let fidelity =
                        self.state.borrow().pdf == Some(crate::native::PdfLayout::Fidelity);
                    message.push_str(if fidelity {
                        " · 원래 배치로 연 PDF의 본문은 ‘PDF 편집용으로 열기…’에서 찾을 수 있음"
                    } else {
                        " · 검색에서 생략된 내용 있음"
                    });
                }
                self.find_panel.count.set_text(&message);
                self.find_panel.cache.replace(Some(result));
            }
            FeatureReply::Replaced { edit, message } => {
                self.find_panel.clear();
                self.apply_edit_receipt(edit);
                self.find_panel.count.set_text(&message);
            }
            FeatureReply::ObjectMenu(point, object, target) => {
                self.show_context_menu(point, object, target)
            }
            FeatureReply::ActionForm(form) => self.show_action_form(*form),
            FeatureReply::ActionDone(edit, message) => {
                self.find_panel.clear();
                self.apply_edit_receipt(edit);
                if let Some(message) = message {
                    self.show_status(message);
                }
            }
            FeatureReply::Copied(copied) => self.publish_copy(copied),
            FeatureReply::History(reply) => self.apply_history_reply(reply),
            FeatureReply::CellRange(context) => self.choose_cell_range(context),
            FeatureReply::CellAppearance(context, appearance) => {
                self.show_cell_appearance(context, appearance)
            }
            FeatureReply::Status(message) => self.show_status(&message),
            FeatureReply::PrintPrepared(path) => self.send_print(path),
            FeatureReply::Capabilities(capabilities, features) => {
                let mut state = self.state.borrow_mut();
                state.object_capabilities = capabilities;
                state.features = Rc::new(features);
                self.find_panel
                    .stories
                    .set_visible(state.features.contains("storySearch"));
            }
        }
    }
}
