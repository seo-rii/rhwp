//! 구형 HWP5 그림 자르기의 관계형 회귀. 원본 모서리를 잘못 추정한 경우와
//! 명시한 좌표계를 구분해 조판 트리의 원본 크기와 SVG의 자르기 창을 확인한다.
//! JPEG는 1670×1038의 SOF0 치수만 담아 픽셀 디코딩에 의존하지 않는다.

use rhwp::document_core::DocumentCore;
use rhwp::model::control::Control;
use rhwp::model::image::CropInfo;
use rhwp::model::shape::{GroupShape, ShapeObject};
use rhwp::renderer::render_tree::{
    BoundingBox, ImageNode, PageRenderTree, RenderNode, RenderNodeType,
};
use rhwp::renderer::svg::SvgRenderer;

const JPEG: &[u8] = &[
    0xff, 0xd8, 0xff, 0xc0, 0, 17, 8, 4, 14, 6, 134, 3, 1, 17, 0, 2, 17, 1, 3, 17, 1, 0xff, 0xd9, 0,
];
type Crop = (i32, i32, i32, i32);
type Size = (u32, u32);
const UPPER: Crop = (0, 0, 79421, 17435);
const MIDDLE: Crop = (0, 19435, 112282, 56213);
const SIDE: Crop = (79465, 1652, 112282, 17446);
const LOWER: Crop = (0, 59103, 68406, 75908);

fn collect_images<'a>(node: &'a RenderNode, images: &mut Vec<&'a ImageNode>) {
    if let RenderNodeType::Image(image) = &node.node_type {
        images.push(image);
    }
    for child in &node.children {
        collect_images(child, images);
    }
}

/// 한 BinData를 공유하는 묶음을 실제로 배치하고 각 원본 창에 대응하는 출력 좌표계를 읽는다.
fn grouped_sizes(pieces: &[(Crop, Option<Size>)]) -> Vec<Option<Size>> {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_picture_native(
        0,
        0,
        0,
        &[],
        JPEG,
        6000,
        6000,
        1670,
        1038,
        "jpg",
        "",
        None,
        None,
    )
    .unwrap();
    let mut document = core.document().clone();
    assert!(document.layout_profile().hwp5_container());
    let controls = &mut document.sections[0].paragraphs[0].controls;
    let slot = controls
        .iter()
        .position(|c| matches!(c, Control::Picture(_)))
        .expect("삽입한 그림");
    let Control::Picture(source) = controls.remove(slot) else {
        unreachable!()
    };
    let mut group = GroupShape {
        common: source.common.clone(),
        shape_attr: source.shape_attr.clone(),
        ..Default::default()
    };
    group.common.width = 6000 * pieces.len() as u32;
    group.shape_attr.original_width = group.common.width;
    group.shape_attr.current_width = group.common.width;
    for (index, &((left, top, right, bottom), size)) in pieces.iter().enumerate() {
        let mut child = source.clone();
        child.crop = CropInfo {
            left,
            top,
            right,
            bottom,
        };
        child.img_dim = size.unwrap_or_default();
        child.shape_attr.offset_x = index as i32 * 6000;
        group.children.push(ShapeObject::Picture(child));
    }
    controls.insert(slot, Control::Shape(Box::new(ShapeObject::Group(group))));
    core.set_document(document);
    let tree = core.build_page_render_tree(0).unwrap();
    let mut images = Vec::new();
    collect_images(&tree.root, &mut images);
    assert_eq!(images.len(), pieces.len());
    pieces
        .iter()
        .map(|&(crop, _)| {
            let image = images
                .iter()
                .find(|image| image.crop == Some(crop))
                .expect("묶음 안의 각 자르기 창은 그대로 유지한다");
            assert_eq!(image.bin_data_id, source.image_attr.bin_data_id);
            image.original_size_hu
        })
        .collect()
}

#[test]
fn grouped_crops_share_a_window_only_with_independent_source_evidence() {
    // 전남 색채 지침 10쪽. 한컴 2020 Print JPEG의 세로 원본 범위는
    // 0..236, 256..752, 19..236, 785..1015 (인쇄용 여분 포함)이다.
    let upper = (UPPER, None);
    let middle = (MIDDLE, None);
    let side = (SIDE, None);
    let lower = (LOWER, None);
    assert_eq!(grouped_sizes(&[upper, middle, side]), [None; 3]);
    assert_eq!(grouped_sizes(&[lower, upper]), [None; 2]);
    assert_eq!(
        grouped_sizes(&[lower, middle, upper, side]),
        [Some((125250, 77850)); 4]
    );

    // 한 조각만 명시한 imgDim은 이웃에게 전파하지 않고 그 조각에서 보존한다.
    let explicit = Some((79421, 17435));
    assert_eq!(
        grouped_sizes(&[lower, side, (UPPER, explicit)]),
        [None, None, explicit]
    );
    let outside = (0, 0, 125251, 17435);
    assert_eq!(grouped_sizes(&[lower, side, (outside, None)]), [None; 3]);
}

fn lower_view_box(size: Option<Size>) -> Vec<f64> {
    let mut image = ImageNode::new(7, Some(JPEG.to_vec()));
    image.crop = Some(LOWER);
    image.original_size_hu = size;
    let mut tree = PageRenderTree::new(0, 300.0, 200.0);
    tree.root.children.push(RenderNode::new(
        1,
        RenderNodeType::Image(image),
        BoundingBox::new(0.0, 0.0, 200.0, 100.0),
    ));
    let mut renderer = SvgRenderer::new();
    renderer.render_tree(&tree);
    let (_, nested) = renderer
        .output()
        .split_once("<svg x=")
        .expect("그림의 자르기 창");
    let (tag, _) = nested.split_once('>').unwrap();
    let (_, view_box) = tag.split_once("viewBox=\"").unwrap();
    view_box
        .split_once('"')
        .unwrap()
        .0
        .split_whitespace()
        .map(|number| number.parse().unwrap())
        .collect()
}

#[test]
fn legacy_picture_crop_recovers_from_disjoint_inferred_scale() {
    // 2012년 전남 색채 지침에서 오른쪽 잘린 끝을 전체 폭으로 보면
    // 아래쪽 조각이 비트맵 바깥으로 밀린다. 원본 크기 생략 시 75 HU/px를 적용한다.
    assert_eq!(
        lower_view_box(None),
        [0.0, 59103.0 / 75.0, 68406.0 / 75.0, 16805.0 / 75.0]
    );
    // 명시한 크기로 의도적으로 빈 창을 지정할 수 있다.
    assert!(lower_view_box(Some((68406, 42500)))[1] >= 1038.0);
}
