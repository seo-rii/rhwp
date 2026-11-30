//! BinData 스토리지 추출
//!
//! CFB 컨테이너의 BinData/ 스토리지에서 이미지 등 바이너리 데이터를 추출한다.
//! DocInfo의 BinData 목록과 매칭하여 실제 바이트 데이터를 제공한다.
//!
//! 구버전 혼합 클립보드 산출물 검사 갱신 2026-12-01T05:48:32+09:00.
//! 직전 파일 변경 2026-11-19T23:24:38+09:00 (b68e334c2edbbea22ddfb3d5e13db74a3836282b).

use super::cfb_reader::CfbReader;

/// BinData 추출 에러
#[derive(Debug)]
pub enum BinDataError {
    ReadError(String),
}

impl std::fmt::Display for BinDataError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            BinDataError::ReadError(e) => write!(f, "BinData 읽기 오류: {}", e),
        }
    }
}

impl std::error::Error for BinDataError {}

/// BinData 콘텐츠 (실제 바이너리 데이터)
#[derive(Debug, Clone)]
pub struct BinDataContent {
    /// 스토리지 내 파일명 (예: "BIN0001.jpg")
    pub storage_name: String,
    /// 바이너리 데이터
    pub data: Vec<u8>,
}

/// CFB 컨테이너에서 모든 BinData 스트림 추출
///
/// BinData/ 스토리지 하위의 모든 스트림을 읽어 반환한다.
pub fn extract_all_bin_data(cfb_reader: &mut CfbReader) -> Vec<BinDataContent> {
    let names = cfb_reader.list_bin_data();
    let mut contents = Vec::new();

    for name in &names {
        if let Ok(data) = cfb_reader.read_bin_data(name) {
            contents.push(BinDataContent {
                storage_name: name.clone(),
                data,
            });
        }
    }

    contents
}

/// Previous clipboard imports into an HWP5 source could retain HWPX's zero attribute
/// word while writing the embedded storage ID and extension instead of two link paths.
pub(super) fn recover_mislabeled_images(
    info: &mut crate::model::document::DocInfo,
    cfb: &mut CfbReader,
    compressed: bool,
) {
    use crate::model::bin_data::BinDataType;
    use std::collections::HashSet;

    let candidates: Vec<_> = info
        .bin_data_list
        .iter()
        .enumerate()
        .filter_map(|(index, record)| {
            if record.attr != 0
                || record.data_type != BinDataType::Link
                || (record.abs_path.is_some() && record.rel_path.is_some())
            {
                return None;
            }
            let raw = record.raw_data.as_deref()?;
            let body = raw.get(2..)?;
            let mut fields = super::byte_reader::ByteReader::new(body);
            let id = fields.read_u16().ok()?;
            let length = fields.read_u16().ok()? as usize;
            // The old importer assigned each new storage ID its 1-based picture ordinal.
            // Reject ambiguous payloads, trailing bytes, and anything resembling a path.
            if usize::from(id) != index + 1
                || length == 0
                || length > 8
                || fields.remaining() != length * 2
            {
                return None;
            }
            let extension = fields.read_utf16_string(length).ok()?;
            if !extension.bytes().all(|byte| byte.is_ascii_alphanumeric()) {
                return None;
            }
            let format = image::ImageFormat::from_extension(&extension)?;
            Some((index, id, extension, format))
        })
        .collect();
    if candidates.is_empty() {
        return;
    }
    let owned: HashSet<_> = info
        .bin_data_list
        .iter()
        .filter(|record| record.data_type != BinDataType::Link)
        .map(|record| record.storage_id)
        .collect();
    for (index, id, extension, format) in candidates {
        let path = format!("/BinData/BIN{id:04X}.{extension}");
        if owned.contains(&id) || cfb.embedded_image_format(&path, compressed) != Some(format) {
            continue;
        }
        let record = &mut info.bin_data_list[index];
        record.data_type = BinDataType::Embedding;
        record.attr = 1;
        record.storage_id = id;
        record.extension = Some(extension);
        record.abs_path = None;
        record.rel_path = None;
        record.raw_data = None;
        info.raw_stream_dirty = true;
    }
}

/// 특정 BinData ID에 해당하는 스토리지명 생성
///
/// DocInfo의 BinData 인덱스(0-based)를 BinData 스토리지명으로 변환.
/// HWP 규칙: BIN{XXXX}.{ext} (XXXX = ID+1, 4자리 0패딩)
pub fn bin_data_storage_name(bin_id: u16, extension: &str) -> String {
    format!("BIN{:04X}.{}", bin_id as u32 + 1, extension)
}

/// 특정 BinData 읽기
pub fn read_bin_data_by_name(
    cfb_reader: &mut CfbReader,
    storage_name: &str,
) -> Result<Vec<u8>, BinDataError> {
    cfb_reader
        .read_bin_data(storage_name)
        .map_err(|e| BinDataError::ReadError(e.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recover_only_owned_legacy_image_records() {
        use crate::model::bin_data::{BinData, BinDataType};
        use crate::parser::{doc_info::parse_doc_info, tags};
        use crate::serializer::{
            doc_info::serialize_bin_data, mini_cfb::build_cfb, record_writer::write_record,
        };
        use flate2::{write::DeflateEncoder, Compression};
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
        let check = |raw: &[Vec<u8>], paths: &[(&str, &[u8])], compressed| {
            let records: Vec<u8> = raw
                .iter()
                .flat_map(|data| write_record(tags::HWPTAG_BIN_DATA, 0, data))
                .collect();
            let (mut info, _) = parse_doc_info(&records).unwrap();
            let mut cfb = CfbReader::open(&build_cfb(paths).unwrap()).unwrap();
            recover_mislabeled_images(&mut info, &mut cfb, compressed);
            info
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
                let mut encoder = DeflateEncoder::new(Vec::new(), Compression::default());
                encoder.write_all(signature).unwrap();
                let bytes = if compressed {
                    encoder.finish().unwrap()
                } else {
                    signature.to_vec()
                };
                let result = check(
                    &[mislabeled(1, ext)],
                    &[(name.as_str(), &bytes)],
                    compressed,
                );
                let record = &result.bin_data_list[0];
                assert_eq!(
                    record.data_type,
                    BinDataType::Embedding,
                    "{ext}, compressed={compressed}"
                );
                assert_eq!(
                    (record.storage_id, record.extension.as_deref()),
                    (1, Some(ext))
                );
                assert!(record.raw_data.is_none() && result.raw_stream_dirty);
            }
        }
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
            let info = check(std::slice::from_ref(&data), &streams, false);
            assert_eq!(
                info.bin_data_list[0].raw_data.as_deref(),
                Some(data.as_slice())
            );
            assert!(!info.raw_stream_dirty);
        }
        let broken = mislabeled(1, "png");
        let info = check(
            &[broken.clone(), serialize_bin_data(&embedded(1, "png"))],
            &[stream],
            false,
        );
        assert_eq!(
            info.bin_data_list[0].raw_data.as_deref(),
            Some(broken.as_slice())
        );
        assert!(!info.raw_stream_dirty);
    }

    #[test]
    fn test_bin_data_storage_name() {
        assert_eq!(bin_data_storage_name(0, "jpg"), "BIN0001.jpg");
        assert_eq!(bin_data_storage_name(1, "png"), "BIN0002.png");
        assert_eq!(bin_data_storage_name(15, "bmp"), "BIN0010.bmp");
        assert_eq!(bin_data_storage_name(255, "gif"), "BIN0100.gif");
    }

    #[test]
    fn test_bin_data_content() {
        let content = BinDataContent {
            storage_name: "BIN0001.jpg".to_string(),
            data: vec![0xFF, 0xD8, 0xFF, 0xE0], // JPEG header
        };
        assert_eq!(content.storage_name, "BIN0001.jpg");
        assert_eq!(content.data.len(), 4);
    }
}
