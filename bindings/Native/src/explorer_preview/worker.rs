use super::ModuleLease;
use crate::explorer_render::{render_first_page, PreviewBitmap, MAX_PREVIEW_BYTES};
use std::collections::VecDeque;
use std::ffi::c_void;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard, Weak};
use windows::core::{Error, Interface, Result, GUID, PCWSTR};
use windows::Win32::Foundation::{
    FreeLibrary, E_ABORT, E_FAIL, E_OUTOFMEMORY, HMODULE, RECT, STG_E_READFAULT, S_FALSE,
};
use windows::Win32::System::Com::*;
use windows::Win32::System::LibraryLoader::{
    GetModuleHandleExW, GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
};
use windows::Win32::System::Threading::{
    FreeLibraryWhenCallbackReturns, TrySubmitThreadpoolCallback, PTP_CALLBACK_INSTANCE,
};

const STD_GLOBAL_INTERFACE_TABLE: GUID = GUID::from_u128(0x00000323_0000_0000_c000_000000000046);

fn global_table() -> Result<IGlobalInterfaceTable> {
    unsafe { CoCreateInstance(&STD_GLOBAL_INTERFACE_TABLE, None, CLSCTX_INPROC_SERVER) }
}

pub(super) struct StreamRegistration {
    table: IGlobalInterfaceTable,
    pub(super) cookie: u32,
}
impl StreamRegistration {
    pub(super) fn new(stream: &IStream) -> Result<Self> {
        let table = global_table()?;
        let cookie = unsafe { table.RegisterInterfaceInGlobal(stream, &IStream::IID)? };
        Ok(Self { table, cookie })
    }
}
impl Drop for StreamRegistration {
    fn drop(&mut self) {
        let _ = unsafe { self.table.RevokeInterfaceFromGlobal(self.cookie) };
    }
}

fn lock<T>(value: &Mutex<T>) -> MutexGuard<'_, T> {
    value.lock().unwrap_or_else(|e| e.into_inner())
}

#[derive(Default)]
pub(super) struct Job {
    cancelled: AtomicBool,
    result: Mutex<Option<RenderResult>>,
}
type RenderResult = std::result::Result<PreviewBitmap, ()>;
impl Job {
    pub(super) fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
    }
    pub(super) fn cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }
    pub(super) fn take_result(&self) -> Option<RenderResult> {
        lock(&self.result).take()
    }
}

struct Request {
    cookie: u32,
    width: u32,
    height: u32,
    job: Weak<Job>,
}
struct Queue {
    active: bool,
    pending: VecDeque<Request>,
}
static QUEUE: Mutex<Queue> = Mutex::new(Queue {
    active: false,
    pending: VecDeque::new(),
});

// A slow parse may finish after Unload. One render lane bounds total memory even if
// Explorer rapidly creates many handlers. Queued requests contain no document bytes.
pub(super) fn enqueue(cookie: u32, rect: RECT, job: &Arc<Job>) -> Result<()> {
    let mut queue = lock(&QUEUE);
    queue
        .pending
        .retain(|r| r.job.upgrade().is_some_and(|j| !j.cancelled()));
    if !queue.active {
        let mut module = HMODULE::default();
        unsafe {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                PCWSTR(run as *const () as *const u16),
                &mut module,
            )?;
            let context = Box::into_raw(Box::new((module, ModuleLease::new())));
            if let Err(e) = TrySubmitThreadpoolCallback(Some(run), Some(context.cast()), None) {
                drop(Box::from_raw(context));
                let _ = FreeLibrary(module);
                return Err(e);
            }
        }
        queue.active = true;
    }
    // Keep enough resolution for a later pane expansion. The renderer preserves the
    // page aspect ratio and clamps both axes to 2048.
    queue.pending.push_back(Request {
        cookie,
        width: (rect.right - rect.left).clamp(1024, 2048) as u32,
        height: (rect.bottom - rect.top).clamp(1448, 2048) as u32,
        job: Arc::downgrade(job),
    });
    Ok(())
}

unsafe extern "system" fn run(instance: PTP_CALLBACK_INSTANCE, context: *mut c_void) {
    let guard = Box::from_raw(context.cast::<(HMODULE, ModuleLease)>());
    // The loader pin is released by Windows after returning from all DLL code.
    FreeLibraryWhenCallbackReturns(instance, guard.0);
    let initialized = CoInitializeEx(None, COINIT_MULTITHREADED).is_ok();
    loop {
        let request = {
            let mut queue = lock(&QUEUE);
            match queue.pending.pop_front() {
                Some(r) => r,
                None => {
                    queue.pending = VecDeque::new();
                    queue.active = false;
                    break;
                }
            }
        };
        let Some(job) = request.job.upgrade() else {
            continue;
        };
        if job.cancelled() {
            continue;
        }
        let result = catch_unwind(AssertUnwindSafe(|| {
            if !initialized {
                return Err(());
            }
            let bytes = read_stream(request.cookie, &job).map_err(|_| ())?;
            if job.cancelled() {
                return Err(());
            }
            render_first_page(&bytes, request.width, request.height).map_err(|_| ())
        }))
        .unwrap_or(Err(()));
        if !job.cancelled() {
            *lock(&job.result) = Some(result);
        }
    }
    if initialized {
        CoUninitialize();
    }
}

fn read_stream(cookie: u32, job: &Job) -> Result<Vec<u8>> {
    let table = global_table()?;
    let mut raw = ptr::null_mut();
    unsafe {
        table.GetInterfaceFromGlobal(cookie, &IStream::IID, &mut raw)?;
    }
    if raw.is_null() {
        return Err(E_FAIL.into());
    }
    let stream = unsafe { IStream::from_raw(raw) };
    if job.cancelled() {
        return Err(E_ABORT.into());
    }
    // Preserve the source position when supported. Non-seekable streams supplied
    // by a namespace provider start at the document and can be read directly.
    let stream = unsafe { stream.Clone() }.unwrap_or(stream);
    let _ = unsafe { stream.Seek(0, STREAM_SEEK_SET, None) };
    let mut stat = STATSTG::default();
    if unsafe { stream.Stat(&mut stat, STATFLAG_NONAME) }.is_ok()
        && stat.cbSize > MAX_PREVIEW_BYTES as u64
    {
        return Err(E_OUTOFMEMORY.into());
    }
    // Non-seekable provider streams may not implement Stat. Check the actual count
    // independently, including a final one-byte read at the exact boundary.
    let mut bytes = Vec::new();
    let mut buffer = [0u8; 32 * 1024];
    loop {
        if job.cancelled() {
            return Err(E_ABORT.into());
        }
        let capacity = buffer.len().min(MAX_PREVIEW_BYTES - bytes.len() + 1);
        let mut read = 0u32;
        let hr =
            unsafe { stream.Read(buffer.as_mut_ptr().cast(), capacity as u32, Some(&mut read)) };
        hr.ok()?;
        let read = read as usize;
        if read > capacity {
            return Err(STG_E_READFAULT.into());
        }
        if read > MAX_PREVIEW_BYTES - bytes.len() {
            return Err(E_OUTOFMEMORY.into());
        }
        bytes
            .try_reserve(read)
            .map_err(|_| Error::from_hresult(E_OUTOFMEMORY))?;
        bytes.extend_from_slice(&buffer[..read]);
        if read == 0 || hr == S_FALSE {
            return Ok(bytes);
        }
    }
}
