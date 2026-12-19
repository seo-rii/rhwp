//! 구형 HWP5 묶음에서 하나의 JPEG를 여러 자르기 창으로 나눈 경우.
//! 원본 Picture는 바꾸지 않고 출력에 전달할 공통 좌표 범위만 보완한다.

use crate::renderer::render_tree::{ImageNode, RenderNode, RenderNodeType};

pub(super) fn resolve(children: &mut [RenderNode]) {
    let mut pictures = Vec::new();
    collect(children, &mut pictures);
    pictures.sort_unstable_by_key(|picture| picture.bin_data_id);
    for pieces in pictures.chunk_by_mut(|a, b| a.bin_data_id == b.bin_data_id) {
        if let Some(reference) = common_reference(pieces) {
            for image in pieces {
                image.original_size_hu = Some(reference);
            }
        }
    }
}

// 글상자 내용과 그림 채우기는 별개다. 묶음의 그림 자식만 방문한다.
fn collect<'a>(children: &'a mut [RenderNode], pictures: &mut Vec<&'a mut ImageNode>) {
    for child in children {
        match &mut child.node_type {
            RenderNodeType::Group(_) => collect(&mut child.children, pictures),
            RenderNodeType::Image(image)
                if image.bin_data_id != 0 && image.fill_mode.is_none() && image.crop.is_some() =>
            {
                pictures.push(image);
            }
            _ => {}
        }
    }
}

fn common_reference(pieces: &[&mut ImageNode]) -> Option<(u32, u32)> {
    if pieces.len() < 2 {
        return None;
    }
    let data = pieces[0].data.as_deref()?;
    if !data.starts_with(&[0xff, 0xd8, 0xff]) {
        return None;
    }
    let (w, h) = crate::renderer::svg::parse_image_dimensions(data)?;
    let (width, height) = (w.checked_mul(75)?, h.checked_mul(75)?);
    let mut nonzero_origin = false;
    let mut disjoint = false;
    for image in pieces {
        // 같은 BinData의 모든 창이 표준 좌표계 안에 있어야 한다.
        // 명시한 imgDim, 외부 이미지, 출력 범위를 벗어난 창은 개별 처리를 유지한다.
        if image.original_size_hu.is_some() || image.external_path.is_some() {
            return None;
        }
        let (l, t, r, b) = image.crop?;
        if l < 0 || t < 0 || r <= l || b <= t || r as u32 > width || b as u32 > height {
            return None;
        }
        nonzero_origin |= l > 0 && t > 0;
        // 0에서 시작한 한 축의 끝을 전체 크기로 보면 다른 축에서 창 전체가
        // 비트맵 밖에 놓인다. 이때 그 축의 끝점 역시 잘린 경계다.
        disjoint |= (l == 0 && t as u64 * u64::from(w) >= r as u64 * u64::from(h))
            || (t == 0 && l as u64 * u64::from(h) >= b as u64 * u64::from(w));
    }
    // 두 축에서 원점이 밀린 다른 조각은 이미 표준 75 HU/px를 쓴다.
    (disjoint && nonzero_origin).then_some((width, height))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn piece(crop: (i32, i32, i32, i32)) -> ImageNode {
        // SOF0 크기 1670×1038. 원본 픽셀은 포함하지 않는다.
        let mut image = ImageNode::new(
            7,
            Some(vec![
                0xff, 0xd8, 0xff, 0xc0, 0, 17, 8, 4, 14, 6, 134, 3, 1, 17, 0, 2, 17, 1, 3, 17, 1,
                0xff, 0xd9, 0,
            ]),
        );
        image.crop = Some(crop);
        image
    }

    #[test]
    fn grouped_crops_share_a_window_only_with_independent_source_evidence() {
        // 전남 색채 지침 10쪽. 한컴 2020 Print JPEG의 세로 원본 범위는
        // 0..236, 256..752, 19..236, 785..1015 (인쇄용 여분 포함)이다.
        let mut upper = piece((0, 0, 79421, 17435));
        let mut middle = piece((0, 19435, 112282, 56213));
        let mut side = piece((79465, 1652, 112282, 17446));
        let mut lower = piece((0, 59103, 68406, 75908));
        assert_eq!(
            common_reference(&[&mut upper, &mut middle, &mut side]),
            None
        );
        assert_eq!(common_reference(&[&mut lower, &mut upper]), None);
        assert_eq!(
            common_reference(&[&mut lower, &mut middle, &mut upper, &mut side]),
            Some((125250, 77850))
        );
        upper.original_size_hu = Some((79421, 17435));
        assert_eq!(common_reference(&[&mut lower, &mut side, &mut upper]), None);
        upper.original_size_hu = None;
        upper.crop = Some((0, 0, 125251, 17435));
        assert_eq!(common_reference(&[&mut lower, &mut side, &mut upper]), None);
    }
}
