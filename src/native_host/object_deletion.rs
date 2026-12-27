//! Restore an editable scalar caret when an inline object changes.

use crate::document_core::native_interaction::{NativeTextPosition, NativeTextSelection};
use crate::model::{control::Control, paragraph::Paragraph};
use crate::DocumentCore;

use super::NativeHostError;

pub(super) fn object_start(
    owner: &Paragraph,
    mut position: NativeTextPosition,
    control: usize,
) -> Result<NativeTextPosition, NativeHostError> {
    let offset = owner.control_text_positions()[control].min(owner.text.chars().count());
    position.scalar_offset = u32::try_from(offset).map_err(|_| {
        NativeHostError::LimitExceeded("object caret offset is out of range".into())
    })?;
    position.inline_affinity = owner.logical_control_positions()[control].saturating_sub(
        crate::document_core::helpers::text_to_logical_offset(owner, offset),
    ) as u32;
    Ok(position)
}

pub(super) fn editable_selection_near_object(
    core: &mut DocumentCore,
    mut position: NativeTextPosition,
) -> Result<NativeTextSelection, NativeHostError> {
    if let Some(selection) = existing_object_caret(core, position.clone())? {
        return Ok(selection);
    }
    position.cell_path.clear();
    position.scalar_offset = 0;
    position.inline_affinity = 0;
    // A document containing only unsupported inline positions still needs one
    // valid caret. Add a paragraph next to the object only as a last resort.
    position.paragraph = position.paragraph.checked_add(1).ok_or_else(|| {
        NativeHostError::LimitExceeded("paragraph address range exhausted".into())
    })?;
    core.insert_paragraph_native(position.section as usize, position.paragraph as usize)?;
    Ok(collapsed(position))
}

/// Find a usable scalar caret without changing the document while moving an object.
pub(super) fn existing_object_caret(
    core: &DocumentCore,
    mut position: NativeTextPosition,
) -> Result<Option<NativeTextSelection>, NativeHostError> {
    if core.check_native_interaction_support(&position).is_ok() {
        return Ok(Some(collapsed(position)));
    }

    // Scalar positions exclude paragraphs that still contain an inline object.
    // Prefer a neighboring paragraph in the same cell before leaving the cell.
    position.scalar_offset = 0;
    position.inline_affinity = 0;
    loop {
        let origin = position.leaf_paragraph() as usize;
        let paragraphs = core.native_text_container(&position)?;
        if let Some(index) = nearest_text_paragraph(paragraphs, origin) {
            position.set_leaf_paragraph(index);
            return Ok(Some(collapsed(position)));
        }
        if position.cell_path.pop().is_none() {
            break;
        }
    }

    for (index, section) in core.document().sections.iter().enumerate() {
        if let (Ok(section_index), Some(paragraph)) = (
            u32::try_from(index),
            nearest_text_paragraph(&section.paragraphs, 0),
        ) {
            position.section = section_index;
            position.paragraph = paragraph;
            return Ok(Some(collapsed(position)));
        }
    }

    Ok(None)
}

fn nearest_text_paragraph(paragraphs: &[Paragraph], origin: usize) -> Option<u32> {
    paragraphs
        .iter()
        .enumerate()
        .filter(|(_, paragraph)| !paragraph.controls.iter().any(Control::is_logical_inline))
        .min_by_key(|(index, _)| (index.abs_diff(origin), *index < origin))
        .and_then(|(index, _)| u32::try_from(index).ok())
}

fn collapsed(position: NativeTextPosition) -> NativeTextSelection {
    NativeTextSelection {
        anchor: position.clone(),
        focus: position,
    }
}
