/// Stored rows in a section revisit many runs from the same style and language.
/// Runs can resolve to different metrics in that slot (e.g. literal vs. regenerated
/// spaces). Compare the complete style before sharing any text measurement.
#[derive(Debug, Default)]
pub(crate) struct ComposedRunWidths {
    styles: std::collections::HashMap<(u32, usize), Vec<StyleRunWidths>>,
    style_count: usize,
    width_count: usize,
}

#[derive(Debug)]
struct StyleRunWidths {
    style: TextStyle,
    widths: std::collections::HashMap<Box<str>, f64>,
}

impl ComposedRunWidths {
    fn measure(&mut self, run: &ComposedTextRun, text: &str, style: TextStyle) -> f64 {
        const MAX_STYLES: usize = 256;
        const MAX_WIDTHS: usize = 8192;
        const MAX_TEXT_BYTES: usize = 256;

        // Supplemental snapshots may be deactivated in place.
        if text.len() > MAX_TEXT_BYTES || style.supplemental_metrics.is_some() {
            return estimate_text_width(text, &style);
        }
        let key = (run.char_style_id, run.lang_index);
        let variants = self.styles.get(&key);
        let mut index = variants.and_then(|v| v.iter().position(|entry| entry.style == style));
        if let Some(width) = variants.zip(index).and_then(|(v, i)| v[i].widths.get(text)) {
            return *width;
        }

        let width = estimate_text_width(text, &style);
        // Bound aggregate storage across all source slots, including documents
        // that introduce a different character shape for every run. A full
        // generation remains available for hits until a miss needs space.
        if self.width_count == MAX_WIDTHS || (index.is_none() && self.style_count == MAX_STYLES) {
            self.styles.clear();
            self.style_count = 0;
            self.width_count = 0;
            index = None;
        }
        let variants = self.styles.entry(key).or_default();
        let i = index.unwrap_or_else(|| {
            self.style_count += 1;
            variants.push(StyleRunWidths {
                style,
                widths: Default::default(),
            });
            variants.len() - 1
        });
        variants[i].widths.insert(text.into(), width);
        self.width_count += 1;
        width
    }
}
