use super::Viewer;
use crate::native::{PageMarginContext, PageMargins};
use crate::ui_features::Feature;
use crate::ui_objects::{measurement_units, object_measurement};
use gtk::prelude::*;
use std::rc::Rc;

impl Viewer {
    fn shows_margin_section(&self, context: &PageMarginContext) -> bool {
        let state = self.state.borrow();
        state
            .page
            .is_some_and(|page| context.matches(page, state.requested_page))
    }

    pub(super) fn show_page_margins(self: &Rc<Self>, context: PageMarginContext) {
        if !self.shows_margin_section(&context) {
            return;
        }
        let editable = context.editable;
        let title = format!("{}구역 쪽 여백", u64::from(context.section()) + 1);
        let dialog = self.input_dialog(&title, if editable { "적용" } else { "닫기" });
        let grid = gtk::Grid::builder()
            .column_spacing(12)
            .row_spacing(6)
            .sensitive(editable)
            .build();
        let initial = context.margins();
        let fields = [
            ("왼쪽 (mm)", initial.margin_left),
            ("오른쪽 (mm)", initial.margin_right),
            ("위쪽 (mm)", initial.margin_top),
            ("아래쪽 (mm)", initial.margin_bottom),
            ("머리말 (mm)", initial.margin_header),
            ("꼬리말 (mm)", initial.margin_footer),
            ("제본 (mm)", initial.margin_gutter),
        ];
        let controls: [_; 7] = std::array::from_fn(|row| {
            let (label, units) = fields[row];
            object_measurement(&grid, row as i32, label, units.into(), 0, 288_000)
        });
        dialog.content_area().append(&grid);
        let message = gtk::Label::builder().wrap(true).xalign(0.0).build();
        if !editable {
            message.set_label("현재 구역에서 편집할 수 있는 본문 위치를 찾지 못했습니다.");
        }
        dialog.content_area().append(&message);
        let weak = Rc::downgrade(self);
        dialog.connect_response(move |dialog, response| {
            if response == gtk::ResponseType::Accept && editable {
                let [
                    margin_left,
                    margin_right,
                    margin_top,
                    margin_bottom,
                    margin_header,
                    margin_footer,
                    margin_gutter,
                ] = controls
                    .each_ref()
                    .map(|spin| measurement_units(spin) as u32);
                let margins = PageMargins {
                    margin_left,
                    margin_right,
                    margin_top,
                    margin_bottom,
                    margin_header,
                    margin_footer,
                    margin_gutter,
                };
                if margins != initial {
                    if !context.has_body(margins) {
                        message.set_label("여백을 줄여 본문 공간을 남겨 주세요.");
                        return;
                    }
                    if let Some(ui) = weak.upgrade() {
                        if ui.shows_margin_section(&context) {
                            ui.queue_feature(Feature::SetPageMargins(context.clone(), margins));
                        } else {
                            ui.show_status("현재 쪽이 바뀌었습니다. 여백을 다시 열어 주세요.");
                        }
                    }
                }
            }
            dialog.close();
        });
        dialog.present();
    }
}
