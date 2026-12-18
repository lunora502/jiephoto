#![windows_subsystem = "windows"]

// 捷画 JieDraw 极简原生热键唤醒器（零外部依赖，纯 Win32 API + Rust 标准库）：
// 替代 Windows Explorer 的 .lnk 快捷键（实测按键到拉起进程约 3 秒）。
// 实测工作集约 5.6 MB（私有 0.9 MB），空闲时 CPU 0%（MsgWaitForMultipleObjects 阻塞等待）：
// - 收到 WM_HOTKEY：若 JieDraw 已在运行，直接 SetEvent("Local\JieDraw.Activate") 唤起画板（不启新进程）；
//                   若未运行，直接 CreateProcessW("<同目录>\JieDraw.exe" /show) 拉起。
// - 热键取 %APPDATA%\JieDraw\wake.json 的 Hotkey（由 JieDraw 维护），缺省 Ctrl+Alt+Q；命令行 --hotkey 可覆盖。
// - 热键被占用（如旧 .lnk 尚未释放、或应用自身热键与之相同）时持续自动重试。
// - 收到命名事件 "Local\JieDraw.WakeExit"：注销热键并干净退出（供 JieDraw 关闭开关/更换热键）。
// - 单实例互斥 "Local\JieDraw.WakeInstance"：更换热键时新实例会等待旧实例退出后再接管。

use std::env;
use std::ffi::OsStr;
use std::os::windows::ffi::OsStrExt;
use std::ptr::{null, null_mut};

type Handle = *mut std::ffi::c_void;
type Hwnd = *mut std::ffi::c_void;

const MOD_ALT: u32 = 0x0001;
const MOD_CONTROL: u32 = 0x0002;
const MOD_SHIFT: u32 = 0x0004;
const MOD_WIN: u32 = 0x0008;
const MOD_NOREPEAT: u32 = 0x4000;

const WM_HOTKEY: u32 = 0x0312;
const WM_QUIT: u32 = 0x0012;
const PM_REMOVE: u32 = 0x0001;
const QS_ALLINPUT: u32 = 0x04FF;
const WAIT_OBJECT_0: u32 = 0x0000_0000;
const INFINITE: u32 = 0xFFFF_FFFF;
const ERROR_ALREADY_EXISTS: u32 = 183;
const EVENT_MODIFY_STATE: u32 = 0x0002;
const HOTKEY_ID: i32 = 1;

#[repr(C)]
struct Point {
    x: i32,
    y: i32,
}

#[repr(C)]
struct Msg {
    hwnd: Hwnd,
    message: u32,
    wparam: usize,
    lparam: isize,
    time: u32,
    pt: Point,
    lprivate: u32,
}

#[repr(C)]
struct StartupInfoW {
    cb: u32,
    lp_reserved: *mut u16,
    lp_desktop: *mut u16,
    lp_title: *mut u16,
    dw_x: u32,
    dw_y: u32,
    dw_x_size: u32,
    dw_y_size: u32,
    dw_x_count_chars: u32,
    dw_y_count_chars: u32,
    dw_fill_attribute: u32,
    dw_flags: u32,
    w_show_window: u16,
    cb_reserved2: u16,
    lp_reserved2: *mut u8,
    h_std_input: Handle,
    h_std_output: Handle,
    h_std_error: Handle,
}

#[repr(C)]
struct ProcessInformation {
    h_process: Handle,
    h_thread: Handle,
    dw_process_id: u32,
    dw_thread_id: u32,
}

#[link(name = "user32")]
extern "system" {
    fn RegisterHotKey(hwnd: Hwnd, id: i32, fs_modifiers: u32, vk: u32) -> i32;
    fn UnregisterHotKey(hwnd: Hwnd, id: i32) -> i32;
    fn PeekMessageW(lp_msg: *mut Msg, hwnd: Hwnd, min: u32, max: u32, remove: u32) -> i32;
    fn MsgWaitForMultipleObjects(
        n_count: u32,
        p_handles: *const Handle,
        b_wait_all: i32,
        dw_milliseconds: u32,
        dw_wake_mask: u32,
    ) -> u32;
}

#[link(name = "kernel32")]
extern "system" {
    fn CreateMutexW(attrs: *mut std::ffi::c_void, initial_owner: i32, name: *const u16) -> Handle;
    fn CreateEventW(
        attrs: *mut std::ffi::c_void,
        manual_reset: i32,
        initial_state: i32,
        name: *const u16,
    ) -> Handle;
    fn OpenEventW(desired_access: u32, inherit_handle: i32, name: *const u16) -> Handle;
    fn SetEvent(handle: Handle) -> i32;
    fn ResetEvent(handle: Handle) -> i32;
    fn CloseHandle(handle: Handle) -> i32;
    fn GetLastError() -> u32;
    fn Sleep(ms: u32);
    fn GetModuleFileNameW(module: Handle, buf: *mut u16, size: u32) -> u32;
    fn CreateProcessW(
        app_name: *const u16,
        cmd_line: *mut u16,
        proc_attrs: *mut std::ffi::c_void,
        thread_attrs: *mut std::ffi::c_void,
        inherit_handles: i32,
        creation_flags: u32,
        env: *mut std::ffi::c_void,
        current_dir: *const u16,
        startup_info: *const StartupInfoW,
        proc_info: *mut ProcessInformation,
    ) -> i32;
}

fn to_wide(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
}

/// 默认目标 = 与唤醒器同目录的 JieDraw.exe（登录自启无需在注册表里写死应用路径）
fn default_target_exe() -> String {
    let mut buf = vec![0u16; 1024];
    let len = unsafe { GetModuleFileNameW(null_mut(), buf.as_mut_ptr(), buf.len() as u32) } as usize;
    if len == 0 {
        return "JieDraw.exe".to_string();
    }
    let self_path = String::from_utf16_lossy(&buf[..len]);
    match self_path.rfind('\\') {
        Some(pos) => format!("{}\\JieDraw.exe", &self_path[..pos]),
        None => "JieDraw.exe".to_string(),
    }
}

/// 从 %APPDATA%\JieDraw\wake.json 读取 {"Hotkey":"Ctrl+Alt+Q"}（JieDraw 维护；极简手写解析，不引入 JSON 库）
fn read_configured_hotkey() -> Option<String> {
    let appdata = env::var_os("APPDATA")?;
    let path = std::path::Path::new(&appdata).join("JieDraw").join("wake.json");
    let text = std::fs::read_to_string(path).ok()?;
    let key = "\"Hotkey\"";
    let idx = text.find(key)?;
    let rest = &text[idx + key.len()..];
    let colon = rest.find(':')?;
    let rest = rest[colon + 1..].trim_start();
    if !rest.starts_with('"') {
        return None;
    }
    let rest = &rest[1..];
    let end = rest.find('"')?;
    let value = unescape_json_string(&rest[..end]);
    if value.is_empty() {
        None
    } else {
        Some(value)
    }
}

/// 极简 JSON 字符串反转义：唤醒器不引入 JSON 库，只需正确处理 `\u002B`（'+' 的一种写法）等常见转义。
fn unescape_json_string(raw: &str) -> String {
    if !raw.contains('\\') {
        return raw.to_string();
    }
    let mut out = String::with_capacity(raw.len());
    let mut chars = raw.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('u') => {
                let hex: String = chars.by_ref().take(4).collect();
                if let Ok(v) = u32::from_str_radix(&hex, 16) {
                    if let Some(ch) = char::from_u32(v) {
                        out.push(ch);
                    }
                }
            }
            Some(e @ ('"' | '\\' | '/')) => out.push(e),
            Some('n') => out.push('\n'),
            Some('t') => out.push('\t'),
            Some('r') => out.push('\r'),
            Some(other) => {
                out.push('\\');
                out.push(other);
            }
            None => out.push('\\'),
        }
    }
    out
}

fn parse_hotkey(spec: &str) -> Option<(u32, u32)> {
    let mut mods = MOD_NOREPEAT;
    let parts: Vec<&str> = spec.split('+').map(|s| s.trim()).filter(|s| !s.is_empty()).collect();
    if parts.len() < 2 {
        return None;
    }
    for &m in &parts[..parts.len() - 1] {
        match m.to_ascii_lowercase().as_str() {
            "ctrl" | "control" => mods |= MOD_CONTROL,
            "alt" => mods |= MOD_ALT,
            "shift" => mods |= MOD_SHIFT,
            "win" => mods |= MOD_WIN,
            _ => return None,
        }
    }
    let key = parts[parts.len() - 1].to_ascii_uppercase();
    let vk: u32 = if key.len() == 1 {
        let b = key.as_bytes()[0];
        if (b'A'..=b'Z').contains(&b) || (b'0'..=b'9').contains(&b) {
            b as u32
        } else {
            return None;
        }
    } else if let Some(rest) = key.strip_prefix('D') {
        // WPF Key 枚举名：D1..D9 对应数字键
        if rest.len() == 1 && rest.as_bytes()[0].is_ascii_digit() {
            rest.as_bytes()[0] as u32
        } else {
            return None;
        }
    } else if let Some(rest) = key.strip_prefix('F') {
        let n: u32 = rest.parse().ok()?;
        if (1..=12).contains(&n) {
            0x70 + (n - 1) // VK_F1..VK_F12
        } else {
            return None;
        }
    } else {
        match key.as_str() {
            "SPACE" => 0x20,
            _ => return None,
        }
    };
    Some((mods, vk))
}

fn wake_or_launch(target_exe: &str) {
    // 1) 已运行快路径：直接触发 Local\JieDraw.Activate 事件（不启新进程）
    let act_name = to_wide("Local\\JieDraw.Activate");
    unsafe {
        let h_evt = OpenEventW(EVENT_MODIFY_STATE, 0, act_name.as_ptr());
        if !h_evt.is_null() {
            SetEvent(h_evt);
            CloseHandle(h_evt);
            return;
        }
    }

    // 2) 冷启动快路径：直接 CreateProcessW 拉起 JieDraw.exe /show
    let mut cmd = to_wide(&format!("\"{}\" /show", target_exe));
    let work_dir = target_exe.rfind('\\').map(|p| to_wide(&target_exe[..p]));
    let si = StartupInfoW {
        cb: std::mem::size_of::<StartupInfoW>() as u32,
        lp_reserved: null_mut(),
        lp_desktop: null_mut(),
        lp_title: null_mut(),
        dw_x: 0,
        dw_y: 0,
        dw_x_size: 0,
        dw_y_size: 0,
        dw_x_count_chars: 0,
        dw_y_count_chars: 0,
        dw_fill_attribute: 0,
        dw_flags: 0,
        w_show_window: 0,
        cb_reserved2: 0,
        lp_reserved2: null_mut(),
        h_std_input: null_mut(),
        h_std_output: null_mut(),
        h_std_error: null_mut(),
    };
    let mut pi = ProcessInformation {
        h_process: null_mut(),
        h_thread: null_mut(),
        dw_process_id: 0,
        dw_thread_id: 0,
    };
    unsafe {
        let ok = CreateProcessW(
            null(),
            cmd.as_mut_ptr(),
            null_mut(),
            null_mut(),
            0,
            0,
            null_mut(),
            work_dir.as_ref().map_or(null(), |v| v.as_ptr()),
            &si,
            &mut pi,
        );
        if ok != 0 {
            if !pi.h_thread.is_null() {
                CloseHandle(pi.h_thread);
            }
            if !pi.h_process.is_null() {
                CloseHandle(pi.h_process);
            }
        }
    }
}

/// 获取单实例互斥；旧实例可能正被 JieDraw 通知退出，最多等 4 秒由新实例接管
fn acquire_instance_mutex() -> Handle {
    let mtx_name = to_wide("Local\\JieDraw.WakeInstance");
    unsafe {
        for _ in 0..40 {
            let h = CreateMutexW(null_mut(), 1, mtx_name.as_ptr());
            if h.is_null() {
                return null_mut();
            }
            if GetLastError() != ERROR_ALREADY_EXISTS {
                return h;
            }
            CloseHandle(h);
            Sleep(100);
        }
    }
    null_mut()
}

fn try_register(mods: u32, vk: u32) -> bool {
    unsafe { RegisterHotKey(null_mut(), HOTKEY_ID, mods, vk) != 0 }
}

fn main() {
    let args: Vec<String> = env::args().collect();
    let mut target = default_target_exe();
    let mut hotkey_arg: Option<String> = None;
    let mut i = 1;
    while i < args.len() {
        if args[i] == "--target" && i + 1 < args.len() {
            target = args[i + 1].clone();
            i += 2;
        } else if args[i] == "--hotkey" && i + 1 < args.len() {
            hotkey_arg = Some(args[i + 1].clone());
            i += 2;
        } else {
            i += 1;
        }
    }

    let h_mtx = acquire_instance_mutex();
    if h_mtx.is_null() {
        return;
    }

    let exit_name = to_wide("Local\\JieDraw.WakeExit");
    let h_exit = unsafe { CreateEventW(null_mut(), 1, 0, exit_name.as_ptr()) };
    if h_exit.is_null() {
        unsafe { CloseHandle(h_mtx) };
        return;
    }
    // 已拿到唯一实例权：清掉可能残留的退出信号
    unsafe { ResetEvent(h_exit) };

    let hotkey = hotkey_arg
        .or_else(read_configured_hotkey)
        .unwrap_or_else(|| "Ctrl+Alt+Q".to_string());
    let (mods, vk) = parse_hotkey(&hotkey).unwrap_or((MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, b'Q' as u32));

    // 首次注册：被占用（ERROR_HOTKEY_ALREADY_REGISTERED，如旧 .lnk 尚未释放）时先做 2 秒快速重试
    let mut registered = try_register(mods, vk);
    if !registered {
        for _ in 0..20 {
            unsafe { Sleep(100) };
            registered = try_register(mods, vk);
            if registered {
                break;
            }
        }
    }

    let handles = [h_exit];
    let mut msg = Msg {
        hwnd: null_mut(),
        message: 0,
        wparam: 0,
        lparam: 0,
        time: 0,
        pt: Point { x: 0, y: 0 },
        lprivate: 0,
    };
    loop {
        // 未注册成功时每秒重试一次（如应用自身热键与之相同：应用退出后由唤醒器接管）
        let timeout = if registered { INFINITE } else { 1000 };
        let r = unsafe { MsgWaitForMultipleObjects(1, handles.as_ptr(), 0, timeout, QS_ALLINPUT) };
        if r == WAIT_OBJECT_0 {
            break;
        }
        if r == WAIT_OBJECT_0 + 1 {
            while unsafe { PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) } != 0 {
                if msg.message == WM_QUIT {
                    break;
                }
                if msg.message == WM_HOTKEY && msg.wparam == HOTKEY_ID as usize {
                    wake_or_launch(&target);
                }
            }
        }
        if !registered {
            registered = try_register(mods, vk);
        }
    }

    if registered {
        unsafe { UnregisterHotKey(null_mut(), HOTKEY_ID) };
    }
    unsafe {
        CloseHandle(h_exit);
        CloseHandle(h_mtx);
    }
}
