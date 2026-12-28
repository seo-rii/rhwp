//! Properties of equations in body paragraphs.
use serde::{Deserialize, Serialize};
use serde_json::json;

use super::commands::{MAX_EQUATION_FONT_SIZE, MAX_EQUATION_SCRIPT_BYTES, MIN_EQUATION_FONT_SIZE};
use super::editor::{NativeEditOutcome, NativeEditor};
use super::NativeHostError;
use crate::document_core::native_interaction::NativeInteractionBounds;
use crate::model::control::{Control, Equation};
use crate::model::shape::SizeCriterion;
use crate::renderer::render_tree::{BoundingBox, RenderNode, RenderNodeType};
use crate::DocumentCore;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct NativeEquationAddress {
    pub section: u32,
    pub paragraph: u32,
    pub control: u32,
}

impl NativeEquationAddress {
    fn resolve(self, core: &DocumentCore) -> Option<&Equation> {
        let control = core
            .document()
            .sections
            .get(self.section as usize)?
            .paragraphs
            .get(self.paragraph as usize)?
            .controls
            .get(self.control as usize)?;
        match control {
            Control::Equation(equation) => Some(equation),
            _ => None,
        }
    }
}

#[derive(Debug, Serialize)]
pub struct NativeEquationObject {
    pub(super) address: NativeEquationAddress,
    bounds: NativeInteractionBounds,
    pub(super) editable: bool,
    properties: NativeEquationProperties,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct NativeEquationProperties {
    script: Option<String>,
    font_size: u32,
    width: u32,
    height: u32,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativeEquationPatch {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(super) script: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    font_size: Option<u32>,
}

impl NativeEquationObject {
    pub(super) fn retained_bytes(&self) -> usize {
        self.properties.script.as_ref().map_or(0, String::capacity)
    }
}

fn equation_editable(equation: &Equation) -> bool {
    let common = &equation.common;
    !common.locked
        && !common.size_protect
        && common.width_criterion == SizeCriterion::Absolute
        && common.height_criterion == SizeCriterion::Absolute
        && equation.script.len() <= MAX_EQUATION_SCRIPT_BYTES
}

pub(super) fn equation_from_node(
    core: &DocumentCore,
    node: &RenderNode,
    point: &BoundingBox,
) -> Option<NativeEquationObject> {
    let RenderNodeType::Equation(rendered) = &node.node_type else {
        return None;
    };
    let BoundingBox {
        x,
        y,
        width,
        height,
    } = node.bbox;
    if !node.visible
        || rendered.note_ref.is_some()
        || rendered.cell_index.is_some()
        || rendered.cell_para_index.is_some()
        || ![x, y, width, height].into_iter().all(f64::is_finite)
        || width <= 0.
        || height <= 0.
        || !node.bbox.contains(point)
    {
        return None;
    }
    let address = NativeEquationAddress {
        section: rendered.section_index?.try_into().ok()?,
        paragraph: rendered.para_index?.try_into().ok()?,
        control: rendered.control_index?.try_into().ok()?,
    };
    let equation = address.resolve(core)?;
    Some(NativeEquationObject {
        address,
        bounds: NativeInteractionBounds {
            x,
            y,
            width,
            height,
        },
        editable: equation_editable(equation),
        properties: NativeEquationProperties {
            script: (equation.script.len() <= MAX_EQUATION_SCRIPT_BYTES)
                .then(|| equation.script.clone()),
            font_size: equation.font_size,
            width: equation.common.width,
            height: equation.common.height,
        },
    })
}

pub(super) fn normalize_equation_script(script: String) -> Result<String, NativeHostError> {
    if script.len() > MAX_EQUATION_SCRIPT_BYTES {
        return Err(NativeHostError::LimitExceeded(format!(
            "equation script exceeds {MAX_EQUATION_SCRIPT_BYTES} UTF-8 bytes"
        )));
    }
    if script.trim().is_empty()
        || script.chars().any(|c| {
            (c.is_control() && !matches!(c, '\n' | '\r' | '\t'))
                || matches!(c, '\u{fffe}' | '\u{ffff}')
        })
    {
        return Err(NativeHostError::InvalidArgument(
            "equation script is empty or contains unsupported characters".into(),
        ));
    }
    Ok(if script.contains('\r') {
        script.replace("\r\n", "\n").replace('\r', "\n")
    } else {
        script
    })
}

pub(super) fn validate_equation_font_size(font_size: u32) -> Result<(), NativeHostError> {
    if !(MIN_EQUATION_FONT_SIZE..=MAX_EQUATION_FONT_SIZE).contains(&font_size) {
        return Err(NativeHostError::InvalidArgument(format!(
            "equation font size must be {MIN_EQUATION_FONT_SIZE}..={MAX_EQUATION_FONT_SIZE} HWPUNIT"
        )));
    }
    Ok(())
}

impl NativeEditor {
    pub(super) fn update_equation_object(
        &mut self,
        revision: u64,
        address: NativeEquationAddress,
        mut properties: NativeEquationPatch,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let Some(equation) = address.resolve(self.session().document()) else {
            return Err(NativeHostError::InvalidArgument(
                "equation address does not identify a body equation".into(),
            ));
        };
        if !equation_editable(equation) {
            return Err(NativeHostError::Unsupported(
                "equation properties cannot be changed".into(),
            ));
        }
        properties.script = properties
            .script
            .map(normalize_equation_script)
            .transpose()?;
        if let Some(size) = properties.font_size {
            validate_equation_font_size(size)?;
        }
        if properties
            .font_size
            .is_none_or(|size| size == equation.font_size)
            && properties
                .script
                .as_ref()
                .is_none_or(|script| script == &equation.script)
        {
            return Ok(self.outcome(false, false));
        }
        let selection = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, |core| {
            core.set_equation_properties_native(
                address.section as usize,
                address.paragraph as usize,
                address.control as usize,
                None,
                None,
                &json!(properties).to_string(),
            )?;
            Ok(selection)
        })
    }
}
