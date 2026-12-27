//! 검사 유형: 관계형.
//! 갱신 2026-12-01T10:56:14+09:00. 직전 변경 a67ac72f819f2497ae83eb28c14bcad9451defb4 (2026-12-01T05:56:09+09:00).
//! 2026-12-01 HWP5 저장 회귀의 기대값은 그림 원본 바이트, CFB 정식 경로, BIN_DATA 레코드에서 얻는다.
//! 2026-10-28 원본 측정 raw(96dpi, PDFium): exam_kor.hwp 1쪽 Native 99.69502% / fresh WASM 99.70440%; 전20쪽 최저 96.74140% / 96.66238%.
//! 저장 스트림의 원본·저장본 비교이며 그림 교체본의 시각 측정값은 아니다.
//! 근거: mydocs/working/assets/review_integration_20261026/validation/post-rebase-8328/header-evidence-ted3-matrix.json.

#![cfg(not(target_arch = "wasm32"))]

//! HWP5 저장은 바뀌지 않은 그림(BinData)의 저장 스트림을 원본 그대로 쓰고,
//! 바꾼 그림은 새 내용으로 쓴다.

use rhwp::document_core::DocumentCore;
use rhwp::model::bin_data::BinDataBytes;
use rhwp::parser::parse_document;

const FIXTURE: &str = "samples/exam_kor.hwp";

fn read_fixture() -> Vec<u8> {
    std::fs::read(std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join(FIXTURE))
        .unwrap_or_else(|error| panic!("read {FIXTURE}: {error}"))
}

#[test]
fn unchanged_bin_data_keeps_stored_stream_and_content() {
    let bytes = read_fixture();
    let original = parse_document(&bytes).expect("parse fixture");
    let core = DocumentCore::from_bytes(&bytes).expect("open fixture");
    let saved = parse_document(&core.export_hwp_native().expect("save")).expect("reparse");

    assert!(
        !original.bin_data_content.is_empty(),
        "{FIXTURE} 에 그림이 있어야 검사가 의미 있다"
    );
    assert_eq!(
        saved.bin_data_content.len(),
        original.bin_data_content.len()
    );
    for (before, after) in original
        .bin_data_content
        .iter()
        .zip(&saved.bin_data_content)
    {
        assert_eq!(after.id, before.id);
        assert_eq!(
            after.data.load(),
            before.data.load(),
            "BIN{:04X} 내용이 저장 뒤 달라졌다",
            before.id
        );
        let (Some(stored_before), Some(stored_after)) =
            (before.data.load_raw(), after.data.load_raw())
        else {
            panic!("BIN{:04X} 저장 형태를 읽지 못했다", before.id);
        };
        assert_eq!(stored_after.compressed, stored_before.compressed);
        assert!(
            stored_after.bytes == stored_before.bytes,
            "BIN{:04X} 저장 스트림이 원본과 다르다",
            before.id
        );
    }
}

#[test]
fn replaced_bin_data_is_written_with_new_content() {
    let bytes = read_fixture();
    let mut core = DocumentCore::from_bytes(&bytes).expect("open fixture");
    let target = core.document().bin_data_content[0].id;
    let mut replacement = core.document().bin_data_content[0].data.load();
    // 같은 형식을 유지하되 내용을 바꾼다(끝 바이트 반전).
    let last = replacement.len() - 1;
    replacement[last] ^= 0xff;
    core.document_mut().bin_data_content[0].data = BinDataBytes::Loaded(replacement.clone());

    let saved = parse_document(&core.export_hwp_native().expect("save")).expect("reparse");
    let after = saved
        .bin_data_content
        .iter()
        .find(|content| content.id == target)
        .expect("saved bin data");
    assert_eq!(
        after.data.load(),
        replacement,
        "바꾼 그림이 원본 저장 스트림으로 덮였다"
    );
}

#[test]
fn recover_only_owned_legacy_image_records() {
    use flate2::{write::DeflateEncoder, Compression};
    use rhwp::model::bin_data::{BinData, BinDataType};
    use rhwp::parser::tags;
    use rhwp::serializer::{
        doc_info::serialize_bin_data, mini_cfb::build_cfb, record_writer::write_record,
    };
    use std::io::Write;

    let embedded = |id, extension: &str| BinData {
        data_type: BinDataType::Embedding,
        storage_id: id,
        extension: Some(extension.into()),
        ..Default::default()
    };
    let mislabeled = |id, extension: &str| {
        let mut data = serialize_bin_data(&embedded(id, extension));
        data[..2].fill(0);
        data
    };
    let stored = |bytes: &[u8], compressed: bool| {
        if !compressed {
            return bytes.to_vec();
        }
        let mut encoder = DeflateEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(bytes).unwrap();
        encoder.finish().unwrap()
    };
    let picture_body = |slot: u16| {
        use rhwp::model::{
            control::Control,
            document::Section,
            image::{ImageAttr, Picture},
            paragraph::Paragraph,
        };
        let picture = Picture {
            image_attr: ImageAttr {
                bin_data_id: slot,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut paragraph = Paragraph::default();
        paragraph.controls.push(Control::Picture(Box::new(picture)));
        let mut section = Section::default();
        section.paragraphs.push(paragraph);
        rhwp::serializer::body_text::serialize_section(&section)
    };
    let body = picture_body(1);
    let check_body = |raw: &[Vec<u8>],
                      paths: &[(&str, &[u8])],
                      compressed: bool,
                      body: &[u8],
                      signed: Option<&[u8]>| {
        use sha2::{Digest, Sha256};
        let mut header = [0u8; 256];
        let signature = b"HWP Document File";
        header[..signature.len()].copy_from_slice(signature);
        header[35] = 5;
        header[36] = u8::from(compressed);
        let mut properties = [0u8; 26];
        properties[0] = 1; // One body section.
        let mut mappings = [0u8; 60];
        mappings[..4].copy_from_slice(&(raw.len() as u32).to_le_bytes());
        let mut records = write_record(tags::HWPTAG_DOCUMENT_PROPERTIES, 0, &properties);
        records.extend(write_record(tags::HWPTAG_ID_MAPPINGS, 0, &mappings));
        for data in raw {
            records.extend(write_record(tags::HWPTAG_BIN_DATA, 1, data));
        }
        let doc_info = stored(&records, compressed);
        let section = stored(body, compressed);
        let mut streams = vec![
            ("/FileHeader", header.as_slice()),
            ("/DocInfo", doc_info.as_slice()),
            ("/BodyText/Section0", section.as_slice()),
        ];
        let mut marker = b"RHWPLT01".to_vec();
        if let Some(signed) = signed {
            marker.extend_from_slice(&Sha256::digest(signed));
            streams.push(("/RhwpLineSegTags", marker.as_slice()));
        }
        streams.extend_from_slice(paths);
        let bytes = build_cfb(&streams).unwrap();
        parse_document(&bytes).expect("parse complete HWP5 compound file")
    };
    let check = |raw: &[Vec<u8>], paths: &[(&str, &[u8])], compressed| {
        check_body(raw, paths, compressed, &body, Some(&body))
    };
    for (ext, signature) in [
        ("png", b"\x89PNG\r\n\x1a\n".as_slice()),
        ("JPG", b"\xff\xd8\xff"),
        ("gif", b"GIF89a"),
        ("bmp", b"BM"),
        ("TIF", b"II*\0"),
        ("webp", b"RIFF\x04\0\0\0WEBP"),
    ] {
        let name = format!("/BinData/BIN0001.{ext}");
        for compressed in [false, true] {
            let bytes = stored(signature, compressed);
            let result = check(
                &[mislabeled(1, ext)],
                &[(name.as_str(), &bytes)],
                compressed,
            );
            let record = &result.doc_info.bin_data_list[0];
            assert_eq!(
                record.data_type,
                BinDataType::Embedding,
                "{ext}, compressed={compressed}"
            );
            assert_eq!(
                (record.storage_id, record.extension.as_deref()),
                (1, Some(ext))
            );
            assert!(record.raw_data.is_none() && result.doc_info.raw_stream_dirty);
            assert_eq!(result.bin_data_content[0].data.load(), signature);
        }
    }
    let assert_original_record = |mut document: rhwp::model::document::Document, raw: &[u8]| {
        let original_type = document.doc_info.bin_data_list[0].data_type;
        for pass in 0..3 {
            let record = &document.doc_info.bin_data_list[0];
            assert_eq!(record.raw_data.as_deref(), Some(raw));
            assert_eq!(record.data_type, original_type);
            assert!(!document.doc_info.raw_stream_dirty);
            if pass < 2 {
                let saved = rhwp::serializer::cfb_writer::serialize_hwp(&document).unwrap();
                document = parse_document(&saved).unwrap();
            }
        }
    };
    let png = b"\x89PNG\r\n\x1a\n";
    let stream = ("/BinData/BIN0001.png", png.as_slice());
    let link = |abs: &str, rel: &str| {
        serialize_bin_data(&BinData {
            abs_path: Some(abs.into()),
            rel_path: Some(rel.into()),
            ..Default::default()
        })
    };
    let ole = serialize_bin_data(&BinData {
        data_type: BinDataType::Storage,
        ..embedded(1, "OLE")
    });
    let mut extra = mislabeled(1, "png");
    extra.push(0);
    for (data, streams) in [
        (link("C:\\Images\\photo.png", "photo.png"), vec![stream]),
        (link("", ""), vec![stream]),
        (ole, vec![stream]),
        (
            mislabeled(1, "png"),
            vec![("/Elsewhere/BIN0001.png", png.as_slice())],
        ),
        (
            mislabeled(1, "png"),
            vec![("/BinData/BIN0001.png", b"GIF89a".as_slice())],
        ),
        (
            mislabeled(2, "png"),
            vec![("/BinData/BIN0002.png", png.as_slice())],
        ),
        (mislabeled(1, "../png"), vec![stream]),
        (extra, vec![stream]),
    ] {
        let document = check(std::slice::from_ref(&data), &streams, false);
        assert_original_record(document, &data);
    }
    let broken = mislabeled(1, "png");
    let other_body = picture_body(2);
    for (body, signed) in [
        (body.as_slice(), None),
        (body.as_slice(), Some(other_body.as_slice())),
        (other_body.as_slice(), Some(other_body.as_slice())),
        ([].as_slice(), Some([].as_slice())),
    ] {
        let document = check_body(
            std::slice::from_ref(&broken),
            &[stream],
            false,
            body,
            signed,
        );
        assert_eq!(
            document.doc_info.bin_data_list[0].data_type,
            BinDataType::Link
        );
        assert_original_record(document, &broken);
    }
    let document = check(
        &[broken.clone(), serialize_bin_data(&embedded(1, "png"))],
        &[stream],
        false,
    );
    assert_eq!(
        document.doc_info.bin_data_list[1].data_type,
        BinDataType::Embedding
    );
    assert_original_record(document, &broken);
}

#[test]
fn rhwp_resave_keeps_the_external_picture_bullet_record() {
    use rhwp::model::bin_data::BinDataType;
    use rhwp::parser::cfb_reader::CfbReader;
    use rhwp::serializer::cfb_writer::serialize_hwp;

    let source = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures/semanticist21_next10_review/paragraph-head-edited.hwp");
    let mut document = parse_document(&std::fs::read(source).unwrap()).unwrap();
    let slot = document
        .doc_info
        .bullets
        .iter()
        .find_map(|b| b.image_reference())
        .unwrap();
    let raw = document.doc_info.bin_data_list[usize::from(slot) - 1]
        .raw_data
        .clone()
        .unwrap();
    for pass in 0..3 {
        let record = &document.doc_info.bin_data_list[usize::from(slot) - 1];
        assert_eq!(record.data_type, BinDataType::Link);
        assert_eq!(record.raw_data.as_deref(), Some(raw.as_slice()));
        assert!(document
            .bin_data_content
            .iter()
            .all(|item| item.data.is_empty()));
        if pass < 2 {
            document.sections[0].raw_stream = None;
            let saved = serialize_hwp(&document).unwrap();
            let mut cfb = CfbReader::open(&saved).unwrap();
            assert!(cfb
                .read_stream_raw("/RhwpLineSegTags")
                .unwrap()
                .starts_with(b"RHWPLT01"));
            document = parse_document(&saved).unwrap();
        }
    }
}
