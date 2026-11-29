//! Produce the read-only first-page bitmap used by the Windows Shell preview pane.

use rhwp_core::native_host::{NativeDocumentSession, MAX_DOCUMENT_BYTES};

pub(crate) const MAX_PREVIEW_BYTES: usize = MAX_DOCUMENT_BYTES;
const MAX_BITMAP_EDGE: u32 = 2048;

pub(crate) struct PreviewBitmap {
    pub width: u32,
    pub height: u32,
    /// Top-down 32-bit DIB pixels, tightly packed and composited on white.
    pub bgra: Vec<u8>,
}

pub(crate) fn render_first_page(
    bytes: &[u8],
    width: u32,
    height: u32,
) -> Result<PreviewBitmap, String> {
    if width == 0 || height == 0 {
        return Err("The Explorer preview pane has no drawable area.".into());
    }
    if bytes.is_empty() || bytes.len() > MAX_PREVIEW_BYTES {
        return Err("The document is empty or exceeds the preview input limit.".into());
    }
    let session = NativeDocumentSession::open_bytes(bytes, None).map_err(|e| e.to_string())?;
    let page = session.page_size(0).map_err(|e| e.to_string())?;
    if !page.width.is_finite()
        || !page.height.is_finite()
        || page.width <= 0.0
        || page.height <= 0.0
    {
        return Err("The document has invalid first-page dimensions.".into());
    }
    let scale = (f64::from(width.min(MAX_BITMAP_EDGE)) / page.width)
        .min(f64::from(height.min(MAX_BITMAP_EDGE)) / page.height)
        .min(64.0)
        .next_down();
    let pixels = session
        .render_page(0, scale)
        .map_err(|e| e.to_string())?
        .pixels;
    let mut bgra = pixels.opaque_rgba_on_white().map_err(|e| e.to_string())?;
    for pixel in bgra.chunks_exact_mut(4) {
        pixel.swap(0, 2);
    }
    Ok(PreviewBitmap {
        width: pixels.width as u32,
        height: pixels.height as u32,
        bgra,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fits_the_first_page_of_hwp_and_hwpx_documents() {
        let hwp = include_bytes!("../../../samples/hwp-multi-001.hwp");
        let hwpx = include_bytes!("../tests/fixtures/inline-svg-page-6.hwpx");
        for bytes in [hwp.as_slice(), hwpx.as_slice()] {
            let bitmap = render_first_page(bytes, 320, 480).unwrap();
            assert!(bitmap.width <= 320 && bitmap.height <= 480);
            assert!(bitmap.width == 320 || bitmap.height == 480);
            assert_eq!(
                bitmap.bgra.len(),
                (bitmap.width * bitmap.height * 4) as usize
            );
            assert!(bitmap.bgra.chunks_exact(4).all(|p| p[3] == 255));
            assert!(bitmap.bgra.chunks_exact(4).any(|p| p[0] < 160));
        }
    }

    #[test]
    fn bounds_the_output_of_a_large_preview_pane() {
        let bytes = include_bytes!("../tests/fixtures/inline-svg-page-6.hwpx");
        let bitmap = render_first_page(bytes, u32::MAX, u32::MAX).unwrap();
        assert!(bitmap.width <= MAX_BITMAP_EDGE && bitmap.height <= MAX_BITMAP_EDGE);
        assert!(bitmap.width == MAX_BITMAP_EDGE || bitmap.height == MAX_BITMAP_EDGE);
    }

    #[test]
    fn rejects_empty_panes_and_unreadable_documents() {
        assert!(render_first_page(&[], 0, 140).is_err());
        assert!(render_first_page(&[], 320, 140).is_err());
        assert!(render_first_page(b"invalid HWP document", 320, 140).is_err());
    }
}
