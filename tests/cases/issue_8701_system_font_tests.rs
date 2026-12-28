//! 관계형 검사. 서로 다른 워커가 같은 글꼴 데이터를 공유하는지와 다시 연 서체의 윤곽·축 값을 비교한다.
//! 주석 갱신 2026-12-01T03:31:37+09:00. 직전 파일 변경 2026-12-01T00:49:24+09:00 (f51ebb85ba58dcc5f0f7cfb6b46b7eb0cbefdaf9).
//! `tests/fixtures/fonts`의 버전별 글꼴과 TTC의 서로 다른 면에서 Skia로 추출한 테이블을 비교하고
//! `ttfs/redistributable/happiness-sans/HappinessSansVF.ttf`의 wght·opsz 값을 바꿔 재개방한다.
//! 입력 글꼴 및 실제 Skia의 글꼴 테이블·축 좌표가 기준이다. 참조를 해제한 뒤 약한 참조의 만료도 확인한다.
//! 글꼴 프로그램과 메모리 소유권을 검사하므로 독립 한컴 Print PDF의 페이지 픽셀 일치율은 비해당이다.
#![cfg(all(not(target_arch = "wasm32"), feature = "native-skia"))]

use skia_safe::{
    font_arguments::{variation_position::Coordinate, VariationPosition},
    Data, FontArguments, FontMgr, FourByteTag, Typeface,
};
use std::cell::RefCell;
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, LazyLock, Mutex, Weak};

mod font_data {
    use super::*;
    // The four fixture programs fit within this harness's live program budget.
    const MAX_FONT_FILES: usize = 8;
    include!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/src/renderer/skia/font_data.inc.rs"
    ));

    #[test]
    fn live_system_font_bytes_are_shared_across_workers_and_released() {
        let bytes = b"two live copies of a system font program";
        let data = shared_system_font_data(bytes.to_vec());
        let original_address = data.as_bytes().as_ptr() as usize;
        let weak = LIVE_SYSTEM_PROGRAMS.lock().unwrap()[&blake3::hash(bytes)].clone();
        let other = std::thread::spawn(move || {
            let same = shared_system_font_data(bytes.to_vec());
            assert_eq!(same.as_bytes().as_ptr() as usize, original_address);
            let different =
                shared_system_font_data(b"two live copies of a system font progran".to_vec());
            assert_ne!(different.as_bytes().as_ptr(), same.as_bytes().as_ptr());
            same
        })
        .join()
        .unwrap();
        drop(data);
        assert_eq!(other.as_bytes(), bytes);
        drop(other);
        assert!(weak.upgrade().is_none());
    }

    #[test]
    fn shared_program_bytes_preserve_exact_font_version_and_collection_face() {
        let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/fonts");
        let mgr = FontMgr::default();
        let tag = u32::from_be_bytes(*b"CFF ");
        let mut outlines = Vec::new();
        for version in ["3.028", "3.052"] {
            let bytes =
                std::fs::read(dir.join(format!("source-sans-3/SourceSans3-{version}-Regular.otf")))
                    .unwrap();
            let source = ttf_parser::Face::parse(&bytes, 0).unwrap();
            let expected = source
                .raw_face()
                .table(ttf_parser::Tag(tag))
                .unwrap()
                .to_vec();
            let independent = typeface_from_snapshot(&mgr, &Data::new_copy(&bytes), 0).unwrap();
            assert_eq!(
                independent.copy_table_data(tag).unwrap().as_bytes(),
                expected
            );
            let face = typeface_from_system_program(&mgr, bytes, 0).unwrap();
            assert_eq!(face.family_name(), "Source Sans 3");
            let actual = face.copy_table_data(tag).unwrap();
            assert_eq!(actual.as_bytes(), expected);
            outlines.push(actual);
        }
        assert_ne!(outlines[0].as_bytes(), outlines[1].as_bytes());

        let collection = std::fs::read(dir.join("RHWPHostFixture.ttc")).unwrap();
        let regular = typeface_from_system_program(&mgr, collection.clone(), 0).unwrap();
        let italic = typeface_from_system_program(&mgr, collection, 1).unwrap();
        assert_eq!(regular.family_name(), italic.family_name());
        assert_ne!(regular.font_style().slant(), italic.font_style().slant());
        assert_ne!(
            regular
                .copy_table_data(u32::from_be_bytes(*b"glyf"))
                .unwrap()
                .as_bytes(),
            italic
                .copy_table_data(u32::from_be_bytes(*b"glyf"))
                .unwrap()
                .as_bytes()
        );
    }
}

use font_data::typeface_from_system_program;
include!(concat!(
    env!("CARGO_MANIFEST_DIR"),
    "/src/renderer/skia/text_replay/system_program_face.inc.rs"
));

#[test]
fn reopened_system_program_preserves_each_variation_axis() {
    let bytes = std::fs::read(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("ttfs/redistributable/happiness-sans/HappinessSansVF.ttf"),
    )
    .unwrap();
    let mgr = FontMgr::default();
    let source = mgr
        .new_from_data(Data::new_with_owner(bytes), None)
        .unwrap();
    let weight = FourByteTag::from_chars('w', 'g', 'h', 't');
    let optical_size = FourByteTag::from_chars('o', 'p', 's', 'z');
    for (wght, opsz) in [(400.0, 900.0), (900.0, 400.0)] {
        let coordinates = [
            Coordinate {
                axis: weight,
                value: wght,
            },
            Coordinate {
                axis: optical_size,
                value: opsz,
            },
        ];
        let mut args = FontArguments::new().set_variation_design_position(VariationPosition {
            coordinates: &coordinates,
        });
        args.set_collection_index(0);
        let original = source.clone_with_arguments(&args).unwrap();
        let reopened = system_program_face(&mgr, &original).unwrap();
        assert!(!reopened.static_truetype);
        let prepared = reopened.face;
        let actual = prepared.variation_design_position().unwrap();
        for item in &coordinates {
            assert!(actual
                .iter()
                .any(|axis| axis.axis == item.axis && (axis.value - item.value).abs() < 0.001));
        }
    }
}
