//! 합성 목차의 관계형 회귀. 가운데 탭 뒤 공백을 어느 글자 모양에 포함하든
//! 공백과 쪽번호를 합한 블록의 중심은 같은 탭 정지에 놓여야 한다.

use rhwp::model::document::DocInfo;
use rhwp::model::footnote::FootnoteShape;
use rhwp::model::page::{ColumnDef, PageDef};
use rhwp::model::paragraph::{CharShapeRef, LineSeg, Paragraph};
use rhwp::model::style::{Alignment, CharShape, ParaShape, TabDef, TabItem};
use rhwp::renderer::composer::compose_paragraph;
use rhwp::renderer::layout::LayoutEngine;
use rhwp::renderer::pagination::Paginator;
use rhwp::renderer::render_tree::{BoundingBox, PageRenderTree, RenderNode, RenderNodeType};
use rhwp::renderer::style_resolver::resolve_styles;

fn layout_with_tab(parts: &[&str], tab: [u16; 7]) -> PageRenderTree {
    let mut info = DocInfo::default();
    // 글자 모양 번호만 바꿔 런 경계를 만들고 모든 런은 17 px로 잰다.
    info.char_shapes = vec![
        CharShape {
            base_size: 1275,
            ..Default::default()
        };
        parts.len()
    ];
    info.para_shapes.push(ParaShape {
        alignment: Alignment::Left,
        margin_left: 3000, // 단 기준 20 px
        ..Default::default()
    });
    info.tab_defs.push(TabDef {
        auto_tab_right: true,
        tabs: vec![TabItem {
            position: 45000, // HWP5 탭 위치는 2배 단위이므로 96 dpi에서 300 px
            hwpx_case_position_char: false,
            tab_type: 2,
            fill_type: 3,
        }],
        ..Default::default()
    });
    let styles = resolve_styles(&info, 96.0);
    let mut para = Paragraph {
        line_segs: vec![LineSeg {
            line_height: 1275,
            text_height: 1275,
            baseline_distance: 1020,
            segment_width: 31500,
            ..Default::default()
        }],
        tab_extended: vec![tab],
        ..Default::default()
    };
    for (id, text) in parts.iter().enumerate() {
        para.char_shapes.push(CharShapeRef {
            start_pos: para.char_count,
            char_shape_id: id as u32,
        });
        for ch in text.chars() {
            para.char_offsets.push(para.char_count);
            para.char_count += if ch == '\t' { 8 } else { ch.len_utf16() as u32 };
            para.text.push(ch);
        }
    }
    para.char_count += 1; // 문단 끝
    let composed = [compose_paragraph(&para)];
    let runs: Vec<_> = composed[0].lines[0]
        .runs
        .iter()
        .map(|r| r.text.as_str())
        .collect();
    assert_eq!(runs, parts, "공백의 글자 모양 경계를 유지해야 한다");
    let paragraphs = [para];
    // 용지 여백을 0으로 두어 트리의 x가 곧 단 기준 x가 되게 한다.
    let page = PageDef {
        width: 31500,
        height: 45000,
        ..Default::default()
    };
    let column = ColumnDef {
        column_count: 1,
        same_width: true,
        ..Default::default()
    };
    let (pages, measured) =
        Paginator::with_default_dpi().paginate(&paragraphs, &composed, &styles, &page, &column, 0);
    assert_eq!(pages.pages.len(), 1);
    LayoutEngine::with_default_dpi().build_render_tree(
        &pages.pages[0],
        &paragraphs,
        &[],
        &[],
        &composed,
        &styles,
        &FootnoteShape::default(),
        &[],
        None,
        &measured.tables,
        None,
        0,
        &[],
    )
}

fn run_box(node: &RenderNode, text: &str) -> Option<BoundingBox> {
    if matches!(&node.node_type, RenderNodeType::TextRun(run) if run.text == text) {
        return Some(node.bbox);
    }
    node.children.iter().find_map(|child| run_box(child, text))
}

#[test]
fn centered_tab_keeps_leading_space_across_runs() {
    // #10507. 저장 전진이 0인 탭은 리더의 유무와 무관하게 정지에서 위치를 계산한다.
    for tab in [
        rhwp::model::paragraph::TAB_EXT_PLACEHOLDER,
        [0, 0, 0x0303, 0, 0, 0, 9],
    ] {
        let layout = |parts: &[&str]| layout_with_tab(parts, tab);
        for number in ["1", "16"] {
            let plain = layout(&["목차\t", number]);
            let combined = layout(&["목차\t ", number]);
            let split = layout(&["목차\t", " ", number]);
            let digits = run_box(&plain.root, number).expect("공백 없는 쪽번호");
            let space = run_box(&split.root, " ").expect("독립 공백 런");
            assert!(space.width > 0.0 && digits.width > 0.0);
            assert!((digits.x + digits.width / 2.0 - 300.0).abs() < 0.001);
            let expected = 300.0 + (space.width - digits.width) / 2.0;
            for tree in [&combined, &split] {
                let placed = run_box(&tree.root, number).expect("공백 뒤의 쪽번호");
                assert!(
                    (placed.x - expected).abs() < 0.001,
                    "쪽번호 {number}의 x={} (예상 {expected})",
                    placed.x
                );
            }
        }
    }
}

#[test]
fn stored_leader_uses_its_advance_across_runs() {
    // 저장한 리더 탭의 전진은 앞 공백까지다. 동적 탭 정지로 다시 맞추면 안 된다.
    let tab = [4200, 0, 0x0303, 0, 0, 0, 9];
    for number in ["1", "16"] {
        let plain = layout_with_tab(&["목차\t", number], tab);
        let combined = layout_with_tab(&["목차\t ", number], tab);
        let split = layout_with_tab(&["목차\t", " ", number], tab);
        let start = run_box(&plain.root, number).unwrap().x;
        let space = run_box(&split.root, " ").unwrap();
        assert!(space.width > 0.0);
        for tree in [&combined, &split] {
            let placed = run_box(&tree.root, number).unwrap();
            assert!((placed.x - start - space.width).abs() < 0.001);
        }
        let longer = layout_with_tab(&["목차\t", number], [4800, 0, 0x0303, 0, 0, 0, 9]);
        let moved = run_box(&longer.root, number).unwrap();
        assert!((moved.x - start - 600.0 * 96.0 / 7200.0).abs() < 0.001);
    }
}
