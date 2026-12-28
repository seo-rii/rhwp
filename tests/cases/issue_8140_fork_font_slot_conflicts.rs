//! 관계형. 포크의 글꼴 이름 선택과 #8140의 언어별 ID 선택을 같은 문단에서 대조한다.
//! 검사 작성일시 2026-12-20T06:53:26+09:00. 합성 입력의 편집·저장 계약이라 한컴 인쇄 좌표나 일치율을 단언하지 않는다.
#![cfg(not(target_arch = "wasm32"))]

use rhwp::document_core::DocumentCore;
use serde_json::{json, Value};

fn slot_names(core: &DocumentCore) -> Value {
    let raw = core.get_char_properties_at_native(0, 0, 0).unwrap();
    serde_json::from_str::<Value>(&raw).unwrap()["fontFamilies"].clone()
}

#[test]
fn conflicting_slot_sources_reject_without_registering_a_font() {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, "가A").unwrap();
    let original = core.export_hwp_native().unwrap();
    let names = slot_names(&core);
    for mut changes in [
        json!({"fontName": "Conflict"}),
        json!({"fontSlotNames": [null, "Conflict", null, null, null, null, null]}),
    ] {
        changes["fontSlotIds"] = json!([null, 0, null, null, null, null, null]);
        let err = core
            .apply_char_format_native(0, 0, 0, 2, &changes.to_string())
            .unwrap_err();
        assert!(err.to_string().contains("fontSlotIds"), "{err:?}");
        assert_eq!(slot_names(&core), names);
        assert_eq!(core.export_hwp_native().unwrap(), original);
    }
}

#[test]
fn named_overrides_and_partial_ids_preserve_other_slots_on_reopen() {
    let mut core = DocumentCore::new_empty();
    core.create_blank_document_native().unwrap();
    core.insert_text_native(0, 0, 0, "가A").unwrap();
    let named = json!({
        "fontName": "Body",
        "fontSlotNames": [null, "Latin", null, null, null, null, null]
    });
    core.apply_char_format_native(0, 0, 0, 2, &named.to_string())
        .unwrap();
    let id = core.find_or_create_font_id_for_lang(0, "Hangul");
    assert!(id >= 0);
    let by_id = json!({"fontSlotIds": [id, null, null, null, null, null, null]});
    core.apply_char_format_native(0, 0, 0, 2, &by_id.to_string())
        .unwrap();
    let expected = json!(["Hangul", "Latin", "Body", "Body", "Body", "Body", "Body"]);
    assert_eq!(slot_names(&core), expected);
    for bytes in [
        core.export_hwp_native().unwrap(),
        core.export_hwpx_native().unwrap(),
    ] {
        let reopened = DocumentCore::from_bytes(&bytes).unwrap();
        assert_eq!(slot_names(&reopened), expected);
    }
}
