//! Editing commands over scalar addresses and extended Unicode graphemes.
//!
//! Left/right are logical text order, not visual bidi navigation. Home/End mean
//! paragraph boundaries; Up/Down consume the existing core visual-line query.
//! SelectAll selects the current body section or the current cell paragraph.
//! Hosts must commit/cancel composition before issuing these commands.

use std::{
    collections::{BTreeMap, BTreeSet},
    ops::Range,
};

use serde::{Deserialize, Serialize};
use unicode_segmentation::UnicodeSegmentation;

use crate::document_core::helpers::{color_ref_to_css, css_color_to_bgr};
use crate::document_core::native_interaction::{
    legacy_cell_path, same_container, NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
    NativeVerticalDirection, NATIVE_CELL_PATH_MAX_DEPTH,
};
use crate::document_core::DocumentCore;
use crate::error::HwpError;
use crate::model::{
    color::opaque_rgb,
    document::DocInfo,
    paragraph::Paragraph,
    style::{Alignment, CharShape, CharShapeMods, CharacterMetricChanges, UnderlineType},
    ColorRef,
};

use super::editor::{NativeEditOutcome, NativeEditor};
use super::equation_object::{
    normalize_equation_script, validate_equation_font_size, NativeEquationAddress,
    NativeEquationPatch,
};
use super::form_control::{NativeFormControlAddress, NativeFormControlChange};
use super::header_footer_edit::NativeHeaderFooterTextEdit;
use super::page_setup::{NativePageColumnSettings, NativePageSetupSettings};
use super::picture_object::{
    NativePictureObjectAddress, NativePicturePlacement, NativePictureTransform,
};
use super::table_object::{NativeTableObjectAddress, NativeTableObjectPropertyChanges};
use super::typing_edit::NativeTextControl;
use super::NativeHostError;

#[path = "authored_page.rs"]
pub mod authored_page;

#[path = "body_paragraph_writing.rs"]
mod body_paragraph_writing;
pub use body_paragraph_writing::NativeBodyParagraphPlacement;

#[path = "cell_appearance.rs"]
pub(super) mod cell_appearance;
pub(super) use cell_appearance::with_batch;
#[path = "text_shape.rs"]
pub(crate) mod text_shape;
pub use cell_appearance::{NativeCellBorderScope, NativeTableCellAppearance};
#[path = "cell_paragraph_commands.rs"]
mod cell_paragraph_commands;
pub(super) use cell_paragraph_commands::check_structural_cell_paragraph;
#[path = "table_grid.rs"]
mod table_grid;
#[path = "table_navigation.rs"]
mod table_navigation;
pub use table_grid::NativeTableGridAction;
#[path = "addressed_table.rs"]
pub mod addressed_table;
use addressed_table::{NativeAddressedTableAction, NativeTablePlacement};

pub const MAX_CREATE_TABLE_ROWS: u16 = 256;
pub const MAX_CREATE_TABLE_COLUMNS: u16 = 256;
pub const MAX_CREATE_TABLE_CELLS: u32 = 4_096;

pub const MAX_EQUATION_SCRIPT_BYTES: usize = 4_096;
pub const MIN_EQUATION_FONT_SIZE: u32 = 200;
pub const MAX_EQUATION_FONT_SIZE: u32 = 40_000;
const DEFAULT_EQUATION_FONT_SIZE: u32 = 1_000;
pub const MIN_SHAPE_SIZE: u32 = 200;
pub const MAX_SHAPE_SIZE: u32 = 200_000;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeSimpleShape {
    Rectangle,
    Ellipse,
    Line,
    TextBox,
    Triangle,
    Diamond,
    Pentagon,
    Hexagon,
    Arc,
    ConnectorStraight,
    ConnectorStraightArrow,
    ConnectorStroke,
    ConnectorStrokeArrow,
    ConnectorArc,
    ConnectorArcArrow,
}

impl NativeSimpleShape {
    pub(super) fn core_name(self) -> &'static str {
        match self {
            Self::Rectangle => "rectangle",
            Self::Ellipse => "ellipse",
            Self::Line => "line",
            Self::TextBox => "textbox",
            Self::Triangle | Self::Diamond | Self::Pentagon | Self::Hexagon => "polygon",
            Self::Arc => "arc",
            Self::ConnectorStraight => "connector-straight",
            Self::ConnectorStraightArrow => "connector-straight-arrow",
            Self::ConnectorStroke => "connector-stroke",
            Self::ConnectorStrokeArrow => "connector-stroke-arrow",
            Self::ConnectorArc => "connector-arc",
            Self::ConnectorArcArrow => "connector-arc-arrow",
        }
    }

    /// 다각형이면 그 크기에 맞춘 꼭짓점. 다른 도형은 비어 있다.
    pub(super) fn points(self, width: u32, height: u32) -> Vec<crate::model::Point> {
        // 틀의 너비와 높이를 1로 본 자리다. 오각형은 틀에 꼭 맞는 정오각형이다.
        let corners: &[(f64, f64)] = match self {
            Self::Triangle => &[(0.5, 0.0), (1.0, 1.0), (0.0, 1.0)],
            Self::Diamond => &[(0.5, 0.0), (1.0, 0.5), (0.5, 1.0), (0.0, 0.5)],
            Self::Pentagon => &[
                (0.5, 0.0),
                (1.0, 0.382),
                (0.809, 1.0),
                (0.191, 1.0),
                (0.0, 0.382),
            ],
            Self::Hexagon => &[
                (0.25, 0.0),
                (0.75, 0.0),
                (1.0, 0.5),
                (0.75, 1.0),
                (0.25, 1.0),
                (0.0, 0.5),
            ],
            _ => &[],
        };
        let at = |ratio: f64, size: u32| (ratio * f64::from(size)).round() as i32;
        corners
            .iter()
            .map(|&(x, y)| crate::model::Point {
                x: at(x, width),
                y: at(y, height),
            })
            .collect()
    }
}

const CLEAR_HIGHLIGHT_COLOR: ColorRef = 0x00FF_FFFF;

fn highlight_color(color: ColorRef) -> Option<ColorRef> {
    opaque_rgb(color).filter(|&rgb| rgb != CLEAR_HIGHLIGHT_COLOR)
}

/// Tab moves to the next editable cell, Shift+Tab to the previous cell.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeTableCellDirection {
    Next,
    Previous,
}

/// Unicode text unit selected within one Native text paragraph.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum NativeTextUnit {
    Word,
    Sentence,
}

/// Paragraph alignment on the Native command wire.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum NativeParagraphAlignment {
    Justify,
    Left,
    Right,
    Center,
    Distribute,
    Split,
}

impl From<NativeParagraphAlignment> for Alignment {
    fn from(alignment: NativeParagraphAlignment) -> Self {
        match alignment {
            NativeParagraphAlignment::Justify => Self::Justify,
            NativeParagraphAlignment::Left => Self::Left,
            NativeParagraphAlignment::Right => Self::Right,
            NativeParagraphAlignment::Center => Self::Center,
            NativeParagraphAlignment::Distribute => Self::Distribute,
            NativeParagraphAlignment::Split => Self::Split,
        }
    }
}

impl From<Alignment> for NativeParagraphAlignment {
    fn from(alignment: Alignment) -> Self {
        match alignment {
            Alignment::Justify => Self::Justify,
            Alignment::Left => Self::Left,
            Alignment::Right => Self::Right,
            Alignment::Center => Self::Center,
            Alignment::Distribute => Self::Distribute,
            Alignment::Split => Self::Split,
        }
    }
}

/// A property can be uniform even when the selected text uses several shapes.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "kind", content = "value", rename_all = "camelCase")]
pub enum NativeFormattingValue<T> {
    Uniform(T),
    Mixed,
}

impl<T: PartialEq> NativeFormattingValue<T> {
    fn include(&mut self, value: T) {
        if matches!(self, Self::Uniform(current) if *current != value) {
            *self = Self::Mixed;
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeCharacterMetricsValue {
    pub ratio: NativeFormattingValue<u8>,
    pub spacing: NativeFormattingValue<i8>,
    pub relative_size: NativeFormattingValue<u8>,
    pub offset: NativeFormattingValue<i8>,
}

impl NativeCharacterMetricsValue {
    fn from_shape(shape: &CharShape, index: usize) -> Self {
        Self {
            ratio: NativeFormattingValue::Uniform(shape.ratios[index]),
            spacing: NativeFormattingValue::Uniform(shape.spacings[index]),
            relative_size: NativeFormattingValue::Uniform(shape.relative_sizes[index]),
            offset: NativeFormattingValue::Uniform(shape.char_offsets[index]),
        }
    }

    fn include(&mut self, shape: &CharShape, index: usize) {
        self.ratio.include(shape.ratios[index]);
        self.spacing.include(shape.spacings[index]);
        self.relative_size.include(shape.relative_sizes[index]);
        self.offset.include(shape.char_offsets[index]);
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeSelectionFormatting {
    pub bold: NativeFormattingValue<bool>,
    pub italic: NativeFormattingValue<bool>,
    pub underline: NativeFormattingValue<bool>,
    pub strikethrough: NativeFormattingValue<bool>,
    /// HWPUNIT (100 units per point), matching formatCharacters.
    pub font_size: NativeFormattingValue<i32>,
    /// Names of the seven HWP language slots, in document order.
    pub font_names: [NativeFormattingValue<Option<String>>; 7],
    pub paragraph_style_name: Option<String>,
    pub metrics: [NativeCharacterMetricsValue; 7],
    /// An explicit RGB color as #RRGGBB. None is an automatic color.
    pub text_color: NativeFormattingValue<Option<String>>,
    /// The Studio highlight (character shade) color. White clears the shade.
    pub shade_color: NativeFormattingValue<Option<String>>,
    /// Alignment of the first included paragraph. Mixed selections mark this below.
    pub alignment: NativeParagraphAlignment,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub mixed_alignment: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativeCharacterFormatting {
    pub bold: Option<bool>,
    pub italic: Option<bool>,
    pub underline: Option<bool>,
    pub strikethrough: Option<bool>,
    pub font_size: Option<i32>,
    pub font_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub font_slot_names: Option<[Option<String>; 7]>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub metric_slots: Option<[CharacterMetricChanges; 7]>,
    pub text_color: Option<String>,
    pub shade_color: Option<String>,
}

/// Editor-owned state; its additional dialog effects never change the public character DTO.
#[derive(Clone, Debug, Default)]
pub(super) struct NativeTypingFormat {
    basic: NativeCharacterFormatting,
    effects: serde_json::Map<String, serde_json::Value>,
}

impl NativeTypingFormat {
    pub(super) fn is_empty(&self) -> bool {
        self.basic.is_empty() && self.effects.is_empty()
    }
    fn merge(&mut self, changes: NativeCharacterFormatting) {
        if changes.underline.is_some() {
            self.effects.remove("underlineType");
        }
        self.basic.merge(changes);
    }
}

impl NativeCharacterFormatting {
    fn merge(&mut self, newer: Self) {
        self.bold = newer.bold.or(self.bold);
        self.italic = newer.italic.or(self.italic);
        self.underline = newer.underline.or(self.underline);
        self.strikethrough = newer.strikethrough.or(self.strikethrough);
        self.font_size = newer.font_size.or(self.font_size);
        if let Some(name) = newer.font_name {
            self.font_name = Some(name);
            self.font_slot_names = None;
        }
        if let Some(new_slots) = newer.font_slot_names {
            let slots = self.font_slot_names.get_or_insert_with(Default::default);
            for (current, replacement) in slots.iter_mut().zip(new_slots) {
                if replacement.is_some() {
                    *current = replacement;
                }
            }
        }
        if let Some(changes) = newer.metric_slots {
            for (slot, change) in self
                .metric_slots
                .get_or_insert_with(Default::default)
                .iter_mut()
                .zip(changes)
            {
                slot.merge(change);
            }
        }
        self.text_color = newer.text_color.or(self.text_color.take());
        self.shade_color = newer.shade_color.or(self.shade_color.take());
    }

    fn overlay(&self, value: &mut NativeSelectionFormatting) {
        fn apply<T>(change: Option<T>, value: &mut NativeFormattingValue<T>) {
            if let Some(change) = change {
                *value = NativeFormattingValue::Uniform(change);
            }
        }
        apply(self.bold, &mut value.bold);
        apply(self.italic, &mut value.italic);
        apply(self.underline, &mut value.underline);
        apply(self.strikethrough, &mut value.strikethrough);
        apply(self.font_size, &mut value.font_size);
        for (index, slot) in value.font_names.iter_mut().enumerate() {
            if let Some(name) = self.font_at(index) {
                *slot = NativeFormattingValue::Uniform(Some(name.to_owned()));
            }
        }
        if let Some(changes) = self.metric_slots {
            for (slot, change) in value.metrics.iter_mut().zip(changes) {
                apply(change.ratio, &mut slot.ratio);
                apply(change.spacing, &mut slot.spacing);
                apply(change.relative_size, &mut slot.relative_size);
                apply(change.offset, &mut slot.offset);
            }
        }
        apply(self.text_color.clone().map(Some), &mut value.text_color);
        apply(
            self.shade_color.as_deref().map(|color| {
                css_color_to_bgr(color)
                    .and_then(highlight_color)
                    .map(color_ref_to_css)
            }),
            &mut value.shade_color,
        );
    }

    fn font_at(&self, language: usize) -> Option<&str> {
        self.font_slot_names
            .as_ref()
            .and_then(|slots| slots[language].as_deref())
            .or(self.font_name.as_deref())
    }

    fn is_empty(&self) -> bool {
        *self == Self::default()
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(
    tag = "command",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativeEditCommand {
    MoveLeft {
        #[serde(default)]
        extend_selection: bool,
    },
    MoveRight {
        #[serde(default)]
        extend_selection: bool,
    },
    Home {
        #[serde(default)]
        extend_selection: bool,
    },
    End {
        #[serde(default)]
        extend_selection: bool,
    },
    MoveUp {
        #[serde(default)]
        extend_selection: bool,
        preferred_x: Option<f64>,
    },
    MoveDown {
        #[serde(default)]
        extend_selection: bool,
        preferred_x: Option<f64>,
    },
    /// Move to the previous or next word boundary, crossing paragraph edges.
    MoveWordLeft {
        #[serde(default)]
        extend_selection: bool,
    },
    MoveWordRight {
        #[serde(default)]
        extend_selection: bool,
    },
    /// Move to the start or end of the document. A header, footer or note is a text
    /// of its own. Extending stays inside the section or cell of the selection.
    MoveDocumentStart {
        #[serde(default)]
        extend_selection: bool,
    },
    MoveDocumentEnd {
        #[serde(default)]
        extend_selection: bool,
    },
    /// Delete the selection, or up to the previous or next word boundary.
    DeleteWordBackward {},
    DeleteWordForward {},
    /// Insert a tab, a line break inside the paragraph, or a special space.
    InsertTextControl {
        control: NativeTextControl,
    },
    /// Replace as many characters after the caret as the text holds. Stops at
    /// the paragraph end, tabs, objects and field edges, then inserts the rest.
    OverwriteText {
        text: String,
    },
    /// Hang the caret's paragraph so later lines start at the caret column.
    SetHangingIndent {},
    /// Move to the next cell. In the last cell, add a row below and enter it.
    AdvanceTableCell {},
    /// Move within the innermost table without changing the document.
    NavigateTableCell {
        direction: NativeTableCellDirection,
    },
    /// Delete the scalar selection, or one complete grapheme at a caret.
    /// At the paragraph start, join with the preceding plain paragraph.
    DeleteBackward {},
    /// Delete the scalar selection, or one complete grapheme at a caret.
    /// At the paragraph end, join with the following body paragraph.
    DeleteForward {},
    /// Replace the scalar selection with a paragraph boundary as one action.
    SplitParagraph {},
    /// Append new page content after the document's last paragraph, independent of the caret.
    AppendPage {
        blocks: Vec<authored_page::NativePageBlock>,
    },
    /// Add real body paragraphs before or after their owning controls in one history entry.
    InsertBodyParagraphs {
        position: NativeBodyParagraphPlacement,
        anchor: NativeTextPosition,
        paragraphs: Vec<String>,
        style: Option<String>,
    },
    /// Insert sibling paragraphs after an addressed table-cell paragraph in a single edit.
    InsertCellParagraphs {
        anchor: NativeTextPosition,
        paragraphs: Vec<String>,
        style: Option<String>,
    },
    /// Remove one complete plain body paragraph. Preserve controls in their owning paragraph.
    DeleteBodyParagraph {
        selection: NativeTextSelection,
    },
    /// Insert a displayed HWP equation at a collapsed body caret. Font size
    /// uses HWPUNIT (100 per point), with a default of 10 points. Color
    /// is a 24-bit COLORREF (0x00BBGGRR), with black as the default.
    /// `inline` keeps the equation in the text of the caret's paragraph
    /// instead of giving it a paragraph of its own.
    InsertEquation {
        script: String,
        font_size: Option<u32>,
        color: Option<u32>,
        #[serde(default)]
        inline: bool,
    },
    /// Update an equation in a body paragraph. Unspecified fields keep their values.
    UpdateEquationObject {
        equation: NativeEquationAddress,
        properties: NativeEquationPatch,
    },
    /// Insert a native drawing object in the body. Sizes are HWPUNIT.
    InsertShape {
        shape: NativeSimpleShape,
        width: u32,
        height: u32,
    },
    /// Check, choose, or fill a form control as a user would. The address is the
    /// anchor of a `form` region in an accessibility page snapshot.
    SetFormControl {
        form: NativeFormControlAddress,
        change: NativeFormControlChange,
    },
    DeletePictureObject {
        picture: NativePictureObjectAddress,
    },
    /// Change the size and alternative text of a picture as one undo step.
    /// An omitted or null field is kept; an empty description removes it.
    ResizePictureObject {
        picture: NativePictureObjectAddress,
        width: Option<u32>,
        height: Option<u32>,
        description: Option<String>,
    },
    /// Join the focus paragraph into its predecessor. Requires a collapsed
    /// selection and places the caret at the join. Backspace/Delete instead
    /// delete a noncollapsed selection.
    JoinPreviousParagraph {},
    SelectAll {},
    /// Select a word or sentence in the paragraph at the supplied position.
    SelectTextUnit {
        unit: NativeTextUnit,
        position: NativeTextPosition,
    },
    /// Format selected text in one plain paragraph, or set the next typing
    /// format at a caret. Font size is in HWPUNIT (100 units per point).
    FormatCharacters(NativeCharacterFormatting),
    FormatTextShape {
        selection: NativeTextSelection,
        #[serde(default)]
        cell_block: bool,
        #[serde(default)]
        cells: Vec<u32>,
        #[serde(default)]
        paragraph: serde_json::Map<String, serde_json::Value>,
        #[serde(default)]
        character: serde_json::Map<String, serde_json::Value>,
    },
    /// Align the paragraph that owns the selection. A collapsed caret is valid.
    SetParagraphAlignment {
        alignment: NativeParagraphAlignment,
    },
    /// Apply an existing paragraph style to the paragraph that owns the selection.
    ApplyParagraphStyle {
        style_id: u8,
    },
    /// Create a table at a collapsed caret in the body or an editable table cell.
    CreateTable {
        rows: u16,
        columns: u16,
    },
    CreatePopulatedTable {
        placement: NativeTablePlacement,
        anchor: Option<NativeTextPosition>,
        columns: u16,
        cells: Vec<String>,
    },
    EditAddressedTable {
        position: NativeTextPosition,
        action: NativeAddressedTableAction,
    },
    FormatTableCells {
        selection: NativeTextSelection,
        #[serde(default)]
        all: bool,
        #[serde(default)]
        cells: Vec<u32>,
        #[serde(default)]
        border_scope: NativeCellBorderScope,
        properties: serde_json::Map<String, serde_json::Value>,
    },
    FormatTableCellText {
        selection: NativeTextSelection,
        #[serde(default)]
        all: bool,
        #[serde(default)]
        cells: Vec<u32>,
        characters: Option<NativeCharacterFormatting>,
        alignment: Option<NativeParagraphAlignment>,
        style_id: Option<u8>,
    },
    EditTableGrid {
        selection: NativeTextSelection,
        #[serde(default)]
        all: bool,
        #[serde(default)]
        cells: Vec<u32>,
        action: NativeTableGridAction,
    },
    /// Apply full paper settings to one explicit, zero-based section.
    SetPageSetup {
        section: u32,
        settings: NativePageSetupSettings,
    },
    /// Apply the same sparse Studio layout change to every document section in one undo step.
    SetDocumentPageLayout {
        change: super::page_layout::NativeDocumentPageLayout,
    },
    SetPageBorderFill {
        section: u32,
        properties: serde_json::Map<String, serde_json::Value>,
    },
    InsertLayoutBreak {
        column: bool,
    },
    SetPageColumns {
        section: u32,
        columns: NativePageColumnSettings,
    },
    SetHeaderFooterText {
        section: u32,
        is_header: bool,
        apply_to: u8,
        paragraphs: Vec<NativeHeaderFooterTextEdit>,
    },
    /// Headers, footers, footnotes, endnotes and page hiding.
    EditStory {
        action: super::story_edit::NativeStoryAction,
    },
    /// Links, bookmarks and click-here fields.
    EditReference {
        action: super::reference_edit::NativeReferenceAction,
    },
    /// Split, join, equalize, transpose and calculate tables. The addressed
    /// cells work like `EditTableGrid`: a rectangle, all cells or a list.
    EditTableTools {
        selection: NativeTextSelection,
        #[serde(default)]
        all: bool,
        #[serde(default)]
        cells: Vec<u32>,
        action: super::table_tools::NativeTableToolAction,
    },
    /// Group, order, caption and chart data. Grouping returns the new object
    /// address as the moved picture.
    ArrangeObjects {
        action: super::object_arrange::NativeObjectArrangeAction,
    },
    /// Styles, numbering and bullet definitions.
    EditStyle {
        action: super::style_edit::NativeStyleAction,
    },
    EditMemo {
        action: super::memo_edit::NativeMemoAction,
    },
    /// Section settings and footnote or endnote shapes.
    EditSection {
        action: super::section_edit::NativeSectionAction,
    },
    SetWatermark {
        section: u32,
        text: String,
    },
    SetTableObjectProperties {
        table: NativeTableObjectAddress,
        properties: NativeTableObjectPropertyChanges,
    },
    DeleteTableObject {
        position: NativeTextPosition,
    },
    DocumentObjectAction {
        selection: NativeTextSelection,
        action: super::agent_document::NativeDocumentObjectAction,
    },
    ResizeTableEdge {
        page: u32,
        font_generation: u64,
        position: NativeTextPosition,
        axis: super::table_resize::NativeTableAxis,
        boundary: u16,
        delta: i32,
    },
    ResizeTableObject {
        table: NativeTableObjectAddress,
        width: Option<u32>,
        height: Option<u32>,
    },
    UpdateShapeObject {
        shape: NativePictureObjectAddress,
        properties: serde_json::Map<String, serde_json::Value>,
    },
    EditShapeText {
        shape: NativePictureObjectAddress,
    },
    MovePictureObject {
        picture: NativePictureObjectAddress,
        source_page: u32,
        page: u32,
        x: f64,
        y: f64,
        left: f64,
        top: f64,
    },
    UpdatePictureObject {
        picture: NativePictureObjectAddress,
        width: Option<u32>,
        height: Option<u32>,
        placement: Option<NativePicturePlacement>,
        caption_text: Option<String>,
        caption_paragraph_edits: Option<BTreeMap<String, String>>,
        transform: Option<NativePictureTransform>,
        description: Option<String>,
    },
}

#[derive(Clone, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeCommandOutcome {
    pub outcome: NativeEditOutcome,
    /// Carry this into the next vertical command to keep the preferred column.
    /// Other commands return None, so the host can reset its vertical sequence.
    pub preferred_x: Option<f64>,
}

impl NativeEditor {
    pub fn execute_command(
        &mut self,
        expected_revision: u64,
        command: NativeEditCommand,
    ) -> Result<NativeCommandOutcome, NativeHostError> {
        self.execute_command_with_picture(expected_revision, command)
            .map(|(result, _)| result)
    }

    /// Execute a command and return the new address when it relocated a picture.
    /// Existing command consumers can continue using the scalar command outcome.
    pub fn execute_command_with_picture(
        &mut self,
        expected_revision: u64,
        command: NativeEditCommand,
    ) -> Result<(NativeCommandOutcome, Option<NativePictureObjectAddress>), NativeHostError> {
        self.check_edit_ready(expected_revision)?;
        let mut preferred_x = None;
        let mut moved_picture = None;
        let outcome = match command {
            NativeEditCommand::MoveLeft { extend_selection } => {
                let target = self.horizontal_target(true, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::MoveRight { extend_selection } => {
                let target = self.horizontal_target(false, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::Home { extend_selection } => {
                let mut target = self.selection().focus.clone();
                target.scalar_offset = 0;
                target.inline_affinity = 0;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::End { extend_selection } => {
                let mut target = self.selection().focus.clone();
                target.scalar_offset = scalar_len(self.command_text(&target)?)?;
                target.inline_affinity = 0;
                target.inline_affinity = self.session().document().native_inline_slots(&target)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::MoveUp {
                extend_selection,
                preferred_x: x,
            }
            | NativeEditCommand::MoveDown {
                extend_selection,
                preferred_x: x,
            } => {
                let direction = if matches!(command, NativeEditCommand::MoveUp { .. }) {
                    NativeVerticalDirection::Up
                } else {
                    NativeVerticalDirection::Down
                };
                let movement = self.session().document().native_move_vertical(
                    &self.selection().focus,
                    direction,
                    x,
                )?;
                preferred_x = Some(movement.preferred_x);
                self.move_focus(expected_revision, movement.position, extend_selection)?
            }
            NativeEditCommand::MoveWordLeft { extend_selection } => {
                let target = self.word_target(true, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::MoveWordRight { extend_selection } => {
                let target = self.word_target(false, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::MoveDocumentStart { extend_selection } => {
                let target = self.document_edge(false, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::MoveDocumentEnd { extend_selection } => {
                let target = self.document_edge(true, extend_selection)?;
                self.move_focus(expected_revision, target, extend_selection)?
            }
            NativeEditCommand::DeleteWordBackward {} => {
                self.delete_word(expected_revision, true)?
            }
            NativeEditCommand::DeleteWordForward {} => {
                self.delete_word(expected_revision, false)?
            }
            NativeEditCommand::InsertTextControl { control } => {
                self.insert_text_control(expected_revision, control)?
            }
            NativeEditCommand::OverwriteText { text } => {
                self.overwrite_text(expected_revision, &text)?
            }
            NativeEditCommand::SetHangingIndent {} => self.set_hanging_indent(expected_revision)?,
            NativeEditCommand::AdvanceTableCell {} => self.advance_table_cell(expected_revision)?,
            NativeEditCommand::NavigateTableCell { direction } => {
                let selection = self.table_cell_selection(direction)?;
                self.set_selection(expected_revision, selection)?
            }
            NativeEditCommand::DeleteBackward {} => {
                self.delete_grapheme(expected_revision, true)?
            }
            NativeEditCommand::DeleteForward {} => {
                self.delete_grapheme(expected_revision, false)?
            }
            NativeEditCommand::SplitParagraph {} => self.split_selection(expected_revision)?,
            NativeEditCommand::AppendPage { blocks } => {
                self.append_page(expected_revision, &blocks)?
            }
            NativeEditCommand::InsertBodyParagraphs {
                position,
                anchor,
                paragraphs,
                style,
            } => self.insert_body_paragraphs(
                expected_revision,
                &anchor,
                position,
                &paragraphs,
                style.as_deref(),
            )?,
            NativeEditCommand::InsertCellParagraphs {
                anchor,
                paragraphs,
                style,
            } => self.insert_cell_paragraphs(
                expected_revision,
                &anchor,
                &paragraphs,
                style.as_deref(),
            )?,
            NativeEditCommand::DeleteBodyParagraph { selection } => {
                self.delete_body_paragraph(expected_revision, &selection)?
            }
            NativeEditCommand::InsertEquation {
                script,
                font_size,
                color,
                inline,
            } => self.insert_equation(expected_revision, script, font_size, color, inline)?,
            NativeEditCommand::UpdateEquationObject {
                equation,
                properties,
            } => self.update_equation_object(expected_revision, equation, properties)?,
            NativeEditCommand::InsertShape {
                shape,
                width,
                height,
            } => self.insert_shape(expected_revision, shape, width, height)?,
            NativeEditCommand::SetFormControl { form, change } => {
                self.set_form_control(expected_revision, &form, &change)?
            }
            NativeEditCommand::DeletePictureObject { picture } => {
                self.delete_picture_object(expected_revision, picture)?
            }
            NativeEditCommand::ResizePictureObject {
                picture,
                width,
                height,
                description,
            } => self.resize_picture_object(
                expected_revision,
                picture,
                width,
                height,
                description.as_deref(),
            )?,
            NativeEditCommand::JoinPreviousParagraph {} => {
                if self.selection().anchor != self.selection().focus {
                    return Err(NativeHostError::InvalidArgument(
                        "joinPreviousParagraph requires a collapsed selection".into(),
                    ));
                }
                if self.selection().focus.cell_path.is_empty() {
                    self.join_at(expected_revision, self.selection().focus.paragraph)?
                } else {
                    self.join_previous_cell_paragraph(expected_revision)?
                }
            }
            NativeEditCommand::FormatTextShape {
                selection,
                cell_block,
                cells,
                paragraph,
                character,
            } => self.format_text_shape(
                expected_revision,
                selection,
                cell_block,
                paragraph,
                character,
                &cells,
            )?,
            NativeEditCommand::FormatCharacters(formatting) => {
                self.format_characters(expected_revision, formatting)?
            }
            NativeEditCommand::SetParagraphAlignment { alignment } => {
                self.set_paragraph_alignment(expected_revision, alignment)?
            }
            NativeEditCommand::ApplyParagraphStyle { style_id } => {
                self.apply_paragraph_style(expected_revision, style_id)?
            }
            NativeEditCommand::CreateTable { rows, columns } => {
                self.create_table(expected_revision, rows, columns)?
            }
            NativeEditCommand::CreatePopulatedTable {
                placement,
                anchor,
                columns,
                cells,
            } => {
                self.create_populated_table(expected_revision, placement, anchor, columns, cells)?
            }
            NativeEditCommand::EditAddressedTable { position, action } => {
                self.edit_addressed_table(expected_revision, position, action)?
            }
            NativeEditCommand::FormatTableCells {
                selection,
                all,
                cells,
                border_scope,
                properties,
            } => self.format_table_cells(
                expected_revision,
                selection,
                all,
                border_scope,
                properties,
                &cells,
            )?,
            NativeEditCommand::FormatTableCellText {
                selection,
                all,
                cells,
                characters,
                alignment,
                style_id,
            } => self.format_table_cell_text(
                expected_revision,
                selection,
                all,
                characters,
                alignment,
                style_id,
                &cells,
            )?,
            NativeEditCommand::EditTableGrid {
                selection,
                all,
                cells,
                action,
            } => self.edit_table_grid(expected_revision, selection, all, action, &cells)?,
            NativeEditCommand::SetDocumentPageLayout { change } => {
                self.set_document_page_layout(expected_revision, change)?
            }
            NativeEditCommand::SetPageSetup { section, settings } => {
                self.set_page_setup(expected_revision, section, settings)?
            }
            NativeEditCommand::UpdateShapeObject { shape, properties } => {
                self.update_shape_object(expected_revision, shape, properties)?
            }
            NativeEditCommand::EditShapeText { shape } => {
                self.edit_shape_text(expected_revision, shape)?
            }
            NativeEditCommand::MovePictureObject {
                picture,
                source_page,
                page,
                x,
                y,
                left,
                top,
            } => {
                let (edit, address) = self.move_picture_object(
                    expected_revision,
                    picture,
                    source_page,
                    page,
                    (x, y),
                    (left, top),
                )?;
                moved_picture = Some(address);
                edit
            }
            NativeEditCommand::SetPageBorderFill {
                section,
                properties,
            } => self.set_page_border_fill(expected_revision, section, properties)?,
            NativeEditCommand::UpdatePictureObject {
                picture,
                width,
                height,
                placement,
                caption_text,
                caption_paragraph_edits,
                transform,
                description,
            } => self.update_picture_object(
                expected_revision,
                picture,
                (width, height),
                placement,
                (caption_text, caption_paragraph_edits),
                transform,
                description.as_deref(),
            )?,
            NativeEditCommand::InsertLayoutBreak { column } => {
                self.insert_layout_break(expected_revision, column)?
            }
            NativeEditCommand::SetPageColumns { section, columns } => {
                self.set_page_columns(expected_revision, section, columns)?
            }
            NativeEditCommand::SetHeaderFooterText {
                section,
                is_header,
                apply_to,
                paragraphs,
            } => self.set_header_footer_text(
                expected_revision,
                section,
                is_header,
                apply_to,
                paragraphs,
            )?,
            NativeEditCommand::EditStory { action } => {
                self.edit_story(expected_revision, action)?
            }
            NativeEditCommand::EditReference { action } => {
                self.edit_reference(expected_revision, action)?
            }
            NativeEditCommand::EditTableTools {
                selection,
                all,
                cells,
                action,
            } => self.edit_table_tools(expected_revision, selection, all, &cells, action)?,
            NativeEditCommand::ArrangeObjects { action } => {
                let (outcome, moved) = self.arrange_objects(expected_revision, action)?;
                moved_picture = moved;
                outcome
            }
            NativeEditCommand::EditStyle { action } => {
                self.edit_style(expected_revision, action)?
            }
            NativeEditCommand::EditMemo { action } => self.edit_memo(expected_revision, action)?,
            NativeEditCommand::EditSection { action } => {
                self.edit_section(expected_revision, action)?
            }
            NativeEditCommand::SetWatermark { section, text } => {
                self.set_watermark(expected_revision, section, &text)?
            }
            NativeEditCommand::SetTableObjectProperties { table, properties } => {
                self.set_table_object_properties(expected_revision, table, properties)?
            }
            NativeEditCommand::DeleteTableObject { position } => {
                self.delete_table_object(expected_revision, position)?
            }
            NativeEditCommand::DocumentObjectAction { selection, action } => {
                self.document_object_action(expected_revision, selection, action)?
            }
            NativeEditCommand::ResizeTableEdge {
                page,
                font_generation,
                position,
                axis,
                boundary,
                delta,
            } => self.resize_table_edge(
                expected_revision,
                (page, font_generation),
                position,
                axis,
                boundary,
                delta,
            )?,
            NativeEditCommand::ResizeTableObject {
                table,
                width,
                height,
            } => self.resize_table_object(expected_revision, table, width, height)?,
            NativeEditCommand::SelectAll {} => self.select_all(expected_revision)?,
            NativeEditCommand::SelectTextUnit { unit, position } => {
                self.select_text_unit(expected_revision, unit, position)?
            }
        };
        Ok((
            NativeCommandOutcome {
                outcome,
                preferred_x,
            },
            moved_picture,
        ))
    }

    fn create_table(
        &mut self,
        revision: u64,
        rows: u16,
        columns: u16,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let caret = self.object_insertion_caret("createTable")?;
        if caret.cell_path.len() >= NATIVE_CELL_PATH_MAX_DEPTH {
            return Err(NativeHostError::LimitExceeded(format!(
                "createTable supports nesting up to {NATIVE_CELL_PATH_MAX_DEPTH} tables"
            )));
        }
        if !(1..=MAX_CREATE_TABLE_ROWS).contains(&rows)
            || !(1..=MAX_CREATE_TABLE_COLUMNS).contains(&columns)
        {
            return Err(NativeHostError::InvalidArgument(format!(
                "createTable requires 1..={MAX_CREATE_TABLE_ROWS} rows and 1..={MAX_CREATE_TABLE_COLUMNS} columns"
            )));
        }
        if u32::from(rows) * u32::from(columns) > MAX_CREATE_TABLE_CELLS {
            return Err(NativeHostError::LimitExceeded(format!(
                "createTable supports at most {MAX_CREATE_TABLE_CELLS} cells"
            )));
        }

        self.edit_explicit_ranges_transaction(revision, |core| {
            let first_cell = Self::create_table_at(core, caret, rows, columns)?;
            Ok(NativeTextSelection {
                anchor: first_cell.clone(),
                focus: first_cell,
            })
        })
    }

    fn create_table_at(
        core: &mut DocumentCore,
        caret: NativeTextPosition,
        rows: u16,
        columns: u16,
    ) -> Result<NativeTextPosition, NativeHostError> {
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct TableLocation {
            #[serde(rename = "paraIdx", alias = "cellParaIdx")]
            paragraph: u32,
            control_idx: u32,
        }

        // With semantic controls excluded, the scalar caret is also the
        // logical caret used by both core table constructors.
        let section = caret.section as usize;
        let paragraph = caret.paragraph as usize;
        let offset = caret.scalar_offset as usize;
        let created = if caret.cell_path.is_empty() {
            core.create_editor_block_table(section, paragraph, offset, rows, columns)?
        } else {
            core.create_table_in_cell_by_path_native(
                section,
                paragraph,
                &legacy_cell_path(&caret.cell_path),
                offset,
                rows,
                columns,
                None,
                None,
                true,
            )?
        };
        let location: TableLocation = serde_json::from_str(&created).map_err(|error| {
            HwpError::RenderError(format!("invalid table creation location: {error}"))
        })?;
        let mut first_cell = caret;
        first_cell.set_leaf_paragraph(location.paragraph);
        first_cell.scalar_offset = 0;
        first_cell.inline_affinity = 0;
        first_cell.cell_path.push(NativeCellPathEntry {
            control: location.control_idx,
            cell: 0,
            paragraph: 0,
        });
        Ok(first_cell)
    }

    pub(super) fn formatting_paragraph(&self) -> Result<&Paragraph, NativeHostError> {
        let selection = self.selection();
        if selection.anchor.leaf_paragraph() != selection.focus.leaf_paragraph() {
            return Err(NativeHostError::Unsupported(
                "formatting requires a selection within one paragraph".into(),
            ));
        }
        let core = self.session().document();
        Self::check_editable_text_span(core, selection)?;
        Ok(core.native_text_paragraph(&selection.focus)?)
    }

    fn character_format_spans(&self) -> Result<Vec<text_shape::Span>, NativeHostError> {
        let core = self.session().document();
        let selection = self.selection();
        let (start, end) = selection.ordered();
        if !same_container(start, end)
            || (start.leaf_paragraph() != end.leaf_paragraph() && core.native_is_shape_text(start))
        {
            return Err(NativeHostError::Unsupported(
                "character formatting requires one body or table-cell text container".into(),
            ));
        }
        Self::check_editable_text_span(core, selection)?;
        text_shape::scalar_spans(core, selection)
    }

    /// Read the selected runs without changing selection or history.
    pub fn selection_formatting(
        &self,
        revision: u64,
        font_generation: u64,
        selection: &NativeTextSelection,
    ) -> Result<NativeSelectionFormatting, NativeHostError> {
        self.check_edit_ready(revision)?;
        if font_generation != self.session().font_generation() {
            return Err(NativeHostError::InvalidArgument(
                "stale font generation".into(),
            ));
        }
        if selection != self.selection() {
            return Err(NativeHostError::InvalidArgument("stale selection".into()));
        }
        let core = self.session().document();
        let doc_info = &core.document().doc_info;
        if selection.anchor == selection.focus {
            let paragraph = self.formatting_paragraph()?;
            let id = caret_char_shape_id(paragraph, &selection.focus);
            let mut result = shape_formatting(doc_info, paragraph, [id])?;
            self.typing_format.basic.overlay(&mut result);
            return Ok(result);
        }
        let (first, _) = selection.ordered();
        let first_paragraph = core.native_text_paragraph(first)?;
        let mut base = None;
        let mut ids = BTreeSet::new();
        let mut mixed_style = false;
        let mut mixed_alignment = false;
        for span in self.character_format_spans()? {
            let paragraph = core.native_text_paragraph(&span.position)?;
            if span.range.is_empty() {
                if !paragraph.text.is_empty() {
                    continue;
                }
                ids.insert(paragraph.char_shape_id_at(span.range.start).unwrap_or(0));
            } else {
                ids.extend(paragraph.char_shape_ids_in_range(span.range.start, span.range.end));
            }
            let alignment = doc_info
                .para_shapes
                .get(paragraph.para_shape_id as usize)
                .ok_or_else(|| {
                    NativeHostError::InvalidArgument("unknown paragraph shape in selection".into())
                })?
                .alignment;
            let (first, initial_alignment) = base.get_or_insert((paragraph, alignment));
            mixed_style |= first.style_id != paragraph.style_id;
            mixed_alignment |= *initial_alignment != alignment;
        }
        // A selection consisting only of a paragraph separator has no character run.
        let paragraph = base.map_or(first_paragraph, |(paragraph, _)| paragraph);
        if ids.is_empty() {
            ids.insert(
                paragraph
                    .char_shape_id_at(first.scalar_offset as usize)
                    .unwrap_or(0),
            );
        }
        let mut result = shape_formatting(doc_info, paragraph, ids)?;
        if mixed_style {
            result.paragraph_style_name = None;
        }
        result.mixed_alignment = mixed_alignment;
        Ok(result)
    }

    fn format_characters(
        &mut self,
        revision: u64,
        mut formatting: NativeCharacterFormatting,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        validate_character_formatting(&mut formatting)?;
        let selection = self.selection().clone();
        if selection.anchor == selection.focus {
            self.formatting_paragraph()?;
            self.typing_format.merge(formatting);
            return Ok(self.outcome(false, false));
        }
        let core = self.session().document();
        let mut changed = Vec::new();
        for span in self.character_format_spans()? {
            let paragraph = core.native_text_paragraph(&span.position)?;
            if (!span.range.is_empty() || paragraph.text.is_empty())
                && changes_character_runs(
                    paragraph,
                    &core.document().doc_info,
                    &span.range,
                    &formatting,
                )?
            {
                changed.push(span);
            }
        }
        if changed.is_empty() {
            return Ok(self.outcome(false, false));
        }
        let properties = serde_json::to_string(&formatting)
            .map_err(|e| NativeHostError::InvalidArgument(e.to_string()))?;
        let batch = changed.len() > 1;
        self.edit_explicit_ranges_transaction(revision, move |core| {
            let apply = |core: &mut DocumentCore| {
                for span in changed {
                    apply_character_run_properties(core, &span.position, span.range, &properties)?;
                }
                Ok(())
            };
            if batch {
                cell_appearance::with_batch(core, apply)?;
            } else {
                apply(core)?;
            }
            Ok(selection)
        })
    }

    fn set_paragraph_alignment(
        &mut self,
        revision: u64,
        alignment: NativeParagraphAlignment,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let paragraph = self.formatting_paragraph()?;
        let shapes = &self.session().document().document().doc_info.para_shapes;
        let shape = shapes
            .get(paragraph.para_shape_id as usize)
            .ok_or_else(|| {
                NativeHostError::InvalidArgument("unknown paragraph shape in selection".into())
            })?;
        if shape.alignment == Alignment::from(alignment) {
            return Ok(self.outcome(false, false));
        }
        let properties = serde_json::json!({"alignment": alignment});
        let selection = self.selection().clone();
        let position = &selection.focus;
        let section = position.section as usize;
        let paragraph = position.paragraph as usize;
        let path = legacy_cell_path(&position.cell_path);
        let properties = properties.to_string();
        self.edit_transaction(revision, |core| {
            if path.is_empty() {
                core.apply_para_format_native(section, paragraph, &properties)?;
            } else {
                core.apply_para_format_in_cell_by_path(section, paragraph, &path, &properties)?;
            }
            Ok(selection)
        })
    }

    fn move_focus(
        &mut self,
        revision: u64,
        focus: NativeTextPosition,
        extend: bool,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let anchor = if extend {
            self.selection().anchor.clone()
        } else {
            focus.clone()
        };
        if extend && !anchor.cell_path.is_empty() && !same_container(&anchor, &focus) {
            return self.set_selection(revision, self.selection().clone());
        }
        self.set_selection(revision, NativeTextSelection { anchor, focus })
    }

    fn command_text(&self, position: &NativeTextPosition) -> Result<&str, NativeHostError> {
        Ok(&self
            .session()
            .document()
            .native_text_paragraph(position)?
            .text)
    }

    fn select_all(&mut self, revision: u64) -> Result<NativeEditOutcome, NativeHostError> {
        let mut start = self.selection().focus.clone();
        let mut end = start.clone();
        end.inline_affinity = 0;
        start.scalar_offset = 0;
        start.inline_affinity = 0;
        if start.cell_path.is_empty() {
            start.paragraph = 0;
            let paragraphs =
                &self.session().document().document().sections[start.section as usize].paragraphs;
            end.paragraph = u32::try_from(paragraphs.len() - 1).map_err(|_| {
                NativeHostError::LimitExceeded("paragraph address range exhausted".into())
            })?;
            end.scalar_offset = 0;
            end.inline_affinity = 0;
        } else if self.session().document().native_is_story_text(&start) {
            // A header, footer or note is one text of its own, like the body.
            let last = self
                .session()
                .document()
                .native_text_container(&start)?
                .len()
                - 1;
            start.set_leaf_paragraph(0);
            start.scalar_offset = self.session().document().native_story_text_start(&start);
            end.set_leaf_paragraph(u32::try_from(last).map_err(|_| {
                NativeHostError::LimitExceeded("paragraph address range exhausted".into())
            })?);
        }
        end.scalar_offset = scalar_len(self.command_text(&end)?)?;
        end.inline_affinity = self.session().document().native_inline_slots(&end)?;
        self.set_selection(
            revision,
            NativeTextSelection {
                anchor: start,
                focus: end,
            },
        )
    }

    fn select_text_unit(
        &mut self,
        revision: u64,
        unit: NativeTextUnit,
        position: NativeTextPosition,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let text = self.command_text(&position)?;
        scalar_len(text)?;
        let offset = position.scalar_offset;
        let (start, segment) = match unit {
            NativeTextUnit::Word => text_segment_at(text.split_word_bounds(), offset),
            NativeTextUnit::Sentence => text_segment_at(text.split_sentence_bounds(), offset),
        };
        let mut clusters = segment.grapheme_indices(true);
        let is_content = |&(_, cluster): &(usize, &str)| !cluster.chars().all(char::is_whitespace);
        let (from, to) = if let Some((first, cluster)) = clusters.find(is_content) {
            let end = clusters
                .rfind(is_content)
                .map_or(first + cluster.len(), |(last, cluster)| {
                    last + cluster.len()
                });
            let from = start + segment[..first].chars().count() as u32;
            (from, from + segment[first..end].chars().count() as u32)
        } else {
            (offset, offset)
        };
        let anchor = NativeTextPosition {
            scalar_offset: from,
            inline_affinity: 0,
            ..position.clone()
        };
        let focus = NativeTextPosition {
            scalar_offset: to,
            inline_affinity: 0,
            ..position
        };
        self.set_selection(revision, NativeTextSelection { anchor, focus })
    }

    pub(super) fn horizontal_target(
        &self,
        backward: bool,
        extend: bool,
    ) -> Result<NativeTextPosition, NativeHostError> {
        let (start, end) = self.selection().ordered();
        if !extend && start != end {
            return Ok(if backward { start } else { end }.clone());
        }
        let mut target = self.selection().focus.clone();
        let slots = self.session().document().native_inline_slots(&target)?;
        if backward && target.inline_affinity > 0 {
            target.inline_affinity -= 1;
            return Ok(target);
        }
        if !backward && target.inline_affinity < slots {
            target.inline_affinity += 1;
            return Ok(target);
        }
        let text = self.command_text(&target)?;
        let length = scalar_len(text)?;
        let paragraph = target.leaf_paragraph();
        if backward && target.scalar_offset == 0 {
            if paragraph > 0 {
                target.set_leaf_paragraph(paragraph - 1);
                target.inline_affinity = 0;
                target.scalar_offset = scalar_len(self.command_text(&target)?)?;
                target.inline_affinity = self.session().document().native_inline_slots(&target)?;
            }
        } else if !backward && target.scalar_offset == length {
            let count = self
                .session()
                .document()
                .native_text_container(&target)?
                .len();
            if (paragraph as usize) + 1 < count {
                let next = paragraph.checked_add(1).ok_or_else(|| {
                    NativeHostError::LimitExceeded("paragraph address range exhausted".into())
                })?;
                target.set_leaf_paragraph(next);
                target.scalar_offset = 0;
                target.inline_affinity = 0;
            }
        } else {
            let (from, to) = grapheme_span(text, target.scalar_offset, backward);
            target.scalar_offset = if backward { from } else { to };
            target.inline_affinity = 0;
            if backward {
                target.inline_affinity = self.session().document().native_inline_slots(&target)?;
            }
        }
        Ok(target)
    }

    pub(super) fn delete_grapheme(
        &mut self,
        revision: u64,
        backward: bool,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        if self.selection().anchor != self.selection().focus {
            return self.replace_selection(revision, "");
        }
        let focus = self.selection().focus.clone();
        let slots = self.session().document().native_inline_slots(&focus)?;
        if (backward && focus.inline_affinity > 0) || (!backward && focus.inline_affinity < slots) {
            let mut edge = focus.clone();
            if backward {
                edge.inline_affinity -= 1;
            } else {
                edge.inline_affinity += 1;
            }
            return self.replace_range(
                revision,
                &NativeTextSelection {
                    anchor: focus,
                    focus: edge,
                },
                "",
            );
        }
        let text = self.command_text(&focus)?;
        let length = scalar_len(text)?;
        if backward
            && focus.scalar_offset > 0
            && focus.scalar_offset <= self.session().document().native_story_text_start(&focus)
        {
            return self.set_selection(revision, self.selection().clone());
        }
        if backward && focus.scalar_offset == 0 {
            return if focus.cell_path.is_empty() {
                self.join_at(revision, focus.paragraph)
            } else {
                self.join_previous_cell_paragraph(revision)
            };
        }
        if !backward && focus.scalar_offset == length {
            if self.session().document().native_is_story_text(&focus) {
                return self.join_next_story_paragraph(revision, focus);
            }
            let count = self.session().document().document().sections[focus.section as usize]
                .paragraphs
                .len();
            if !focus.cell_path.is_empty() || (focus.paragraph as usize) + 1 == count {
                return self.set_selection(revision, self.selection().clone());
            }
            let next = focus.paragraph.checked_add(1).ok_or_else(|| {
                NativeHostError::LimitExceeded("paragraph address range exhausted".into())
            })?;
            return self.join_at(revision, next);
        }
        // A scalar caret supplied inside a grapheme deletes the entire containing
        // grapheme, never an orphan combining mark or half of an emoji sequence.
        let (from, to) = grapheme_span(text, focus.scalar_offset, backward);
        let mut anchor = focus.clone();
        anchor.scalar_offset = from;
        if from != focus.scalar_offset {
            anchor.inline_affinity = 0;
            anchor.inline_affinity = self.session().document().native_inline_slots(&anchor)?;
        }
        let mut focus = focus;
        focus.scalar_offset = to;
        if to != anchor.scalar_offset {
            focus.inline_affinity = 0;
        }
        self.replace_range(revision, &NativeTextSelection { anchor, focus }, "")
    }

    fn insert_equation(
        &mut self,
        revision: u64,
        script: String,
        font_size: Option<u32>,
        color: Option<u32>,
        inline: bool,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let script = normalize_equation_script(script)?;
        let font_size = font_size.unwrap_or(DEFAULT_EQUATION_FONT_SIZE);
        validate_equation_font_size(font_size)?;
        let color = color.unwrap_or_default();
        if color > 0x00ff_ffff {
            return Err(NativeHostError::InvalidArgument(
                "equation color must be a 24-bit COLORREF".into(),
            ));
        }

        self.require_body_selection("insertEquation")?;
        if inline {
            let caret = self.object_insertion_caret("insertEquation")?;
            let offset = self.session().document().native_layout_offset(&caret)?;
            let mut after = caret.clone();
            after.inline_affinity += 1;
            return self.edit_explicit_ranges_transaction(revision, |core| {
                core.insert_equation_native(
                    caret.section as usize,
                    caret.paragraph as usize,
                    offset,
                    &script,
                    font_size,
                    color,
                )?;
                Ok(NativeTextSelection {
                    anchor: after.clone(),
                    focus: after,
                })
            });
        }
        self.insert_display_object(revision, "insertEquation", |core, position| {
            core.insert_equation_native(
                position.section as usize,
                position.paragraph as usize,
                0,
                &script,
                font_size,
                color,
            )?;
            Ok(())
        })
    }

    fn insert_shape(
        &mut self,
        revision: u64,
        shape: NativeSimpleShape,
        width: u32,
        height: u32,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let allowed = MIN_SHAPE_SIZE..=MAX_SHAPE_SIZE;
        if !allowed.contains(&width) || !allowed.contains(&height) {
            return Err(NativeHostError::InvalidArgument(format!(
                "shape dimensions must be {MIN_SHAPE_SIZE}..={MAX_SHAPE_SIZE} HWPUNIT"
            )));
        }
        self.require_body_selection("insertShape")?;
        self.insert_object_paragraph(revision, "insertShape", |core, position| {
            let created = core.create_shape_control_native(
                position.section as usize,
                position.paragraph as usize,
                0,
                width,
                height,
                0,
                0,
                true,
                "InFrontOfText",
                shape.core_name(),
                false,
                false,
                &shape.points(width, height),
            )?;
            if shape != NativeSimpleShape::TextBox {
                return Ok(None);
            }
            // 글상자는 글을 쓰려고 넣으므로 커서를 그 안에 둔다.
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Created {
                control_idx: u32,
            }
            let created: Created = serde_json::from_str(&created)
                .map_err(|error| HwpError::RenderError(error.to_string()))?;
            let mut inside = position.clone();
            inside.cell_path.push(NativeCellPathEntry {
                control: created.control_idx,
                cell: 0,
                paragraph: 0,
            });
            Ok(Some(inside))
        })
    }

    fn object_insertion_caret(&self, command: &str) -> Result<NativeTextPosition, NativeHostError> {
        let selection = self.selection();
        if selection.anchor != selection.focus {
            return Err(NativeHostError::InvalidArgument(format!(
                "{command} requires a collapsed caret"
            )));
        }

        let core = self.session().document();
        Self::check_editable_text_span(core, selection)?;
        let caret = selection.focus.clone();
        let paragraph = core.native_text_paragraph(&caret)?;
        if !paragraph.field_ranges.is_empty() || !paragraph.orphan_field_ends.is_empty() {
            return Err(NativeHostError::Unsupported(format!(
                "{command} cannot split a paragraph with field boundaries"
            )));
        }
        let text = &paragraph.text;
        if caret.scalar_offset < scalar_len(text)?
            && grapheme_span(text, caret.scalar_offset, false).0 != caret.scalar_offset
        {
            return Err(NativeHostError::InvalidArgument(format!(
                "{command} requires a grapheme boundary"
            )));
        }
        Ok(caret)
    }

    pub(super) fn insert_display_object(
        &mut self,
        revision: u64,
        command: &str,
        insert: impl FnOnce(&mut DocumentCore, &NativeTextPosition) -> Result<(), HwpError>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.insert_object_paragraph(revision, command, |core, position| {
            insert(core, position).map(|()| None)
        })
    }

    /// 개체만 든 문단을 넣는다. `insert`가 자리를 돌려주면 그곳에, 아니면 개체 뒤에 커서를 둔다.
    fn insert_object_paragraph(
        &mut self,
        revision: u64,
        command: &str,
        insert: impl FnOnce(
            &mut DocumentCore,
            &NativeTextPosition,
        ) -> Result<Option<NativeTextPosition>, HwpError>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let caret = self.object_insertion_caret(command)?;
        let paragraphs_added =
            1 + u32::from(self.session().document().native_layout_offset(&caret)? != 0);
        let after_paragraph = caret
            .leaf_paragraph()
            .checked_add(paragraphs_added)
            .ok_or_else(|| {
                NativeHostError::LimitExceeded("paragraph address range exhausted".into())
            })?;
        let mut object = caret.clone();
        object.set_leaf_paragraph(after_paragraph - 1);
        object.scalar_offset = 0;
        object.inline_affinity = 0;
        let mut after = object.clone();
        after.set_leaf_paragraph(after_paragraph);
        self.edit_explicit_ranges_transaction(revision, |core| {
            // The addressable caret continues in the text tail after the object.
            split_at_position(core, &caret)?;
            if caret.leaf_paragraph() != object.leaf_paragraph() {
                split_at_position(core, &object)?;
            }
            let caret = insert(core, &object)?.unwrap_or(after);
            Ok(NativeTextSelection {
                anchor: caret.clone(),
                focus: caret,
            })
        })
    }

    fn delete_body_paragraph(
        &mut self,
        revision: u64,
        selection: &NativeTextSelection,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        Self::validate_selection(self.session().document(), selection)?;
        let (start, end) = selection.ordered();
        if start.section != end.section
            || start.paragraph != end.paragraph
            || !start.cell_path.is_empty()
            || !end.cell_path.is_empty()
            || start.scalar_offset != 0
        {
            return Err(NativeHostError::InvalidArgument(
                "expected a complete body paragraph".into(),
            ));
        }
        let s = start.section as usize;
        let p = start.paragraph as usize;
        let paragraphs = &self.session().document().document().sections[s].paragraphs;
        let item = &paragraphs[p];
        if end.scalar_offset as usize != item.text.chars().count() || paragraphs.len() <= 1 {
            return Err(NativeHostError::InvalidArgument(
                "expected a complete paragraph in a section with at least two paragraphs".into(),
            ));
        }
        // A section definition, table, footnote or header/footer belongs to its paragraph.
        // The scalar replacement adapter checks inline controls and preserves their structures.
        Self::check_editable_text_span(self.session().document(), selection)?;
        if !item.controls.is_empty()
            || !item.field_ranges.is_empty()
            || !item.orphan_field_ends.is_empty()
        {
            return self.replace_range(revision, selection, "");
        }
        let survivor = p.min(paragraphs.len() - 2);
        let mut caret = start.clone();
        caret.paragraph = survivor as u32;
        self.edit_explicit_ranges_transaction(revision, move |core| {
            core.delete_paragraph_native(s, p)?;
            Ok(NativeTextSelection {
                anchor: caret.clone(),
                focus: caret,
            })
        })
    }

    fn split_selection(&mut self, revision: u64) -> Result<NativeEditOutcome, NativeHostError> {
        let selection = self.selection().clone();
        if !selection.focus.cell_path.is_empty() {
            return self.split_cell_selection(revision, selection);
        }
        let (start, end) = selection.ordered();
        let mut after = start.clone();
        after.paragraph = after.paragraph.checked_add(1).ok_or_else(|| {
            NativeHostError::LimitExceeded("paragraph address range exhausted".into())
        })?;
        after.scalar_offset = 0;
        after.inline_affinity = 0;
        self.edit_transaction(revision, |core| {
            if start != end {
                Self::apply_replacement(core, &selection, "")?;
            }
            split_at_position(core, start)?;
            Ok(NativeTextSelection {
                anchor: after.clone(),
                focus: after,
            })
        })
    }

    fn join_at(
        &mut self,
        revision: u64,
        paragraph: u32,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        if paragraph == 0 {
            return self.set_selection(revision, self.selection().clone());
        }
        let mut next = self.selection().focus.clone();
        next.paragraph = paragraph;
        next.scalar_offset = 0;
        next.inline_affinity = 0;
        let mut previous = next.clone();
        previous.paragraph -= 1;
        previous.scalar_offset = scalar_len(self.command_text(&previous)?)?;
        previous.inline_affinity = 0;
        previous.inline_affinity = self.session().document().native_inline_slots(&previous)?;
        let span = NativeTextSelection {
            anchor: previous.clone(),
            focus: next.clone(),
        };
        Self::validate_selection(self.session().document(), &span)?;
        self.edit_transaction(revision, |core| {
            core.merge_paragraph_native(next.section as usize, paragraph as usize)?;
            Ok(NativeTextSelection {
                anchor: previous.clone(),
                focus: previous,
            })
        })
    }
}

fn split_at_position(
    core: &mut DocumentCore,
    position: &NativeTextPosition,
) -> Result<(), NativeHostError> {
    let section = position.section as usize;
    let paragraph = position.paragraph as usize;
    let offset = core.native_layout_offset(position)?;
    if position.cell_path.is_empty() {
        core.split_paragraph_native(section, paragraph, offset, None)?;
    } else {
        core.split_paragraph_in_cell_by_path(
            section,
            paragraph,
            &legacy_cell_path(&position.cell_path),
            offset,
            None,
        )?;
    }
    Ok(())
}

fn validate_character_formatting(
    formatting: &mut NativeCharacterFormatting,
) -> Result<(), NativeHostError> {
    if formatting.is_empty() {
        return Err(NativeHostError::InvalidArgument(
            "formatCharacters requires at least one character property".into(),
        ));
    }
    // The model stores its base size as HWPUNIT, with 100 units per point
    // and an upper bound of 4096 points.
    if formatting
        .font_size
        .is_some_and(|size| !(1..=409_600).contains(&size))
    {
        return Err(NativeHostError::InvalidArgument(
            "fontSize must be within 1..=409600 HWPUNIT".into(),
        ));
    }
    if let Some(name) = &mut formatting.font_name {
        normalize_font_name(name)?;
    }
    if let Some(slots) = &mut formatting.font_slot_names {
        if slots.iter().all(Option::is_none) {
            return Err(NativeHostError::InvalidArgument(
                "fontSlotNames must name at least one font".into(),
            ));
        }
        for name in slots.iter_mut().flatten() {
            normalize_font_name(name)?;
        }
    }
    if let Some(slots) = &formatting.metric_slots {
        if slots
            .iter()
            .all(|slot| *slot == CharacterMetricChanges::default())
            || slots.iter().any(|slot| {
                slot.ratio.is_some_and(|value| !(50..=200).contains(&value))
                    || slot
                        .spacing
                        .is_some_and(|value| !(-50..=50).contains(&value))
                    || slot
                        .relative_size
                        .is_some_and(|value| !(10..=250).contains(&value))
                    || slot
                        .offset
                        .is_some_and(|value| !(-100..=100).contains(&value))
            })
        {
            return Err(NativeHostError::InvalidArgument(
                "metricSlots requires a valid ratio, spacing, relative size or offset".into(),
            ));
        }
    }
    for (value, property) in [
        (&mut formatting.text_color, "textColor"),
        (&mut formatting.shade_color, "shadeColor"),
    ] {
        if let Some(value) = value {
            if !value.bytes().skip(1).all(|byte| byte.is_ascii_hexdigit())
                || css_color_to_bgr(value).is_none()
            {
                return Err(NativeHostError::InvalidArgument(format!(
                    "{property} must be #RRGGBB"
                )));
            }
            value.make_ascii_lowercase();
        }
    }
    Ok(())
}

/// At a normal run boundary typing inherits the preceding character. At a
/// hyperlink end it uses the restored shape after FIELD_END, including when
/// there is no following scalar. At an adjacent FIELD_BEGIN the run at the
/// insertion point moves with the next link (Paragraph::insert_text_at_caret).
fn caret_char_shape_id(para: &Paragraph, position: &NativeTextPosition) -> u32 {
    use crate::model::control::{Control, FieldType, CTRL_CHAR_CODE_UNITS};

    let offset = position.scalar_offset as usize;
    let preceding = || para.char_shape_id_at(offset.saturating_sub(1)).unwrap_or(0);
    if offset == 0 || position.inline_affinity != 0 {
        return preceding();
    }

    // Only interpret a single closing link and an optional opening link.
    // Other fields and inline slots can have their own boundary rules.
    let mut closes = false;
    let mut opens = false;
    for range in &para.field_ranges {
        let start = range.start_char_idx == offset;
        let end = range.end_char_idx == offset;
        if !start && !end {
            continue;
        }
        if range.start_char_idx >= range.end_char_idx
            || (start && opens)
            || (end && closes)
            || !matches!(para.controls.get(range.control_idx),
                Some(Control::Field(field)) if field.field_type == FieldType::Hyperlink)
        {
            return preceding();
        }
        opens |= start;
        closes |= end;
    }
    if !closes
        || para
            .orphan_field_ends
            .iter()
            .any(|end| end.char_idx == offset)
    {
        return preceding();
    }

    let Some((&previous, ch)) = para
        .char_offsets
        .get(offset - 1)
        .zip(para.text.chars().nth(offset - 1))
    else {
        return preceding();
    };
    let Some(after_end) =
        previous.checked_add(Paragraph::char_stream_len(ch) + CTRL_CHAR_CODE_UNITS)
    else {
        return preceding();
    };
    let next = para.char_offsets.get(offset).copied();
    if opens {
        if next.is_none() || next != after_end.checked_add(CTRL_CHAR_CODE_UNITS) {
            return preceding();
        }
    } else if next.is_some_and(|pos| pos != after_end) {
        return preceding();
    }
    para.char_shapes
        .iter()
        .rev()
        .find(|shape| shape.start_pos < after_end || (!opens && shape.start_pos == after_end))
        .map_or_else(preceding, |shape| shape.char_shape_id)
}

fn shape_formatting(
    doc_info: &DocInfo,
    paragraph: &Paragraph,
    ids: impl IntoIterator<Item = u32>,
) -> Result<NativeSelectionFormatting, NativeHostError> {
    let shape_for = |id: u32| {
        doc_info.char_shapes.get(id as usize).ok_or_else(|| {
            NativeHostError::InvalidArgument("unknown character shape in selection".into())
        })
    };
    let font_name = |shape: &CharShape, language: usize| {
        doc_info
            .font_faces
            .get(language)
            .and_then(|fonts| fonts.get(shape.font_ids[language] as usize))
            .map(|font| font.name.as_str())
    };
    let mut ids = ids.into_iter();
    let first = ids
        .next()
        .ok_or_else(|| NativeHostError::InvalidArgument("invalid character format range".into()))?;
    let first = shape_for(first)?;
    let mut bold = NativeFormattingValue::Uniform(first.bold);
    let mut italic = NativeFormattingValue::Uniform(first.italic);
    let mut underline = NativeFormattingValue::Uniform(first.underline_type != UnderlineType::None);
    let mut strikethrough = NativeFormattingValue::Uniform(first.strikethrough);
    let mut font_size = NativeFormattingValue::Uniform(first.base_size);
    let mut font_names =
        std::array::from_fn(|language| NativeFormattingValue::Uniform(font_name(first, language)));
    let mut metrics =
        std::array::from_fn(|language| NativeCharacterMetricsValue::from_shape(first, language));
    let mut text_color = NativeFormattingValue::Uniform(opaque_rgb(first.text_color));
    let mut shade_color = NativeFormattingValue::Uniform(highlight_color(first.shade_color));
    for id in ids {
        let shape = shape_for(id)?;
        bold.include(shape.bold);
        italic.include(shape.italic);
        underline.include(shape.underline_type != UnderlineType::None);
        strikethrough.include(shape.strikethrough);
        font_size.include(shape.base_size);
        for (language, name) in font_names.iter_mut().enumerate() {
            name.include(font_name(shape, language));
            metrics[language].include(shape, language);
        }
        text_color.include(opaque_rgb(shape.text_color));
        shade_color.include(highlight_color(shape.shade_color));
    }
    let alignment = doc_info
        .para_shapes
        .get(paragraph.para_shape_id as usize)
        .ok_or_else(|| {
            NativeHostError::InvalidArgument("unknown paragraph shape in selection".into())
        })?
        .alignment
        .into();
    Ok(NativeSelectionFormatting {
        bold,
        italic,
        underline,
        strikethrough,
        font_size,
        metrics,
        font_names: font_names.map(|name| match name {
            NativeFormattingValue::Uniform(name) => {
                NativeFormattingValue::Uniform(name.map(str::to_owned))
            }
            NativeFormattingValue::Mixed => NativeFormattingValue::Mixed,
        }),
        paragraph_style_name: doc_info
            .styles
            .get(paragraph.style_id as usize)
            .map(|style| {
                if style.local_name.trim().is_empty() {
                    style.english_name.clone()
                } else {
                    style.local_name.clone()
                }
            }),
        text_color: match text_color {
            NativeFormattingValue::Uniform(color) => {
                NativeFormattingValue::Uniform(color.map(color_ref_to_css))
            }
            NativeFormattingValue::Mixed => NativeFormattingValue::Mixed,
        },
        shade_color: match shade_color {
            NativeFormattingValue::Uniform(color) => {
                NativeFormattingValue::Uniform(color.map(color_ref_to_css))
            }
            NativeFormattingValue::Mixed => NativeFormattingValue::Mixed,
        },
        alignment,
        mixed_alignment: false,
    })
}

fn changes_character_runs(
    paragraph: &Paragraph,
    doc_info: &DocInfo,
    range: &Range<usize>,
    formatting: &NativeCharacterFormatting,
) -> Result<bool, NativeHostError> {
    let ids = if range.start == 0 && range.is_empty() && paragraph.text.is_empty() {
        vec![paragraph.char_shape_id_at(0).unwrap_or(0)]
    } else {
        paragraph.char_shape_ids_in_range(range.start, range.end)
    };
    if ids.is_empty() {
        return Err(NativeHostError::InvalidArgument(
            "invalid character format range".into(),
        ));
    }
    let requested_families: [Option<String>; 7] =
        std::array::from_fn(|language| formatting.font_at(language).map(str::to_lowercase));
    let shade_color = formatting.shade_color.as_deref().and_then(css_color_to_bgr);
    let mods = CharShapeMods {
        metric_slots: formatting.metric_slots,
        bold: formatting.bold,
        italic: formatting.italic,
        underline: formatting.underline,
        strikethrough: formatting.strikethrough,
        base_size: formatting.font_size,
        text_color: formatting.text_color.as_deref().and_then(css_color_to_bgr),
        ..Default::default()
    };
    let mut changes_style = false;
    for id in ids {
        let shape = doc_info.char_shapes.get(id as usize).ok_or_else(|| {
            NativeHostError::InvalidArgument("unknown character shape in selection".into())
        })?;
        changes_style |= mods.apply_to(shape) != *shape
            || shade_color
                .is_some_and(|color| highlight_color(shape.shade_color) != highlight_color(color))
            || requested_families
                .iter()
                .enumerate()
                .any(|(language, requested)| {
                    requested.as_ref().is_some_and(|requested| {
                        doc_info
                            .font_faces
                            .get(language)
                            .and_then(|fonts| fonts.get(shape.font_ids[language] as usize))
                            .is_none_or(|font| font.name.to_lowercase() != *requested)
                    })
                });
    }
    Ok(changes_style)
}

fn normalize_font_name(name: &mut String) -> Result<(), NativeHostError> {
    let trimmed = name.trim();
    if trimmed.is_empty() || trimmed.chars().count() > 64 || name.chars().any(char::is_control) {
        return Err(NativeHostError::InvalidArgument(
            "font names must contain 1 to 64 non-control characters".into(),
        ));
    }
    if trimmed.len() != name.len() {
        *name = trimmed.to_owned();
    }
    Ok(())
}

fn apply_character_runs(
    core: &mut DocumentCore,
    position: &NativeTextPosition,
    range: Range<usize>,
    formatting: &NativeCharacterFormatting,
) -> Result<(), NativeHostError> {
    let properties = serde_json::to_string(formatting).map_err(|error| {
        NativeHostError::InvalidArgument(format!("invalid character formatting: {error}"))
    })?;
    apply_character_run_properties(core, position, range, &properties)
}

fn apply_character_run_properties(
    core: &mut DocumentCore,
    position: &NativeTextPosition,
    range: Range<usize>,
    properties: &str,
) -> Result<(), NativeHostError> {
    let section = position.section as usize;
    let paragraph = position.paragraph as usize;
    let path = legacy_cell_path(&position.cell_path);
    if range.is_empty() {
        let para = core.native_text_paragraph(position)?;
        if range.start != 0 || !para.text.is_empty() {
            return Ok(());
        }
        // An empty paragraph has a persisted default run for the first inserted
        // character. A scalar range alone cannot reach this run. Preserve other
        // entries, including those belonging to non-text controls.
        let base = para.char_shape_id_at(0).unwrap_or(0);
        let mut mods = crate::document_core::parse_char_shape_mods(properties);
        core.resolve_font_name_mods(&mut mods)?;
        if crate::document_core::json_has_border_keys(properties) {
            mods.border_fill_id = Some(core.create_border_fill_from_json(properties));
        }
        let id = core.document.find_or_create_char_shape(base, &mods);
        let para = if path.is_empty() {
            &mut core.document.sections[section].paragraphs[paragraph]
        } else {
            core.get_cell_paragraph_mut_by_path(section, paragraph, &path)?
        };
        if let Some(mark) = para.char_shapes.iter_mut().rfind(|r| r.start_pos == 0) {
            mark.char_shape_id = id;
        } else {
            para.char_shapes.insert(
                0,
                crate::model::paragraph::CharShapeRef {
                    start_pos: 0,
                    char_shape_id: id,
                },
            );
        }
    }
    // The regular setter invalidates the raw section and rendering and emits
    // the same change notification for both paragraph marks and visible text.
    if path.is_empty() {
        core.apply_char_format_native(section, paragraph, range.start, range.end, properties)?;
    } else {
        core.apply_char_format_in_cell_by_path(
            section,
            paragraph,
            &path,
            range.start,
            range.end,
            properties,
        )?;
    }
    Ok(())
}

pub(super) fn format_inserted_text(
    core: &mut DocumentCore,
    position: &NativeTextPosition,
    text: &str,
    formatting: &NativeTypingFormat,
) -> Result<(), NativeHostError> {
    if text.is_empty() || (formatting.effects.is_empty() && formatting.basic.is_empty()) {
        return Ok(());
    }
    let start = position.scalar_offset as usize;
    let end = start.checked_add(text.chars().count()).ok_or_else(|| {
        NativeHostError::LimitExceeded("inserted text exceeds the scalar address range".into())
    })?;
    let range = start..end;
    if !formatting.effects.is_empty() {
        return text_shape::apply_typing_effects(core, position, range, formatting);
    }
    let paragraph = core.native_text_paragraph(position)?;
    let doc_info = &core.document().doc_info;
    if changes_character_runs(paragraph, doc_info, &range, &formatting.basic)? {
        apply_character_runs(core, position, range, &formatting.basic)?;
    }
    Ok(())
}

pub(super) fn scalar_len(text: &str) -> Result<u32, NativeHostError> {
    u32::try_from(text.chars().count()).map_err(|_| {
        NativeHostError::LimitExceeded("paragraph exceeds the scalar address range".into())
    })
}

/// Find the segment at a validated scalar offset. At the leading edge of
/// whitespace, keep the preceding segment so the trailing caret on a visible
/// glyph can still select it. At paragraph end, use the last segment.
fn text_segment_at<'a>(segments: impl Iterator<Item = &'a str>, offset: u32) -> (u32, &'a str) {
    let mut start = 0;
    let mut previous = (0, "");
    for segment in segments {
        let end = start + segment.chars().count() as u32;
        if offset < end {
            if offset == start
                && segment.chars().all(char::is_whitespace)
                && !previous.1.chars().all(char::is_whitespace)
            {
                return previous;
            }
            return (start, segment);
        }
        previous = (start, segment);
        start = end;
    }
    previous
}

/// Called only after scalar_len proved that the paragraph fits the public range.
pub(super) fn grapheme_span(text: &str, offset: u32, backward: bool) -> (u32, u32) {
    let mut start = 0;
    for grapheme in text.graphemes(true) {
        let end = start + grapheme.chars().count() as u32;
        if offset < end || (backward && offset == end) {
            return (start, end);
        }
        start = end;
    }
    (start, start)
}

/// The surrounding-text window and selected-text cap share this scalar limit.
pub const NATIVE_IME_CONTEXT_SCALARS: usize = 4096;

/// Bounded surrounding text for an OS adapter. Cursor/anchor are scalar offsets
/// inside `text`; the OS adapter converts them to UTF-16 where required.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativeImeContext {
    pub text: String,
    pub cursor_scalar: u32,
    pub anchor_scalar: Option<u32>,
    pub selected_text: String,
    pub absolute_start_scalar: u32,
    /// The first surrounding-text boundary may follow an inline object. The
    /// context stops at objects so UTF-16 IME deltas cannot consume their slots.
    #[serde(default)]
    pub start_inline_affinity: u32,
    pub position: NativeTextPosition,
    pub text_truncated: bool,
    pub selection_truncated: bool,
}

impl NativeEditor {
    /// Query also during preedit; never move selection or mutate the document.
    pub fn ime_context(&self, expected_revision: u64) -> Result<NativeImeContext, NativeHostError> {
        self.session().check_revision(expected_revision)?;
        let selection = self.selection();
        Self::validate_selection(self.session().document(), selection)?;
        let core = self.session().document();
        let focus = &selection.focus;
        if !focus.cell_path.is_empty() {
            Self::check_editable_text_span(core, selection)?;
        }
        let paragraph = core.native_text_paragraph(focus)?;
        let length = paragraph.text.chars().count();
        let logical = core.native_layout_offset(focus)?;
        let slots: Vec<usize> = paragraph
            .controls
            .iter()
            .zip(paragraph.logical_control_positions())
            .filter_map(|(control, slot)| control.is_logical_inline().then_some(slot))
            .collect();
        let left_logical = slots
            .iter()
            .filter(|&&slot| slot < logical)
            .max()
            .map_or(0, |slot| slot + 1);
        let right_logical = slots
            .iter()
            .filter(|&&slot| slot >= logical)
            .min()
            .copied()
            .unwrap_or_else(|| crate::document_core::helpers::logical_paragraph_length(paragraph));
        let left = crate::document_core::helpers::logical_to_text_offset(paragraph, left_logical).0;
        let right =
            crate::document_core::helpers::logical_to_text_offset(paragraph, right_logical).0;
        let start =
            left.max((focus.scalar_offset as usize).saturating_sub(NATIVE_IME_CONTEXT_SCALARS / 2));
        let end = length
            .min(right)
            .min(start.saturating_add(NATIVE_IME_CONTEXT_SCALARS));
        let start_inline_affinity = if start == left {
            left_logical.saturating_sub(crate::document_core::helpers::text_to_logical_offset(
                paragraph, left,
            )) as u32
        } else {
            0
        };
        let text = paragraph
            .text
            .chars()
            .skip(start)
            .take(end - start)
            .collect();
        let anchor = &selection.anchor;
        let anchor_scalar = (anchor.leaf_paragraph() == focus.leaf_paragraph()
            && (anchor.scalar_offset as usize) >= start
            && (anchor.scalar_offset as usize) <= end
            && core
                .native_layout_offset(anchor)
                .is_ok_and(|offset| (left_logical..=right_logical).contains(&offset)))
        .then(|| anchor.scalar_offset - start as u32);
        let (from, to) = selection.ordered();
        let paragraphs = core.native_text_container(from)?;
        let first = from.leaf_paragraph() as usize;
        let last = to.leaf_paragraph() as usize;
        let mut selected = String::new();
        let mut count = 0usize;
        let mut truncated = false;
        'paragraphs: for (index, paragraph) in
            paragraphs.iter().enumerate().take(last + 1).skip(first)
        {
            if index > first {
                if count == NATIVE_IME_CONTEXT_SCALARS {
                    truncated = true;
                    break;
                }
                selected.push('\n');
                count += 1;
            }
            let left = if index == first {
                from.scalar_offset as usize
            } else {
                0
            };
            let count_in_paragraph = if index == last {
                to.scalar_offset as usize - left
            } else {
                usize::MAX
            };
            for ch in paragraph.text.chars().skip(left).take(count_in_paragraph) {
                if count == NATIVE_IME_CONTEXT_SCALARS {
                    truncated = true;
                    break 'paragraphs;
                }
                selected.push(ch);
                count += 1;
            }
        }
        Ok(NativeImeContext {
            text,
            cursor_scalar: focus.scalar_offset - start as u32,
            anchor_scalar,
            selected_text: selected,
            absolute_start_scalar: start as u32,
            start_inline_affinity,
            position: focus.clone(),
            text_truncated: start > 0 || end < length,
            selection_truncated: truncated || anchor_scalar.is_none(),
        })
    }
}
