//! Apartment-threaded Explorer preview handler, loaded in the preview surrogate.
//! The apartment owns all HWNDs. The worker obtains its own marshaled IStream.
#![allow(non_snake_case)]

mod thumbnail;
mod view;
mod worker;

use std::cell::{Cell, RefCell};
use std::ffi::c_void;
use std::ptr;
use std::rc::Rc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use windows::core::{implement, Error, IUnknown, Interface, Ref, Result, BOOL, GUID, HRESULT};
use windows::Win32::Foundation::*;
use windows::Win32::System::Com::{
    CoGetApartmentType, IClassFactory, IClassFactory_Impl, IStream, APTTYPEQUALIFIER,
    APTTYPE_CURRENT, APTTYPE_MAINSTA, APTTYPE_STA, STGM_WRITE,
};
use windows::Win32::System::Ole::{
    IObjectWithSite, IObjectWithSite_Impl, IOleWindow, IOleWindow_Impl,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{GetFocus, SetFocus};
use windows::Win32::UI::Shell::PropertiesSystem::{
    IInitializeWithStream, IInitializeWithStream_Impl,
};
use windows::Win32::UI::Shell::{IPreviewHandler, IPreviewHandlerFrame, IPreviewHandler_Impl};
use windows::Win32::UI::WindowsAndMessaging::{DestroyWindow, MSG};

const PREVIEW_CLSID: GUID = GUID::from_u128(0xe9b092c1_cafb_4f07_8f2e_9058990e8526);
const THUMBNAIL_CLSID: GUID = GUID::from_u128(0x6b75c145_6a40_41f3_9e0a_17fb3a2b25b5);
static OBJECTS: AtomicUsize = AtomicUsize::new(0);
static SERVER_LOCKS: AtomicUsize = AtomicUsize::new(0);

struct ModuleLease;
impl ModuleLease {
    fn new() -> Self {
        OBJECTS.fetch_add(1, Ordering::SeqCst);
        Self
    }
}
impl Drop for ModuleLease {
    fn drop(&mut self) {
        OBJECTS.fetch_sub(1, Ordering::SeqCst);
    }
}

fn check_out(iid: *const GUID, out: *mut *mut c_void) -> Result<()> {
    if out.is_null() {
        return Err(E_POINTER.into());
    }
    unsafe { *out = ptr::null_mut() };
    if iid.is_null() {
        Err(E_POINTER.into())
    } else {
        Ok(())
    }
}

/// Obtain the Explorer preview class factory for the requested COM interface.
///
/// # Safety
/// The caller must supply readable GUIDs and a writable COM output pointer.
#[no_mangle]
pub unsafe extern "system" fn DllGetClassObject(
    clsid: *const GUID,
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    if let Err(e) = check_out(iid, out) {
        return e.code();
    }
    let Some(clsid) = clsid.as_ref() else {
        return E_POINTER;
    };
    if *clsid != PREVIEW_CLSID && *clsid != THUMBNAIL_CLSID {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    let factory: IClassFactory = PreviewFactory {
        thumbnail: *clsid == THUMBNAIL_CLSID,
        _lease: ModuleLease::new(),
    }
    .into();
    factory.query(iid, out)
}

#[no_mangle]
pub extern "system" fn DllCanUnloadNow() -> HRESULT {
    if OBJECTS.load(Ordering::SeqCst) == 0 && SERVER_LOCKS.load(Ordering::SeqCst) == 0 {
        S_OK
    } else {
        S_FALSE
    }
}

#[implement(IClassFactory, Agile = false)]
struct PreviewFactory {
    thumbnail: bool,
    _lease: ModuleLease,
}

impl IClassFactory_Impl for PreviewFactory_Impl {
    fn CreateInstance(
        &self,
        outer: Ref<IUnknown>,
        iid: *const GUID,
        out: *mut *mut c_void,
    ) -> Result<()> {
        check_out(iid, out)?;
        if !outer.is_null() {
            return Err(CLASS_E_NOAGGREGATION.into());
        }
        // COM activates both Apartment registrations on an STA. Direct DLL clients
        // must provide that apartment too, since the streams and HWNDs are thread-affine.
        let mut apartment = APTTYPE_CURRENT;
        let mut qualifier = APTTYPEQUALIFIER::default();
        unsafe {
            CoGetApartmentType(&mut apartment, &mut qualifier)?;
        }
        if !matches!(apartment, APTTYPE_STA | APTTYPE_MAINSTA) {
            return Err(RPC_E_WRONG_THREAD.into());
        }
        if self.thumbnail {
            let handler: windows::Win32::UI::Shell::IThumbnailProvider =
                thumbnail::Thumbnail::new().into();
            return unsafe { handler.query(iid, out).ok() };
        }
        let handler: IPreviewHandler = Handler::new().into();
        unsafe { handler.query(iid, out).ok() }
    }
    fn LockServer(&self, lock: BOOL) -> Result<()> {
        if lock.as_bool() {
            SERVER_LOCKS.fetch_add(1, Ordering::SeqCst);
        } else {
            SERVER_LOCKS
                .fetch_update(Ordering::SeqCst, Ordering::SeqCst, |v| v.checked_sub(1))
                .map_err(|_| Error::from_hresult(E_UNEXPECTED))?;
        }
        Ok(())
    }
}

struct Session {
    hwnd: Rc<Cell<HWND>>,
    job: Arc<worker::Job>,
    registration: RefCell<Option<worker::StreamRegistration>>,
}

impl Session {
    fn close(&self) {
        self.job.cancel();
        let hwnd = self.hwnd.get();
        if !hwnd.0.is_null() {
            let _ = unsafe { DestroyWindow(hwnd) };
        }
        drop(self.registration.take());
    }
}

#[implement(
    IPreviewHandler,
    IInitializeWithStream,
    IObjectWithSite,
    IOleWindow,
    Agile = false
)]
struct Handler {
    stream: RefCell<Option<IStream>>,
    site: RefCell<Option<IUnknown>>,
    frame: RefCell<Option<IPreviewHandlerFrame>>,
    parent: Cell<HWND>,
    rect: Cell<RECT>,
    session: RefCell<Option<Rc<Session>>>,
    _lease: ModuleLease,
}

impl Handler {
    fn new() -> Self {
        Self {
            stream: RefCell::default(),
            site: RefCell::default(),
            frame: RefCell::default(),
            parent: Cell::default(),
            rect: Cell::default(),
            session: RefCell::default(),
            _lease: ModuleLease::new(),
        }
    }
    fn window(&self) -> Option<HWND> {
        self.session
            .borrow()
            .as_ref()
            .map(|s| s.hwnd.get())
            .filter(|h| !h.0.is_null())
    }
    fn unload(&self) {
        self.parent.set(HWND::default());
        self.rect.set(RECT::default());
        let stream = self.stream.take();
        if let Some(session) = self.session.take() {
            session.close();
        }
        drop(stream);
    }
}
impl Drop for Handler {
    fn drop(&mut self) {
        self.unload();
    }
}

impl IInitializeWithStream_Impl for Handler_Impl {
    fn Initialize(&self, stream: Ref<IStream>, mode: u32) -> Result<()> {
        initialize_stream(&self.stream, stream, mode)
    }
}

fn initialize_stream(
    slot: &RefCell<Option<IStream>>,
    stream: Ref<IStream>,
    mode: u32,
) -> Result<()> {
    let stream = stream.ok()?;
    if mode & 3 == STGM_WRITE.0 {
        return Err(STG_E_ACCESSDENIED.into());
    }
    if mode & 3 == 3 {
        return Err(E_INVALIDARG.into());
    }
    if slot.borrow().is_some() {
        return Err(ERROR_ALREADY_INITIALIZED.to_hresult().into());
    }
    slot.replace(Some(stream.clone()));
    Ok(())
}

impl IObjectWithSite_Impl for Handler_Impl {
    fn SetSite(&self, site: Ref<IUnknown>) -> Result<()> {
        let site = site.as_ref().cloned();
        let frame = site.as_ref().and_then(|s| s.cast().ok());
        let previous = self.site.replace(site);
        drop(self.frame.replace(frame));
        drop(previous);
        Ok(())
    }
    fn GetSite(&self, iid: *const GUID, out: *mut *mut c_void) -> Result<()> {
        check_out(iid, out)?;
        let site = self
            .site
            .borrow()
            .clone()
            .ok_or_else(|| Error::from_hresult(E_FAIL))?;
        unsafe { site.query(iid, out).ok() }
    }
}

impl IOleWindow_Impl for Handler_Impl {
    fn GetWindow(&self) -> Result<HWND> {
        self.window().ok_or_else(|| Error::from_hresult(E_FAIL))
    }
    fn ContextSensitiveHelp(&self, _: BOOL) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
}

fn placement(rect: *const RECT) -> Result<RECT> {
    let r = unsafe { rect.as_ref() }.ok_or_else(|| Error::from_hresult(E_POINTER))?;
    if r.right.checked_sub(r.left).is_none_or(|w| w < 0)
        || r.bottom.checked_sub(r.top).is_none_or(|h| h < 0)
    {
        return Err(E_INVALIDARG.into());
    }
    Ok(*r)
}

impl IPreviewHandler_Impl for Handler_Impl {
    fn SetWindow(&self, parent: HWND, rect: *const RECT) -> Result<()> {
        let rect = placement(rect)?;
        if parent.0.is_null() {
            return Err(E_INVALIDARG.into());
        }
        if let Some(child) = self.window() {
            view::move_window(child, (self.parent.get() != parent).then_some(parent), rect)?;
        }
        self.parent.set(parent);
        self.rect.set(rect);
        Ok(())
    }
    fn SetRect(&self, rect: *const RECT) -> Result<()> {
        let rect = placement(rect)?;
        if let Some(child) = self.window() {
            view::move_window(child, None, rect)?;
        }
        self.rect.set(rect);
        Ok(())
    }
    fn DoPreview(&self) -> Result<()> {
        let stream = self
            .stream
            .borrow()
            .clone()
            .ok_or_else(|| Error::from_hresult(E_UNEXPECTED))?;
        if self.parent.get().0.is_null() || self.session.borrow().is_some() {
            return Err(E_UNEXPECTED.into());
        }
        let session = Rc::new(Session {
            hwnd: Rc::default(),
            job: Arc::default(),
            registration: RefCell::default(),
        });
        self.session.replace(Some(session.clone()));
        let result = (|| {
            let registration = worker::StreamRegistration::new(&stream)?;
            if session.job.cancelled() {
                return Err(E_ABORT.into());
            }
            let cookie = registration.cookie;
            session.registration.replace(Some(registration));
            let rect = self.rect.get();
            view::create(
                self.parent.get(),
                rect,
                session.hwnd.clone(),
                session.job.clone(),
            )?;
            if session.job.cancelled() {
                return Err(E_ABORT.into());
            }
            worker::enqueue(cookie, rect, &session.job)
        })();
        if result.is_err() {
            let current = self
                .session
                .borrow()
                .as_ref()
                .is_some_and(|s| Rc::ptr_eq(s, &session));
            if current {
                self.session.take();
            }
            session.close();
        }
        result
    }
    fn Unload(&self) -> Result<()> {
        self.unload();
        Ok(())
    }
    fn SetFocus(&self) -> Result<()> {
        let child = self.GetWindow()?;
        unsafe {
            let _ = SetFocus(Some(child));
            if GetFocus() == child {
                Ok(())
            } else {
                Err(E_FAIL.into())
            }
        }
    }
    fn QueryFocus(&self) -> Result<HWND> {
        let focused = unsafe { GetFocus() };
        if focused.0.is_null() {
            Err(E_FAIL.into())
        } else {
            Ok(focused)
        }
    }
    fn TranslateAccelerator(&self, msg: *const MSG) -> Result<()> {
        if msg.is_null() {
            return Err(E_POINTER.into());
        }
        let frame = self.frame.borrow().clone();
        let hr = frame.map_or(S_FALSE, |f| unsafe {
            (f.vtable().TranslateAccelerator)(f.as_raw(), msg)
        });
        // HRESULT::ok() would turn S_FALSE (let the host process the key) into S_OK.
        if hr == S_OK {
            Ok(())
        } else {
            Err(Error::from_hresult(hr))
        }
    }
}
