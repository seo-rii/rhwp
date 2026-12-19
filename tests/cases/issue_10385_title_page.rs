//! 관계형. 앞에 빈 쪽이 붙은 구역에서 본문 편집 후 전체 조판과 재사용 경로를 대조한다.
//! 주석을 2026-12-20T04:50:29+09:00에 갱신했다.
//! 합성 IR에서 두 경로의 쪽수와 SVG 일치만 검사한다. 실제 한컴 문서의 절대 좌표를
//! 단언하지 않아 Native·WASM 인쇄 일치율은 해당하지 않는다.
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

#[test]
fn title_filler_does_not_shift_reused_body_pages() {
    let mut fast = document_with_title(true);
    let mut full = document_with_title(true);
    assert_eq!(
        fast.page_count(),
        document_with_title(false).page_count() + 1
    );
    for offset in 0..2 {
        // Mutable IR access drops the previous revision's layout checkpoints.
        let _ = full.document_mut();
        full.insert_text_native(1, 2, offset, "가").unwrap();
        fast.insert_text_native(1, 2, offset, "가").unwrap();
        assert_eq!(fast.page_count(), full.page_count());
        for i in 0..full.page_count() {
            assert!(
                fast.render_page_svg_native(i).unwrap() == full.render_page_svg_native(i).unwrap(),
                "edit {offset}, page {i}"
            );
        }
    }
}
