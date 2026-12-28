//! Ordered body blocks appended on an explicit new page, with one edit history entry.
use super::{addressed_table, cell_appearance::with_batch, NativeEditOutcome, NativeEditor};
use crate::document_core::native_interaction::{
    NativeCellPathEntry, NativeTextPosition, NativeTextSelection, NATIVE_CELL_PATH_MAX_DEPTH,
};
use crate::model::{control::Control, paragraph::Paragraph, table::Table};
use crate::native_host::{paragraph_style::named_paragraph_style, NativeHostError};
use crate::DocumentCore;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::io::{self, Write};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePageCellChange {
    pub row: u16,
    pub column: u16,
    pub text: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativePageBlock {
    Paragraph {
        text: String,
        style: Option<String>,
    },
    Table {
        columns: u16,
        cells: Vec<String>,
    },
    CloneTable {
        table: u32,
        #[serde(default)]
        changes: Vec<NativePageCellChange>,
    },
}

fn invalid(reason: &str) -> NativeHostError {
    NativeHostError::InvalidArgument(reason.into())
}

pub(crate) fn request_bytes(blocks: &Vec<NativePageBlock>) -> Result<usize, NativeHostError> {
    if blocks.is_empty() || blocks.len() > 128 {
        return Err(invalid("provide 1..128 ordered page blocks"));
    }
    let mut bytes = blocks
        .capacity()
        .saturating_mul(std::mem::size_of::<NativePageBlock>());
    for block in blocks {
        match block {
            NativePageBlock::Paragraph { text, style } => {
                if text.chars().any(char::is_control)
                    || style
                        .as_ref()
                        .is_some_and(|s| s.is_empty() || s.len() > 300)
                {
                    return Err(invalid("invalid paragraph text or style"));
                }
                bytes = bytes
                    .saturating_add(text.capacity())
                    .saturating_add(style.as_ref().map_or(0, String::capacity));
            }
            NativePageBlock::Table { columns, cells } => {
                if !(1..=20).contains(columns)
                    || cells.is_empty()
                    || cells.len() > 400
                    || cells.len() % usize::from(*columns) != 0
                {
                    return Err(invalid(
                        "table requires complete rows with 1–20 columns and at most 400 cells",
                    ));
                }
                bytes = bytes.saturating_add(
                    cells
                        .capacity()
                        .saturating_mul(std::mem::size_of::<String>()),
                );
                for t in cells {
                    check_cell(t)?;
                    bytes = bytes.saturating_add(t.capacity());
                }
            }
            NativePageBlock::CloneTable { table, changes } => {
                if *table == 0 || changes.len() > 400 {
                    return Err(invalid("invalid source table or cell count"));
                }
                bytes = bytes.saturating_add(
                    changes
                        .capacity()
                        .saturating_mul(std::mem::size_of::<NativePageCellChange>()),
                );
                let mut seen = std::collections::HashSet::new();
                for c in changes {
                    check_cell(&c.text)?;
                    if c.row == 0 || c.column == 0 || !seen.insert((c.row, c.column)) {
                        return Err(invalid(
                            "each replacement must use a distinct one-based cell coordinate",
                        ));
                    }
                    bytes = bytes.saturating_add(c.text.capacity());
                }
            }
        }
    }
    if bytes > 256 * 1024 {
        return Err(NativeHostError::LimitExceeded(
            "page authoring request exceeds 256 KiB".into(),
        ));
    }
    Ok(bytes)
}

fn check_cell(t: &str) -> Result<(), NativeHostError> {
    if t.chars().count() > 2000
        || t.chars()
            .any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}'))
    {
        return Err(invalid(
            "cell text must be a single line of at most 2000 characters",
        ));
    }
    Ok(())
}

// Visit each table once in document order. A cell address at its first cell also identifies the owning control.
fn visit_tables<'a>(
    core: &'a DocumentCore,
    mut visit: impl FnMut(u32, &'a Table, &NativeTextPosition) -> bool,
) {
    fn paragraph<'a>(
        p: &'a Paragraph,
        pos: &mut NativeTextPosition,
        index: &mut u32,
        f: &mut impl FnMut(u32, &'a Table, &NativeTextPosition) -> bool,
    ) -> bool {
        if pos.cell_path.len() >= NATIVE_CELL_PATH_MAX_DEPTH {
            return true;
        }
        for (ci, control) in p.controls.iter().enumerate() {
            let Control::Table(t) = control else { continue };
            pos.cell_path.push(NativeCellPathEntry {
                control: ci as u32,
                cell: 0,
                paragraph: 0,
            });
            *index += 1;
            if !f(*index, t, pos) {
                return false;
            }
            for (cell_idx, cell) in t.cells.iter().enumerate() {
                for (pi, child) in cell.paragraphs.iter().enumerate() {
                    let leaf = pos.cell_path.last_mut().unwrap();
                    leaf.cell = cell_idx as u32;
                    leaf.paragraph = pi as u32;
                    if !paragraph(child, pos, index, f) {
                        return false;
                    }
                }
            }
            pos.cell_path.pop();
        }
        true
    }
    let mut n = 0;
    for (s, sec) in core.document().sections.iter().enumerate() {
        for (i, p) in sec.paragraphs.iter().enumerate() {
            let mut pos = NativeTextPosition {
                section: s as u32,
                paragraph: i as u32,
                scalar_offset: 0,
                cell_path: vec![],
                inline_affinity: 0,
            };
            if !paragraph(p, &mut pos, &mut n, &mut visit) {
                return;
            }
        }
    }
}

fn find_table(
    core: &DocumentCore,
    number: u32,
) -> Result<(NativeTextPosition, &Table), NativeHostError> {
    if number == 0 {
        return Err(invalid("table numbers start at 1"));
    }
    let mut found = None;
    visit_tables(core, |n, t, p| {
        if n == number {
            found = Some((p.clone(), t));
            false
        } else {
            true
        }
    });
    found.ok_or_else(|| invalid("the source table number is outside the observed document"))
}

pub(crate) fn list_tables(core: &DocumentCore, from: usize) -> Result<Value, NativeHostError> {
    let mut count = 0;
    let mut tables = Vec::new();
    let mut next = None;
    visit_tables(core, |n, t, p| {
        count = n as usize;
        if count <= from {
            return true;
        }
        if tables.len() == 50 {
            next = Some(count - 1);
            return false;
        }
        tables.push(json!({"table":n,"section":p.section,"paragraph":p.paragraph,"depth":p.cell_path.len(),"rows":t.row_count,"columns":t.col_count,"physicalCells":t.cells.len(),"preview":t.cells.iter().flat_map(|c| &c.paragraphs).find(|p| !p.text.trim().is_empty()).map(|p|p.text.chars().take(100).collect::<String>())}));
        true
    });
    if from > count {
        return Err(invalid("table list offset out of range"));
    }
    Ok(json!({"tables":tables,"nextFrom":next,"truncated":next.is_some()}))
}

pub(crate) fn table_structure(
    core: &DocumentCore,
    number: u32,
    from: usize,
) -> Result<Value, NativeHostError> {
    let (_, t) = find_table(core, number)?;
    if from > t.cells.len() {
        return Err(invalid("cell list offset out of range"));
    }
    let cells:Vec<_>=t.cells.iter().skip(from).take(32).map(|c|{
       let preview=c.paragraphs.first().map(|p|&p.text[..]).unwrap_or("");
       json!({"row":u32::from(c.row)+1,"column":u32::from(c.col)+1,"rowSpan":c.row_span,"columnSpan":c.col_span,"widthHwp":c.width,"heightHwp":c.height,"paragraphCount":c.paragraphs.len(),"firstParagraphText":preview.chars().take(256).collect::<String>(),"textTruncated":preview.chars().nth(256).is_some(),"protected":c.cell_protect()})
    }).collect();
    let next = (from + cells.len() < t.cells.len()).then_some(from + cells.len());
    Ok(
        json!({"table":number,"rows":t.row_count,"columns":t.col_count,"physicalCells":t.cells.len(),"cells":cells,"nextFrom":next,"truncated":next.is_some()}),
    )
}

// Bound the amount of original model data copied, even when cells contain nested controls.
struct CopyBudget(usize);
impl Write for CopyBudget {
    fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
        self.0 = self.0.checked_sub(bytes.len()).ok_or_else(|| {
            io::Error::other("copied table content exceeds page authoring budget")
        })?;
        Ok(bytes.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

impl NativeEditor {
    pub(super) fn append_page(
        &mut self,
        revision: u64,
        blocks: &Vec<NativePageBlock>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        request_bytes(blocks)?;
        let core = self.session().document();
        let section = core
            .document()
            .sections
            .iter()
            .rposition(|s| !s.paragraphs.is_empty())
            .ok_or_else(|| invalid("document has no body boundary"))?;
        let start = core.document().sections[section].paragraphs.len();
        let mut budget = CopyBudget(8 * 1024 * 1024);
        let mut sources = std::collections::HashMap::new();
        for b in blocks {
            if let NativePageBlock::CloneTable { table, changes } = b {
                let (pos, src) = find_table(core, *table)?;
                serde_json::to_writer(&mut budget, src)
                    .map_err(|e| NativeHostError::LimitExceeded(e.to_string()))?;
                for c in changes {
                    addressed_table::addressed_text(core, &pos, c.row - 1, c.column - 1)?;
                }
                sources.insert(*table, pos);
            }
        }
        self.edit_explicit_ranges_transaction(revision, |core| {
            let mut index = start;
            let mut caret = NativeTextPosition {
                section: section as u32,
                paragraph: start as u32,
                scalar_offset: 0,
                cell_path: vec![],
                inline_affinity: 0,
            };
            with_batch(core, |core| {
                for block in blocks {
                    if index == core.document().sections[section].paragraphs.len() {
                        core.insert_paragraph_native(section, index)?;
                    }
                    caret.paragraph = index as u32;
                    caret.scalar_offset = 0;
                    match block {
                        NativePageBlock::Paragraph { text, style } => {
                            if let Some(name) = style {
                                let (id, _) =
                                    named_paragraph_style(&core.document().doc_info, name)?;
                                core.apply_style_native(section, index, usize::from(id))?;
                            }
                            if !text.is_empty() {
                                core.insert_text_native(section, index, 0, text)?;
                            }
                            caret.scalar_offset = text.chars().count() as u32;
                        }
                        NativePageBlock::Table { columns, cells } => {
                            let first = Self::create_table_at(
                                core,
                                caret.clone(),
                                (cells.len() / usize::from(*columns)) as u16,
                                *columns,
                            )?;
                            addressed_table::populate_table(core, first, cells)?;
                            caret.paragraph += 1;
                        }
                        NativePageBlock::CloneTable { table, changes } => {
                            core.clone_table_into_body_paragraph(&sources[table], section, index)?;
                            let first = NativeTextPosition {
                                cell_path: vec![NativeCellPathEntry {
                                    control: 0,
                                    cell: 0,
                                    paragraph: 0,
                                }],
                                ..caret.clone()
                            };
                            for change in changes {
                                let (range, previous) = addressed_table::addressed_text(
                                    core,
                                    &first,
                                    change.row - 1,
                                    change.column - 1,
                                )?;
                                if previous != change.text {
                                    Self::apply_replacement(core, &range, &change.text)?;
                                }
                            }
                            caret.paragraph += 1;
                        }
                    }
                    index += 1;
                }
                core.mark_page_break_at_paragraph_start_native(section, start)?;
                Ok(())
            })?;
            Ok(NativeTextSelection {
                anchor: caret.clone(),
                focus: caret,
            })
        })
    }
}
