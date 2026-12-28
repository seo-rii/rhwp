//! 관계형·고정형 검사. 합성 JPEG의 스캔 구성에 따른 대형 출력 허용 경로와 4961×7015 헤더 크기를 확인한다.
//! 주석 갱신 2026-12-01T03:31:37+09:00. 직전 파일 변경 2026-12-01T00:49:24+09:00 (f51ebb85ba58dcc5f0f7cfb6b46b7eb0cbefdaf9).
//! SOF0·SOS·EOI 세그먼트를 조립해 단일 순차 스캔과 다중·불완전 스캔을 직접 PDF exporter에 넣는다.
//! 양자화·허프먼 테이블은 생략한다. 완전한 단일 스캔만 Skia 디코더 단계에 도달해야 한다.
//! 근거는 `src/renderer/image_header.rs`와 독립 `image::ImageReader::into_dimensions` 판독이다.
//! 이 입력은 JPEG 구조·디코딩 분기를 검사하므로 한컴 Print PDF의 페이지 픽셀 일치율은 비해당이다.
#![cfg(all(not(target_arch = "wasm32"), feature = "native-skia"))]

use rhwp::paint::{LayerNode, PageLayerTree, PaintOp, RenderProfile};
use rhwp::renderer::pdf::layer_trees_to_pdf;
use rhwp::renderer::render_tree::{BoundingBox, ImageNode};

fn admitted_to_strict_replay(bytes: &[u8]) -> bool {
    let bounds = BoundingBox::new(0.0, 0.0, 96.0, 96.0);
    let op = PaintOp::image(bounds, ImageNode::new(1, Some(bytes.to_vec())), None);
    let tree = PageLayerTree::with_profile(
        96.0,
        96.0,
        LayerNode::leaf(bounds, None, vec![op]),
        RenderProfile::Print,
    );
    // These structural fixtures deliberately omit the quantization and Huffman tables.
    // A complete single scan reaches strict image replay. All other cases must
    // fail the large-image eligibility check before attempting actual decoding.
    let error = layer_trees_to_pdf(&[tree]).unwrap_err();
    if error.contains("JPEG outside the supported decode limits") {
        return false;
    }
    assert!(
        error.contains("Skia image decode failed for binData 1"),
        "unexpected export error: {error}"
    );
    true
}

fn segment(bytes: &mut Vec<u8>, marker: u8, payload: &[u8]) {
    bytes.extend_from_slice(&[0xff, marker]);
    bytes.extend_from_slice(&u16::try_from(payload.len() + 2).unwrap().to_be_bytes());
    bytes.extend_from_slice(payload);
}

fn frame(ids: &[u8]) -> Vec<u8> {
    let mut bytes = vec![0xff, 0xd8];
    // Same dimensions as the four large scans in the 140-page public report.
    let mut header = vec![8];
    header.extend_from_slice(&7015u16.to_be_bytes());
    header.extend_from_slice(&4961u16.to_be_bytes());
    header.push(ids.len() as u8);
    for &id in ids {
        header.extend_from_slice(&[id, 0x11, 0]);
    }
    segment(&mut bytes, 0xc0, &header);
    bytes
}

fn scan(bytes: &mut Vec<u8>, ids: &[u8], parameters: [u8; 3]) {
    let mut header = vec![ids.len() as u8];
    for &id in ids {
        header.extend_from_slice(&[id, 0]);
    }
    header.extend_from_slice(&parameters);
    segment(bytes, 0xda, &header);
    bytes.push(0x27);
}

#[test]
fn admits_complete_sequential_color_and_grayscale_scans() {
    for ids in [&[0, 1, 2][..], &[19]] {
        let mut bytes = frame(ids);
        scan(&mut bytes, ids, [0, 63, 0]);
        bytes.extend_from_slice(&[0xff, 0x00, 0xda, 0xff, 0xff, 0xd0, 0x2a]);
        segment(&mut bytes, 0xfe, &[0xff, 0xda]);
        bytes.extend_from_slice(&[0xff, 0xff, 0xd9]);
        assert!(admitted_to_strict_replay(&bytes));
    }
}

#[test]
fn rejects_multiscan_sequential_frames_before_full_buffer_decode() {
    let mut bytes = frame(&[0, 1, 2]);
    for id in [0, 1, 2] {
        scan(&mut bytes, &[id], [0, 63, 0]);
    }
    bytes.extend_from_slice(&[0xff, 0xd9]);
    assert_eq!(
        image::ImageReader::with_format(std::io::Cursor::new(&bytes), image::ImageFormat::Jpeg)
            .into_dimensions()
            .unwrap(),
        (4961, 7015)
    );
    assert!(!admitted_to_strict_replay(&bytes));

    let mut twice = frame(&[0, 1, 2]);
    scan(&mut twice, &[0, 1, 2], [0, 63, 0]);
    scan(&mut twice, &[0, 1, 2], [0, 63, 0]);
    twice.extend_from_slice(&[0xff, 0xd9]);
    assert!(!admitted_to_strict_replay(&twice));
}

#[test]
fn rejects_incomplete_or_mismatched_scans() {
    let mut bytes = frame(&[0, 1, 2]);
    assert!(!admitted_to_strict_replay(&bytes));
    scan(&mut bytes, &[0, 1, 2], [0, 63, 0]);
    assert!(!admitted_to_strict_replay(&bytes));
    bytes.extend_from_slice(&[0xff, 0xfe, 0x00, 0xff, 0xff, 0xd9]);
    assert!(!admitted_to_strict_replay(&bytes));

    for (ids, params) in [
        ([0, 1, 1], [0, 63, 0]),
        ([0, 1, 9], [0, 63, 0]),
        ([0, 1, 2], [1, 63, 0]),
        ([0, 1, 2], [0, 0, 0]),
        ([0, 1, 2], [0, 63, 1]),
    ] {
        let mut bytes = frame(&[0, 1, 2]);
        scan(&mut bytes, &ids, params);
        bytes.extend_from_slice(&[0xff, 0xd9]);
        assert!(!admitted_to_strict_replay(&bytes));
    }
}
