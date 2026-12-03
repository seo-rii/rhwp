use super::Viewer;
use crate::native::{
    MAX_PAPER_UNITS, MIN_PAPER_UNITS, PageMargins, PageSettings, PageSetupContext,
};
use crate::ui_features::Feature;
use crate::ui_objects::{MM_PER_HWPUNIT, measurement_units, object_measurement};
use gtk::prelude::*;
use std::cell::Cell;
use std::rc::Rc;

const PAPER_SIZES: [(&str, f64, f64); 5] = [
    ("A4", 210.0, 297.0),
    ("A5", 148.0, 210.0),
    ("B5 (JIS)", 182.0, 257.0),
    ("Letter", 215.9, 279.4),
    ("Legal", 215.9, 355.6),
];

fn oriented<T>(width: T, height: T, landscape: bool) -> (T, T) {
    if landscape {
        (height, width)
    } else {
        (width, height)
    }
}

fn matching_preset(width_mm: f64, height_mm: f64) -> u32 {
    // A native HWPUNIT is about 0.0035 mm. Recognize paper stored at
    // the same hundredth of a millimetre without rewriting its original size.
    PAPER_SIZES
        .iter()
        .position(|&(_, w, h)| (width_mm - w).abs() < 0.005 && (height_mm - h).abs() < 0.005)
        .map_or(0, |index| index as u32 + 1)
}

fn choice(grid: &gtk::Grid, row: i32, label: &str, items: &[&str], selected: u32) -> gtk::DropDown {
    let dropdown = gtk::DropDown::from_strings(items);
    dropdown.set_selected(selected);
    let caption = gtk::Label::builder().label(label).xalign(0.0).build();
    caption.set_mnemonic_widget(Some(&dropdown));
    grid.attach(&caption, 0, row, 1, 1);
    grid.attach(&dropdown, 1, row, 1, 1);
    dropdown
}

struct PaperControls {
    preset: gtk::DropDown,
    orientation: gtk::DropDown,
    binding: gtk::DropDown,
    width: gtk::SpinButton,
    height: gtk::SpinButton,
    updating: Cell<bool>,
}

impl PaperControls {
    fn new(grid: &gtk::Grid, initial: &PageSettings) -> Rc<Self> {
        let names: Vec<_> = std::iter::once("사용자 지정")
            .chain(PAPER_SIZES.iter().map(|p| p.0))
            .collect();
        let preset = matching_preset(
            f64::from(initial.width) * MM_PER_HWPUNIT,
            f64::from(initial.height) * MM_PER_HWPUNIT,
        );
        let (width, height) = initial.displayed_size();
        let make_size = |row, title, value| {
            object_measurement(
                grid,
                row,
                title,
                f64::from(value),
                MIN_PAPER_UNITS as i32,
                MAX_PAPER_UNITS as i32,
            )
        };
        let controls = Rc::new(Self {
            preset: choice(grid, 0, "용지 종류", &names, preset),
            orientation: choice(
                grid,
                1,
                "방향",
                &["세로", "가로"],
                u32::from(initial.landscape),
            ),
            width: make_size(2, "용지 폭 (mm)", width),
            height: make_size(3, "용지 높이 (mm)", height),
            binding: choice(
                grid,
                4,
                "제본 방식",
                &["한쪽 편집", "맞쪽 편집", "위로 넘기기"],
                u32::from(initial.binding),
            ),
            updating: Cell::new(false),
        });
        let weak = Rc::downgrade(&controls);
        controls.preset.connect_selected_notify(move |dropdown| {
            let Some(form) = weak.upgrade() else { return };
            if form.updating.get() || dropdown.selected() == 0 {
                return;
            }
            if let Some(&(_, w, h)) = PAPER_SIZES.get(dropdown.selected() as usize - 1) {
                let (w, h) = oriented(w, h, form.landscape());
                form.set_dimensions(w, h);
            }
        });
        let weak = Rc::downgrade(&controls);
        controls.orientation.connect_selected_notify(move |_| {
            if let Some(form) = weak.upgrade() {
                // Include a dimension the user typed before changing orientation.
                form.width.update();
                form.height.update();
                form.set_dimensions(form.height.value(), form.width.value());
                form.sync_preset();
            }
        });
        for spin in [&controls.width, &controls.height] {
            let weak = Rc::downgrade(&controls);
            spin.connect_value_changed(move |_| {
                if let Some(form) = weak.upgrade() {
                    form.sync_preset();
                }
            });
        }
        controls
    }

    fn landscape(&self) -> bool {
        self.orientation.selected() == 1
    }

    fn set_dimensions(&self, width: f64, height: f64) {
        self.updating.set(true);
        self.width.set_value(width);
        self.height.set_value(height);
        self.updating.set(false);
    }

    fn sync_preset(&self) {
        if self.updating.replace(true) {
            return;
        }
        let (width, height) = oriented(self.width.value(), self.height.value(), self.landscape());
        self.preset.set_selected(matching_preset(width, height));
        self.updating.set(false);
    }

    fn settings(&self, original: &PageSettings, margins: PageMargins) -> PageSettings {
        let mut settings = original.clone();
        settings.landscape = self.landscape();
        (settings.width, settings.height) = oriented(
            measurement_units(&self.width) as u32,
            measurement_units(&self.height) as u32,
            settings.landscape,
        );
        settings.binding = self.binding.selected() as u8;
        settings.margins = margins;
        settings
    }
}

impl Viewer {
    fn shows_setup_section(&self, context: &PageSetupContext) -> bool {
        let state = self.state.borrow();
        state
            .page
            .is_some_and(|page| context.matches(page, state.requested_page))
    }

    pub(super) fn show_page_setup(self: &Rc<Self>, context: PageSetupContext) {
        if !self.shows_setup_section(&context) {
            return;
        }
        let editable = context.editable;
        let title = format!("{}구역 쪽 설정", u64::from(context.section()) + 1);
        let dialog = self.input_dialog(&title, if editable { "적용" } else { "닫기" });
        let grid = gtk::Grid::builder()
            .column_spacing(12)
            .row_spacing(6)
            .sensitive(editable)
            .build();
        let paper = PaperControls::new(&grid, context.settings());
        let initial = context.settings().margins;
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
            object_measurement(
                &grid,
                5 + row as i32,
                label,
                units.into(),
                0,
                MAX_PAPER_UNITS as i32,
            )
        });
        let scroll = gtk::ScrolledWindow::builder()
            .hscrollbar_policy(gtk::PolicyType::Never)
            .propagate_natural_height(true)
            .max_content_height(480)
            .child(&grid)
            .build();
        dialog.content_area().append(&scroll);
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
                let settings = paper.settings(context.settings(), margins);
                if &settings != context.settings() {
                    if let Err(error) = settings.validate() {
                        message.set_label(&error.to_string());
                        return;
                    }
                    if let Some(ui) = weak.upgrade() {
                        if ui.shows_setup_section(&context) {
                            ui.queue_feature(Feature::SetPageSetup(context.clone(), settings));
                        } else {
                            ui.show_status("현재 쪽이 바뀌었습니다. 쪽 설정을 다시 열어 주세요.");
                        }
                    }
                }
            }
            dialog.close();
        });
        dialog.present();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "requires a GTK display"]
    fn paper_controls_preserve_original_units_and_orient_custom_dimensions() {
        gtk::init().unwrap();
        let original: PageSettings = serde_json::from_value(serde_json::json!({
            "width": 59528, "height": 84188, "landscape": false, "binding": 0,
            "marginLeft": 1300, "marginRight": 2400, "marginGutter": 600, "marginTop": 4230,
            "marginBottom": 3200, "marginHeader": 700, "marginFooter": 600
        }))
        .unwrap();
        let form = PaperControls::new(&gtk::Grid::new(), &original);
        assert_eq!(form.preset.selected(), 1);
        form.orientation.set_selected(1);
        assert_eq!(measurement_units(&form.width), 84188);
        form.orientation.set_selected(0);
        assert_eq!(form.settings(&original, original.margins), original);

        form.orientation.set_selected(1);
        form.preset.set_selected(5);
        form.binding.set_selected(2);
        assert_eq!(measurement_units(&form.width), 100800);
        assert_eq!(measurement_units(&form.height), 61200);
        form.width.set_value(277.1234);
        assert_eq!(form.preset.selected(), 0);
        let updated = form.settings(&original, original.margins);
        assert_eq!(updated.width, 61200);
        assert_eq!(updated.height, (277.1234 / MM_PER_HWPUNIT).round() as u32);
        assert!(updated.landscape);
        assert_eq!(updated.binding, 2);
        assert_eq!(updated.margins, original.margins);
    }
}
