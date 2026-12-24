//! Native shape properties and edit-in-place text addresses for body and nested cell objects.
use super::{
    editor::{NativeEditOutcome, NativeEditor},
    picture_object::NativePictureObjectAddress,
    NativeDocumentSession, NativeHostError,
};
use crate::document_core::native_interaction::{
    legacy_cell_path, NativeCellPathEntry, NativeTextPosition, NativeTextSelection,
};
use crate::model::{
    control::Control,
    paragraph::Paragraph,
    shape::{ShapeObject, TextBox},
};
use crate::DocumentCore;
use serde::Serialize;
use serde_json::{Map, Value};

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeShapeObject {
    pub address: NativePictureObjectAddress,
    pub editable: bool,
    pub can_edit_text: bool,
    pub text_start: Option<NativeTextPosition>,
    pub properties: Map<String, Value>,
}

pub(crate) fn property_bytes(map: &Map<String, Value>) -> usize {
    fn bytes(value: &Value) -> usize {
        match value {
            Value::Object(map) => property_bytes(map),
            Value::String(s) => s.capacity(),
            Value::Array(items) => items.iter().fold(
                items
                    .capacity()
                    .saturating_mul(std::mem::size_of::<Value>()),
                |n, v| n.saturating_add(bytes(v)),
            ),
            _ => 0,
        }
    }
    map.iter().fold(0usize, |n, (k, v)| {
        n.saturating_add(128)
            .saturating_add(k.capacity())
            .saturating_add(bytes(v))
    })
}

impl NativeShapeObject {
    pub(crate) fn retained_bytes(&self) -> usize {
        let count = self.address.cell_path.capacity().saturating_add(
            self.text_start
                .as_ref()
                .map_or(0, |p| p.cell_path.capacity()),
        );
        property_bytes(&self.properties)
            .saturating_add(count.saturating_mul(std::mem::size_of::<NativeCellPathEntry>()))
    }
}

fn owner(address: &NativePictureObjectAddress) -> NativeTextPosition {
    NativeTextPosition {
        section: address.section,
        paragraph: address.paragraph,
        scalar_offset: 0,
        cell_path: address.cell_path.clone(),
        inline_affinity: 0,
    }
}

fn resolve_shape<'a>(
    core: &'a DocumentCore,
    address: &NativePictureObjectAddress,
) -> Result<(&'a ShapeObject, bool), NativeHostError> {
    let position = owner(address);
    let paragraph = core.native_text_paragraph(&position)?;
    let Some(Control::Shape(shape)) = paragraph.controls.get(address.control as usize) else {
        return Err(NativeHostError::InvalidArgument(
            "address does not identify a drawing shape".into(),
        ));
    };
    if matches!(
        shape.as_ref(),
        ShapeObject::Picture(_) | ShapeObject::Ole(_)
    ) {
        return Err(NativeHostError::Unsupported(
            "this object has its own properties".into(),
        ));
    }
    let editable = !shape.common().locked && core.native_editable_text_paragraph(&position).is_ok();
    Ok((shape, editable))
}

pub(super) fn supports_text(shape: &ShapeObject) -> bool {
    matches!(
        shape,
        ShapeObject::Rectangle(_)
            | ShapeObject::Ellipse(_)
            | ShapeObject::Polygon(_)
            | ShapeObject::Curve(_)
    )
}

fn text_position(
    address: &NativePictureObjectAddress,
    paragraph: usize,
) -> Result<NativeTextPosition, NativeHostError> {
    let mut position = owner(address);
    if position.cell_path.len()
        >= crate::document_core::native_interaction::NATIVE_CELL_PATH_MAX_DEPTH
    {
        return Err(NativeHostError::LimitExceeded(
            "shape text path exceeds depth limit".into(),
        ));
    }
    position.cell_path.push(NativeCellPathEntry {
        control: address.control,
        cell: 0,
        paragraph: paragraph
            .try_into()
            .map_err(|_| NativeHostError::LimitExceeded("too many shape paragraphs".into()))?,
    });
    Ok(position)
}

impl NativeDocumentSession {
    pub fn shape_object(
        &self,
        revision: u64,
        address: &NativePictureObjectAddress,
    ) -> Result<NativeShapeObject, NativeHostError> {
        self.check_revision(revision)?;
        let core = self.document();
        let (shape, editable) = resolve_shape(core, address)?;
        let (s, p, c) = (
            address.section as usize,
            address.paragraph as usize,
            address.control as usize,
        );
        let path = legacy_cell_path(&address.cell_path);
        let json = if path.is_empty() {
            core.get_shape_properties_native(s, p, c)?
        } else {
            core.get_cell_shape_properties_by_path_native(
                s,
                p,
                &DocumentCore::format_path_json(&path),
                c,
            )?
        };
        let mut properties: Map<String, Value> = serde_json::from_str(&json).map_err(|_| {
            NativeHostError::InvalidArgument("invalid core shape properties".into())
        })?;
        // The core stores signed offsets as raw unsigned words. The native host
        // exposes signed HWPUNIT values, matching picture/table placement.
        for key in ["vertOffset", "horzOffset"] {
            if let Some(value) = properties.get_mut(key) {
                if let Some(number) = value.as_u64() {
                    *value = (number as u32 as i32).into();
                }
            }
        }
        let mut text_start = None;
        if let Some(tb) = crate::document_core::helpers::get_textbox_from_shape(shape) {
            for index in 0..tb.paragraphs.len() {
                let position = text_position(address, index)?;
                if core.check_native_interaction_support(&position).is_ok() {
                    text_start = Some(position);
                    break;
                }
            }
        }
        let can_edit_text = editable && supports_text(shape);
        Ok(NativeShapeObject {
            address: address.clone(),
            editable,
            can_edit_text,
            text_start,
            properties,
        })
    }
}

impl NativeEditor {
    pub(super) fn update_shape_object(
        &mut self,
        revision: u64,
        address: NativePictureObjectAddress,
        mut properties: Map<String, Value>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        let state = self.session().shape_object(revision, &address)?;
        if !state.editable {
            return Err(NativeHostError::Unsupported(
                "the shape or its owner is locked".into(),
            ));
        }
        let dimensions = properties.contains_key("width") || properties.contains_key("height");
        if dimensions
            && state.properties["sizeProtect"] == true
            && properties.get("sizeProtect").is_none_or(|v| v != false)
        {
            return Err(NativeHostError::Unsupported(
                "shape dimensions are protected".into(),
            ));
        }
        let changed = properties
            .iter()
            .any(|(key, value)| state.properties.get(key) != Some(value));
        for key in ["vertOffset", "horzOffset"] {
            if let Some(value) = properties.get_mut(key) {
                let n = value
                    .as_i64()
                    .and_then(|x| i32::try_from(x).ok())
                    .ok_or_else(|| {
                        NativeHostError::InvalidArgument(format!("invalid signed {key}"))
                    })?;
                *value = (n as u32).into();
            }
        }
        if properties.contains_key("restoreStoredZero") {
            return Err(NativeHostError::InvalidArgument(
                "shape history flags cannot be edited".into(),
            ));
        }
        for key in ["width", "height"] {
            if properties.get(key).is_some_and(|value| {
                value
                    .as_u64()
                    .is_none_or(|n| n == 0 || n > super::commands::MAX_SHAPE_SIZE as u64)
            }) {
                return Err(NativeHostError::InvalidArgument(format!(
                    "invalid shape {key}"
                )));
            }
        }
        for key in [
            "roundRate",
            "arcType",
            "tbMarginLeft",
            "tbMarginRight",
            "tbMarginTop",
            "tbMarginBottom",
            "tbVerticalAlign",
        ] {
            if properties.contains_key(key) && !state.properties.contains_key(key) {
                return Err(NativeHostError::Unsupported(format!(
                    "this shape has no {key} property"
                )));
            }
        }
        if properties
            .keys()
            .any(|key| key.starts_with("caption") && key != "hasCaption")
            && !properties.contains_key("hasCaption")
            && state.properties.get("hasCaption") == Some(&Value::Bool(true))
        {
            properties.insert("hasCaption".into(), true.into());
        }
        const IMAGE_FIELDS: [&str; 5] = [
            "imageBinDataId",
            "imageFillMode",
            "imageBrightness",
            "imageContrast",
            "imageEffect",
        ];
        let has_image_changes = IMAGE_FIELDS.iter().any(|key| properties.contains_key(*key));
        if has_image_changes {
            // Core recreates ImageFill from these five fields. Complete a sparse edit
            // using this same image's existing values before passing it to the setter.
            for key in IMAGE_FIELDS {
                if !properties.contains_key(key) {
                    if let Some(current) = state.properties.get(key) {
                        properties.insert(key.into(), current.clone());
                    }
                }
            }
        }
        if (properties
            .get("fillType")
            .is_some_and(|value| value == "image")
            || has_image_changes)
            && properties
                .get("imageBinDataId")
                .or_else(|| state.properties.get("imageBinDataId"))
                .and_then(Value::as_u64)
                .is_none_or(|id| id == 0 || id > u16::MAX.into())
        {
            return Err(NativeHostError::InvalidArgument(
                "image fill requires an embedded image ID".into(),
            ));
        }
        let patch = crate::document_core::check_shape_props(&Value::Object(properties).to_string())
            .map_err(NativeHostError::InvalidArgument)?;
        if !changed {
            return Ok(self.outcome(false, false));
        }
        let retained = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, move |core| {
            let (s, p, c) = (
                address.section as usize,
                address.paragraph as usize,
                address.control as usize,
            );
            if address.cell_path.is_empty() {
                core.set_shape_properties_native(s, p, c, &patch)?;
            } else {
                core.set_cell_shape_properties_by_path_native(
                    s,
                    p,
                    &DocumentCore::format_path_json(&legacy_cell_path(&address.cell_path)),
                    c,
                    &patch,
                )?;
            }
            if Self::validate_selection(core, &retained).is_ok() {
                Ok(retained)
            } else {
                super::object_deletion::editable_selection_near_object(core, owner(&address))
            }
        })
    }

    pub(super) fn edit_shape_text(
        &mut self,
        revision: u64,
        address: NativePictureObjectAddress,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        let state = self.session().shape_object(revision, &address)?;
        if !state.can_edit_text {
            return Err(NativeHostError::Unsupported(
                "this shape cannot edit text".into(),
            ));
        }
        if let Some(position) = state.text_start {
            return self.set_selection(
                revision,
                NativeTextSelection {
                    anchor: position.clone(),
                    focus: position,
                },
            );
        }
        let core = self.session().document();
        let (shape, _) = resolve_shape(core, &address)?;
        if crate::document_core::helpers::get_textbox_from_shape(shape)
            .is_some_and(|tb| !tb.paragraphs.is_empty())
        {
            return Err(NativeHostError::Unsupported(
                "shape has no editable text paragraph".into(),
            ));
        }
        let position = text_position(&address, 0)?;
        self.edit_explicit_ranges_transaction(revision, move |core| {
            let (s, p, c) = (
                address.section as usize,
                address.paragraph as usize,
                address.control as usize,
            );
            let path = legacy_cell_path(&address.cell_path);
            let host = if path.is_empty() {
                &mut core.document.sections[s].paragraphs[p]
            } else {
                core.get_cell_paragraph_mut_by_path(s, p, &path)?
            };
            let mut paragraph = Paragraph::new_empty_like(host);
            let at = host.control_text_positions()[c];
            paragraph.set_single_char_shape(host.char_shape_id_at(at).unwrap_or(0));
            let Some(Control::Shape(shape)) = host.controls.get_mut(c) else {
                unreachable!("validated shape")
            };
            let width = shape.common().width;
            let drawing = shape.drawing_mut().expect("validated editable drawing");
            let tb = drawing.text_box.get_or_insert_with(|| TextBox {
                margin_left: 283,
                margin_right: 283,
                margin_top: 283,
                margin_bottom: 283,
                max_width: width,
                raw_list_header_extra: vec![0; 13],
                ..Default::default()
            });
            tb.paragraphs.push(paragraph);
            drawing.sync_text_box_storage_bit();
            core.document.sections[s].raw_stream = None;
            core.mark_paragraph_dirty(s, p);
            let leaf_path = legacy_cell_path(&position.cell_path);
            core.reflow_cell_paragraph_by_path(s, p, &leaf_path, 0);
            core.rebuild_section_deferred_in_batch(s);
            Ok(NativeTextSelection {
                anchor: position.clone(),
                focus: position,
            })
        })
    }
}
