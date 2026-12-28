use super::{worker::Job, ModuleLease};
use crate::explorer_render::PreviewBitmap;
use std::cell::{Cell, RefCell};
use std::mem::size_of;
use std::rc::Rc;
use std::sync::Arc;
use windows::core::{w, Result};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass};
use windows::Win32::UI::WindowsAndMessaging::*;

const SUBCLASS: usize = 1;
const POLL: usize = 1;

#[derive(Clone)]
enum Content {
    Loading,
    Failed,
    Page(Rc<PreviewBitmap>),
}

struct View {
    slot: Rc<Cell<HWND>>,
    job: Arc<Job>,
    content: RefCell<Content>,
    _lease: ModuleLease,
}

pub(super) fn create(parent: HWND, r: RECT, slot: Rc<Cell<HWND>>, job: Arc<Job>) -> Result<()> {
    unsafe {
        let hwnd = CreateWindowExW(
            WINDOW_EX_STYLE::default(),
            w!("Static"),
            w!("rhwp 문서 미리보기"),
            WS_CHILD | WS_CLIPSIBLINGS | WS_TABSTOP,
            r.left,
            r.top,
            r.right - r.left,
            r.bottom - r.top,
            Some(parent),
            None,
            None,
            None,
        )?;
        let view = Rc::new(View {
            slot: slot.clone(),
            job,
            content: RefCell::new(Content::Loading),
            _lease: ModuleLease::new(),
        });
        let raw = Rc::into_raw(view);
        if !SetWindowSubclass(hwnd, Some(window_proc), SUBCLASS, raw as usize).as_bool() {
            drop(Rc::from_raw(raw));
            let _ = DestroyWindow(hwnd);
            return Err(E_FAIL.into());
        }
        slot.set(hwnd);
        if SetTimer(Some(hwnd), POLL, 50, None) == 0 {
            let _ = DestroyWindow(hwnd);
            return Err(E_FAIL.into());
        }
        let _ = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        Ok(())
    }
}

pub(super) fn move_window(hwnd: HWND, parent: Option<HWND>, r: RECT) -> Result<()> {
    unsafe {
        if let Some(parent) = parent {
            SetParent(hwnd, Some(parent))?;
        }
        SetWindowPos(
            hwnd,
            None,
            r.left,
            r.top,
            r.right - r.left,
            r.bottom - r.top,
            SWP_NOACTIVATE | SWP_NOZORDER,
        )
    }
}

unsafe extern "system" fn window_proc(
    hwnd: HWND,
    msg: u32,
    wp: WPARAM,
    lp: LPARAM,
    id: usize,
    data: usize,
) -> LRESULT {
    // All calls are on the HWND's thread. A message may be reentrant and destroy
    // the child before an outer call returns, so hold a separate invocation ref.
    let raw = data as *const View;
    Rc::increment_strong_count(raw);
    let view = Rc::from_raw(raw);
    match msg {
        WM_NCDESTROY => {
            view.slot.set(HWND::default());
            view.job.cancel();
            let _ = RemoveWindowSubclass(hwnd, Some(window_proc), id);
            drop(Rc::from_raw(raw));
            DefSubclassProc(hwnd, msg, wp, lp)
        }
        WM_TIMER if wp.0 == POLL => {
            if let Some(result) = view.job.take_result() {
                let _ = KillTimer(Some(hwnd), POLL);
                view.content.replace(match result {
                    Ok(page) if valid_bitmap(&page) => Content::Page(Rc::new(page)),
                    _ => Content::Failed,
                });
                let _ = InvalidateRect(Some(hwnd), None, false);
            }
            LRESULT(0)
        }
        WM_SIZE => {
            let _ = InvalidateRect(Some(hwnd), None, false);
            DefSubclassProc(hwnd, msg, wp, lp)
        }
        WM_ERASEBKGND => LRESULT(1),
        WM_PAINT => {
            let content = view.content.borrow().clone();
            let mut ps = PAINTSTRUCT::default();
            let dc = BeginPaint(hwnd, &mut ps);
            paint(hwnd, dc, &content);
            let _ = EndPaint(hwnd, &ps);
            LRESULT(0)
        }
        // Standard WM_PRINT flag handling forwards the client area to the Skia page painter.
        WM_PRINT => DefWindowProcW(hwnd, msg, wp, lp),
        WM_PRINTCLIENT => {
            let content = view.content.borrow().clone();
            paint(hwnd, HDC(wp.0 as *mut _), &content);
            LRESULT(0)
        }
        _ => DefSubclassProc(hwnd, msg, wp, lp),
    }
}

fn valid_bitmap(page: &PreviewBitmap) -> bool {
    (1..=2048).contains(&page.width)
        && (1..=2048).contains(&page.height)
        && page.bgra.len() == page.width as usize * page.height as usize * 4
}

unsafe fn paint(hwnd: HWND, dc: HDC, content: &Content) {
    let mut r = RECT::default();
    if !dc.0.is_null() && GetClientRect(hwnd, &mut r).is_ok() {
        FillRect(dc, &r, GetSysColorBrush(COLOR_WINDOW));
        match content {
            Content::Page(page) if r.right > 0 && r.bottom > 0 => {
                let width = i64::from(page.width);
                let height = i64::from(page.height);
                let w = i64::from(r.right)
                    .min(i64::from(r.bottom) * width / height)
                    .max(1) as i32;
                let h = (i64::from(w) * height / width).clamp(1, i64::from(r.bottom)) as i32;
                let info = BITMAPINFO {
                    bmiHeader: BITMAPINFOHEADER {
                        biSize: size_of::<BITMAPINFOHEADER>() as u32,
                        biWidth: width as i32,
                        biHeight: -(height as i32),
                        biPlanes: 1,
                        biBitCount: 32,
                        biCompression: BI_RGB.0,
                        ..Default::default()
                    },
                    ..Default::default()
                };
                SetStretchBltMode(dc, HALFTONE);
                let _ = SetBrushOrgEx(dc, 0, 0, None);
                StretchDIBits(
                    dc,
                    (r.right - w) / 2,
                    (r.bottom - h) / 2,
                    w,
                    h,
                    0,
                    0,
                    width as i32,
                    height as i32,
                    Some(page.bgra.as_ptr().cast()),
                    &info,
                    DIB_RGB_COLORS,
                    SRCCOPY,
                );
            }
            Content::Page(_) => {}
            state => {
                let message = if matches!(state, Content::Failed) {
                    "문서를 미리 볼 수 없습니다."
                } else {
                    "미리보기 불러오는 중…"
                };
                let mut text: Vec<u16> = message.encode_utf16().collect();
                SetBkMode(dc, TRANSPARENT);
                SetTextColor(dc, COLORREF(GetSysColor(COLOR_WINDOWTEXT)));
                let old = SelectObject(dc, GetStockObject(DEFAULT_GUI_FONT));
                DrawTextW(
                    dc,
                    &mut text,
                    &mut r,
                    DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS,
                );
                SelectObject(dc, old);
            }
        }
    }
}
