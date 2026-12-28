//! 관계형. 합성 문서의 앞쪽 본문과 마지막 미주를 한 묶음으로 편집한다.
//! 주석 갱신 2026-12-20T05:02:52+09:00. 직전 변경 f5c319a6938, 2026-12-19T23:37:41+09:00.
//! 두 입력 순서에서 모든 쪽의 SVG와 미주 작업량을 전체 조판과 비교한다.
//! 독립 한컴 인쇄 원본이 없는 합성 입력으로, 고정 픽셀과 인쇄 일치율은 검사하지 않는다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{diagnostics::perf_counters::WorkCounters, DocumentCore};

mod pages {
    include!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests/support/raster_page_core.rs"
    ));
}

fn with_endnote() -> DocumentCore {
    let mut doc = pages::core(8, "가나다");
    doc.insert_endnote_native(0, 15, 2).unwrap();
    doc.insert_text_in_footnote_native(0, 15, 0, 0, 0, "마지막 미주")
        .unwrap();
    doc.insert_text_native(0, 1, 1, "예").unwrap();
    doc
}

fn mixed_edit(doc: &mut DocumentCore, note_first: bool) -> u64 {
    let before = WorkCounters::current();
    doc.begin_batch_native().unwrap();
    for is_note in [note_first, !note_first] {
        if is_note {
            doc.insert_text_in_footnote_native(0, 15, 0, 0, 1, "수정")
                .unwrap();
        } else {
            doc.insert_text_native(0, 1, 2, "나").unwrap();
        }
    }
    doc.end_batch_native().unwrap();
    WorkCounters::current().since(before).typeset_paragraphs
}

#[test]
fn a_mixed_batch_cannot_hide_a_late_endnote_edit() {
    for note_first in [false, true] {
        let mut full = with_endnote();
        let mut fast = with_endnote();
        let _ = full.document_mut();
        let expected = mixed_edit(&mut full, note_first);
        let actual = mixed_edit(&mut fast, note_first);
        eprintln!("note first {note_first}, full {expected}, mixed {actual}");
        assert_eq!(full.page_count(), fast.page_count());
        for p in 0..full.page_count() {
            assert!(
                fast.render_page_svg_native(p).unwrap() == full.render_page_svg_native(p).unwrap(),
                "mixed batch, note first {note_first}, page {}",
                p + 1
            );
        }
        assert_eq!(actual, expected);
    }
}
