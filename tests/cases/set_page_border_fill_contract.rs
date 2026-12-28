//! 관계형·고정형. 쪽 테두리와 배경의 표시 범위 및 첫 쪽 예외.
//! 주석 갱신 2026-12-28T15:17:43+09:00. 직전 파일 변경 2026-12-28T10:43:13+09:00 d89af33d87cd66e12e8effb439b9fa6339d2c2de.
//! 2026-12-28 KST 한컴 Print 대조. 96 dpi, 반경 2px, 실루엣 raw. 측정 코드 a415433a884c7df7fcfb951966fbbf928c65a38e.
//! 33-first.hwpx와 33-hidden.hwpx는 각각 2쪽이다. 각 파일 1·2쪽과 전쪽 최저 모두
//! Native 100.00000%, fresh WASM 100.00000%. 첫 쪽의 표시 여부와 무늬 영역을 함께 확인했다.
//! 전쪽 수치와 입력·인쇄본 및 빌드 식별자는 measurements.tsv, inputs.tsv, builds.tsv 참조.
//! https://github.com/seo-rii/rhwp/tree/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12
#![cfg(not(target_arch = "wasm32"))]

use std::path::{Path, PathBuf};
use std::process::Command;

use rhwp::wasm_api::HwpDocument;

fn rhwp_bin() -> String {
    test_cli!("rhwp").to_owned()
}

fn sample() -> String {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("samples/field-01.hwp")
        .to_string_lossy()
        .into_owned()
}

fn first_section(path: &str) -> usize {
    let bytes = std::fs::read(path).expect("sample");
    let doc = HwpDocument::from_bytes(&bytes).expect("parse");
    doc.document()
        .sections
        .iter()
        .enumerate()
        .map(|(i, _)| i)
        .next()
        .expect("구역이 없다")
}

fn spacing_left(path: &Path, section: usize) -> i64 {
    let bytes = std::fs::read(path).unwrap();
    let doc = HwpDocument::from_bytes(&bytes).unwrap();
    let raw = doc
        .get_page_border_fill_native(section)
        .expect("page border fill");
    let v: serde_json::Value = serde_json::from_str(&raw).unwrap();
    v["spacingLeft"].as_i64().expect("spacingLeft")
}

fn temp(tag: &str) -> PathBuf {
    std::env::temp_dir().join(format!(
        "rhwp-pgborder-{tag}-{}-{}.hwp",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ))
}

#[test]
fn spacing_left_is_visible() {
    let src = sample();
    let section = first_section(&src);
    let before = spacing_left(Path::new(&src), section);
    let target = before + 80;
    let props = format!(r#"{{"spacingLeft":{target}}}"#);
    let out = temp("out");
    let sec_s = section.to_string();
    let output = Command::new(rhwp_bin())
        .args([
            "edit",
            "set-page-border-fill",
            src.as_str(),
            "--section",
            &sec_s,
            "--props",
            &props,
            "-o",
            out.to_str().unwrap(),
            "--json",
        ])
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(0), "{:?}", output);
    let v: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(v["section"], section);
    assert_eq!(
        spacing_left(&out, section),
        target,
        "쪽 테두리 spacingLeft 가 저장본에 없다"
    );
    let _ = std::fs::remove_file(&out);
}

#[test]
fn dry_run_json_has_fields_and_no_file() {
    let src = sample();
    let section = first_section(&src);
    let out = temp("dry");
    let sec_s = section.to_string();
    let output = Command::new(rhwp_bin())
        .args([
            "edit",
            "set-page-border-fill",
            src.as_str(),
            "--section",
            &sec_s,
            "--props",
            r#"{"spacingLeft":120}"#,
            "-o",
            out.to_str().unwrap(),
            "--dry-run",
            "--json",
        ])
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(0), "{:?}", output);
    assert!(!out.exists());
    let v: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(v["dryRun"], true);
    assert_eq!(v["section"], section);
}

#[test]
fn unknown_flag_empty_stdout() {
    let src = sample();
    let out = Command::new(rhwp_bin())
        .args([
            "edit",
            "set-page-border-fill",
            src.as_str(),
            "--props",
            r#"{"spacingLeft":120}"#,
            "--nope",
        ])
        .output()
        .unwrap();
    assert_eq!(out.status.code(), Some(2));
    assert!(out.stdout.is_empty());
}

#[test]
fn mcp_declared() {
    let output = Command::new(rhwp_bin())
        .args(["capabilities", "--mcp"])
        .output()
        .unwrap();
    let v: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert!(v["tools"]
        .as_array()
        .unwrap()
        .iter()
        .any(|t| t["name"] == "hwp_set_page_border_fill"));
}

#[test]
fn page_border_paint_hides_only_the_selected_pages_and_clips_hatching_to_the_border() {
    use rhwp::document_core::DocumentCore;
    use rhwp::renderer::render_tree::RenderNodeType;

    let mut core = DocumentCore::from_bytes(include_bytes!("../../saved/blank_hwpx.hwpx")).unwrap();
    core.insert_page_break_native(0, 0, 0).unwrap();
    assert_eq!(core.page_count(), 2);
    let patch = serde_json::json!({
        "basis": "paper", "spacingLeft": 1440, "spacingTop": 720,
        "spacingRight": 1800, "spacingBottom": 960, "fillArea": "border",
        "borderLeft": {"type": 1, "width": 7, "color": "#c40044"},
        "fillType": "solid", "fillColor": "#ddeeff", "patternType": 0, "patternColor": "#017329",
        "hideFill": true, "hideBorder": true
    });
    core.set_page_border_fill_native(0, &patch.to_string())
        .unwrap();

    fn check(core: &DocumentCore, page: u32, decorated: bool) {
        let tree = core.build_page_render_tree(page).unwrap();
        let node = tree
            .root
            .children
            .iter()
            .find(|node| matches!(node.node_type, RenderNodeType::PageBackground(_)))
            .unwrap();
        let RenderNodeType::PageBackground(background) = &node.node_type else {
            unreachable!()
        };
        assert_eq!(
            background.pattern.map(|p| p.pattern_type),
            decorated.then_some(0)
        );
        let svg = core
            .render_page_svg_native(page)
            .unwrap()
            .to_ascii_lowercase();
        assert_eq!(
            svg.contains("#c40044"),
            decorated,
            "page border ink on {page}"
        );
        assert_eq!(
            svg.contains("#017329"),
            decorated,
            "page hatch ink on {page}"
        );
        if decorated {
            assert!(node.bbox.x > 15.0 && node.bbox.y > 7.0);
            assert!(node.bbox.width + node.bbox.x < tree.root.bbox.width);
            assert!(node.bbox.height + node.bbox.y < tree.root.bbox.height);
        } else {
            assert_eq!((node.bbox.x, node.bbox.y), (0.0, 0.0));
        }
    }

    check(&core, 0, false);
    check(&core, 1, true);
    let current: serde_json::Value =
        serde_json::from_str(&core.get_page_border_fill_native(0).unwrap()).unwrap();
    let first_only = serde_json::json!({
        "borderFillId": current["borderFillId"], "hideFill": false, "hideBorder": false,
        "firstPageFill": true, "firstPageBorder": true
    });
    core.set_page_border_fill_native(0, &first_only.to_string())
        .unwrap();
    check(&core, 0, true);
    check(&core, 1, false);
}
