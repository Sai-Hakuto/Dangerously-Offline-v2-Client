//! Native Win32 splash shown before the WebView (sptmm pattern, cockpit-HUD colours from docs/release/ui-concept/tokens.css):
//! "EDO Launcher" and a sliding accent bar.
//! Closed by the `close_splash` command once React has rendered.

use std::ffi::c_void;
use std::sync::atomic::{AtomicPtr, AtomicU32, Ordering};

type Hwnd = *mut c_void;
static SPLASH: AtomicPtr<c_void> = AtomicPtr::new(std::ptr::null_mut());
static TICK: AtomicU32 = AtomicU32::new(0);

// Opaque equivalents of the HUD tokens: --surface-solid, --stroke over it, --text, --accent, --accent-soft over the surface.
const SURFACE: (u8, u8, u8) = (23, 15, 7);
const STROKE: (u8, u8, u8) = (151, 92, 20);
const TEXT: (u8, u8, u8) = (255, 181, 94);
const ACCENT: (u8, u8, u8) = (255, 154, 31);
const TRACK: (u8, u8, u8) = (60, 37, 11);

pub fn show() {
    std::thread::spawn(|| unsafe { run() });
}

pub fn close() {
    let h = SPLASH.swap(std::ptr::null_mut(), Ordering::SeqCst);
    if !h.is_null() {
        unsafe {
            windows_sys::Win32::UI::WindowsAndMessaging::PostMessageW(h, windows_sys::Win32::UI::WindowsAndMessaging::WM_CLOSE, 0, 0);
        }
    }
}

unsafe fn run() {
    use windows_sys::Win32::Graphics::Gdi::*;
    use windows_sys::Win32::System::LibraryLoader::*;
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    let class = w("EDO_LAUNCHER_SPLASH");
    let hinst = GetModuleHandleW(std::ptr::null());
    let null: Hwnd = std::ptr::null_mut();
    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: 0,
        lpfnWndProc: Some(wnd_proc),
        cbClsExtra: 0,
        cbWndExtra: 0,
        hInstance: hinst,
        hIcon: null,
        hCursor: LoadCursorW(std::ptr::null_mut(), IDC_ARROW),
        hbrBackground: CreateSolidBrush(rgb(SURFACE)),
        lpszMenuName: std::ptr::null(),
        lpszClassName: class.as_ptr(),
        hIconSm: null,
    };
    RegisterClassExW(&wc);
    let (sw, sh) = (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));
    let (ww, wh) = (300, 96);
    // No WS_EX_TOPMOST: a splash must never cover a fullscreen game.
    let h = CreateWindowExW(WS_EX_TOOLWINDOW, class.as_ptr(), std::ptr::null(), WS_POPUP,
        (sw - ww) / 2, (sh - wh) / 2, ww, wh, null, null, hinst, std::ptr::null());
    SPLASH.store(h, Ordering::SeqCst);
    ShowWindow(h, SW_SHOWNOACTIVATE);
    UpdateWindow(h);
    SetTimer(h, 1, 40, None);
    let mut msg = std::mem::zeroed::<MSG>();
    while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}

unsafe extern "system" fn wnd_proc(hwnd: Hwnd, msg: u32, wp: usize, lp: isize) -> isize {
    use windows_sys::Win32::Foundation::*;
    use windows_sys::Win32::Graphics::Gdi::*;
    use windows_sys::Win32::UI::WindowsAndMessaging::*;
    match msg {
        WM_PAINT => {
            let mut ps = std::mem::zeroed::<PAINTSTRUCT>();
            let hdc = BeginPaint(hwnd, &mut ps);
            let mut rc = std::mem::zeroed::<RECT>();
            GetClientRect(hwnd, &mut rc);
            let bg = CreateSolidBrush(rgb(SURFACE));
            FillRect(hdc, &rc, bg);
            DeleteObject(bg as _);
            let border = CreateSolidBrush(rgb(STROKE));
            FrameRect(hdc, &rc, border);
            DeleteObject(border as _);
            SetBkMode(hdc, 1);
            let font = CreateFontW(24, 0, 0, 0, 700, 0, 0, 0, 0, 0, 0, 0, 0, w("Segoe UI").as_ptr());
            let old = SelectObject(hdc, font as _);
            let (a, b) = (w("EDO"), w(" Launcher"));
            let (mut sa, mut sb) = (std::mem::zeroed::<SIZE>(), std::mem::zeroed::<SIZE>());
            GetTextExtentPoint32W(hdc, a.as_ptr(), 3, &mut sa);
            GetTextExtentPoint32W(hdc, b.as_ptr(), 9, &mut sb);
            let x = (rc.right - sa.cx - sb.cx) / 2;
            SetTextColor(hdc, rgb(ACCENT));
            TextOutW(hdc, x, 22, a.as_ptr(), 3);
            SetTextColor(hdc, rgb(TEXT));
            TextOutW(hdc, x + sa.cx, 22, b.as_ptr(), 9);
            SelectObject(hdc, old);
            DeleteObject(font as _);
            let (tw, ty) = (140i32, 64i32);
            let tx = (rc.right - tw) / 2;
            let track = CreateSolidBrush(rgb(TRACK));
            FillRect(hdc, &RECT { left: tx, top: ty, right: tx + tw, bottom: ty + 3 }, track);
            DeleteObject(track as _);
            let tick = TICK.load(Ordering::Relaxed) as i32;
            let fw = 44i32;
            let pos = ((tick * 4) % (tw + 2 * fw)) - fw;
            let (fl, fr) = ((tx + pos).max(tx), (tx + pos + fw).min(tx + tw));
            if fr > fl {
                let fill = CreateSolidBrush(rgb(ACCENT));
                FillRect(hdc, &RECT { left: fl, top: ty, right: fr, bottom: ty + 3 }, fill);
                DeleteObject(fill as _);
            }
            EndPaint(hwnd, &ps);
            0
        }
        WM_TIMER => {
            TICK.fetch_add(1, Ordering::Relaxed);
            InvalidateRect(hwnd, std::ptr::null(), 0);
            0
        }
        WM_DESTROY => {
            KillTimer(hwnd, 1);
            PostQuitMessage(0);
            0
        }
        WM_NCHITTEST => HTCAPTION as isize,
        _ => DefWindowProcW(hwnd, msg, wp, lp),
    }
}

fn rgb((r, g, b): (u8, u8, u8)) -> u32 {
    (r as u32) | ((g as u32) << 8) | ((b as u32) << 16)
}

fn w(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}
