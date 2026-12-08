//! Read-only, revision-bound language-model views of the live document.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use super::editor::{NativeEditOutcome, NativeEditor};
use super::{NativeDocumentSession, NativeHostError};
use crate::document_core::native_interaction::{legacy_cell_path, NativeTextSelection};
use crate::renderer::render_tree::{RenderNode, RenderNodeType};

const PAGE_CHARS: usize = 12_000;
const MAX_REPORT: usize = 128 * 1024;

#[derive(Debug, Serialize, Deserialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativeAgentQuery {
    Info,
    Tables {
        #[serde(default)]
        from: usize,
    },
    TableStructure {
        table: u32,
        #[serde(default)]
        from: usize,
    },
    TextLeaf {
        position: crate::document_core::native_interaction::NativeTextPosition,
    },
    ParagraphStyles {
        position: crate::document_core::native_interaction::NativeTextPosition,
    },
    TableObjectDeletion {
        position: crate::document_core::native_interaction::NativeTextPosition,
    },
    TableCell {
        position: crate::document_core::native_interaction::NativeTextPosition,
        row: u16,
        column: u16,
    },
    Layout {
        page: u32,
    },
    Page {
        page: u32,
        #[serde(default)]
        offset: usize,
    },
    Paragraphs {
        section: usize,
        from: usize,
        count: usize,
        #[serde(default)]
        offset: usize,
    },
    Outline {
        #[serde(default)]
        from: usize,
    },
    Fields {
        #[serde(default)]
        from: usize,
    },
    Charts {
        #[serde(default)]
        from: usize,
    },
}

fn invalid(message: &str) -> NativeHostError {
    NativeHostError::InvalidArgument(message.into())
}

fn page_items(
    items: impl IntoIterator<Item = Value>,
    from: usize,
    name: &str,
) -> Result<Value, NativeHostError> {
    let mut items = items.into_iter().enumerate();
    for _ in 0..from {
        items
            .next()
            .ok_or_else(|| invalid("start index is out of range"))?;
    }
    let mut bytes = 0;
    let mut entries = Vec::new();
    for (index, entry) in items {
        let size = entry.to_string().len();
        if bytes + size > MAX_REPORT - 256 || entries.len() == 50 {
            if entries.is_empty() {
                return Err(NativeHostError::LimitExceeded(
                    "one entry exceeds the document tool response limit".into(),
                ));
            }
            return Ok(json!({(name): entries, "truncated":true,"nextFrom":index}));
        }
        entries.push(entry);
        bytes += size;
    }
    Ok(json!({(name):entries, "truncated":false}))
}

impl NativeDocumentSession {
    pub fn agent_inspect(
        &self,
        revision: u64,
        query: NativeAgentQuery,
    ) -> Result<String, NativeHostError> {
        self.check_revision(revision)?;
        let core = &self.core;
        let sections = &core.document().sections;
        let data = match query {
            NativeAgentQuery::Tables { from } => {
                super::commands::authored_page::list_tables(core, from)?
            }
            NativeAgentQuery::TableStructure { table, from } => {
                super::commands::authored_page::table_structure(core, table, from)?
            }
            NativeAgentQuery::ParagraphStyles { position } => {
                let paragraph = core.native_text_paragraph(&position)?;
                json!(
                    super::paragraph_style::NativeParagraphStyles::for_paragraph(
                        &core.document().doc_info,
                        paragraph
                    )
                )
            }
            NativeAgentQuery::TextLeaf { position } => {
                let paragraph = core.native_text_paragraph(&position)?;
                if paragraph.text.encode_utf16().count() > 32_768 {
                    return Err(NativeHostError::LimitExceeded(
                        "paragraph exceeds the agent target text limit".into(),
                    ));
                }
                let length = paragraph.text.chars().count();
                let mut start = position.clone();
                start.scalar_offset = 0;
                let mut end = position;
                end.scalar_offset = length as u32;
                let selection = NativeTextSelection {
                    anchor: start,
                    focus: end,
                };
                let editable = NativeEditor::check_editable_text_span(core, &selection).is_ok();
                json!({"text":paragraph.text,"length":length,"editable":editable})
            }
            NativeAgentQuery::Info => {
                let mut body = sections
                    .iter()
                    .enumerate()
                    .filter(|(_, s)| !s.paragraphs.is_empty());
                let first = body.next().map(
                    |(s, _)| json!({"section":s,"paragraph":0,"scalarOffset":0,"cellPath":[]}),
                );
                let last = sections.iter().enumerate().rev().find_map(|(s,section)| section.paragraphs.last().map(|p|
                    json!({"section":s,"paragraph":section.paragraphs.len()-1,"scalarOffset":p.text.chars().count(),"cellPath":[]})));
                json!({"pageCount":core.page_count(), "sectionCount":sections.len(),"firstBody":first,"lastBody":last,
                    "paragraphCounts":sections.iter().map(|s|s.paragraphs.len()).collect::<Vec<_>>() })
            }
            NativeAgentQuery::TableObjectDeletion { position } => {
                super::table_object::table_deletion_target(core, position)?;
                json!({"canDelete": true})
            }
            NativeAgentQuery::TableCell {
                position,
                row,
                column,
            } => {
                let (selection, text) =
                    super::commands::addressed_table::addressed_text(core, &position, row, column)?;
                if text.len() > MAX_REPORT - 2048 {
                    return Err(NativeHostError::LimitExceeded(
                        "cell text exceeds the review limit".into(),
                    ));
                }
                json!({"selection":selection,"text":text})
            }
            NativeAgentQuery::Layout { page } => {
                use crate::diagnostics::layout_anomaly::{scan_page_with_source, AnomalyOptions};
                if page >= core.page_count() {
                    return Err(invalid("page number is out of range"));
                }
                let tree = core.build_page_tree(page)?;
                let report = scan_page_with_source(
                    page,
                    &tree.root,
                    core.page_count(),
                    &AnomalyOptions::default(),
                    Some(core.document()),
                );
                json!({
                    "overflow": report.overflow.len(),
                    "offCanvas": report.off_canvas.len(),
                    "overlap": report.overlap.len(),
                    "textOverlap": report.text_overlap.len(),
                    "storedLineEscape": report.stored_line_escape.len(),
                    "emptyPage": report.empty_page.is_some()
                })
            }
            NativeAgentQuery::Page { page, offset } => {
                if page == 0 || page > core.page_count() {
                    return Err(invalid("page number is out of range"));
                }
                let tree = core.build_page_tree(page - 1)?;
                let mut text = String::new();
                let mut last = None;
                let mut nodes = vec![&tree.root];
                let mut skip = offset;
                let mut remaining = PAGE_CHARS;
                let mut truncated = false;
                while let Some(node) = nodes.pop() {
                    nodes.extend(node.children.iter().rev());
                    let RenderNode {
                        node_type: RenderNodeType::TextRun(run),
                        ..
                    } = node
                    else {
                        continue;
                    };
                    let owner = (run.section_index, run.para_index, run.cell_context.as_ref());
                    let boundary = last.as_ref() != Some(&owner);
                    let prefix = if boundary {
                        let separator = if last.is_some() { "\n" } else { "" };
                        if let Some(cell) = &run.cell_context {
                            let path = cell
                                .path
                                .iter()
                                .map(|e| format!("{}.{}", e.control_index, e.cell_index))
                                .collect::<Vec<_>>();
                            format!("{separator}[표/셀 {}] ", path.join("/"))
                        } else {
                            separator.to_owned()
                        }
                    } else {
                        String::new()
                    };
                    last = Some(owner);
                    for c in prefix.chars().chain(run.text.chars()) {
                        if skip > 0 {
                            skip -= 1;
                            continue;
                        }
                        if remaining == 0 {
                            truncated = true;
                            break;
                        }
                        text.push(c);
                        remaining -= 1;
                    }
                    if truncated {
                        break;
                    }
                }
                if skip > 0 {
                    return Err(invalid("page text offset is out of range"));
                }
                json!({"page":page,"pageCount":core.page_count(),"offset":offset,"text":text,"truncated":truncated,
                    "nextOffset":truncated.then(||offset + PAGE_CHARS)})
            }
            NativeAgentQuery::Paragraphs {
                section,
                from,
                count,
                offset,
            } => {
                let paras = &sections
                    .get(section)
                    .ok_or_else(|| invalid("section is out of range"))?
                    .paragraphs;
                if from > paras.len() || !(1..=50).contains(&count) {
                    return Err(invalid("invalid paragraph window"));
                }
                let mut result = Vec::new();
                let mut budget = PAGE_CHARS;
                let mut next = from;
                let mut next_offset = offset;
                for p in paras.iter().skip(from).take(count) {
                    let length = p.text.chars().count();
                    if next_offset > length {
                        return Err(invalid("paragraph offset is out of range"));
                    }
                    let n = (length - next_offset).min(budget);
                    let text: String = p.text.chars().skip(next_offset).take(n).collect();
                    result.push(
                        json!({"paragraph":next,"offset":next_offset,"text":text,"length":length}),
                    );
                    budget -= n;
                    next_offset += n;
                    if next_offset < length {
                        break;
                    }
                    next += 1;
                    next_offset = 0;
                    if budget == 0 {
                        break;
                    }
                }
                json!({"section":section,"paragraphs":result,"paragraphCount":paras.len(),"truncated":next<paras.len(),
                    "nextFrom":next,"nextOffset":next_offset})
            }
            NativeAgentQuery::Outline { from } => {
                let outline: Value = serde_json::from_str(&core.get_outline_navigation_native()?)
                    .map_err(|_| invalid("invalid outline data"))?;
                let items = outline["outline"]
                    .as_array()
                    .ok_or_else(|| invalid("missing outline"))?;
                page_items(items.iter().cloned(), from, "items")?
            }
            NativeAgentQuery::Fields { from } => {
                let list = core.collect_all_fields();
                let total = list.len();
                let mut result = page_items(list.into_iter().map(|entry| {
                    let text: String = entry.value.chars().take(1024).collect();
                    json!({"id":entry.field.field_id, "name":entry.field.field_name(),"guide":entry.field.guide_text(),
                        "type":entry.field.field_type_str(),"valueTruncated":text.len()<entry.value.len(),"value":text})
                }), from, "fields")?;
                result["totalFields"] = total.into();
                result
            }
            NativeAgentQuery::Charts { from } => {
                let mut charts = Vec::new();
                for index in from..from
                    .checked_add(51)
                    .ok_or_else(|| invalid("chart index overflow"))?
                {
                    let Ok(raw) = core.get_chart_data_by_index_native(index) else {
                        break;
                    };
                    let value: Value =
                        serde_json::from_str(&raw).map_err(|_| invalid("invalid chart data"))?;
                    if value["ok"] == true {
                        charts.push(json!({"chart":index+1,"readable":true,"plot":value["plot"],"labels":value["labels"],"series":value["series"]}));
                    } else {
                        // Keep the file's chart numbering even when one representation
                        // has no readable data. Later valid charts remain addressable.
                        charts.push(json!({"chart":index+1,"readable":false,"reason":value["invalid"][0]["reason"]}));
                    }
                }
                let mut result = page_items(charts, 0, "charts")?;
                if let Some(next) = result["nextFrom"].as_u64() {
                    result["nextFrom"] = (from as u64 + next).into();
                }
                result
            }
        };
        let report = data.to_string();
        if report.len() > MAX_REPORT {
            return Err(NativeHostError::LimitExceeded(
                "document tool result is too large".into(),
            ));
        }
        Ok(report)
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativeDocumentObjectAction {
    Hyperlink {
        url: String,
    },
    Bookmark {
        name: String,
    },
    Field {
        name: String,
        guide: String,
    },
    FillField {
        id: u32,
        value: String,
    },
    Footnote {
        text: String,
    },
    Endnote,
    EndnoteText {
        text: String,
    },
    HeaderFooterField {
        section: u32,
        is_header: bool,
        apply_to: u8,
        paragraph: u32,
        offset: u32,
        field: u8,
    },
    Equation {
        script: String,
        font_size: u32,
    },
    Shape {
        shape: super::commands::NativeSimpleShape,
        width: u32,
        height: u32,
        text: String,
    },
    PageNumber {
        number: u16,
    },
    ChartData {
        chart: usize,
        series: usize,
        values: Vec<String>,
        labels: Option<Vec<String>>,
    },
}

fn one_line(value: &str, max: usize, allow_empty: bool) -> Result<(), NativeHostError> {
    if value.len() > max
        || (!allow_empty && value.trim().is_empty())
        || value.chars().any(char::is_control)
    {
        return Err(invalid("document object argument must fit on one line"));
    }
    Ok(())
}

fn checked_result(raw: String) -> Result<Value, NativeHostError> {
    let data: Value =
        serde_json::from_str(&raw).map_err(|_| invalid("invalid document edit result"))?;
    if data["ok"] != true {
        return Err(invalid(
            data["error"]
                .as_str()
                .or_else(|| data["invalid"][0]["message"].as_str())
                .unwrap_or("document edit was rejected"),
        ));
    }
    Ok(data)
}

impl NativeEditor {
    pub(super) fn document_object_action(
        &mut self,
        revision: u64,
        range: NativeTextSelection,
        action: NativeDocumentObjectAction,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        use NativeDocumentObjectAction as Action;
        Self::validate_selection(self.session().document(), &range)?;
        if matches!(
            action,
            Action::Hyperlink { .. }
                | Action::Bookmark { .. }
                | Action::Footnote { .. }
                | Action::EndnoteText { .. }
        ) {
            Self::check_editable_text_span(self.session().document(), &range)?;
        }
        let a = &range.anchor;
        let b = &range.focus;
        if a.section != b.section || a.paragraph != b.paragraph || a.cell_path != b.cell_path {
            return Err(invalid("an object anchor must be in one paragraph"));
        }
        if !a.cell_path.is_empty()
            && !matches!(
                action,
                Action::Hyperlink { .. }
                    | Action::FillField { .. }
                    | Action::ChartData { .. }
                    | Action::HeaderFooterField { .. }
            )
        {
            return Err(NativeHostError::Unsupported(
                "this object needs a body paragraph".into(),
            ));
        }
        let s = a.section as usize;
        let p = a.paragraph as usize;
        let start = a.scalar_offset.min(b.scalar_offset) as usize;
        let end = a.scalar_offset.max(b.scalar_offset) as usize;
        let selection = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, move |core| {
            match action {
                Action::Hyperlink { url } => {
                    one_line(&url, 2048, false)?;
                    let target = crate::document_core::hyperlink::HyperlinkTarget {
                        section: s,
                        para: p,
                        cell_path: legacy_cell_path(&range.anchor.cell_path),
                    };
                    core.insert_hyperlink_native(&target, start, end, &url)?;
                }
                Action::Bookmark { name } => {
                    one_line(&name, 256, false)?;
                    checked_result(core.add_bookmark_native(s, p, start, &name)?)?;
                }
                Action::Field { name, guide } => {
                    one_line(&name, 256, false)?;
                    one_line(&guide, 2048, true)?;
                    checked_result(
                        core.insert_click_here_field_at(s, p, end, &guide, "", &name, true)?,
                    )?;
                }
                Action::FillField { id, value } => {
                    one_line(&value, 8192, true)?;
                    checked_result(core.set_field_value_by_id(id, &value)?)?;
                }
                Action::Footnote { text } => {
                    one_line(&text, 8192, false)?;
                    let address = checked_result(core.insert_footnote_native(s, p, end)?)?;
                    let ctrl = address["controlIdx"]
                        .as_u64()
                        .ok_or_else(|| invalid("missing footnote index"))?
                        as usize;
                    let para = address["paraIdx"].as_u64().unwrap_or(p as u64) as usize;
                    checked_result(
                        core.insert_text_in_footnote_native(s, para, ctrl, 0, 0, &text)?,
                    )?;
                }
                Action::Endnote => {
                    checked_result(core.insert_endnote_native(s, p, end)?)?;
                }
                Action::EndnoteText { text } => {
                    one_line(&text, 8192, false)?;
                    let address = checked_result(core.insert_endnote_native(s, p, end)?)?;
                    let ctrl = address["controlIdx"]
                        .as_u64()
                        .ok_or_else(|| invalid("missing endnote index"))?
                        as usize;
                    let para = address["paraIdx"].as_u64().unwrap_or(p as u64) as usize;
                    let offset = core
                        .get_footnote_paragraph_ref(s, para, ctrl, 0)
                        .ok_or_else(|| invalid("missing endnote paragraph"))?
                        .text
                        .chars()
                        .count();
                    checked_result(
                        core.insert_text_in_footnote_native(s, para, ctrl, 0, offset, &text)?,
                    )?;
                }
                Action::HeaderFooterField {
                    section,
                    is_header,
                    apply_to,
                    paragraph,
                    offset,
                    field,
                } => {
                    let section = section as usize;
                    let paragraph = paragraph as usize;
                    if apply_to > 2 || !(1..=3).contains(&field) {
                        return Err(invalid("invalid header/footer field"));
                    }
                    let current = checked_result(
                        core.get_header_footer_native(section, is_header, apply_to)?,
                    )?;
                    if current["exists"] == false {
                        if paragraph != 0 || offset != 0 {
                            return Err(invalid("expected the start of the new header or footer"));
                        }
                        checked_result(
                            core.create_header_footer_native(section, is_header, apply_to)?,
                        )?;
                    }
                    let info = checked_result(core.get_header_footer_para_info_native(
                        section, is_header, apply_to, paragraph,
                    )?)?;
                    if !info["paraCount"]
                        .as_u64()
                        .is_some_and(|n| (paragraph as u64) < n)
                        || !info["charCount"]
                            .as_u64()
                            .is_some_and(|n| u64::from(offset) <= n)
                    {
                        return Err(invalid("header/footer position is out of bounds"));
                    }
                    checked_result(core.insert_field_in_hf_native(
                        section,
                        is_header,
                        apply_to,
                        paragraph,
                        offset as usize,
                        field,
                    )?)?;
                }
                Action::Equation { script, font_size } => {
                    one_line(&script, super::commands::MAX_EQUATION_SCRIPT_BYTES, false)?;
                    if !(500..=10000).contains(&font_size) {
                        return Err(invalid("equation font size must be 5 to 100 points"));
                    }
                    checked_result(core.insert_equation_native(s, p, end, &script, font_size, 0)?)?;
                }
                Action::Shape {
                    shape,
                    width,
                    height,
                    text,
                } => {
                    use super::commands::NativeSimpleShape;
                    if !(1..=200000).contains(&width)
                        || height > 200000
                        || (height == 0 && shape != NativeSimpleShape::Line)
                    {
                        return Err(invalid("invalid shape dimensions"));
                    }
                    one_line(&text, 8192, true)?;
                    if shape != NativeSimpleShape::TextBox && !text.is_empty() {
                        return Err(invalid("only a text box accepts text"));
                    }
                    let kind = match shape {
                        NativeSimpleShape::Rectangle => "rectangle",
                        NativeSimpleShape::Ellipse => "ellipse",
                        NativeSimpleShape::Line => "line",
                        NativeSimpleShape::TextBox => "textbox",
                    };
                    let addr = checked_result(core.create_shape_control_native(
                        s,
                        p,
                        end,
                        width,
                        height,
                        0,
                        0,
                        true,
                        "InFrontOfText",
                        kind,
                        false,
                        false,
                        &[],
                    )?)?;
                    if !text.is_empty() {
                        let ctrl = addr["controlIdx"]
                            .as_u64()
                            .ok_or_else(|| invalid("missing shape index"))?
                            as usize;
                        let para = addr["paraIdx"].as_u64().unwrap_or(p as u64) as usize;
                        checked_result(
                            core.insert_text_in_cell_native(s, para, ctrl, 0, 0, 0, &text)?,
                        )?;
                    }
                }
                Action::PageNumber { number } => {
                    if number == 0 {
                        return Err(invalid("page numbers start at one"));
                    }
                    checked_result(core.insert_new_number_native(s, p, start, number)?)?;
                }
                Action::ChartData {
                    chart,
                    series,
                    values,
                    labels,
                } => {
                    if chart == 0
                        || series == 0
                        || values.is_empty()
                        || values.len() > 500
                        || values.iter().any(|n| {
                            n.len() > 32 || n.trim().parse::<f64>().map_or(true, |v| !v.is_finite())
                        })
                    {
                        return Err(invalid("invalid chart or series data"));
                    }
                    if let Some(labels) = &labels {
                        if labels.len() != values.len() {
                            return Err(invalid("chart category count does not match values"));
                        }
                        for label in labels {
                            one_line(label, 512, true)?;
                        }
                    }
                    let original = checked_result(core.get_chart_data_by_index_native(chart - 1)?)?;
                    if labels.is_none()
                        && original["labels"]
                            .as_array()
                            .is_some_and(|l| l.len() != values.len())
                    {
                        return Err(invalid(
                            "provide new labels when changing the number of chart categories",
                        ));
                    }
                    let old = original["series"]
                        .as_array()
                        .ok_or_else(|| invalid("chart has no series"))?;
                    let mut edits: Vec<Value> =
                        old.iter().map(|s| json!({"values":s["values"]})).collect();
                    *edits
                        .get_mut(series - 1)
                        .ok_or_else(|| invalid("chart series is out of range"))? =
                        json!({"values":values});
                    let mut data = json!({"series":edits});
                    if let Some(labels) = labels {
                        data["labels"] = json!(labels);
                    }
                    checked_result(
                        core.set_chart_data_by_index_native(chart - 1, &data.to_string())?,
                    )?;
                }
            }
            if Self::validate_selection(core, &selection).is_ok() {
                Ok(selection)
            } else {
                // Inline controls can make the old scalar caret ambiguous. Keep the
                // control in its text run and use the nearest valid editing position.
                super::object_deletion::editable_selection_near_object(core, selection.focus)
            }
        })
    }
}
