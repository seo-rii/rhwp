//! 실제 줄과 표가 소비한 물리 끝에서 TAC 호스트의 종료 간격을 한 번 확정한다.

use crate::{
    model::{control::Control, paragraph::Paragraph},
    renderer::{
        composer::ComposedParagraph,
        hwpunit_to_px,
        render_tree::{RenderNode, RenderNodeType},
    },
};

/// 첫 합성 줄의 뒤 문단이 원래 표 높이·여백·줄간격의 합에서 곧바로 시작하면
/// 그 원점은 옛 표 높이를 포함한다. 독립된 공백을 저장한 문단은 이동하지 않는다.
pub(in crate::renderer::layout) fn projected_successor_top(
    host: &Paragraph,
    composed: &ComposedParagraph,
    next_top: i32,
) -> Option<i32> {
    let ([Control::Table(table)], [line]) = (host.controls.as_slice(), composed.lines.as_slice())
    else {
        return None;
    };
    let body = composed.inline_table_height_hu(0)?;
    if !table.common.treat_as_char
        || !host.text.is_empty()
        || !crate::renderer::para_has_no_stored_line_segs(host)
        || body >= table.common.height
    {
        return None;
    }
    let margins = i64::from(table.outer_margin_top) + i64::from(table.outer_margin_bottom);
    if i64::from(line.line_height) != i64::from(body) + margins
        || i64::from(next_top)
            != i64::from(table.common.height) + margins + i64::from(line.line_spacing)
    {
        return None;
    }
    line.line_height.checked_add(line.line_spacing)
}

pub(super) fn close(
    children: &[RenderNode],
    current_end: f64,
    trailing_spacing: f64,
    controls: &[Control],
    dpi: f64,
) -> f64 {
    // 자식은 이 호스트를 배치한 범위뿐이다. 글자가 없는 TextLine도 물리 줄이다.
    // 낡은 저장 줄보다 표가 자랐으면 줄 상자에는 실제 바깥여백이 들어 있지 않다.
    // 실제로 배치한 표의 소유 control에서 아래 바깥여백을 읽어 물리 끝을 복원한다.
    let occupied_end = children
        .iter()
        .filter(|node| {
            matches!(
                node.node_type,
                RenderNodeType::TextLine(_) | RenderNodeType::Table(_)
            )
        })
        .map(|node| {
            let bottom_margin = match &node.node_type {
                RenderNodeType::Table(table) => table
                    .control_index
                    .and_then(|index| controls.get(index))
                    .and_then(|control| match control {
                        Control::Table(source) if source.common.treat_as_char => {
                            Some(hwpunit_to_px(i32::from(source.outer_margin_bottom), dpi))
                        }
                        _ => None,
                    })
                    .unwrap_or(0.0),
                _ => 0.0,
            };
            node.bbox.y + node.bbox.height + bottom_margin
        })
        .reduce(f64::max);
    occupied_end.map_or(current_end + trailing_spacing, |end| {
        current_end.max(end + trailing_spacing)
    })
}
