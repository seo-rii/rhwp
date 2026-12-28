use rhwp::DocumentCore;
use std::fs;
fn main() {
    let bytes = fs::read("source.hwp").unwrap();
    let mut mismatches = 0;
    for n in 0..=4 {
        let mut core = DocumentCore::from_bytes(&bytes).unwrap();
        if n > 0 {
            let title = format!("{} ", core.document().sections[0].paragraphs[2].text);
            core.insert_text_native(0, 2, 0, &title.repeat(n)).unwrap();
            core.begin_batch_native().unwrap();
            core.end_batch_native().unwrap();
        }
        let count = if n == 0 { 2 } else { 3 };
        println!("edit {n} {}", core.page_count());
        assert_eq!(core.page_count(), count);
        for ext in ["hwp", "hwpx"] {
            let save = |doc: &DocumentCore| {
                if ext == "hwpx" {
                    doc.export_hwpx_native().unwrap()
                } else {
                    doc.export_hwp_native().unwrap()
                }
            };
            let b = if [1, 3].contains(&n) {
                fs::read(format!("../print12/inputs/121-title{n}.{ext}")).unwrap()
            } else {
                save(&core)
            };
            let mut doc = DocumentCore::from_bytes(&b).unwrap();
            for pass in 0..3 {
                let svg = doc.render_page_svg_native(1).unwrap();
                println!(
                    "{n} {ext} {pass} {} {}",
                    doc.page_count(),
                    svg.matches("<text ").count()
                );
                let body = svg
                    .split("</text>")
                    .filter_map(|a| a.rsplit_once('>').map(|(_, t)| t))
                    .collect::<String>();
                let flat = body.split_whitespace().collect::<String>();
                if doc.page_count() != count
                    || !flat.contains("피해시설기능복구반")
                    || !flat.contains("홍보담당관")
                {
                    mismatches += 1;
                    println!("mismatch {}", flat.chars().take(48).collect::<String>());
                }
                if pass == 2 {
                    break;
                }
                doc = DocumentCore::from_bytes(&save(&doc)).unwrap();
            }
        }
    }
    assert_eq!(mismatches, 0);
}
