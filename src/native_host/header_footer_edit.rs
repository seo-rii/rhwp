//! Page-scoped access to plain header and footer paragraphs.

use serde::{Deserialize, Serialize};

use crate::document_core::native_interaction::NativeTextPosition;
use crate::document_core::{header_footer_apply_from_u8, header_footer_apply_to_u8};
use crate::model::{control::Control, paragraph::Paragraph};

use super::clipboard::MAX_CLIPBOARD_PARAGRAPHS;
use super::editor::{NativeEditOutcome, NativeEditor};
use super::{NativeDocumentSession, NativeHostError};

const MAX_TEXT_BYTES: usize = 64 * 1024;

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeHeaderFooter {
    section: u32,
    apply_to: u8,
    start_position: Option<NativeTextPosition>,
    paragraphs: Vec<NativeHeaderFooterParagraph>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct NativeHeaderFooterParagraph {
    editable: bool,
    text: String,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativeHeaderFooterTextEdit {
    paragraph: u32,
    text: String,
}

impl NativeDocumentSession {
    /// Resolve the definition displayed on this page, including inherited definitions.
    pub fn header_footer(
        &self,
        revision: u64,
        page: u32,
        is_header: bool,
    ) -> Result<NativeHeaderFooter, NativeHostError> {
        let setup = self.page_setup(revision, Some(page), None)?;
        let (page, _, _) = self.core.find_page(page)?;
        let active = if is_header {
            &page.active_header
        } else {
            &page.active_footer
        };
        let (section, apply_to) = if let Some(active) = active {
            let section = active.source_section_index;
            let control = self
                .core
                .document()
                .sections
                .get(section)
                .and_then(|section| section.paragraphs.get(active.para_index))
                .filter(|_| active.table_path.is_empty())
                .and_then(|paragraph| paragraph.controls.get(active.control_index));
            let apply = match control {
                Some(Control::Header(header)) if is_header => header.apply_to,
                Some(Control::Footer(footer)) if !is_header => footer.apply_to,
                _ => {
                    return Err(NativeHostError::Unsupported(
                        "editing a header or footer nested inside a table is unsupported".into(),
                    ));
                }
            };
            if self
                .core
                .find_header_footer_control(section, is_header, apply)
                != Some((active.para_index, active.control_index))
            {
                return Err(NativeHostError::Unsupported(
                    "editing a second header or footer for the same page range is unsupported"
                        .into(),
                ));
            }
            (section, header_footer_apply_to_u8(apply))
        } else {
            // A definition can exist while hidden on this particular page.
            let section = page.section_index;
            let parity = if page.page_number % 2 == 0 { 1 } else { 2 };
            let apply_to = if self
                .core
                .find_header_footer_control(section, is_header, header_footer_apply_from_u8(parity))
                .is_some()
            {
                parity
            } else {
                0
            };
            (section, apply_to)
        };
        let mut paragraphs = Vec::new();
        if self
            .core
            .find_header_footer_control(section, is_header, header_footer_apply_from_u8(apply_to))
            .is_some()
        {
            for paragraph in self
                .core
                .get_hf_paragraphs_ref(section, is_header, apply_to)?
            {
                let editable = plain_paragraph(paragraph);
                let text = if editable {
                    paragraph.text.clone()
                } else {
                    paragraph
                        .text
                        .chars()
                        .filter(|&ch| valid_character(ch))
                        .take(200)
                        .collect()
                };
                paragraphs.push(NativeHeaderFooterParagraph { editable, text });
            }
            if paragraphs.is_empty() {
                return Err(NativeHostError::Unsupported(
                    "the existing header or footer has no paragraphs".into(),
                ));
            }
        } else {
            paragraphs.push(NativeHeaderFooterParagraph {
                editable: true,
                text: String::new(),
            });
        }
        Ok(NativeHeaderFooter {
            section: u32::try_from(section).map_err(|_| {
                NativeHostError::LimitExceeded(
                    "header or footer section exceeds address range".into(),
                )
            })?,
            apply_to,
            start_position: setup.start_position,
            paragraphs,
        })
    }
}

impl NativeEditor {
    pub(super) fn set_header_footer_text(
        &mut self,
        revision: u64,
        section: u32,
        is_header: bool,
        apply_to: u8,
        mut paragraphs: Vec<NativeHeaderFooterTextEdit>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        if apply_to > 2 {
            return Err(NativeHostError::InvalidArgument(
                "invalid header or footer page range".into(),
            ));
        }
        let core = self.session().document();
        let section = section as usize;
        if section >= core.document().sections.len() {
            return Err(NativeHostError::InvalidArgument(
                "section index out of range".into(),
            ));
        }
        let existing = core
            .find_header_footer_control(section, is_header, header_footer_apply_from_u8(apply_to))
            .map(|_| core.get_hf_paragraphs_ref(section, is_header, apply_to))
            .transpose()?;
        // Edits can add paragraphs. Edit from the end so earlier indices stay valid.
        paragraphs.sort_unstable_by_key(|edit| std::cmp::Reverse(edit.paragraph));
        if paragraphs
            .windows(2)
            .any(|pair| pair[0].paragraph == pair[1].paragraph)
        {
            return Err(NativeHostError::InvalidArgument(
                "duplicate paragraph index".into(),
            ));
        }
        let mut changes = Vec::new();
        let mut added_paragraphs = 0;
        for edit in paragraphs {
            let paragraph = edit.paragraph as usize;
            if edit.text.len() > MAX_TEXT_BYTES {
                return Err(NativeHostError::LimitExceeded(
                    "header or footer paragraph exceeds 64 KiB".into(),
                ));
            }
            if edit.text.chars().any(|ch| !valid_character(ch)) {
                return Err(NativeHostError::InvalidArgument(
                    "invalid header or footer text".into(),
                ));
            }
            let text = crate::model::paragraph::normalize_text_newlines(&edit.text);
            let old_text = match existing {
                Some(paragraphs) => {
                    let current = paragraphs.get(paragraph).ok_or_else(|| {
                        NativeHostError::InvalidArgument("paragraph index out of range".into())
                    })?;
                    if !plain_paragraph(current) {
                        return Err(NativeHostError::Unsupported(
                            "this header or footer paragraph contains elements that require rich editing".into(),
                        ));
                    }
                    current.text.as_str()
                }
                None if paragraph == 0 => "",
                None => {
                    return Err(NativeHostError::InvalidArgument(
                        "paragraph index out of range".into(),
                    ))
                }
            };
            if old_text != text {
                let (start, end, replacement) = changed_range(old_text, &text);
                added_paragraphs += replacement.bytes().filter(|&byte| byte == b'\n').count();
                if added_paragraphs > MAX_CLIPBOARD_PARAGRAPHS {
                    return Err(NativeHostError::LimitExceeded(
                        "too many additional header or footer paragraphs".into(),
                    ));
                }
                changes.push((paragraph, start, end, replacement.to_owned()));
            }
        }
        if changes.is_empty() {
            return Ok(self.outcome(false, false));
        }

        let create = existing.is_none();
        let selection = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, |core| {
            if create {
                core.create_header_footer_native(section, is_header, apply_to)?;
            }
            for (paragraph, start, end, replacement) in changes {
                core.replace_range_in_header_footer_native(
                    section,
                    is_header,
                    apply_to,
                    paragraph,
                    start,
                    paragraph,
                    end,
                    &replacement,
                )?;
            }
            Ok(selection)
        })
    }
}

fn valid_character(ch: char) -> bool {
    matches!(ch, '\n' | '\r' | '\t') || (!ch.is_control() && ch != '\u{fffc}')
}

fn plain_paragraph(paragraph: &Paragraph) -> bool {
    paragraph.text.len() <= MAX_TEXT_BYTES
        && paragraph.controls.is_empty()
        && paragraph.range_tags.is_empty()
        && paragraph.field_ranges.is_empty()
        && paragraph.orphan_field_ends.is_empty()
        && paragraph.title_marks.is_empty()
        && paragraph.markpen_marks.is_empty()
        && paragraph
            .text
            .chars()
            .all(|ch| valid_character(ch) && !matches!(ch, '\n' | '\r'))
}

// Keep unchanged text outside the replaced range so its formatting is preserved.
fn changed_range<'a>(previous: &str, replacement: &'a str) -> (usize, usize, &'a str) {
    let mut start = 0;
    let mut prefix_bytes = 0;
    for (left, right) in previous.chars().zip(replacement.chars()) {
        if left != right {
            break;
        }
        start += 1;
        prefix_bytes += left.len_utf8();
    }
    let previous = &previous[prefix_bytes..];
    let replacement = &replacement[prefix_bytes..];
    let mut suffix_bytes = 0;
    for (left, right) in previous.chars().rev().zip(replacement.chars().rev()) {
        if left != right {
            break;
        }
        suffix_bytes += left.len_utf8();
    }
    let end = start + previous[..previous.len() - suffix_bytes].chars().count();
    (start, end, &replacement[..replacement.len() - suffix_bytes])
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::document_core::native_interaction::NativeTextSelection;

    fn editor(session: NativeDocumentSession) -> NativeEditor {
        let start = session
            .page_setup(0, Some(0), None)
            .unwrap()
            .start_position
            .unwrap();
        NativeEditor::new(
            session,
            NativeTextSelection {
                anchor: start.clone(),
                focus: start,
            },
        )
        .unwrap()
    }

    fn change(paragraph: u32, text: &str) -> NativeHeaderFooterTextEdit {
        NativeHeaderFooterTextEdit {
            paragraph,
            text: text.into(),
        }
    }

    #[test]
    fn creates_edits_and_undoes_footer_paragraphs_in_one_transaction() {
        let mut editor = editor(NativeDocumentSession::new_blank().unwrap());
        let new = editor
            .set_header_footer_text(0, 0, false, 0, vec![change(0, "왼쪽 😀\r\n기존")])
            .unwrap();
        let edit = editor
            .set_header_footer_text(
                new.revision,
                0,
                false,
                0,
                vec![change(0, "왼쪽\n줄 😀"), change(1, "새 끝")],
            )
            .unwrap();
        let read = editor
            .session()
            .header_footer(edit.revision, 0, false)
            .unwrap();
        let texts: Vec<_> = read
            .paragraphs
            .iter()
            .map(|paragraph| paragraph.text.as_str())
            .collect();
        assert_eq!(texts, ["왼쪽", "줄 😀", "새 끝"]);
        assert_eq!(edit.selection, new.selection);

        let undo = editor.undo(edit.revision).unwrap();
        let read = editor
            .session()
            .header_footer(undo.revision, 0, false)
            .unwrap();
        let texts: Vec<_> = read
            .paragraphs
            .iter()
            .map(|paragraph| paragraph.text.as_str())
            .collect();
        assert_eq!(texts, ["왼쪽 😀", "기존"]);
    }

    #[test]
    fn protects_document_fields_before_mutating_any_paragraph() {
        let mut session = NativeDocumentSession::new_blank().unwrap();
        session
            .core
            .create_header_footer_native(0, true, 0)
            .unwrap();
        session
            .core
            .replace_range_in_header_footer_native(0, true, 0, 0, 0, 0, 0, "앞\n쪽 번호 ")
            .unwrap();
        session
            .core
            .insert_field_in_hf_native(0, true, 0, 1, 5, 1)
            .unwrap();
        let mut editor = editor(session);
        let read = editor.session().header_footer(0, 0, true).unwrap();
        assert!(read.paragraphs[0].editable);
        assert!(!read.paragraphs[1].editable);

        let error =
            editor.set_header_footer_text(0, 0, true, 0, vec![change(0, "뒤"), change(1, "")]);
        assert!(matches!(error, Err(NativeHostError::Unsupported(_))));
        assert!(!editor.can_undo());
        assert_eq!(
            editor
                .session()
                .header_footer(0, 0, true)
                .unwrap()
                .paragraphs[0]
                .text,
            "앞"
        );
    }
}
