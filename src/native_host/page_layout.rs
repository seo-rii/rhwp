//! Sparse paper, column and border changes over every document section. Validate
//! each section first and retain its own settings and border-fill base when applying.
use super::commands::cell_appearance::{property_bytes, with_batch};
use super::editor::{NativeEditOutcome, NativeEditor};
use super::page_border_fill::prepare_page_border_fill;
use super::page_setup::{NativePageColumnSettings, NativePageSetupSettings};
use super::NativeHostError;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePaperPatch {
    pub width: Option<u32>,
    pub height: Option<u32>,
    pub landscape: Option<bool>,
    pub margin_left: Option<u32>,
    pub margin_right: Option<u32>,
    pub margin_top: Option<u32>,
    pub margin_bottom: Option<u32>,
}

impl NativePaperPatch {
    fn apply(
        &self,
        old: NativePageSetupSettings,
        minimum_body: u32,
    ) -> Result<NativePageSetupSettings, NativeHostError> {
        if self == &Self::default() {
            return Err(NativeHostError::InvalidArgument(
                "empty paper change".into(),
            ));
        }
        let next = NativePageSetupSettings {
            width: self.width.unwrap_or(old.width),
            height: self.height.unwrap_or(old.height),
            landscape: self.landscape.unwrap_or(old.landscape),
            margin_left: self.margin_left.unwrap_or(old.margin_left),
            margin_right: self.margin_right.unwrap_or(old.margin_right),
            margin_top: self.margin_top.unwrap_or(old.margin_top),
            margin_bottom: self.margin_bottom.unwrap_or(old.margin_bottom),
            ..old
        };
        next.validate()?;
        let (width, height) = if next.landscape {
            (next.height, next.width)
        } else {
            (next.width, next.height)
        };
        let free_width = width - next.margin_left - next.margin_right - next.margin_gutter;
        let free_height =
            height - next.margin_top - next.margin_bottom - next.margin_header - next.margin_footer;
        if free_width < minimum_body || free_height < minimum_body {
            return Err(NativeHostError::InvalidArgument(
                "a section would have less than the required text area".into(),
            ));
        }
        Ok(next)
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativeDocumentPageLayout {
    Paper {
        settings: NativePaperPatch,
        #[serde(default)]
        minimum_body: u32,
    },
    Columns {
        columns: NativePageColumnSettings,
    },
    BorderFill {
        properties: Map<String, Value>,
    },
}

impl NativeDocumentPageLayout {
    pub(super) fn retained_bytes(&self) -> usize {
        match self {
            Self::BorderFill { properties } => property_bytes(properties),
            _ => 0,
        }
    }
}

enum SectionChange {
    Paper(String),
    Columns(NativePageColumnSettings),
    BorderFill(String),
}

impl NativeEditor {
    pub(super) fn set_document_page_layout(
        &mut self,
        revision: u64,
        change: NativeDocumentPageLayout,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let core = self.session().document();
        let mut changes = Vec::new();
        for (index, section) in core.document().sections.iter().enumerate() {
            let value = match &change {
                NativeDocumentPageLayout::Paper {
                    settings,
                    minimum_body,
                } => {
                    let old = NativePageSetupSettings::from(&section.section_def.page_def);
                    let new = settings.apply(old, *minimum_body)?;
                    if old == new {
                        continue;
                    }
                    SectionChange::Paper(
                        serde_json::to_string(&new)
                            .map_err(|e| NativeHostError::InvalidArgument(e.to_string()))?,
                    )
                }
                NativeDocumentPageLayout::Columns { columns } => {
                    columns.validate(section)?;
                    if *columns == NativePageColumnSettings::from_section(section) {
                        continue;
                    }
                    SectionChange::Columns(*columns)
                }
                NativeDocumentPageLayout::BorderFill { properties } => {
                    let section = u32::try_from(index).map_err(|_| {
                        NativeHostError::LimitExceeded("too many document sections".into())
                    })?;
                    let Some(json) = prepare_page_border_fill(core, section, properties.clone())?
                    else {
                        continue;
                    };
                    SectionChange::BorderFill(json)
                }
            };
            changes.push((index, value));
        }
        if changes.is_empty() {
            return Ok(self.outcome(false, false));
        }
        let retained = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, |core| {
            with_batch(core, |core| {
                for (section, value) in changes {
                    match value {
                        SectionChange::Paper(json) => {
                            core.set_page_def_native(section, &json)?;
                        }
                        SectionChange::Columns(c) => {
                            core.set_column_def_native(
                                section,
                                c.count,
                                c.kind,
                                c.same_width,
                                c.gap,
                            )?;
                        }
                        SectionChange::BorderFill(json) => {
                            core.set_page_border_fill_native(section, &json)?;
                        }
                    }
                }
                Ok(())
            })?;
            Ok(retained)
        })
    }
}
