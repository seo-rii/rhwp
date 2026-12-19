//! 관계형. #8480 가운뎃점을 포함한 원문과 Direct PDF에서 추출한 문자열·문자 수를 대조한다.
//! 주석을 2026-12-20T06:23:31+09:00에 갱신했다. 최초 추가는 644e258e2c7 (2026-12-20T04:43:32+09:00)이다.
//! saved/blank2010.hwp에 본문 또는 머리말·꼬리말을 삽입하는 합성 입력으로 PDF에서 검색·복사한 문자와 순서를 검사한다.
//! 실제 문서의 시각 출력과 좌표를 단언하지 않아 Native·WASM raw는 해당하지 않는다.
//! 별도 대조 문서는 samples/issue8480/prism-1351000-202000035.hwp와
//! pdf/issue8480/prism-1351000-202000035-2024.pdf 17쪽이다.
#![cfg(all(
    feature = "pdf-import",
    feature = "native-skia",
    not(target_arch = "wasm32")
))]

use rhwp::{model::style::CharShape, DocumentCore};

fn extracted_text(source: &str, configure: impl Fn(&mut CharShape)) -> String {
    let mut core = DocumentCore::from_bytes(include_bytes!("../../saved/blank2010.hwp")).unwrap();
    let mut doc = core.document().clone();
    for style in &mut doc.doc_info.char_shapes {
        configure(style);
    }
    core.set_document(doc);
    core.set_hangul2024_compat(true);
    core.insert_text_native(0, 0, 0, source).unwrap();
    pdf_text(&core, source)
}

fn pdf_text(core: &DocumentCore, source: &str) -> String {
    let bytes = if source.contains('\u{302e}') {
        // Supply a licensed face with U+302E even on a minimal Linux host.
        let mut options = rhwp::renderer::pdf::DirectPdfExportOptions::default();
        options.font_paths.push(
            std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("ttfs/opensource/NotoSansKR-ExtraLight.ttf"),
        );
        core.render_pages_pdf_direct_native_with_options(&[0], &options)
            .unwrap()
    } else {
        core.render_page_pdf_direct_native(0).unwrap()
    };
    let pdf = pdf_oxide::PdfDocument::from_bytes_with_limits(bytes, Default::default()).unwrap();
    pdf.extract_text(0).unwrap().split_whitespace().collect()
}

#[test]
fn direct_pdf_preserves_vector_middle_dots_in_reading_order() {
    let source = "BF·편의증진 기술·제품개발 BF · 편의시설";
    let actual = extracted_text(source, |_| {});
    let expected: String = source.split_whitespace().collect();
    assert!(actual.contains(&expected), "{actual}");
    assert_eq!(
        actual.matches('·').count(),
        source.matches('·').count(),
        "{actual}"
    );
}

#[test]
fn direct_pdf_publishes_each_vector_dot_once_across_paint_passes() {
    use rhwp::model::text_paint::TextPaint;

    let source = "A·B · C";
    for paint in [
        "outline",
        "emboss",
        "engrave",
        "shadow",
        "stroke",
        "fill_stroke",
    ] {
        let actual = extracted_text(source, |style| match paint {
            "outline" => style.outline_type = 1,
            "emboss" => style.emboss = true,
            "engrave" => style.engrave = true,
            "shadow" => style.shadow_type = 1,
            "stroke" | "fill_stroke" => {
                style.text_paint = Some(TextPaint {
                    fill: paint == "fill_stroke",
                    width_mpt: 300,
                    stroke_color: 0,
                    fill_alpha: 255,
                    stroke_alpha: 255,
                    line_join: 0,
                    miter_limit_milli: 2000,
                });
            }
            _ => unreachable!(),
        });
        assert_eq!(
            actual.matches('·').count(),
            source.matches('·').count(),
            "{paint} {actual}"
        );
    }
}

#[test]
fn direct_pdf_does_not_turn_a_hangul_tone_mark_into_a_searchable_middle_dot() {
    let source = "\u{302e} 가·나 ·\u{302e}";
    let actual = extracted_text(source, |_| {});
    assert_eq!(
        actual.matches('·').count(),
        source.matches('·').count(),
        "{actual}"
    );
    assert_eq!(
        actual.matches('\u{302e}').count(),
        source.matches('\u{302e}').count(),
        "{actual}"
    );
    assert!(actual.contains("가·나"), "{actual}");
}

#[test]
fn direct_pdf_retains_tone_marks_next_to_header_and_footer_fields() {
    for header in [false, true] {
        let source = "\u{302e}·";
        let mut core =
            DocumentCore::from_bytes(include_bytes!("../../saved/blank2010.hwp")).unwrap();
        core.set_hangul2024_compat(true);
        core.create_header_footer_native(0, header, 0).unwrap();
        core.insert_text_in_header_footer_native(0, header, 0, 0, 0, source)
            .unwrap();
        core.insert_field_in_hf_native(0, header, 0, 0, 1, 1)
            .unwrap();
        let actual = pdf_text(&core, source);
        assert_eq!(actual.matches('\u{302e}').count(), 1, "{actual}");
        assert_eq!(actual.matches('·').count(), 1, "{actual}");
        assert!(actual.contains('1'), "{actual}");
    }
}

#[cfg(feature = "wasm-api")]
#[test]
fn direct_pdf_preserves_tone_marks_in_the_displayed_file_name() {
    let name = "가\u{302e}·.hwp";
    let mut doc =
        rhwp::wasm_api::HwpDocument::from_bytes(include_bytes!("../../saved/blank2010.hwp"))
            .unwrap();
    doc.set_file_name(name);
    doc.create_header_footer_native(0, true, 0).unwrap();
    doc.insert_field_in_hf_native(0, true, 0, 0, 0, 3).unwrap();
    let actual = pdf_text(&doc, name);
    assert!(actual.contains(name), "{actual}");
}

#[test]
fn direct_pdf_retains_both_tone_marks_around_an_automatic_page_number() {
    use rhwp::model::control::{AutoNumber, Control};
    let source = "\u{302e} \u{302e}·";
    let mut core = DocumentCore::from_bytes(include_bytes!("../../saved/blank2010.hwp")).unwrap();
    core.create_header_footer_native(0, false, 0).unwrap();
    core.insert_text_in_header_footer_native(0, false, 0, 0, 0, source)
        .unwrap();
    let mut doc = core.document().clone();
    let p = doc.sections[0]
        .paragraphs
        .iter_mut()
        .flat_map(|p| &mut p.controls)
        .find_map(|c| match c {
            Control::Footer(f) => f.paragraphs.first_mut(),
            _ => None,
        })
        .unwrap();
    // The space is an eight-unit page-number control in the same run.
    p.char_offsets = vec![0, 1, 9, 10];
    p.char_count = 12;
    p.controls.push(Control::AutoNumber(AutoNumber::default()));
    core.set_document(doc);
    let actual = pdf_text(&core, source);
    assert!(actual.contains("\u{302e}1\u{302e}·"), "{actual}");
}
