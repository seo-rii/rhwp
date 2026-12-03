use super::features::check_target;
use super::{EditReceipt, Page, Position, Worker};
use anyhow::{Result, ensure};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::sync::atomic::AtomicBool;

#[derive(Clone, Copy, Deserialize, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PageMargins {
    pub margin_left: u32,
    pub margin_right: u32,
    pub margin_top: u32,
    pub margin_bottom: u32,
    pub margin_header: u32,
    pub margin_footer: u32,
    pub margin_gutter: u32,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct PageSettings {
    width: u32,
    height: u32,
    landscape: bool,
    #[serde(flatten)]
    margins: PageMargins,
    // Echo the Native library's other paper settings, including binding.
    #[serde(flatten)]
    other: Map<String, Value>,
}

impl PageSettings {
    fn has_body(&self, margins: PageMargins) -> bool {
        let (width, height) = if self.landscape {
            (self.height, self.width)
        } else {
            (self.width, self.height)
        };
        let horizontal = u64::from(margins.margin_left)
            + u64::from(margins.margin_right)
            + u64::from(margins.margin_gutter);
        let vertical = u64::from(margins.margin_top)
            + u64::from(margins.margin_bottom)
            + u64::from(margins.margin_header)
            + u64::from(margins.margin_footer);
        horizontal < u64::from(width) && vertical < u64::from(height)
    }
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SectionSetup {
    section: u32,
    settings: PageSettings,
    start_position: Option<Position>,
}

#[derive(Clone)]
pub struct PageMarginContext {
    source: Page,
    pub index: u32,
    setup: SectionSetup,
    pub editable: bool,
}

impl PageMarginContext {
    pub fn matches(&self, page: Page, visible_index: u32) -> bool {
        page.same_document_revision(self.source) && visible_index == self.index
    }

    pub fn section(&self) -> u32 {
        self.setup.section
    }

    pub fn margins(&self) -> PageMargins {
        self.setup.settings.margins
    }

    pub fn has_body(&self, margins: PageMargins) -> bool {
        self.setup.settings.has_body(margins)
    }
}

impl Worker {
    pub fn page_margins(
        &mut self,
        page: Page,
        index: u32,
        stop: &AtomicBool,
    ) -> Result<PageMarginContext> {
        let info = self.feature_document(page, stop)?;
        let mut reply = self.current(json!({"op":"pageSetup", "page":index}), stop)?;
        check_target(&reply, "pageSetup", info.document.target)?;
        let setup: SectionSetup = serde_json::from_value(reply["pageSetup"].take())?;
        ensure!(
            setup.start_position.as_ref().is_none_or(
                |position| position.section == setup.section && position.cell_path.is_empty()
            ),
            "현재 구역의 편집 위치를 확인할 수 없습니다."
        );
        Ok(PageMarginContext {
            source: page,
            index,
            editable: info.selection.is_some() || setup.start_position.is_some(),
            setup,
        })
    }

    pub fn set_page_margins(
        &mut self,
        page: Page,
        context: &PageMarginContext,
        margins: PageMargins,
        stop: &AtomicBool,
    ) -> Result<EditReceipt> {
        ensure!(
            page.same_document_revision(context.source),
            "현재 쪽이 바뀌었습니다. 여백을 다시 열어 주세요."
        );
        let info = self.feature_document(page, stop)?;
        if margins != context.margins() {
            ensure!(
                context.has_body(margins),
                "여백을 줄여 본문 공간을 남겨 주세요."
            );
            self.begin_edit_at(&info, context.setup.start_position.as_ref(), stop)?;
            let settings = PageSettings {
                margins,
                ..context.setup.settings.clone()
            };
            self.edit_command(
                json!({"op":"executeCommand","command":{
                    "command":"setPageSetup", "section":context.section(), "settings":settings
                }}),
                stop,
            )?;
            self.preferred_x = None;
        }
        self.editor_receipt(context.index, false, stop)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "requires RHWP_NATIVE_LIBRARY with Native Skia"]
    fn visible_section_is_edited_before_its_page_size_reply_arrives() -> Result<()> {
        let fixture = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../samples/semanticist21-20261124-rework/two-sections-2020.hwp");
        let stop = AtomicBool::new(false);
        let mut worker = Worker::create()?;
        let first = worker.open(&fixture, &stop)?;
        let last_index = first.count() - 1;
        let first_section = worker.page_margins(first, first.index, &stop)?;
        let visible = worker.page_margins(first, last_index, &stop)?;
        assert_ne!(visible.section(), first_section.section());
        assert!(visible.matches(first, last_index));
        assert!(!visible.matches(first, first.index));
        let mut margins = visible.margins();
        margins.margin_bottom += 300;
        let changed = worker
            .set_page_margins(first, &visible, margins, &stop)?
            .page;
        assert_eq!(changed.index, last_index);
        assert_eq!(
            worker
                .page_margins(changed, first.index, &stop)?
                .margins()
                .margin_bottom,
            first_section.margins().margin_bottom
        );
        assert_eq!(
            worker
                .page_margins(changed, last_index, &stop)?
                .margins()
                .margin_bottom,
            margins.margin_bottom
        );
        assert!(
            worker
                .set_page_margins(changed, &visible, margins, &stop)
                .is_err()
        );
        Ok(())
    }

    #[test]
    fn landscape_margins_preserve_other_native_fields_and_leave_space_for_text() {
        let original = json!({"width":9000,"height":12000,"landscape":true,"binding":2,
            "marginLeft":1000,"marginRight":250,"marginGutter":10,"marginTop":500,
            "marginBottom":4252,"marginHeader":800,"marginFooter":400});
        let mut settings: PageSettings = serde_json::from_value(original.clone()).unwrap();
        settings.margins.margin_bottom = 5452;
        assert!(settings.has_body(settings.margins));
        let mut expected = original;
        expected["marginBottom"] = json!(5452);
        assert_eq!(serde_json::to_value(&settings).unwrap(), expected);
        settings.margins.margin_top = 2348;
        assert!(!settings.has_body(settings.margins));
        settings.margins.margin_top = 100;
        settings.margins.margin_left = 11739;
        assert!(settings.has_body(settings.margins));
        settings.margins.margin_gutter = 11;
        assert!(!settings.has_body(settings.margins));
        settings.margins.margin_left = u32::MAX;
        assert!(!settings.has_body(settings.margins));
    }
}
