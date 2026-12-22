//! 관계형. 문서 전체 조건을 바꾸는 편집 후 증분 조판과 전체 조판의 쪽수 및 SVG를 대조한다.
//! 주석을 2026-12-20T06:25:37+09:00에 갱신했다. 최초 추가는 39d3f79c1b7 (2026-12-20T04:52:27+09:00)이다.
//! 합성 표지와 exambank_math_equations_min.hwp에 새 구역을 붙여 다시 쓴 합성 HWP를 사용한다.
//! 이 구성에 대응하는 독립 인쇄본이 없어 Native·WASM 일치율과 절대 좌표는 단언하지 않는다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{
    model::{
        control::{Control, PageHide},
        document::{Document, Section},
        image::Picture,
        paragraph::{ColumnBreakType, Paragraph},
        shape::TextWrap,
    },
    DocumentCore,
};

fn document_with_title(full_page_figure: bool) -> DocumentCore {
    let mut doc = Document::default();
    let mut section = Section::default();
    section.section_def.page_def.width = 60000;
    section.section_def.page_def.height = 84000;
    let mut paragraph = Paragraph::new_empty();
    paragraph.insert_text_at(0, "표지");
    section.paragraphs.push(paragraph);
    doc.sections.push(section.clone());

    section.section_def.flags |= 3;
    let controls = &mut section.paragraphs[0].controls;
    controls.push(Control::PageHide(PageHide {
        hide_header: true,
        hide_page_num: true,
        ..PageHide::default()
    }));
    if full_page_figure {
        let mut figure = Picture::default();
        figure.common.treat_as_char = false;
        figure.common.text_wrap = TextWrap::BehindText;
        figure.common.width = section.section_def.page_def.width;
        figure.common.height = section.section_def.page_def.height;
        controls.push(Control::Picture(Box::new(figure)));
    }
    for i in 0..80 {
        let mut p = Paragraph::new_empty();
        p.insert_text_at(0, &format!("본문 {i}"));
        if i % 10 == 0 {
            p.column_type = ColumnBreakType::Page;
        }
        section.paragraphs.push(p);
    }
    doc.sections.push(section);
    let mut core = DocumentCore::new_empty();
    core.set_document(doc);
    core
}

fn check_full_layout(edited: &DocumentCore) {
    let mut full = DocumentCore::new_empty();
    full.set_document(edited.document().clone());
    assert_eq!(edited.page_count(), full.page_count());
    for i in 0..full.page_count() {
        assert!(
            edited.render_page_svg_native(i).unwrap() == full.render_page_svg_native(i).unwrap(),
            "page {i}"
        );
    }
}

#[test]
fn title_filler_does_not_shift_reused_body_pages() {
    let mut edited = document_with_title(true);
    assert_eq!(
        edited.page_count(),
        document_with_title(false).page_count() + 1
    );
    for offset in 0..2 {
        edited.insert_text_native(1, 2, offset, "가").unwrap();
        check_full_layout(&edited);
    }
}

#[test]
fn title_filler_tracks_the_preceding_sections_last_page() {
    let mut edited = document_with_title(true);
    // The new body page replaces the filler. Removing the break restores it.
    edited.insert_page_break_native(0, 0, 1).unwrap();
    check_full_layout(&edited);
    assert!(edited
        .clear_page_break_at_paragraph_start_native(0, 1)
        .unwrap());
    check_full_layout(&edited);
}

#[test]
fn title_filler_tracks_document_wide_line_tolerance() {
    let mut core = document_with_title(true);
    let mut doc = core.document().clone();
    doc.sections[1].paragraphs.truncate(49);
    core.set_document(doc);
    let initial_pages = core.page_count();

    // The first section still fits on one page, but crossing the document's
    // paragraph-count threshold enables the title policy in the next section.
    core.split_paragraph_native(0, 0, 1, None).unwrap();
    check_full_layout(&core);
    assert_eq!(core.page_count(), initial_pages + 1);
    core.merge_paragraph_native(0, 1).unwrap();
    check_full_layout(&core);
    assert_eq!(core.page_count(), initial_pages);
}

#[test]
fn title_parity_passes_through_a_deleted_section() {
    use rhwp::{
        model::document::RawRecord,
        parser::tags::{HWPTAG_PARA_HEADER, HWPTAG_PARA_RANGE_TAG, HWPTAG_TRACK_CHANGE},
    };
    let mut core = document_with_title(true);
    let mut doc = core.document().clone();
    let initial_pages = core.page_count();
    // The only body token is a paragraph end covered by deletion 1. Its
    // section is still addressable but contributes no page of its own.
    let mut change = vec![0; 26];
    change[0] = 0x11;
    change[22] = 1;
    doc.doc_info.extra_records.push(RawRecord {
        tag_id: HWPTAG_TRACK_CHANGE,
        level: 0,
        data: change,
    });
    let records = [
        u32::from(HWPTAG_PARA_HEADER) | (4 << 20),
        1,
        u32::from(HWPTAG_PARA_RANGE_TAG) | (1 << 10) | (12 << 20),
        0,
        1,
        0x1100_0001,
    ];
    let hidden = Section {
        raw_stream: Some(records.into_iter().flat_map(u32::to_le_bytes).collect()),
        ..Section::default()
    };
    doc.sections.insert(1, hidden);
    core.set_document(doc);
    assert_eq!(core.page_count(), initial_pages);
    core.insert_page_break_native(0, 0, 1).unwrap();
    check_full_layout(&core);
    assert_eq!(core.page_count(), initial_pages);
    assert!(core
        .clear_page_break_at_paragraph_start_native(0, 1)
        .unwrap());
    check_full_layout(&core);
}

fn document_with_equation_and_tail(viewport: bool, table: bool) -> DocumentCore {
    let source = include_bytes!("../../samples/hml/exambank_math_equations_min.hwp");
    let mut core = DocumentCore::from_bytes(source).unwrap();
    let mut doc = core.document().clone();
    assert_eq!(doc.sections.len(), 1);
    let mut tail = Section::default();
    let mut p = Paragraph::new_empty();
    p.insert_text_at(0, "끝");
    tail.paragraphs.push(p);
    doc.sections.push(tail);
    core.set_document(doc);

    if table {
        core.create_table_native(1, 0, 1, 1, 1).unwrap();
    }
    // Seal both section streams as a single, unedited HWP5 document.
    let bytes = core.export_hwp_native().unwrap();
    let mut core = if viewport {
        DocumentCore::from_bytes_for_viewport(&bytes, None).unwrap()
    } else {
        DocumentCore::from_bytes(&bytes).unwrap()
    };
    core.finish_viewport_layout();
    assert!(!core.document().layout_profile().session_edited());
    check_full_layout(&core);
    core
}

fn edited_profile_reflows_earlier_equations(viewport: bool) {
    let mut core = document_with_equation_and_tail(viewport, false);
    for offset in 0..2 {
        core.insert_text_native(1, 0, offset, "가").unwrap();
        assert!(core.document().layout_profile().session_edited());
        core.finish_viewport_layout();
        check_full_layout(&core);
    }
}

#[test]
fn first_edit_in_last_section_refreshes_equation_layout() {
    edited_profile_reflows_earlier_equations(false);
}

#[test]
fn first_edit_in_last_section_drops_obsolete_viewport_prefix() {
    edited_profile_reflows_earlier_equations(true);
}

#[test]
fn first_cell_edit_cannot_retain_the_previous_sections_measurements() {
    let mut core = document_with_equation_and_tail(false, true);
    let snapshot = core.save_snapshot_native();
    let (para, control) = core.document().sections[1]
        .paragraphs
        .iter()
        .enumerate()
        .find_map(|(i, p)| {
            p.controls
                .iter()
                .position(|c| matches!(c, Control::Table(_)))
                .map(|j| (i, j))
        })
        .unwrap();
    for offset in 0..2 {
        core.insert_text_in_cell_native(1, para, control, 0, 0, offset, "가")
            .unwrap();
        assert!(core.document().layout_profile().session_edited());
        check_full_layout(&core);
    }
    core.restore_snapshot_native(snapshot).unwrap();
    assert!(!core.document().layout_profile().session_edited());
    check_full_layout(&core);
}
