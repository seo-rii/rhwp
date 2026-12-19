//! 관계형. 윤명조320의 일반체 한점 리더만 선언된 한컴바탕의 전진과 대조한다.
//! 주석을 2026-12-20T06:20:37+09:00에 갱신했다. 최초 추가는 552aef1ff2e (2026-12-20T06:04:04+09:00)이다.
//! saved/blank2010.hwp에서 글꼴과 본문을 합성해 공급자·전진 관계만 검사한다.
//! 실제 문서의 절대 위치나 실루엣을 단언하지 않아 Native·WASM raw는 해당하지 않는다.
//! 독립 대조 근거는 samples/issue8480/prism-1351000-202000035.hwp와
//! pdf/issue8480/prism-1351000-202000035-2024.pdf의 9·10·21·44·51·56·71쪽이다.
//! PDFium으로 확인한 15개 모두 Haansoft Batang의 1.68pt 전진을 쓴다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::{
    model::style::{Font, SubstFont},
    DocumentCore,
};
use serde_json::Value;

fn metric(
    primary: &str,
    fallback: Option<&str>,
    bold: bool,
    italic: bool,
    kind: u8,
    sub_kind: u8,
) -> Value {
    let mut core = DocumentCore::from_bytes(include_bytes!(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/saved/blank2010.hwp"
    )))
    .unwrap();
    let mut doc = core.document().clone();
    for f in doc.doc_info.font_faces.iter_mut().flatten() {
        *f = Font {
            name: primary.into(),
            alt_type: kind,
            alt_name: fallback.map(str::to_owned),
            subst_font: fallback.map(|face| SubstFont {
                face: face.into(),
                font_type: sub_kind,
                ..Default::default()
            }),
            ..Default::default()
        };
    }
    for st in &mut doc.doc_info.char_shapes {
        st.bold = bold;
        st.italic = italic;
    }
    core.set_document(doc);
    core.set_hangul2024_compat(true);
    core.insert_text_native(0, 0, 0, "․ 1종").unwrap();
    let trace: Value =
        serde_json::from_str(&core.get_font_decision_trace_native(0, "{}").unwrap()).unwrap();
    let dot = trace["records"]
        .as_array()
        .unwrap()
        .iter()
        .find(|r| r["source"]["character"] == "․")
        .unwrap();
    dot["layoutMetric"].clone()
}

#[test]
fn declared_hancom_batang_owns_only_the_verified_regular_leader() {
    let verified = Some("한컴바탕");
    let original = "-윤명조320";
    let dot = metric(original, verified, false, false, 1, 1);
    for negative in [
        metric(original, None, false, false, 1, 1),
        metric(original, Some("Arial"), false, false, 1, 1),
        metric("Any Unknown", verified, false, false, 1, 1),
        metric(original, verified, true, false, 1, 1),
        metric(original, verified, false, true, 1, 1),
        metric(original, verified, false, false, 2, 1),
        metric(original, verified, false, false, 0, 1),
        metric(original, verified, false, false, 1, 2),
        metric(original, verified, false, false, 1, 0),
        metric("-윤명조320,한컴바탕", None, false, false, 1, 1),
    ] {
        assert_ne!(negative["widthSource"], "metricGlyphFallback", "{negative}");
    }
    assert_eq!(dot["widthSource"], "metricGlyphFallback");
    assert_eq!(dot["aliasResolvedFace"], "Haansoft Batang");
    let reference = metric("Haansoft Batang", None, false, false, 1, 1);
    assert_eq!(dot["baseAdvanceHwpunit"], reference["baseAdvanceHwpunit"]);
}
