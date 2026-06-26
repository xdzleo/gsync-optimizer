// GSyncWatch — watcher nativo (Win32 FFI puro, zero deps).
// Reaplica o cap de FPS no RTSS pro monitor atual e escuta troca de tela.
#![windows_subsystem = "windows"]

use std::fs;
use std::iter::once;
use std::os::windows::process::CommandExt;
use std::process::Command;

// ---------------- tipos / structs Win32 ----------------
type Hwnd = isize;
type Handle = isize;

#[repr(C)]
struct DisplayDeviceW {
    cb: u32,
    device_name: [u16; 32],
    device_string: [u16; 128],
    state_flags: u32,
    device_id: [u16; 128],
    device_key: [u16; 128],
}

#[repr(C)]
struct Devmode {
    dm_device_name: [u16; 32],
    dm_spec_version: u16,
    dm_driver_version: u16,
    dm_size: u16,
    dm_driver_extra: u16,
    dm_fields: u32,
    dm_position_x: i32,
    dm_position_y: i32,
    dm_display_orientation: u32,
    dm_display_fixed_output: u32,
    dm_color: i16,
    dm_duplex: i16,
    dm_y_resolution: i16,
    dm_tt_option: i16,
    dm_collate: i16,
    dm_form_name: [u16; 32],
    dm_log_pixels: u16,
    dm_bits_per_pel: u32,
    dm_pels_width: u32,
    dm_pels_height: u32,
    dm_display_flags: u32,
    dm_display_frequency: u32,
    dm_icm_method: u32,
    dm_icm_intent: u32,
    dm_media_type: u32,
    dm_dither_type: u32,
    dm_reserved1: u32,
    dm_reserved2: u32,
    dm_panning_width: u32,
    dm_panning_height: u32,
}

#[repr(C)]
struct Msg {
    hwnd: Hwnd,
    message: u32,
    w_param: usize,
    l_param: isize,
    time: u32,
    pt_x: i32,
    pt_y: i32,
}

#[repr(C)]
struct WndClassW {
    style: u32,
    wndproc: Option<unsafe extern "system" fn(Hwnd, u32, usize, isize) -> isize>,
    cb_cls_extra: i32,
    cb_wnd_extra: i32,
    h_instance: Handle,
    h_icon: Handle,
    h_cursor: Handle,
    hbr_background: Handle,
    menu_name: *const u16,
    class_name: *const u16,
}

const ENUM_CURRENT_SETTINGS: u32 = 0xFFFF_FFFF;
const WM_TIMER: u32 = 0x0113;
const WM_DISPLAYCHANGE: u32 = 0x007E;
const WM_POWERBROADCAST: u32 = 0x0218;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

#[link(name = "user32")]
extern "system" {
    fn EnumDisplayDevicesW(dev: *const u16, idx: u32, p: *mut DisplayDeviceW, flags: u32) -> i32;
    fn EnumDisplaySettingsW(dev: *const u16, mode: u32, p: *mut Devmode) -> i32;
    fn RegisterClassW(c: *const WndClassW) -> u16;
    fn CreateWindowExW(ex: u32, cls: *const u16, name: *const u16, style: u32, x: i32, y: i32,
                       w: i32, h: i32, parent: Hwnd, menu: Handle, inst: Handle,
                       param: *mut core::ffi::c_void) -> Hwnd;
    fn DefWindowProcW(h: Hwnd, m: u32, w: usize, l: isize) -> isize;
    fn GetMessageW(msg: *mut Msg, h: Hwnd, min: u32, max: u32) -> i32;
    fn TranslateMessage(m: *const Msg) -> i32;
    fn DispatchMessageW(m: *const Msg) -> isize;
    fn SetTimer(h: Hwnd, id: usize, ms: u32, f: usize) -> usize;
    fn KillTimer(h: Hwnd, id: usize) -> i32;
}

#[link(name = "kernel32")]
extern "system" {
    fn GetModuleHandleW(n: *const u16) -> Handle;
    fn GetCurrentProcess() -> Handle;
    fn SetProcessWorkingSetSize(h: Handle, mn: usize, mx: usize) -> i32;
}

// ---------------- helpers ----------------
fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(once(0)).collect()
}

fn local_dir() -> String {
    // ProgramData: acessivel pela tarefa do agendador (elevada) e por todos os usuarios
    let base = std::env::var("ProgramData").unwrap_or_else(|_| "C:\\ProgramData".into());
    format!("{}\\GSyncOptimizer", base)
}

fn read_mode() -> String {
    let p = format!("{}\\config.txt", local_dir());
    match fs::read_to_string(&p) {
        Ok(s) => {
            let t = s.trim().to_string();
            if t.is_empty() { "Primary".into() } else { t }
        }
        Err(_) => "Primary".into(),
    }
}

fn log(msg: &str) {
    use std::io::Write;
    let p = format!("{}\\watch.log", local_dir());
    let _ = fs::create_dir_all(local_dir());
    if let Ok(mut f) = fs::OpenOptions::new().create(true).append(true).open(&p) {
        let _ = writeln!(f, "{}", msg);
    }
}

// Blur Busters: cap pra ficar dentro da faixa VRR
fn vrr_cap(hz: i32) -> i32 {
    if hz <= 0 { return 0; }
    let mut cap = (hz as f64 - (hz as f64 * hz as f64) / 3600.0).round() as i32;
    if hz - cap < 3 { cap = hz - 3; }
    if cap < 1 { cap = 1; }
    cap
}

// retorna (max_hz, primary) por monitor ativo
fn detect() -> Vec<(i32, bool)> {
    let mut out = Vec::new();
    let mut i = 0u32;
    loop {
        let mut dd: DisplayDeviceW = unsafe { std::mem::zeroed() };
        dd.cb = std::mem::size_of::<DisplayDeviceW>() as u32;
        if unsafe { EnumDisplayDevicesW(std::ptr::null(), i, &mut dd, 0) } == 0 {
            break;
        }
        if dd.state_flags & 0x1 != 0 {
            let primary = dd.state_flags & 0x4 != 0;
            let mut cur: Devmode = unsafe { std::mem::zeroed() };
            cur.dm_size = std::mem::size_of::<Devmode>() as u16;
            unsafe { EnumDisplaySettingsW(dd.device_name.as_ptr(), ENUM_CURRENT_SETTINGS, &mut cur) };
            let (w, h) = (cur.dm_pels_width, cur.dm_pels_height);
            let mut maxhz = cur.dm_display_frequency as i32;
            let mut m = 0u32;
            loop {
                let mut dm: Devmode = unsafe { std::mem::zeroed() };
                dm.dm_size = std::mem::size_of::<Devmode>() as u16;
                if unsafe { EnumDisplaySettingsW(dd.device_name.as_ptr(), m, &mut dm) } == 0 {
                    break;
                }
                if dm.dm_pels_width == w && dm.dm_pels_height == h
                    && dm.dm_display_frequency as i32 > maxhz {
                    maxhz = dm.dm_display_frequency as i32;
                }
                m += 1;
            }
            out.push((maxhz, primary));
        }
        i += 1;
    }
    out
}

fn pick_cap(mons: &[(i32, bool)], mode: &str) -> i32 {
    if mons.is_empty() { return 0; }
    let target = match mode {
        "Lowest" => mons.iter().min_by_key(|x| x.0),
        "Highest" => mons.iter().max_by_key(|x| x.0),
        _ => mons.iter().find(|x| x.1).or_else(|| mons.first()),
    };
    target.map(|x| vrr_cap(x.0)).unwrap_or(0)
}

fn rtss_dir() -> Option<String> {
    for var in ["ProgramFiles(x86)", "ProgramFiles"] {
        if let Ok(pf) = std::env::var(var) {
            let dir = format!("{}\\RivaTuner Statistics Server", pf);
            if std::path::Path::new(&format!("{}\\RTSS.exe", dir)).exists() {
                return Some(dir);
            }
        }
    }
    None
}

fn write_rtss(dir: &str, cap: i32) {
    let global = format!("{}\\Profiles\\Global", dir);
    let mut kept = String::new();
    if let Ok(existing) = fs::read_to_string(&global) {
        for line in existing.lines() {
            let t = line.trim_start();
            if t.starts_with("Limit") || t == "[Framerate]" { continue; }
            kept.push_str(line);
            kept.push_str("\r\n");
        }
    }
    let content = format!("[Framerate]\r\nLimit={}\r\nLimitDenominator=1\r\nLimitFPS=1\r\n{}", cap, kept);
    let _ = fs::create_dir_all(format!("{}\\Profiles", dir));
    let _ = fs::write(&global, content);
}

fn restart_rtss(dir: &str) {
    let _ = Command::new("taskkill").args(["/F", "/IM", "RTSS.exe"])
        .creation_flags(CREATE_NO_WINDOW).output();
    let exe = format!("{}\\RTSS.exe", dir);
    let _ = Command::new(exe).creation_flags(CREATE_NO_WINDOW).spawn();
}

fn trim() {
    unsafe { SetProcessWorkingSetSize(GetCurrentProcess(), usize::MAX, usize::MAX); }
}

fn apply() {
    let mode = read_mode();
    let mons = detect();
    let cap = pick_cap(&mons, &mode);
    if cap <= 0 { log("sem monitor/cap"); return; }
    if let Some(dir) = rtss_dir() {
        write_rtss(&dir, cap);
        restart_rtss(&dir);
    }
    trim();
    log(&format!("cap = {} fps ({})", cap, mode));
}

unsafe extern "system" fn wndproc(hwnd: Hwnd, msg: u32, w: usize, l: isize) -> isize {
    match msg {
        WM_DISPLAYCHANGE | WM_POWERBROADCAST => {
            // debounce: agenda apply pra 1.5s depois do ultimo evento
            SetTimer(hwnd, 1, 1500, 0);
            0
        }
        WM_TIMER => {
            KillTimer(hwnd, 1);
            apply();
            trim();
            0
        }
        _ => DefWindowProcW(hwnd, msg, w, l),
    }
}

fn main() {
    log("watch: iniciado");
    apply(); // aplica uma vez ao iniciar (logon)

    unsafe {
        let hinst = GetModuleHandleW(std::ptr::null());
        let cls = wide("GSyncWatchWndCls");
        let wc = WndClassW {
            style: 0,
            wndproc: Some(wndproc),
            cb_cls_extra: 0,
            cb_wnd_extra: 0,
            h_instance: hinst,
            h_icon: 0,
            h_cursor: 0,
            hbr_background: 0,
            menu_name: std::ptr::null(),
            class_name: cls.as_ptr(),
        };
        RegisterClassW(&wc);
        let name = wide("GSyncWatch");
        // janela top-level oculta (nao mostrada) — recebe WM_DISPLAYCHANGE
        let _hwnd = CreateWindowExW(0, cls.as_ptr(), name.as_ptr(), 0, 0, 0, 0, 0,
                                    0, 0, hinst, std::ptr::null_mut());
        let mut msg: Msg = std::mem::zeroed();
        while GetMessageW(&mut msg, 0, 0, 0) > 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}
