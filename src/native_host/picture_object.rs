//! Editable pictures in body paragraphs and table cells.

mod picture_move;

use std::{collections::BTreeMap, io::Cursor};

use image::{DynamicImage, ImageDecoder, ImageFormat, ImageReader};
use serde::{Deserialize, Serialize};
use serde_json::json;

use crate::document_core::native_interaction::{
    legacy_cell_path, NativeCellPathEntry, NativeInteractionBounds, NativeTextPosition,
    NativeTextSelection, NATIVE_CELL_PATH_MAX_DEPTH,
};
use crate::document_core::queries::object_description::DescribedObjectAddress;
use crate::document_core::queries::page_text::author_description;
use crate::model::{
    control::Control,
    image::Picture,
    paragraph::Paragraph,
    shape::{ShapeObject, SizeCriterion},
};
use crate::renderer::{
    layout::CellContext,
    page_layout::PageLayoutInfo,
    px_to_hwpunit,
    render_tree::{BoundingBox, GroupNode, RenderNode, RenderNodeType, ShapeTransform},
};
use crate::{DocumentCore, HwpError};

use super::clipboard::MAX_CLIPBOARD_PARAGRAPHS;
use super::editor::{NativeEditOutcome, NativeEditor};
use super::object_deletion::{editable_selection_near_object, existing_object_caret, object_start};
use super::{NativeDocumentSession, NativeHostError};

pub const MAX_PICTURE_BYTES: usize = 16 * 1024 * 1024;
pub const MAX_PICTURE_SIZE: u32 = 200_000;
const MAX_IMAGE_AXIS: u32 = 16_384;
const MAX_IMAGE_PIXELS: u64 = 32 * 1024 * 1024;
const HWPUNIT_PER_PIXEL: u32 = 75;
const MAX_CAPTION_PARAGRAPH_BYTES: usize = 4096;

#[derive(Clone, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePictureObjectAddress {
    pub section: u32,
    /// Body paragraph containing the picture or its outermost table.
    pub paragraph: u32,
    /// Picture index in the addressed paragraph.
    pub control: u32,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub cell_path: Vec<NativeCellPathEntry>,
}

impl NativePictureObjectAddress {
    fn resolve<'a>(&self, core: &'a DocumentCore) -> Option<(&'a Picture, bool)> {
        let position = NativeTextPosition {
            section: self.section,
            paragraph: self.paragraph,
            scalar_offset: 0,
            cell_path: self.cell_path.clone(),
            inline_affinity: 0,
        };
        let paragraph = core.native_text_paragraph(&position).ok()?;
        let picture = match paragraph.controls.get(self.control as usize)? {
            Control::Picture(picture) => picture,
            Control::Shape(shape) => match shape.as_ref() {
                ShapeObject::Picture(picture) => picture,
                _ => return None,
            },
            _ => return None,
        };
        let owner_editable =
            self.cell_path.is_empty() || core.native_editable_text_paragraph(&position).is_ok();
        Some((picture, owner_editable))
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativePictureObjectProperties {
    pub width: u32,
    pub height: u32,
    pub original_width: u32,
    pub original_height: u32,
    pub treat_as_char: bool,
    pub size_protect: bool,
    pub locked: bool,
    /// Author-written alternative text. Generated type names and file details are left out.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    pub placement: Option<NativePicturePlacement>,
    pub caption: Option<NativePictureCaption>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub caption_paragraphs: Option<Vec<NativePictureCaptionParagraph>>,
    pub transform: NativePictureTransform,
    pub crop_extent_width: i32,
    pub crop_extent_height: i32,
}

#[derive(Clone, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePictureTransform {
    rotation_angle: i16,
    horz_flip: bool,
    vert_flip: bool,
    crop_left: i32,
    crop_top: i32,
    crop_right: i32,
    crop_bottom: i32,
}

impl NativePictureTransform {
    fn read(picture: &Picture) -> Self {
        let (crop_left, crop_top, crop_right, crop_bottom) =
            DocumentCore::picture_crop_ui_amounts(picture);
        Self {
            rotation_angle: picture.shape_attr.rotation_angle,
            horz_flip: picture.shape_attr.horz_flip,
            vert_flip: picture.shape_attr.vert_flip,
            crop_left,
            crop_top,
            crop_right,
            crop_bottom,
        }
    }

    fn changes(
        &self,
        picture: &Picture,
    ) -> Result<serde_json::Map<String, serde_json::Value>, NativeHostError> {
        let before = Self::read(picture);
        if self.rotation_angle != before.rotation_angle {
            if !can_resize(picture) {
                return Err(NativeHostError::Unsupported(
                    "rotation requires editable absolute picture dimensions".into(),
                ));
            }
            if !(-360..=360).contains(&self.rotation_angle) {
                return Err(NativeHostError::InvalidArgument(
                    "picture angle must be within -360..=360 degrees".into(),
                ));
            }
        }
        if (
            self.crop_left,
            self.crop_top,
            self.crop_right,
            self.crop_bottom,
        ) != (
            before.crop_left,
            before.crop_top,
            before.crop_right,
            before.crop_bottom,
        ) {
            let (width, height) = DocumentCore::picture_crop_extent_hu(picture);
            if [
                self.crop_left,
                self.crop_top,
                self.crop_right,
                self.crop_bottom,
            ]
            .into_iter()
            .any(|value| value < 0)
                || i64::from(self.crop_left) + i64::from(self.crop_right) >= width
                || i64::from(self.crop_top) + i64::from(self.crop_bottom) >= height
            {
                return Err(NativeHostError::InvalidArgument(
                    "crop margins must leave part of the picture visible".into(),
                ));
            }
        }
        let serde_json::Value::Object(mut changes) = json!(self) else {
            unreachable!()
        };
        let original = json!(before);
        changes.retain(|key, value| original.get(key) != Some(value));
        Ok(changes)
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativePictureCaption {
    pub text: String,
    pub exists: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativePictureCaptionParagraph {
    pub text: String,
    pub editable: bool,
}

fn editable_caption_paragraph_text(paragraph: &Paragraph) -> Option<&str> {
    let start = DocumentCore::picture_caption_paragraph_edit_start(paragraph)?;
    let offset = paragraph
        .text
        .char_indices()
        .nth(start)
        .map_or(paragraph.text.len(), |(offset, _)| offset);
    let text = &paragraph.text[offset..];
    (text.len() <= MAX_CAPTION_PARAGRAPH_BYTES && !text.chars().any(char::is_control))
        .then_some(text)
}

fn picture_caption_paragraphs(picture: &Picture) -> Option<&[Paragraph]> {
    picture
        .caption
        .as_ref()
        .map(|caption| caption.paragraphs.as_slice())
        .filter(|paragraphs| (2..=MAX_CLIPBOARD_PARAGRAPHS).contains(&paragraphs.len()))
}

fn read_picture_caption(picture: &Picture) -> Option<NativePictureCaption> {
    let Some(caption) = &picture.caption else {
        return Some(NativePictureCaption {
            text: String::new(),
            exists: false,
        });
    };
    let (index, start) = DocumentCore::picture_caption_edit_span(caption)?;
    Some(NativePictureCaption {
        text: caption.paragraphs[index].text.chars().skip(start).collect(),
        exists: true,
    })
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePicturePlacement {
    pub treat_as_char: bool,
    pub horz_rel_to: String,
    pub horz_align: String,
    pub horz_offset: i32,
    pub vert_rel_to: String,
    pub vert_align: String,
    pub vert_offset: i32,
    pub text_wrap: String,
    pub allow_overlap: bool,
}

impl NativePicturePlacement {
    pub(super) fn from_common(attr: &crate::model::shape::CommonObjAttr) -> Self {
        Self {
            treat_as_char: attr.treat_as_char,
            horz_rel_to: format!("{:?}", attr.horz_rel_to),
            horz_align: format!("{:?}", attr.horz_align),
            horz_offset: attr.horizontal_offset as i32,
            vert_rel_to: format!("{:?}", attr.vert_rel_to),
            vert_align: format!("{:?}", attr.vert_align),
            vert_offset: attr.vertical_offset as i32,
            text_wrap: format!("{:?}", attr.text_wrap),
            allow_overlap: attr.allow_overlap,
        }
    }

    pub(super) fn valid(&self) -> bool {
        matches!(
            self.horz_rel_to.as_str(),
            "Paper" | "Page" | "Column" | "Para"
        ) && matches!(
            self.horz_align.as_str(),
            "Left" | "Center" | "Right" | "Inside" | "Outside"
        ) && matches!(self.vert_rel_to.as_str(), "Paper" | "Page" | "Para")
            && matches!(
                self.vert_align.as_str(),
                "Top" | "Center" | "Bottom" | "Inside" | "Outside"
            )
            && matches!(
                self.text_wrap.as_str(),
                "Square" | "Tight" | "Through" | "TopAndBottom" | "BehindText" | "InFrontOfText"
            )
            && self.horz_offset.unsigned_abs() <= MAX_PICTURE_SIZE
            && self.vert_offset.unsigned_abs() <= MAX_PICTURE_SIZE
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativePictureObject {
    pub address: NativePictureObjectAddress,
    pub bounds: NativeInteractionBounds,
    pub properties: NativePictureObjectProperties,
    pub can_resize: bool,
    pub can_describe: bool,
}

impl NativePictureObject {
    pub(crate) fn retained_bytes(&self) -> usize {
        let caption_bytes = self
            .properties
            .caption
            .as_ref()
            .map_or(0, |caption| caption.text.capacity());
        let paragraphs = self
            .properties
            .caption_paragraphs
            .as_ref()
            .map_or(0, |paragraphs| {
                paragraphs.iter().fold(
                    paragraphs
                        .capacity()
                        .saturating_mul(std::mem::size_of::<NativePictureCaptionParagraph>()),
                    |bytes, paragraph| bytes.saturating_add(paragraph.text.capacity()),
                )
            });
        caption_bytes.saturating_add(paragraphs).saturating_add(
            self.properties
                .description
                .as_ref()
                .map_or(0, String::capacity),
        )
    }
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeDrawingObject {
    pub address: NativePictureObjectAddress,
    pub bounds: NativeInteractionBounds,
    pub shape_type: &'static str,
}

/// Original embedded file bytes, with no scaling, preview transcoding or recompression.
pub struct NativePictureOriginal {
    pub bytes: Box<[u8]>,
    pub mime_type: &'static str,
    pub extension: &'static str,
}

pub(super) enum DrawingObjectHit<'a> {
    Equation(super::equation_object::NativeEquationObject),
    Picture(PictureHit<'a>),
    Shape(NativeDrawingObject),
}

pub(super) struct PictureHit<'a> {
    address: NativePictureObjectAddress,
    bounds: BoundingBox,
    picture: &'a Picture,
    owner_editable: bool,
}

impl NativeDocumentSession {
    pub fn picture_original(
        &self,
        revision: u64,
        address: &NativePictureObjectAddress,
        limit: usize,
        reserve: impl FnOnce(usize) -> bool,
    ) -> Result<NativePictureOriginal, NativeHostError> {
        use crate::model::bin_data::{content_index, BinDataBytes};

        self.check_revision(revision)?;
        let core = self.document();
        let (picture, _) = address.resolve(core).ok_or_else(|| {
            NativeHostError::InvalidArgument("picture address is outside the document".into())
        })?;
        let contents = &core.document().bin_data_content;
        let resource = content_index(contents, picture.image_attr.bin_data_id)
            .and_then(|index| contents.get(index))
            .ok_or_else(|| {
                NativeHostError::Unsupported("this picture has no embedded original".into())
            })?;
        let size = match &resource.data {
            BinDataBytes::Loaded(bytes) => Some(bytes.len()),
            BinDataBytes::Lazy { resolver, key } => resolver.stable_size_bound(key),
        };
        let budget = size.unwrap_or(limit).min(limit);
        if !reserve(budget) {
            return Err(NativeHostError::LimitExceeded(
                "original image exceeds the buffer budget".into(),
            ));
        }
        let bytes = resource.data.load_limited(budget).ok_or_else(|| {
            NativeHostError::LimitExceeded("original image exceeds the byte limit".into())
        })?;
        if bytes.is_empty() {
            return Err(NativeHostError::Unsupported(
                "this picture has no embedded original".into(),
            ));
        }
        let mime_type = crate::renderer::image_resolver::detect_image_mime_type(&bytes);
        let extension = match mime_type {
            "image/png" => "png",
            "image/jpeg" if resource.extension.eq_ignore_ascii_case("jpeg") => "jpeg",
            "image/jpeg" => "jpg",
            "image/gif" => "gif",
            "image/webp" => "webp",
            "image/bmp" => "bmp",
            "image/tiff" if resource.extension.eq_ignore_ascii_case("tif") => "tif",
            "image/tiff" => "tiff",
            "image/svg+xml" => "svg",
            "image/x-wmf" => "wmf",
            "image/x-emf" => "emf",
            "image/x-pcx" => "pcx",
            "application/postscript" if resource.extension.eq_ignore_ascii_case("ai") => "ai",
            "application/postscript" => "eps",
            _ => "bin",
        };
        Ok(NativePictureOriginal {
            bytes: bytes.into_boxed_slice(),
            mime_type,
            extension,
        })
    }

    pub(super) fn drawing_object_at(
        &self,
        revision: u64,
        page: u32,
        x: f64,
        y: f64,
        include_shapes: bool,
        include_equations: bool,
    ) -> Result<Option<DrawingObjectHit<'_>>, NativeHostError> {
        self.check_revision(revision)?;
        self.check_page(page)?;
        if !x.is_finite() || !y.is_finite() {
            return Err(NativeHostError::InvalidArgument(
                "drawing hit coordinates must be finite".into(),
            ));
        }
        let core = self.document();
        let point = BoundingBox::new(x, y, 0.0, 0.0);
        Ok(core.with_page_tree_cached(page, |tree| {
            Ok(find_drawn_object(
                &tree.root,
                None,
                false,
                &|node, enclosing| {
                    if include_equations && enclosing.is_none() {
                        if let Some(equation) =
                            super::equation_object::equation_from_node(core, node, &point)
                        {
                            return Some(DrawingObjectHit::Equation(equation));
                        }
                    }
                    if include_shapes {
                        if let Some(shape) = drawing_shape(core, node, enclosing, x, y) {
                            return Some(DrawingObjectHit::Shape(shape));
                        }
                    }
                    picture_hit_from_node(core, node, &|_, bounds| bounds.contains(&point))
                        .map(DrawingObjectHit::Picture)
                },
            ))
        })?)
    }
    pub fn picture_object_at(
        &self,
        revision: u64,
        page: u32,
        x: f64,
        y: f64,
    ) -> Result<Option<NativePictureObject>, NativeHostError> {
        if !x.is_finite() || !y.is_finite() {
            return Err(NativeHostError::InvalidArgument(
                "picture hit coordinates must be finite".into(),
            ));
        }
        let point = BoundingBox::new(x, y, 0.0, 0.0);
        self.find_picture_object(revision, page, |_, bounds| bounds.contains(&point))
    }

    pub fn picture_object(
        &self,
        revision: u64,
        page: u32,
        requested: NativePictureObjectAddress,
    ) -> Result<Option<NativePictureObject>, NativeHostError> {
        self.find_picture_object(revision, page, |address, _| address == &requested)
    }

    fn find_picture_object(
        &self,
        revision: u64,
        page: u32,
        matches: impl Fn(&NativePictureObjectAddress, BoundingBox) -> bool,
    ) -> Result<Option<NativePictureObject>, NativeHostError> {
        self.check_revision(revision)?;
        let core = self.document();
        if page >= core.page_count() {
            return Err(NativeHostError::InvalidArgument(
                "picture bounds page is outside the document".into(),
            ));
        }
        Ok(core.with_page_tree_cached(page, |tree| Ok(find_picture(core, &tree.root, &matches)))?)
    }
}

fn picture_address(node: &RenderNode) -> Option<NativePictureObjectAddress> {
    let (section, paragraph, control, cell) = match &node.node_type {
        RenderNodeType::Image(image)
            if image.fill_mode.is_none()
                && image.header_footer_ref.is_none()
                && (image.cell_index.is_none() || image.cell_context.is_some()) =>
        {
            (
                image.section_index?,
                image.para_index?,
                image.control_index?,
                image.cell_context.as_ref(),
            )
        }
        RenderNodeType::Placeholder(placeholder) => {
            let reference = placeholder
                .control_ref
                .as_ref()
                .filter(|r| r.kind == "picture")?;
            (
                reference.section_index,
                reference.para_index,
                reference.control_index,
                placeholder.cell_context.as_ref(),
            )
        }
        _ => return None,
    };
    object_address(section, paragraph, control, cell)
}

/// 그려진 개체가 적어 둔 자리를 네이티브 개체 주소로 옮긴다. 글상자 안이면 없다.
fn object_address(
    section: usize,
    paragraph: usize,
    control: usize,
    cell: Option<&CellContext>,
) -> Option<NativePictureObjectAddress> {
    let (paragraph, cell_path) = match cell {
        Some(cell) => {
            if cell.in_textbox
                || cell.path.is_empty()
                || cell.path.len() > NATIVE_CELL_PATH_MAX_DEPTH
            {
                return None;
            }
            let path = cell
                .path
                .iter()
                .map(|entry| {
                    Some(NativeCellPathEntry {
                        control: u32::try_from(entry.control_index).ok()?,
                        cell: u32::try_from(entry.cell_index).ok()?,
                        paragraph: u32::try_from(entry.cell_para_index).ok()?,
                    })
                })
                .collect::<Option<Vec<_>>>()?;
            (cell.parent_para_index, path)
        }
        None => (paragraph, Vec::new()),
    };
    Some(NativePictureObjectAddress {
        section: u32::try_from(section).ok()?,
        paragraph: u32::try_from(paragraph).ok()?,
        control: u32::try_from(control).ok()?,
        cell_path,
    })
}

fn find_picture(
    core: &DocumentCore,
    node: &RenderNode,
    matches: &impl Fn(&NativePictureObjectAddress, BoundingBox) -> bool,
) -> Option<NativePictureObject> {
    find_drawn_object(node, None, false, &|node, _| {
        picture_hit_from_node(core, node, matches)
    })
    .map(PictureHit::into_object)
}

fn find_drawn_object<'a, T>(
    node: &'a RenderNode,
    table: Option<&'a RenderNode>,
    in_group: bool,
    hit: &impl Fn(&RenderNode, Option<&RenderNode>) -> Option<T>,
) -> Option<T> {
    if node.node_type.is_page_area() || matches!(node.node_type, RenderNodeType::FootnoteArea) {
        return None;
    }
    let containing_table = if matches!(node.node_type, RenderNodeType::Table(_)) {
        Some(node)
    } else {
        table
    };
    let group = matches!(node.node_type, RenderNodeType::Group(_));
    node.children
        .iter()
        .rev()
        .find_map(|child| find_drawn_object(child, containing_table, in_group || group, hit))
        // 묶음 안의 묶음은 바깥 묶음과 주소가 같다. 고르는 개체는 바깥 묶음 하나다.
        .or_else(|| hit(node, table).filter(|_| !(in_group && group)))
}

fn picture_hit_from_node<'a>(
    core: &'a DocumentCore,
    node: &RenderNode,
    matches: &impl Fn(&NativePictureObjectAddress, BoundingBox) -> bool,
) -> Option<PictureHit<'a>> {
    let address = picture_address(node)?;
    let bounds = node.bbox;
    if ![bounds.x, bounds.y, bounds.width, bounds.height]
        .into_iter()
        .all(f64::is_finite)
        || bounds.width <= 0.0
        || bounds.height <= 0.0
        || !matches(&address, bounds)
    {
        return None;
    }
    let (picture, owner_editable) = address.resolve(core)?;
    Some(PictureHit {
        address,
        bounds,
        picture,
        owner_editable,
    })
}

impl PictureHit<'_> {
    pub(super) fn into_object(self) -> NativePictureObject {
        let Self {
            address,
            bounds,
            picture,
            owner_editable,
        } = self;
        let placement = Some(NativePicturePlacement::from_common(&picture.common));
        let caption = read_picture_caption(picture);
        let caption_paragraphs = picture_caption_paragraphs(picture).map(|paragraphs| {
            paragraphs
                .iter()
                .map(
                    |paragraph| match editable_caption_paragraph_text(paragraph) {
                        Some(text) => NativePictureCaptionParagraph {
                            text: text.to_owned(),
                            editable: true,
                        },
                        None => NativePictureCaptionParagraph {
                            text: paragraph
                                .text
                                .chars()
                                .filter(|ch| !ch.is_control())
                                .take(200)
                                .collect(),
                            editable: false,
                        },
                    },
                )
                .collect()
        });
        let (crop_extent_width, crop_extent_height) = DocumentCore::picture_crop_extent_hu(picture);
        NativePictureObject {
            address,
            bounds: NativeInteractionBounds {
                x: bounds.x,
                y: bounds.y,
                width: bounds.width,
                height: bounds.height,
            },
            properties: NativePictureObjectProperties {
                width: picture.common.width,
                height: picture.common.height,
                original_width: picture.shape_attr.original_width,
                original_height: picture.shape_attr.original_height,
                treat_as_char: picture.common.treat_as_char,
                size_protect: picture.common.size_protect,
                locked: is_locked(picture) || !owner_editable,
                description: author_description(&picture.common),
                placement,
                caption,
                caption_paragraphs,
                transform: NativePictureTransform::read(picture),
                // Keep the signed 32-bit desktop wire fields while validating
                // edits against the full image extent in the core.
                crop_extent_width: i32::try_from(crop_extent_width).unwrap_or(i32::MAX),
                crop_extent_height: i32::try_from(crop_extent_height).unwrap_or(i32::MAX),
            },
            can_resize: owner_editable && can_resize(picture),
            can_describe: owner_editable && !is_locked(picture),
        }
    }
}

/// 묶은 개체는 자식이 아니라 묶음 상자 전체를 한 개체로 고른다.
fn drawing_group(
    core: &DocumentCore,
    node: &RenderNode,
    group: &GroupNode,
    x: f64,
    y: f64,
) -> Option<NativeDrawingObject> {
    let bbox = node.bbox;
    if !bbox.contains(&BoundingBox::new(x, y, 0.0, 0.0)) {
        return None;
    }
    let address = object_address(
        group.section_index?,
        group.para_index?,
        group.control_index?,
        group.cell_context.as_ref(),
    )?;
    let position = NativeTextPosition {
        section: address.section,
        paragraph: address.paragraph,
        scalar_offset: 0,
        cell_path: address.cell_path.clone(),
        inline_affinity: 0,
    };
    let owner = core.native_text_paragraph(&position).ok()?;
    let Control::Shape(shape) = owner.controls.get(address.control as usize)? else {
        return None;
    };
    matches!(**shape, ShapeObject::Group(_)).then(|| NativeDrawingObject {
        address,
        bounds: NativeInteractionBounds {
            x: bbox.x,
            y: bbox.y,
            width: bbox.width.max(1.0),
            height: bbox.height.max(1.0),
        },
        shape_type: "group",
    })
}

fn drawing_shape(
    core: &DocumentCore,
    node: &RenderNode,
    enclosing_table: Option<&RenderNode>,
    x: f64,
    y: f64,
) -> Option<NativeDrawingObject> {
    if let RenderNodeType::Group(group) = &node.node_type {
        return drawing_group(core, node, group, x, y);
    }
    macro_rules! address {
        ($shape:expr) => {{
            let shape = $shape;
            (
                shape.section_index?,
                shape.para_index?,
                shape.control_index?,
                shape.cell_index,
                shape.cell_para_index,
                shape.outer_table_control_index,
            )
        }};
    }
    let (address, transform, line) = match &node.node_type {
        RenderNodeType::Line(shape) => (
            address!(shape),
            shape.transform,
            Some((shape.x1, shape.y1, shape.x2, shape.y2)),
        ),
        RenderNodeType::Rectangle(shape) if !shape.picture_border => {
            (address!(shape), shape.transform, None)
        }
        RenderNodeType::Ellipse(shape) => (address!(shape), shape.transform, None),
        RenderNodeType::Path(shape) => {
            (address!(shape), shape.transform, shape.connector_endpoints)
        }
        _ => return None,
    };
    let bbox = node.bbox;
    let transform: ShapeTransform = transform;
    let [a, b, c, d, e, f] = transform.matrix_about(bbox);
    let det = a * d - b * c;
    if !det.is_finite() || det.abs() < 1e-12 {
        return None;
    }
    let (local_x, local_y) = (
        (d * (x - e) - c * (y - f)) / det,
        (a * (y - f) - b * (x - e)) / det,
    );
    let hit = if let Some((x1, y1, x2, y2)) = line {
        let (dx, dy) = (x2 - x1, y2 - y1);
        let length = dx * dx + dy * dy;
        let fraction = if length > 0.0 {
            (((local_x - x1) * dx + (local_y - y1) * dy) / length).clamp(0.0, 1.0)
        } else {
            0.0
        };
        (local_x - x1 - fraction * dx).hypot(local_y - y1 - fraction * dy) <= 4.0
    } else if matches!(node.node_type, RenderNodeType::Ellipse(_))
        && bbox.width > 0.0
        && bbox.height > 0.0
    {
        ((local_x - bbox.x) * 2.0 / bbox.width - 1.0)
            .hypot((local_y - bbox.y) * 2.0 / bbox.height - 1.0)
            <= 1.0
    } else {
        bbox.contains(&BoundingBox::new(local_x, local_y, 0.0, 0.0))
    };
    if !hit {
        return None;
    }
    let (section, paragraph, control, cell, cell_paragraph, table) = address;
    let position = match (cell, cell_paragraph, table, enclosing_table) {
        (None, None, None, None) => NativeTextPosition {
            section: section.try_into().ok()?,
            paragraph: paragraph.try_into().ok()?,
            scalar_offset: 0,
            cell_path: Vec::new(),
            inline_affinity: 0,
        },
        (Some(index), Some(para), Some(_), Some(container)) => {
            let RenderNodeType::Table(meta) = &container.node_type else {
                return None;
            };
            let table =
                super::table_cell_selection::LayoutTableAddress::from_node(container, meta)?;
            let mut position = table.cell_position(index)?;
            position.cell_path.last_mut()?.paragraph = para.try_into().ok()?;
            position
        }
        _ => return None,
    };
    let model = core.native_text_paragraph(&position).ok()?;
    let Control::Shape(shape) = model.controls.get(control)? else {
        return None;
    };
    let shape_type = match shape.as_ref() {
        ShapeObject::Line(_) => "line",
        ShapeObject::Rectangle(_) => "rectangle",
        ShapeObject::Ellipse(_) => "ellipse",
        ShapeObject::Arc(_) => "arc",
        ShapeObject::Polygon(_) => "polygon",
        ShapeObject::Curve(_) => "curve",
        _ => return None,
    };
    let points = [
        (bbox.x, bbox.y),
        (bbox.x + bbox.width, bbox.y),
        (bbox.x, bbox.y + bbox.height),
        (bbox.x + bbox.width, bbox.y + bbox.height),
    ];
    let corners = points.map(|(x, y)| (a * x + c * y + e, b * x + d * y + f));
    if !corners.iter().all(|(x, y)| x.is_finite() && y.is_finite()) {
        return None;
    }
    let left = corners
        .iter()
        .map(|point| point.0)
        .fold(f64::INFINITY, f64::min);
    let top = corners
        .iter()
        .map(|point| point.1)
        .fold(f64::INFINITY, f64::min);
    let right = corners
        .iter()
        .map(|point| point.0)
        .fold(f64::NEG_INFINITY, f64::max);
    let bottom = corners
        .iter()
        .map(|point| point.1)
        .fold(f64::NEG_INFINITY, f64::max);
    Some(NativeDrawingObject {
        address: NativePictureObjectAddress {
            section: position.section,
            paragraph: position.paragraph,
            control: u32::try_from(control).ok()?,
            cell_path: position.cell_path,
        },
        bounds: NativeInteractionBounds {
            x: left,
            y: top,
            width: (right - left).max(1.0),
            height: (bottom - top).max(1.0),
        },
        shape_type,
    })
}

fn is_locked(picture: &Picture) -> bool {
    picture.common.locked || picture.lock
}

fn can_resize(picture: &Picture) -> bool {
    !is_locked(picture)
        && !picture.common.size_protect
        && picture.common.width_criterion == SizeCriterion::Absolute
        && picture.common.height_criterion == SizeCriterion::Absolute
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct NativePictureInsertOptions {
    pub placement: NativePictureInsertPlacement,
    pub width_mm: Option<f64>,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum NativePictureInsertPlacement {
    After {
        section: u32,
        paragraph: u32,
        scalar_offset: u32,
    },
    Cell {
        position: NativeTextPosition,
    },
    End,
}

#[derive(Clone, Copy)]
enum PictureSizing {
    FitPage,
    BodyWidth(Option<f64>),
}

struct EncodedPicture<'a> {
    bytes: &'a [u8],
    extension: &'static str,
    width: u32,
    height: u32,
}
impl<'a> EncodedPicture<'a> {
    fn read(bytes: &'a [u8]) -> Result<Self, NativeHostError> {
        let (extension, width, height) = validate_image(bytes)?;
        Ok(Self {
            bytes,
            extension,
            width,
            height,
        })
    }

    fn insert(
        &self,
        core: &mut DocumentCore,
        position: &NativeTextPosition,
        sizing: PictureSizing,
    ) -> Result<(), HwpError> {
        let (bytes, extension, natural_width, natural_height) =
            (self.bytes, self.extension, self.width, self.height);
        let section = position.section as usize;
        let paragraph = position.paragraph as usize;
        let path = legacy_cell_path(&position.cell_path);
        let model = &core.document().sections[section];
        let columns = DocumentCore::find_column_def_for_paragraph(&model.paragraphs, paragraph);
        let layout = PageLayoutInfo::from_page_def(&model.section_def.page_def, &columns, core.dpi);
        let content_width = if path.is_empty() {
            let width = core
                .get_column_area_for_paragraph(section, paragraph)
                .map_or(layout.body_area.width, |(_, _, width)| width);
            px_to_hwpunit(width, core.dpi)
        } else {
            let metrics = core
                .resolve_innermost_cell_metrics(section, paragraph, &path)
                .ok_or_else(|| HwpError::RenderError("picture cell width is unavailable".into()))?;
            metrics.width.saturating_sub(metrics.horizontal_padding)
        };
        let natural_width_hu = f64::from(natural_width * HWPUNIT_PER_PIXEL);
        let natural_height_hu = f64::from(natural_height * HWPUNIT_PER_PIXEL);
        let max_width = content_width.clamp(1, MAX_PICTURE_SIZE as i32);
        let max_height =
            px_to_hwpunit(layout.body_area.height, core.dpi).clamp(1, MAX_PICTURE_SIZE as i32);
        let scale = match sizing {
            PictureSizing::FitPage => (f64::from(max_width) / natural_width_hu)
                .min(f64::from(max_height) / natural_height_hu)
                .min(1.0),
            PictureSizing::BodyWidth(width_mm) => {
                let requested =
                    width_mm.map_or(natural_width_hu, |mm| (mm * 7200.0 / 25.4).round());
                (requested.min(f64::from(max_width)) / natural_width_hu)
                    .min(f64::from(MAX_PICTURE_SIZE) / natural_height_hu)
            }
        };
        let width = (natural_width_hu * scale).round().max(1.0) as u32;
        let height = (natural_height_hu * scale).round().max(1.0) as u32;
        let insert = if path.is_empty() {
            DocumentCore::insert_picture_native
        } else {
            DocumentCore::insert_picture_in_cell_native
        };
        let inserted = insert(
            core,
            section,
            paragraph,
            position.scalar_offset as usize,
            &path,
            bytes,
            width,
            height,
            natural_width,
            natural_height,
            extension,
            "",
            None,
            None,
        )?;
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct InsertedPicture {
            control_idx: usize,
        }
        let result: InsertedPicture = serde_json::from_str(&inserted)
            .map_err(|error| HwpError::RenderError(error.to_string()))?;
        // Both core constructors create floating pictures. Inline placement
        // follows the inserted paragraph in the text flow.
        if path.is_empty() {
            core.set_picture_properties_native(
                section,
                paragraph,
                result.control_idx,
                r#"{"treatAsChar":true}"#,
            )?;
        } else {
            core.set_cell_picture_properties_by_path_native(
                section,
                paragraph,
                &DocumentCore::format_path_json(&path),
                result.control_idx,
                // Inline layout sizes the cell through its paragraphs. The floating
                // placement flag would resize it to this picture alone.
                r#"{"treatAsChar":true,"restrictInPage":false}"#,
            )?;
        }

        Ok(())
    }
}

impl NativeEditor {
    /// Insert encoded picture bytes at the ordinary collapsed body or table-cell caret.
    pub fn insert_picture(
        &mut self,
        revision: u64,
        bytes: &[u8],
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        let picture = EncodedPicture::read(bytes)?;
        self.insert_display_object(revision, "insertPicture", |core, p| {
            picture.insert(core, p, PictureSizing::FitPage)
        })
    }

    /// Insert inline at an observed body/cell position or after the final document content.
    /// The original selection, image bytes, size and placement share one undo snapshot.
    pub fn insert_picture_at(
        &mut self,
        revision: u64,
        bytes: &[u8],
        options: NativePictureInsertOptions,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.check_edit_ready(revision)?;
        if options
            .width_mm
            .is_some_and(|width| !width.is_finite() || !(5.0..=400.0).contains(&width))
        {
            return Err(NativeHostError::InvalidArgument(
                "picture width must be 5..400 mm".into(),
            ));
        }
        let picture = EncodedPicture::read(bytes)?;
        let before = self.selection().clone();
        self.edit_explicit_ranges_transaction(revision, |core| {
            let position = match options.placement {
                NativePictureInsertPlacement::After {
                    section,
                    paragraph,
                    scalar_offset,
                } => {
                    let at = NativeTextPosition {
                        section,
                        paragraph,
                        scalar_offset,
                        cell_path: vec![],
                        inline_affinity: 0,
                    };
                    Self::validate_selection(
                        core,
                        &NativeTextSelection {
                            anchor: at.clone(),
                            focus: at.clone(),
                        },
                    )?;
                    at
                }
                NativePictureInsertPlacement::Cell { position } => {
                    let paragraph =
                        super::commands::check_structural_cell_paragraph(core, &position)?;
                    if position.cell_path.is_empty() || core.native_is_shape_text(&position) {
                        return Err(NativeHostError::InvalidArgument(
                            "picture cell placement requires a table-cell paragraph".into(),
                        ));
                    }
                    super::table_cell_selection::resolve_table(core, &position)?;
                    if super::commands::grapheme_span(
                        &paragraph.text,
                        position.scalar_offset,
                        false,
                    )
                    .0 != position.scalar_offset
                    {
                        return Err(NativeHostError::InvalidArgument(
                            "picture cell placement requires a grapheme boundary".into(),
                        ));
                    }
                    position
                }
                NativePictureInsertPlacement::End => {
                    let sections = &core.document().sections;
                    let section = sections.len().checked_sub(1).ok_or_else(|| {
                        NativeHostError::InvalidArgument("document has no section".into())
                    })?;
                    let paragraphs = &sections[section].paragraphs;
                    let mut paragraph = paragraphs.len().checked_sub(1).ok_or_else(|| {
                        NativeHostError::InvalidArgument("section has no paragraph".into())
                    })?;
                    let last = &paragraphs[paragraph];
                    if !last.text.is_empty()
                        || last
                            .controls
                            .iter()
                            .any(|c| !matches!(c, Control::SectionDef(_) | Control::ColumnDef(_)))
                    {
                        paragraph += 1;
                        core.insert_paragraph_native(section, paragraph)?;
                    }
                    NativeTextPosition {
                        section: section as u32,
                        paragraph: paragraph as u32,
                        scalar_offset: 0,
                        cell_path: vec![],
                        inline_affinity: 0,
                    }
                }
            };
            picture.insert(core, &position, PictureSizing::BodyWidth(options.width_mm))?;
            if Self::validate_selection(core, &before).is_ok() {
                return Ok(before);
            }
            if position.cell_path.is_empty() {
                return editable_selection_near_object(core, position);
            }
            if let Some(selection) = existing_object_caret(core, position.clone())? {
                return Ok(selection);
            }
            // A document can consist of a single table. Find another usable cell before adding
            // a paragraph. A new caret, when required, belongs inside the approved destination.
            let mut parent = position.clone();
            while !parent.cell_path.is_empty() {
                if let Ok(table) = super::table_cell_selection::table_of(core, &parent) {
                    for index in 0..table.cells.len() {
                        if let Some(point) = super::table_cell_selection::position_in_cell(
                            core, &parent, table, index,
                        )
                        .filter(|p| {
                            core.check_native_interaction_support(p).is_ok()
                                && core.native_editable_text_paragraph(p).is_ok()
                        }) {
                            return Ok(NativeTextSelection {
                                anchor: point.clone(),
                                focus: point,
                            });
                        }
                    }
                }
                parent.cell_path.pop();
            }
            let path = legacy_cell_path(&position.cell_path);
            core.insert_paragraphs_after_cell_by_path(
                position.section as usize,
                position.paragraph as usize,
                &path,
                &[String::new()],
                None,
            )?;
            let mut caret = position;
            let next = caret.leaf_paragraph().checked_add(1).ok_or_else(|| {
                NativeHostError::LimitExceeded("cell paragraph address range exhausted".into())
            })?;
            caret.set_leaf_paragraph(next);
            caret.scalar_offset = 0;
            Ok(NativeTextSelection {
                anchor: caret.clone(),
                focus: caret,
            })
        })
    }

    pub(super) fn delete_picture_object(
        &mut self,
        revision: u64,
        address: NativePictureObjectAddress,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let core = self.session().document();
        let (picture, owner_editable) = address.resolve(core).ok_or_else(|| {
            NativeHostError::InvalidArgument("picture address is outside the document".into())
        })?;
        if !owner_editable || !super::object_deletion::can_delete_picture(picture) {
            return Err(NativeHostError::Unsupported(
                "locked pictures and pictures in protected cells cannot be deleted".into(),
            ));
        }

        let position = NativeTextPosition {
            section: address.section,
            paragraph: address.paragraph,
            scalar_offset: 0,
            cell_path: address.cell_path,
            inline_affinity: 0,
        };
        let owner = core.native_editable_text_paragraph(&position)?;
        let control = address.control as usize;
        let direct_picture = matches!(&owner.controls[control], Control::Picture(_));
        let caret = object_start(owner, position, control)?;
        let section = caret.section as usize;
        let paragraph = caret.paragraph as usize;
        let path = legacy_cell_path(&caret.cell_path);

        self.edit_explicit_ranges_transaction(revision, |core| {
            if !path.is_empty() {
                let path = DocumentCore::format_path_json(&path);
                core.delete_cell_picture_control_by_path_native(
                    section, paragraph, &path, control,
                )?;
            } else if direct_picture {
                core.delete_picture_control_native(section, paragraph, control)?;
            } else {
                core.delete_control_native(section, paragraph, control)?;
            }
            editable_selection_near_object(core, caret)
        })
    }

    pub(super) fn resize_picture_object(
        &mut self,
        revision: u64,
        address: NativePictureObjectAddress,
        width: Option<u32>,
        height: Option<u32>,
        description: Option<&str>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        self.update_picture_object(
            revision,
            address,
            (width, height),
            None,
            (None, None),
            None,
            description,
        )
    }

    pub(super) fn update_picture_object(
        &mut self,
        revision: u64,
        address: NativePictureObjectAddress,
        dimensions: (Option<u32>, Option<u32>),
        placement: Option<NativePicturePlacement>,
        caption: (Option<String>, Option<BTreeMap<String, String>>),
        transform: Option<NativePictureTransform>,
        description: Option<&str>,
    ) -> Result<NativeEditOutcome, NativeHostError> {
        let (width, height) = dimensions;
        let (caption_text, caption_paragraph_edits) = caption;
        let (picture, owner_editable) =
            address.resolve(self.session().document()).ok_or_else(|| {
                NativeHostError::InvalidArgument("picture address is outside the document".into())
            })?;
        if description.is_some() && (!owner_editable || is_locked(picture)) {
            return Err(NativeHostError::Unsupported(
                "a locked picture cannot be described".into(),
            ));
        }
        let width = width.filter(|v| *v != picture.common.width);
        let height = height.filter(|v| *v != picture.common.height);
        if (width.is_some() || height.is_some()) && (!owner_editable || !can_resize(picture)) {
            return Err(NativeHostError::Unsupported(
                "picture resizing requires an unprotected picture with absolute dimensions".into(),
            ));
        }
        if [width, height]
            .into_iter()
            .flatten()
            .any(|v| !(1..=MAX_PICTURE_SIZE).contains(&v))
        {
            return Err(NativeHostError::InvalidArgument(format!(
                "picture dimensions must be 1..={MAX_PICTURE_SIZE} HWPUNIT"
            )));
        }
        if (placement.is_some()
            || caption_text.is_some()
            || caption_paragraph_edits.is_some()
            || transform.is_some())
            && (!owner_editable || picture.common.locked || picture.lock)
        {
            return Err(NativeHostError::Unsupported(
                "picture properties require an unlocked picture and owner".into(),
            ));
        }
        if placement.as_ref().is_some_and(|value| !value.valid()) {
            return Err(NativeHostError::InvalidArgument(
                "invalid picture placement".into(),
            ));
        }
        let placement = placement
            .filter(|value| *value != NativePicturePlacement::from_common(&picture.common));
        if caption_text.is_some() && caption_paragraph_edits.is_some() {
            return Err(NativeHostError::InvalidArgument(
                "send either caption text or caption paragraph edits".into(),
            ));
        }
        let caption_text = if let Some(text) = caption_text {
            if text.len() > MAX_CAPTION_PARAGRAPH_BYTES || text.chars().any(char::is_control) {
                return Err(NativeHostError::InvalidArgument(
                    "caption must be a single text paragraph up to 4096 bytes".into(),
                ));
            }
            let previous = read_picture_caption(picture).ok_or_else(|| {
                NativeHostError::Unsupported(
                    "caption editing cannot include non-numbering controls".into(),
                )
            })?;
            (text != previous.text).then_some(text)
        } else {
            None
        };
        let mut changed_caption_paragraphs = BTreeMap::new();
        if let Some(edits) = caption_paragraph_edits.filter(|edits| !edits.is_empty()) {
            let paragraphs = picture_caption_paragraphs(picture).ok_or_else(|| {
                NativeHostError::Unsupported("picture caption paragraphs cannot be edited".into())
            })?;
            for (key, text) in edits {
                let index = key
                    .parse::<usize>()
                    .ok()
                    .filter(|index| index.to_string() == key)
                    .ok_or_else(|| {
                        NativeHostError::InvalidArgument("invalid caption paragraph index".into())
                    })?;
                let paragraph = paragraphs.get(index).ok_or_else(|| {
                    NativeHostError::InvalidArgument("caption paragraph index out of range".into())
                })?;
                let previous = editable_caption_paragraph_text(paragraph).ok_or_else(|| {
                    NativeHostError::Unsupported("this caption paragraph is read-only".into())
                })?;
                if text.len() > MAX_CAPTION_PARAGRAPH_BYTES || text.chars().any(char::is_control) {
                    return Err(NativeHostError::InvalidArgument(
                        "caption must be a single text paragraph up to 4096 bytes".into(),
                    ));
                }
                if text != previous {
                    changed_caption_paragraphs.insert(index, text);
                }
            }
        }
        let transforms = transform
            .map(|value| value.changes(picture))
            .transpose()?
            .unwrap_or_default();
        let described = description.filter(|text| {
            author_description(&picture.common)
                .as_deref()
                .unwrap_or_default()
                != text.trim()
        });
        let change_properties = !(width.is_none()
            && height.is_none()
            && placement.is_none()
            && caption_text.is_none()
            && changed_caption_paragraphs.is_empty()
            && transforms.is_empty());
        if !change_properties && described.is_none() {
            return Ok(self.outcome(false, false));
        }
        let section = address.section as usize;
        let paragraph = address.paragraph as usize;
        let control = address.control as usize;
        let selection = self.selection().clone();
        let mut properties = serde_json::Value::Object(transforms);
        properties["width"] = json!(width);
        properties["height"] = json!(height);
        if let Some(placement) = placement {
            let serde_json::Value::Object(fields) = json!(placement) else {
                unreachable!()
            };
            for (key, value) in fields {
                properties[key] = value;
            }
        }
        if let Some(caption_text) = caption_text {
            properties["hasCaption"] = json!(true);
            properties["captionText"] = json!(caption_text);
        }
        if !changed_caption_paragraphs.is_empty() {
            properties["captionParagraphEdits"] = json!(changed_caption_paragraphs);
        }
        let properties = properties.to_string();
        self.edit_explicit_ranges_transaction(revision, |core| {
            if change_properties {
                if address.cell_path.is_empty() {
                    core.set_picture_properties_native(section, paragraph, control, &properties)?;
                } else {
                    let path =
                        DocumentCore::format_path_json(&legacy_cell_path(&address.cell_path));
                    core.set_cell_picture_properties_by_path_native(
                        section,
                        paragraph,
                        &path,
                        control,
                        &properties,
                    )?;
                }
            }
            if let Some(text) = described {
                let address = DescribedObjectAddress {
                    section,
                    para: paragraph,
                    control,
                    cell_path: legacy_cell_path(&address.cell_path),
                };
                core.set_object_description_native(&address, text)?;
            }
            Ok(selection)
        })
    }
}

fn validate_image(bytes: &[u8]) -> Result<(&'static str, u32, u32), NativeHostError> {
    if bytes.len() > MAX_PICTURE_BYTES {
        return Err(NativeHostError::LimitExceeded(format!(
            "picture data exceeds {MAX_PICTURE_BYTES} bytes"
        )));
    }
    let invalid_format =
        || NativeHostError::InvalidArgument("picture must be a PNG or JPEG".into());
    let format = image::guess_format(bytes).map_err(|_| invalid_format())?;
    let extension = match format {
        ImageFormat::Png => "png",
        ImageFormat::Jpeg => "jpg",
        _ => return Err(invalid_format()),
    };
    let invalid_data =
        |_| NativeHostError::InvalidArgument("picture data cannot be decoded".into());
    let reader = ImageReader::with_format(Cursor::new(bytes), format);
    let decoder = reader.into_decoder().map_err(invalid_data)?;
    let (width, height) = decoder.dimensions();
    if width == 0
        || height == 0
        || width > MAX_IMAGE_AXIS
        || height > MAX_IMAGE_AXIS
        || u64::from(width) * u64::from(height) > MAX_IMAGE_PIXELS
    {
        return Err(NativeHostError::LimitExceeded(
            "picture pixel dimensions are outside the supported range".into(),
        ));
    }
    DynamicImage::from_decoder(decoder).map_err(invalid_data)?;
    Ok((extension, width, height))
}
