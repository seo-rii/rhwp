//! Move temporary Skia word markers into PDF text objects.

use std::{io::Write, ops::Range};

const WORD_MARKERS: [&[u8]; 2] = [b"/Artifact BMC", b"/Artifact <</Type /Layout >>BDC"];

struct WordSpan {
    open: Range<usize>,
    close: Range<usize>,
    marker: usize,
}

pub(super) fn rewrite(content: &[u8], words: &[String]) -> Result<Vec<u8>, &'static str> {
    transform(content, Some(words))
}

pub(super) fn strip(content: &[u8]) -> Result<Vec<u8>, &'static str> {
    transform(content, None)
}

fn transform(content: &[u8], words: Option<&[String]>) -> Result<Vec<u8>, &'static str> {
    let spans = word_spans(content)?;
    if words.is_some_and(|words| {
        words.len() != spans.len()
            || spans
                .iter()
                .enumerate()
                .any(|(index, span)| span.marker != index % WORD_MARKERS.len())
    }) {
        return Err("Skia PDF word markers differ from the source words");
    }
    let mut changes = Vec::new();
    for (index, span) in spans.into_iter().enumerate() {
        let body = span.open.end;
        if let Some(word) = words
            .and_then(|words| words.get(index))
            .filter(|word| word.is_ascii())
        {
            // These markers are only emitted for one ASCII glyph per draw.
            // If clipping dropped a glyph, leave the visible drawing unmarked.
            if let Some((begin, end)) = text_region(&content[body..span.close.start], word.len()) {
                let mut begin_mark = b"/Span <</ActualText <FEFF".to_vec();
                for unit in word.encode_utf16() {
                    write!(&mut begin_mark, "{unit:04X}").expect("writing to a Vec cannot fail");
                }
                begin_mark.extend_from_slice(b"> >> BDC\n");
                changes.push((body + begin..body + begin, begin_mark));
                changes.push((body + end..body + end, b"EMC\n".to_vec()));
            }
        }
        changes.push((span.open, Vec::new()));
        changes.push((span.close, Vec::new()));
    }
    changes.sort_unstable_by_key(|(range, _)| (range.start, range.end));
    let mut result = Vec::with_capacity(content.len());
    let mut offset = 0;
    for (range, replacement) in changes {
        result.extend_from_slice(&content[offset..range.start]);
        result.extend_from_slice(&replacement);
        offset = range.end;
    }
    result.extend_from_slice(&content[offset..]);
    Ok(result)
}

fn content_lines(content: &[u8]) -> impl Iterator<Item = (Range<usize>, &[u8])> {
    let mut offset = 0;
    content
        .split_inclusive(|&byte| byte == b'\n')
        .map(move |raw| {
            let start = offset;
            offset += raw.len();
            let line = raw.strip_suffix(b"\n").unwrap_or(raw);
            (start..offset, line.strip_suffix(b"\r").unwrap_or(line))
        })
}

fn word_spans(content: &[u8]) -> Result<Vec<WordSpan>, &'static str> {
    if !WORD_MARKERS.iter().any(|marker| {
        content
            .windows(marker.len())
            .any(|window| window == *marker)
    }) {
        return Ok(Vec::new());
    }
    let mut spans = Vec::new();
    let mut stack = Vec::new();
    for (range, line) in content_lines(content) {
        if let Some(marker) = WORD_MARKERS.iter().position(|&marker| marker == line) {
            stack.push(Some(spans.len()));
            spans.push(WordSpan {
                open: range,
                close: 0..0,
                marker,
            });
        } else if starts_mark(line) {
            stack.push(None);
        } else if line == b"EMC" {
            match stack.pop() {
                Some(Some(index)) => spans[index].close = range,
                Some(None) => {}
                None => return Err("unexpected EMC in Skia PDF word stream"),
            }
        }
    }
    if !stack.is_empty() {
        return Err("unfinished mark in Skia PDF word stream");
    }
    Ok(spans)
}

fn starts_mark(line: &[u8]) -> bool {
    line.starts_with(b"/")
        && (line.ends_with(b" BMC") || line.ends_with(b" BDC") || line.ends_with(b">>BDC"))
}

fn text_region(body: &[u8], expected: usize) -> Option<(usize, usize)> {
    if content_lines(body).any(|(_, line)| starts_mark(line) || line == b"EMC") {
        return None;
    }
    let start = content_lines(body)
        .find(|(_, line)| *line == b"BT")?
        .0
        .start;
    let end = content_lines(body)
        .filter(|(_, line)| *line == b"ET")
        .last()?
        .0
        .end;
    if start >= end {
        return None;
    }

    // Poppler computes ActualText geometry from the text state at EMC.
    // Insert the marks inside BT/ET and use only glyph objects sharing a CTM.
    let mut lines = content_lines(&body[start..end]);
    let mut begin = None;
    let mut finish = 0;
    let mut count = 0;
    let mut word_font = None;
    while let Some((_, line)) = lines.next() {
        if line == b"BT" {
            let font = lines.next()?.1;
            if *word_font.get_or_insert(font) != font
                || !is_font(font)
                || !is_number_op(lines.next()?.1, b" Tm", 6)
            {
                return None;
            }
            let (glyph, drawing) = lines.next()?;
            if !is_glyph(drawing) {
                return None;
            }
            begin.get_or_insert(start + glyph.start);
            let (close, operator) = lines.next()?;
            if operator != b"ET" {
                return None;
            }
            finish = start + close.start;
            count += 1;
        } else if !is_number_op(line, b" Tz", 1) {
            return None;
        }
    }
    if count == expected {
        Some((begin?, finish))
    } else {
        None
    }
}

fn is_font(line: &[u8]) -> bool {
    let Some(text) = line.strip_suffix(b" Tf") else {
        return false;
    };
    let mut parts = text.split(|&byte| byte == b' ');
    let font = parts.next().and_then(|field| field.strip_prefix(b"/F"));
    font.is_some_and(|id| !id.is_empty() && id.iter().all(u8::is_ascii_digit))
        && parts.next().is_some_and(is_number)
        && parts.next().is_none()
}

fn is_glyph(line: &[u8]) -> bool {
    let Some(text) = line.strip_suffix(b"> Tj") else {
        return false;
    };
    let Some(separator) = text.iter().position(|&byte| byte == b'<') else {
        return false;
    };
    let (position, glyph_with_prefix) = text.split_at(separator);
    let glyph = &glyph_with_prefix[1..];
    (position.is_empty() || is_number_op(position, b" Td ", 2))
        && matches!(glyph.len(), 2 | 4)
        && glyph.iter().all(u8::is_ascii_hexdigit)
}

fn is_number_op(line: &[u8], suffix: &[u8], count: usize) -> bool {
    let Some(text) = line.strip_suffix(suffix) else {
        return false;
    };
    let mut numbers = text.split(|&byte| byte == b' ');
    (0..count).all(|_| numbers.next().is_some_and(is_number)) && numbers.next().is_none()
}

fn is_number(bytes: &[u8]) -> bool {
    std::str::from_utf8(bytes)
        .ok()
        .and_then(|value| value.parse::<f32>().ok())
        .is_some_and(f32::is_finite)
}

#[cfg(test)]
mod tests {
    use super::{rewrite, strip};

    const FIRST: &str = "BT\n/F4 13.333333 Tf\n1 0 0 -1 0 0 Tm\n113.46 -143.6 Td <003A> Tj\nET\n";
    const SECOND: &str = "BT\n/F4 13.333333 Tf\n1 0 0 -1 0 0 Tm\n125.54 -143.6 Td <0052> Tj\nET\n";

    #[test]
    fn wraps_differently_scaled_glyphs_inside_the_first_and_last_text_objects() {
        let input = format!("/Artifact BMC\n{FIRST}98 Tz\n{SECOND}EMC\n");
        let expected = format!(
            "{}98 Tz\n{}",
            FIRST.replace(
                "113.46",
                "/Span <</ActualText <FEFF0057006F> >> BDC\n113.46"
            ),
            SECOND.replace("ET\n", "EMC\nET\n")
        );
        assert_eq!(
            rewrite(input.as_bytes(), &["Wo".into()]).unwrap(),
            expected.as_bytes()
        );
    }

    #[test]
    fn unsupported_transforms_and_clipped_glyphs_keep_the_original_drawing() {
        let changing = format!("{FIRST}q\n1 0 0 1 12 0 cm\n{SECOND}Q\n");
        let marked = format!("/Artifact BMC\n{changing}EMC\n");
        assert_eq!(
            rewrite(marked.as_bytes(), &["Wo".into()]).unwrap(),
            changing.as_bytes()
        );

        let clipped = format!("/Artifact BMC\n{FIRST}EMC\n");
        assert_eq!(
            rewrite(clipped.as_bytes(), &["Wo".into()]).unwrap(),
            FIRST.as_bytes()
        );

        let mixed_fonts = format!("{FIRST}{}", SECOND.replace("/F4", "/F7"));
        let marked = format!("/Artifact BMC\n{mixed_fonts}EMC\n");
        assert_eq!(
            rewrite(marked.as_bytes(), &["Wo".into()]).unwrap(),
            mixed_fonts.as_bytes()
        );
    }

    #[test]
    fn strips_only_temporary_markers_and_preserves_other_nested_content() {
        let other = format!("/Widget <</ID 2>> BDC\n{FIRST}EMC\n{SECOND}");
        let marked = format!("/Artifact BMC\n{other}EMC\n");
        assert_eq!(strip(marked.as_bytes()).unwrap(), other.as_bytes());
        assert!(rewrite(marked.as_bytes(), &[]).is_err());
        assert!(strip(b"/Artifact BMC\nBT\n").is_err());
    }
}
