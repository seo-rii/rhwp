//! 관계형. 합성 표의 글자 배치, 겹침 순서와 원본 순번을 화면 레이어로 그대로 전달한다.
//! 주석 갱신 2026-12-22T09:16:45+09:00. 이관 전 `src/paint/builder/tests.rs`의 마지막 변경 2026-12-20T21:32:59+09:00 (d1fe05b3720de8134bbdfc77260b1a99c132c830).
//! 메모리에서 만든 렌더 트리의 속성을 대조한다. 원본 문서나 PDF 시각 측정은 사용하지 않는다.

use rhwp::model::shape::TextWrap;
use rhwp::paint::{LayerBuilder, LayerNodeKind, RenderProfile};
use rhwp::renderer::render_tree::{
    BoundingBox, PageRenderTree, RenderLayerInfo, RenderNode, RenderNodeType, TableNode,
};

#[test]
fn copies_render_layer_metadata_to_layer_node() {
    let mut tree = PageRenderTree::new(0, 100.0, 100.0);
    let layer = RenderLayerInfo::new(Some(TextWrap::BehindText), 7, 42);
    let table = RenderNode::new(
        1,
        RenderNodeType::Table(TableNode {
            row_count: 1,
            col_count: 1,
            border_fill_id: 0,
            section_index: Some(0),
            para_index: Some(0),
            control_index: Some(0),
            cell_context: None,
        }),
        BoundingBox::new(0.0, 0.0, 10.0, 10.0),
    )
    .with_layer(layer);
    tree.root.children.push(table);

    let mut builder = LayerBuilder::new(RenderProfile::Screen);
    let layer_tree = builder.build(&tree);
    let LayerNodeKind::Group { children, .. } = &layer_tree.root.kind else {
        panic!("expected root group");
    };
    let copied = children[0].layer.expect("table layer copied");

    assert_eq!(copied.text_wrap, Some(TextWrap::BehindText));
    assert_eq!(copied.z_order, 7);
    assert_eq!(copied.stable_index, 42);
}
