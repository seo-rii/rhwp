//! Poll on the GTK main loop without filling the worker queue. Its idle time
//! advances pagination, while navigation and file replacement stay interactive.
use super::{Page, Reply, State, Viewer, Work, failure};
use anyhow::Result;
use gtk::{glib, prelude::*};
use std::{rc::Rc, time::Duration};

const LAYOUT_INTERVAL: Duration = Duration::from_millis(100);
const WAIT_FOR_LAYOUT: &str = "전체 쪽수를 계산하는 중입니다. 계산이 끝나면 다시 시도해 주세요.";

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Poll {
    Idle,
    Scheduled,
    Due,
}

impl State {
    pub(super) fn opening(&self) -> bool {
        matches!(self.file_action, Some(Work::Open(..)))
            || (self.file_action.is_none() && matches!(self.pending, Some(Work::Open(..))))
    }

    pub(super) fn superseded(&self, work: &Work) -> bool {
        self.file_action.is_some()
            && matches!(
                work,
                Work::Open(..)
                    | Work::OpenRecovery(_)
                    | Work::OpenVersion(_)
                    | Work::New
                    | Work::PageSizes(..)
                    | Work::LayoutProgress(_)
                    | Work::Render { .. }
                    | Work::TypingBand(..)
                    | Work::Accessibility(_)
            )
    }

    fn layout_pending(&self) -> bool {
        self.page.is_some_and(|page| !page.complete())
    }

    pub(super) fn needs_accessibility(&self, page: Page) -> bool {
        page.complete()
            && !self.file_busy()
            && !self.editor.composing
            && self.requested_page == page.index
            && self.page.is_some_and(|current| current.same_content(page))
            && self
                .accessibility_page
                .is_none_or(|loaded| !loaded.same_content(page))
    }

    pub(super) fn accept_accessibility(&mut self, page: Page) -> bool {
        if !self.needs_accessibility(page) {
            return false;
        }
        // Both text and a displayed "unavailable" result settle this request.
        // A superseded reply must leave the previous document eligible for a retry.
        self.accessibility_page = Some(page);
        true
    }

    pub(super) fn can_show_preview(&self, page: Page) -> bool {
        page.complete()
            && self.requested_page == page.index
            && self.page.is_some_and(|current| current.same_content(page))
            && !self.file_busy()
            && !self.edit_busy()
            && self.zoom_tick.is_none()
            && !self.editor.composing
            && self.cell_preview.is_none()
            && !self.needs_typing_band
    }

    pub(super) fn take_zoom_preview(&mut self, page: Page) -> bool {
        self.zoom_preview
            .take()
            .is_some_and(|before| before.same_document_revision(page))
            && self.can_show_preview(page)
    }

    pub(super) fn request_layout_poll(&mut self) {
        if self.layout_pending() && self.layout_poll == Poll::Idle {
            self.layout_poll = Poll::Due;
        }
    }

    pub(super) fn take_layout_poll(&mut self) -> Option<Page> {
        if self.layout_poll != Poll::Due {
            return None;
        }
        self.layout_poll = Poll::Idle;
        self.page.filter(|page| !page.complete())
    }

    fn advance_layout(&mut self, source: Page, next: Page) -> Option<(Page, bool)> {
        let current = self.page?;
        if !source.same_document_revision(current) || !current.accepts_progress(next) {
            return None;
        }
        let invalidate = !current.same_document_revision(next);
        if !invalidate && current.count() == next.count() {
            return None;
        }
        let page = current.with_progress(next);
        self.page = Some(page);
        if invalidate {
            self.requested_page = self.requested_page.min(page.count() - 1);
            self.accessibility_page = None;
            self.needs_typing_band = false;
            self.cell_preview = None;
        }
        Some((page, invalidate))
    }
}

impl Viewer {
    pub(super) fn require_complete_layout(&self) -> bool {
        if self.state.borrow().layout_pending() {
            self.show_status(WAIT_FOR_LAYOUT);
            return false;
        }
        true
    }

    pub(super) fn schedule_layout_poll(self: &Rc<Self>) {
        let mut state = self.state.borrow_mut();
        if !state.layout_pending() || state.layout_poll != Poll::Idle {
            return;
        }
        state.layout_poll = Poll::Scheduled;
        let weak = Rc::downgrade(self);
        glib::timeout_add_local_once(LAYOUT_INTERVAL, move || {
            let Some(ui) = weak.upgrade() else { return };
            let mut state = ui.state.borrow_mut();
            state.layout_poll = Poll::Idle;
            // Only wake the current document. No page or worker handle crosses the timeout.
            state.request_layout_poll();
            if state.layout_poll == Poll::Due {
                drop(state);
                ui.queue_refresh();
            }
        });
    }

    fn preserve_reading_position(&self, update: impl FnOnce()) {
        let vertical = self.scroller.vadjustment();
        let y = vertical.value();
        let anchor = self
            .canvas
            .anchor(0., y)
            .map(|(index, ..)| (index, self.canvas.page_top(index)));
        update();
        // A reply may update sheets above the one reached while it was in
        // flight. Let GTK clamp a retracted page to the new scroll extent.
        if let Some((index, top)) = anchor
            && self.canvas.sheet_size(index).is_some()
        {
            let delta = self.canvas.page_top(index) - top;
            if delta != 0. {
                self.with_fixed_scroll(|| vertical.set_value(y + delta));
            }
        }
    }

    pub(super) fn apply_progress(&self, source: Page, reply: Result<Reply>) {
        let Ok(Reply::Page(next)) = reply else {
            self.show_status(&failure("전체 쪽수를 확인할 수 없습니다.", reply));
            return;
        };
        let mut state = self.state.borrow_mut();
        let Some((page, invalidate)) = state.advance_layout(source, next) else {
            return;
        };
        drop(state);
        self.preserve_reading_position(|| {
            if invalidate {
                self.canvas.discard_provisional_layout(page);
                self.reader.clear();
            }
            self.set_canvas_page(Some(page));
        });
        let requested = self.state.borrow().requested_page;
        self.canvas.set_accessible_label(requested, page, "");
        if page.complete() && self.status.label() == WAIT_FOR_LAYOUT {
            self.show_status("");
        }
    }

    pub(super) fn apply_sizes(self: &Rc<Self>, source: Page, first: u32, reply: Result<Reply>) {
        let mut state = self.state.borrow_mut();
        if !state
            .page
            .is_some_and(|current| current.same_document_revision(source))
        {
            return;
        }
        let Ok(Reply::Pages(pages)) = reply else {
            self.canvas.failed_size(first);
            if source.complete() {
                drop(state);
                self.show_status(&failure("쪽을 열 수 없습니다.", reply));
            } else {
                state.request_layout_poll();
            }
            return;
        };
        if let Some(&page) = pages.iter().find(|p| p.index == state.requested_page) {
            state.page = Some(page);
        }
        let zoom = state.scale();
        drop(state);
        self.preserve_reading_position(|| self.canvas.set_geometries(&pages, zoom));
        self.viewport_changed(false);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn discarded_read_does_not_suppress_the_next_request_for_the_same_page() {
        let page = Page::fixture(4, 2, 1, true);
        let mut state = State {
            page: Some(page),
            ..State::default()
        };
        assert!(state.needs_accessibility(page));
        state.file_action = Some(Work::Open("broken.hwp".into(), false));
        assert!(state.superseded(&Work::Accessibility(page)));
        assert!(!state.accept_accessibility(page));
        state.file_action = None;
        assert!(state.needs_accessibility(page));
        state.requested_page = 1;
        assert!(!state.accept_accessibility(page));
        state.requested_page = 0;
        assert!(!state.accept_accessibility(Page::fixture(5, 2, 1, true)));
        assert!(state.accept_accessibility(page));
        assert!(!state.needs_accessibility(page));
    }

    #[test]
    fn zoom_preview_is_spent_once_and_late_replies_yield_to_navigation_and_edits() {
        let original = Page::fixture(8, 4, 3, true);
        let mut state = State {
            page: Some(original),
            zoom_preview: Some(original),
            ..State::default()
        };
        assert!(state.take_zoom_preview(original));
        assert!(!state.take_zoom_preview(original));
        assert!(state.can_show_preview(original));
        state.requested_page = 1;
        assert!(!state.can_show_preview(original));
        state.requested_page = 0;
        state.needs_typing_band = true;
        assert!(!state.can_show_preview(original));
        state.needs_typing_band = false;
        state.editor.composing = true;
        assert!(!state.can_show_preview(original));
        state.editor.composing = false;
        state.file_action = Some(Work::Close);
        assert!(!state.can_show_preview(original));
        state.file_action = None;
        let revised = Page::fixture(8, 4, 4, true);
        state.zoom_preview = Some(original);
        state.page = Some(revised);
        assert!(!state.can_show_preview(original));
        assert!(!state.take_zoom_preview(revised));
        assert!(state.zoom_preview.is_none());
    }

    #[test]
    fn polling_preserves_navigation_and_clamps_retracted_pages() {
        let first = Page::fixture(17, 5, 0, false);
        let mut state = State {
            page: Some(first),
            layout_poll: Poll::Due,
            ..State::default()
        };
        let request = state.take_layout_poll().unwrap();
        assert!(state.take_layout_poll().is_none());
        // A wheel event can move the current page before the reply.
        state.requested_page = 4;
        state.page = Some(first.at(4, first.size));
        let (active, repaint) = state
            .advance_layout(request, Page::fixture(17, 8, 0, false))
            .unwrap();
        assert!(!repaint);
        assert_eq!((active.index, active.count()), (4, 8));
        assert!(state.layout_pending());
        assert!(!state.file_busy() && !state.edit_busy());

        let smaller = Page::fixture(17, 3, 1, false);
        let (current, repaint) = state
            .advance_layout(active, smaller.at(2, smaller.size))
            .unwrap();
        assert!(repaint);
        assert_eq!((current.index, state.requested_page), (2, 2));
        assert!(state.advance_layout(request, active).is_none());
        let complete = Page::fixture(17, 3, 2, true);
        let (_, repaint) = state
            .advance_layout(current, complete.at(2, complete.size))
            .unwrap();
        assert!(repaint && !state.layout_pending());
        state.request_layout_poll();
        assert!(state.take_layout_poll().is_none());
    }

    #[test]
    fn replacement_and_cancellation_ignore_late_replies() {
        let old = Page::fixture(4, 2, 0, false);
        let mut state = State {
            page: Some(old),
            pending: Some(Work::Open("second.hwp".into(), false)),
            ..State::default()
        };
        assert!(state.opening() && state.file_busy());
        state.file_action = Some(Work::CancelOpen);
        assert!(state.superseded(state.pending.as_ref().unwrap()));
        assert!(!state.opening());
        assert!(state.page.unwrap().same_content(old));
        state.file_action = Some(Work::Open("third.hwp".into(), false));
        assert!(state.superseded(&Work::LayoutProgress(old)));
        assert!(state.superseded(&Work::PageSizes(old, 0, 1)));
        state.page = Some(Page::fixture(6, 1, 0, false));
        assert!(
            state
                .advance_layout(old, Page::fixture(4, 10, 1, true))
                .is_none()
        );
        assert_eq!(state.page.unwrap().count(), 1);
    }
}
