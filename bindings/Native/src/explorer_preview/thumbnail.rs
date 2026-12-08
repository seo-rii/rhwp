//! Stream-based thumbnail extraction for Explorer's cache and Details pane.

use super::{initialize_stream, worker, ModuleLease};
use crate::explorer_render::render_first_page;
use std::cell::RefCell;
use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use windows::core::{implement, Error, Ref, Result};
use windows::Win32::Foundation::{E_FAIL, E_INVALIDARG, E_POINTER, E_UNEXPECTED};
use windows::Win32::Graphics::Gdi::{
    CreateDIBSection, DeleteObject, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, DIB_RGB_COLORS, HBITMAP,
};
use windows::Win32::System::Com::IStream;
use windows::Win32::UI::Shell::PropertiesSystem::{
    IInitializeWithStream, IInitializeWithStream_Impl,
};
use windows::Win32::UI::Shell::{
    IThumbnailProvider, IThumbnailProvider_Impl, WTSAT_RGB, WTSAT_UNKNOWN, WTS_ALPHATYPE,
};

#[implement(IThumbnailProvider, IInitializeWithStream, Agile = false)]
pub(super) struct Thumbnail {
    stream: RefCell<Option<IStream>>,
    _lease: ModuleLease,
}

impl Thumbnail {
    pub(super) fn new() -> Self {
        Self {
            stream: RefCell::default(),
            _lease: ModuleLease::new(),
        }
    }
}

impl IInitializeWithStream_Impl for Thumbnail_Impl {
    fn Initialize(&self, stream: Ref<IStream>, mode: u32) -> Result<()> {
        initialize_stream(&self.stream, stream, mode)
    }
}

impl IThumbnailProvider_Impl for Thumbnail_Impl {
    fn GetThumbnail(
        &self,
        edge: u32,
        bitmap: *mut HBITMAP,
        alpha: *mut WTS_ALPHATYPE,
    ) -> Result<()> {
        if bitmap.is_null() || alpha.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *bitmap = HBITMAP::default();
            *alpha = WTSAT_UNKNOWN;
        }
        if edge == 0 {
            return Err(E_INVALIDARG.into());
        }
        let source = self
            .stream
            .borrow()
            .clone()
            .ok_or_else(|| Error::from_hresult(E_UNEXPECTED))?;
        let bytes = worker::read_document(source, &worker::Job::default())?;
        let page = catch_unwind(|| render_first_page(&bytes, edge, edge))
            .ok()
            .and_then(std::result::Result::ok)
            .ok_or_else(|| Error::from_hresult(E_FAIL))?;
        let pixel_bytes = (page.width as usize)
            .checked_mul(page.height as usize)
            .and_then(|pixels| pixels.checked_mul(4));
        if pixel_bytes != Some(page.bgra.len()) {
            return Err(E_UNEXPECTED.into());
        }
        let info = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: page.width as i32,
                biHeight: -(page.height as i32),
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits: *mut c_void = ptr::null_mut();
        unsafe {
            let dib = CreateDIBSection(None, &info, DIB_RGB_COLORS, &mut bits, None, 0)?;
            if bits.is_null() {
                let _ = DeleteObject(dib.into());
                return Err(E_FAIL.into());
            }
            ptr::copy_nonoverlapping(page.bgra.as_ptr(), bits.cast(), page.bgra.len());
            *bitmap = dib; // The caller owns this handle.
            *alpha = WTSAT_RGB;
        }
        Ok(())
    }
}
