//! 관계형. #8480 가운뎃점을 포함한 원문과 Direct PDF에서 추출한 문자열·문자 수를 대조한다.
//! 주석을 2026-12-20T04:37:47+09:00에 갱신했다.
//! saved/blank2010.hwp에 본문을 삽입하는 합성 입력으로 PDF 검색·복사 순서만 검사한다.
//! 실제 문서의 시각 출력과 좌표를 단언하지 않아 Native·WASM raw는 해당하지 않는다.
//! 별도 대조 문서는 samples/issue8480/prism-1351000-202000035.hwp와
//! pdf/issue8480/prism-1351000-202000035-2024.pdf 17쪽이다.
#![cfg(all(
    feature = "pdf-import",
    feature = "native-skia",
    not(target_arch = "wasm32")
))]

#[test]
fn direct_pdf_preserves_vector_middle_dots_in_reading_order() {
    let mut doc =
        rhwp::DocumentCore::from_bytes(include_bytes!("../../saved/blank2010.hwp")).unwrap();
    doc.set_hangul2024_compat(true);
    let source = "BF·편의증진 기술·제품개발 BF · 편의시설";
    doc.insert_text_native(0, 0, 0, source).unwrap();
    let bytes = doc.render_page_pdf_direct_native(0).unwrap();
    let pdf = pdf_oxide::PdfDocument::from_bytes_with_limits(bytes, Default::default()).unwrap();
    let actual: String = pdf.extract_text(0).unwrap().split_whitespace().collect();
    let expected: String = source.split_whitespace().collect();
    assert!(actual.contains(&expected), "{actual}");
    assert_eq!(
        actual.matches('·').count(),
        source.matches('·').count(),
        "{actual}"
    );
}
