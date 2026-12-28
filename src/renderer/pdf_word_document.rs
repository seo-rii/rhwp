//! Apply text semantics to content streams emitted by our Skia PDF writer.
//!
//! The generated PDF uses one classic cross-reference table and direct stream
//! lengths. Replacing content objects in an incremental update preserves font
//! resources, annotations, destinations, and the page tree.

use std::io::{Read, Write};

use flate2::{bufread::ZlibDecoder, write::ZlibEncoder, Compression};

use super::pdf_word_content;

const PDF_STREAM_LIMIT: u64 = 64 * 1024 * 1024;
const INVALID_PDF: &str = "unexpected Skia PDF structure while recording selectable words";

#[derive(Debug)]
pub(crate) enum Error {
    Structure(&'static str),
    OutputLimit,
}

impl From<&'static str> for Error {
    fn from(message: &'static str) -> Self {
        Self::Structure(message)
    }
}

fn number(bytes: &[u8]) -> Option<usize> {
    std::str::from_utf8(bytes).ok()?.parse().ok()
}

fn field<'a>(object: &'a [u8], name: &[u8]) -> Option<&'a [u8]> {
    object
        .split(|&byte| byte == b'\n')
        .find_map(|line| line.strip_prefix(name))
}

fn reference(bytes: &[u8]) -> Option<usize> {
    number(bytes.strip_suffix(b" 0 R")?)
}

struct PdfObjects<'a> {
    pdf: &'a [u8],
    xref_offset: usize,
    trailer: &'a [u8],
    objects: Vec<std::ops::Range<usize>>,
}

impl<'a> PdfObjects<'a> {
    fn parse(pdf: &'a [u8]) -> Option<Self> {
        let end = pdf.strip_suffix(b"\n%%EOF\n")?;
        let marker = end
            .windows(b"\nstartxref\n".len())
            .rposition(|bytes| bytes == b"\nstartxref\n")?;
        let xref_offset = number(&end[marker + b"\nstartxref\n".len()..])?;
        let mut table = end
            .get(xref_offset..marker)?
            .splitn(3, |&byte| byte == b'\n');
        if table.next()? != b"xref" {
            return None;
        }
        let count = number(table.next()?.strip_prefix(b"0 ")?)?;
        let entries = table.next()?;
        const ENTRY: usize = 20;
        let (entries, trailer) = entries.split_at_checked(count.checked_mul(ENTRY)?)?;
        if entries.get(..ENTRY)? != b"0000000000 65535 f \n" {
            return None;
        }
        let trailer = trailer.strip_prefix(b"trailer\n")?.strip_suffix(b">>")?;
        let mut ordered = Vec::with_capacity(count);
        for (id, entry) in entries.chunks_exact(ENTRY).enumerate().skip(1) {
            let offset = number(entry.strip_suffix(b" 00000 n \n")?)?;
            if offset == 0 || offset >= xref_offset {
                return None;
            }
            ordered.push((offset, id));
        }
        ordered.sort_unstable();
        ordered.push((xref_offset, 0));
        let mut objects = vec![0..0; count];
        for pair in ordered.windows(2) {
            let (start, id) = pair[0];
            let end = pair[1].0;
            let header = format!("{id} 0 obj\n");
            if !pdf.get(start..end)?.starts_with(header.as_bytes()) {
                return None;
            }
            objects[id] = start + header.len()..end;
        }
        Some(Self {
            pdf,
            xref_offset,
            trailer,
            objects,
        })
    }
}

fn stream(object: &[u8]) -> Option<(&[u8], &[u8])> {
    let separator = b" stream\n";
    let index = object
        .windows(separator.len())
        .position(|v| v == separator)?;
    let header = &object[..index];
    let length = field(header, b"/Length ").or_else(|| header.strip_prefix(b"<</Length "))?;
    let length = number(length.strip_suffix(b">>").unwrap_or(length))?;
    let start = index + separator.len();
    let end = start.checked_add(length)?;
    if !object.get(end..)?.starts_with(b"\nendstream\nendobj") {
        return None;
    }
    Some((header, &object[start..end]))
}

pub(crate) fn preserve_words(
    pdf: &mut Vec<u8>,
    pages: &[Vec<String>],
    limit: usize,
    is_active: impl Fn() -> bool,
) -> Result<(), Error> {
    if pages.iter().all(Vec::is_empty) || !is_active() {
        return Ok(());
    }
    let objects = PdfObjects::parse(pdf).ok_or(INVALID_PDF)?;
    let mut page_streams = Vec::with_capacity(pages.len());
    let mut form_streams = Vec::new();
    for (id, range) in objects.objects.iter().enumerate().skip(1) {
        let object = &objects.pdf[range.clone()];
        if object.starts_with(b"<</Type /Page\n") {
            let id = field(object, b"/Contents ")
                .and_then(reference)
                .filter(|&id| id > 0 && id < objects.objects.len())
                .ok_or(INVALID_PDF)?;
            page_streams.push(id);
        } else if object.starts_with(b"<</Type /XObject\n/Subtype /Form\n") {
            form_streams.push(id);
        }
    }
    if page_streams.len() != pages.len() {
        return Err(INVALID_PDF.into());
    }
    // Skia emits each page stream as that page ends, before it writes the tree.
    page_streams.sort_unstable_by_key(|&id| objects.objects[id].start);
    let mut changes = Vec::new();
    let mut update = Vec::new();
    for (id, words) in page_streams
        .into_iter()
        .zip(pages.iter().map(Some))
        .chain(form_streams.into_iter().map(|id| (id, None)))
    {
        if !is_active() {
            return Ok(());
        }
        if words.is_some_and(Vec::is_empty) {
            continue;
        }
        let (header, input) =
            stream(&objects.pdf[objects.objects[id].clone()]).ok_or(INVALID_PDF)?;
        let compressed = field(header, b"/Filter ") == Some(b"/FlateDecode")
            || header.starts_with(b"<</Filter /FlateDecode\n");
        let decoded: std::borrow::Cow<'_, [u8]> = if compressed {
            let mut bytes = Vec::new();
            ZlibDecoder::new(input)
                .take(PDF_STREAM_LIMIT + 1)
                .read_to_end(&mut bytes)
                .map_err(|_| INVALID_PDF)?;
            bytes.into()
        } else {
            input.into()
        };
        if decoded.len() as u64 > PDF_STREAM_LIMIT {
            return Err(Error::OutputLimit);
        }
        let modified = match words {
            Some(words) => pdf_word_content::rewrite(&decoded, words)
                .or_else(|_| pdf_word_content::strip(&decoded))?,
            None => pdf_word_content::strip(&decoded)?,
        };
        if modified.as_slice() == decoded.as_ref() {
            continue;
        }
        let contents = if compressed {
            let mut encoder = ZlibEncoder::new(Vec::new(), Compression::default());
            encoder.write_all(&modified).map_err(|_| INVALID_PDF)?;
            encoder.finish().map_err(|_| INVALID_PDF)?
        } else {
            modified
        };
        let mut header_lines = header
            .strip_prefix(b"<<")
            .and_then(|value| value.strip_suffix(b">>"))
            .ok_or(INVALID_PDF)?
            .split(|&byte| byte == b'\n')
            .filter(|line| !line.starts_with(b"/Length "));
        let offset = pdf.len() + update.len() + 1;
        if offset >= 10_000_000_000_u64.min(usize::MAX as u64) as usize
            || offset.saturating_add(contents.len()) > limit
        {
            return Err(Error::OutputLimit);
        }
        changes.push((id, offset));
        write!(update, "\n{id} 0 obj\n<<").map_err(|_| INVALID_PDF)?;
        for line in &mut header_lines {
            update.extend_from_slice(line);
            update.push(b'\n');
        }
        write!(update, "/Length {}>>\nstream\n", contents.len()).map_err(|_| INVALID_PDF)?;
        update.extend_from_slice(&contents);
        update.extend_from_slice(b"\nendstream\nendobj\n");
    }
    if changes.is_empty() {
        return Ok(());
    }
    let xref = pdf.len() + update.len();
    changes.sort_unstable();
    update.extend_from_slice(b"xref\n");
    for (id, offset) in changes {
        write!(update, "{id} 1\n{offset:010} 00000 n \n").map_err(|_| INVALID_PDF)?;
    }
    update.extend_from_slice(b"trailer\n");
    update.extend_from_slice(objects.trailer);
    writeln!(
        update,
        "\n/Prev {}>>\nstartxref\n{xref}\n%%EOF",
        objects.xref_offset
    )
    .map_err(|_| INVALID_PDF)?;
    if update.len() > limit.saturating_sub(pdf.len())
        || pdf.try_reserve_exact(update.len()).is_err()
    {
        return Err(Error::OutputLimit);
    }
    pdf.extend_from_slice(&update);
    Ok(())
}
