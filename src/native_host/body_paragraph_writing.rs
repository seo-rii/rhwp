//! Structural insertion at a body boundary never addresses text inside the paragraph's controls.
use serde::{Deserialize, Serialize};

use crate::document_core::native_interaction::{NativeTextPosition, NativeTextSelection};
use crate::native_host::editor::{NativeEditOutcome, NativeEditor};
use crate::native_host::paragraph_style::is_applicable_style;
use crate::native_host::NativeHostError;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum NativeBodyParagraphPlacement {
    Start,
    End,
    After,
}

impl NativeEditor {
    pub(super) fn insert_body_paragraphs(
        &mut self,
        revision: u64,
        anchor: &NativeTextPosition,
        placement: NativeBodyParagraphPlacement,
        lines: &[String],
        style: Option<&str>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        use NativeBodyParagraphPlacement as At;
        self.check_edit_ready(revision)?;
        let invalid = |reason: &str| NativeHostError::InvalidArgument(reason.into());
        if !anchor.cell_path.is_empty()
            || lines.is_empty()
            || lines.len() > 128
            || lines.iter().any(|s| s.chars().any(char::is_control))
            || lines
                .iter()
                .try_fold(0usize, |n, s| n.checked_add(s.len()))
                .is_none_or(|n| n > 128 * 1024)
        {
            return Err(invalid(
                "expected a body boundary and 1 to 128 bounded plain paragraphs",
            ));
        }
        let section = anchor.section as usize;
        let paragraph = anchor.paragraph as usize;
        let core = self.session().document();
        let doc = core.document();
        let first = doc.sections.iter().position(|s| !s.paragraphs.is_empty());
        let last = doc.sections.iter().rposition(|s| !s.paragraphs.is_empty());
        let owner = doc
            .sections
            .get(section)
            .ok_or_else(|| invalid("invalid body section"))?;
        let para = owner
            .paragraphs
            .get(paragraph)
            .ok_or_else(|| invalid("invalid body paragraph"))?;
        let at_end = anchor.scalar_offset as usize == para.text.chars().count();
        match placement {
            At::Start if Some(section) == first && paragraph == 0 && anchor.scalar_offset == 0 => {}
            At::End
                if Some(section) == last && paragraph + 1 == owner.paragraphs.len() && at_end => {}
            At::After if at_end => {}
            _ => {
                return Err(invalid(
                    "the named position is not the requested body boundary",
                ))
            }
        }
        let style_id = if let Some(name) = style {
            if name.trim().is_empty() || name.chars().count() > 100 {
                return Err(invalid("invalid paragraph style name"));
            }
            Some(
                doc.doc_info
                    .styles
                    .iter()
                    .take(256)
                    .enumerate()
                    .find(|(_, item)| {
                        is_applicable_style(&doc.doc_info, item)
                            && (item.local_name == name.trim()
                                || item.english_name.eq_ignore_ascii_case(name.trim()))
                    })
                    .map(|(index, _)| index)
                    .ok_or_else(|| invalid("unknown or unavailable paragraph style"))?,
            )
        } else {
            None
        };
        let point = NativeTextSelection {
            anchor: anchor.clone(),
            focus: anchor.clone(),
        };
        let can_fill = para.text.is_empty()
            && para.field_ranges.is_empty()
            && para.orphan_field_ends.is_empty()
            && Self::check_body_text_span(core, &point).is_ok();
        let sole_empty = first == last && owner.paragraphs.len() == 1 && can_fill;
        let insert_empty = lines.len() == 1 && lines[0].is_empty();
        let reuse = !insert_empty
            && (placement == At::End && can_fill || placement == At::Start && sole_empty);
        let first_new = match placement {
            At::Start => 0,
            At::End if reuse => paragraph,
            _ => paragraph + 1,
        };

        self.edit_explicit_ranges_transaction(revision, |core| {
            let mut last = anchor.clone();
            for (i, text) in lines.iter().enumerate() {
                let at = first_new + i;
                if i != 0 || !reuse {
                    core.insert_paragraph_native(section, at)?;
                }
                if !text.is_empty() {
                    core.insert_text_native(section, at, 0, text)?;
                }
                if let Some(id) = style_id {
                    core.apply_style_native(section, at, id)?;
                }
                last.paragraph = u32::try_from(at)
                    .map_err(|_| invalid("paragraph index exceeds the address range"))?;
                last.scalar_offset = text.chars().count() as u32;
            }
            Ok(NativeTextSelection {
                anchor: last.clone(),
                focus: last,
            })
        })
    }
}
