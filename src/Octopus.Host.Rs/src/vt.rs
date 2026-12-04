//! Minimal, dynamically loaded FFI to ghostty-vt.dll for real VT screen snapshots.
//!
//! The DLL is optional: if it cannot be loaded, callers fall back to the ring-buffer
//! replay path. Call sequence and struct layouts mirror `TerminalCore.Create/FormatVt`
//! from TKCode.Arc.Terminal.dll (decompiled with ILSpy), including its use of a null
//! allocator so ghostty's built-in default allocator is used.

use std::ffi::CString;
use std::ptr;
use std::sync::Arc;

#[cfg(not(target_os = "windows"))]
compile_error!("ghostty-vt FFI requires Windows");

type Ptr = *mut std::ffi::c_void;

// ghostty C ABI function pointer types. Structs larger than 8 bytes are passed by
// reference in the Windows x64 ABI, so FormatterTerminalNew takes the options by
// value here and lets rustc apply the platform's struct-passing convention.
type TerminalNewFn = unsafe extern "C" fn(Ptr, *mut Ptr, u16, u16) -> i32;
type TerminalVtWriteFn = unsafe extern "C" fn(Ptr, *const u8, usize);
type TerminalResizeFn = unsafe extern "C" fn(Ptr, u16, u16, u32, u32) -> i32;
type TerminalFreeFn = unsafe extern "C" fn(Ptr);
type FormatterTerminalNewFn = unsafe extern "C" fn(Ptr, *mut Ptr, Ptr, *const FormatterOptions) -> i32;
type FormatterFormatAllocFn = unsafe extern "C" fn(Ptr, Ptr, *mut *mut u8, *mut usize) -> i32;
type FormatterFreeFn = unsafe extern "C" fn(Ptr);
type AllocFreeFn = unsafe extern "C" fn(Ptr, *mut u8, usize);

/// 56-byte layout reflected from TKCode.Arc.Terminal.dll. Raw bytes are used because
/// the nested `size` fields (16/32/56) are ABI version markers that must be exact.
#[repr(C, align(8))]
struct FormatterOptions {
    bytes: [u8; 56],
}

impl FormatterOptions {
    /// Exact equivalent of TerminalCore.FormatVt(): Emit=Vt, all Extra/Screen flags on.
    fn vt() -> Self {
        let mut bytes = [0u8; 56];
        // Byte-for-byte identical to TerminalCore.FormatVt()'s options in
        // TKCode.Arc.Terminal.dll (verified by .NET reflection):
        //   @0 size=56, @8 emit=Vt(1)
        //   @16 extra.size=32, @24 six extra flags
        //   @32 screen.size=16, @40 six screen flags
        bytes[0..8].copy_from_slice(&56u64.to_le_bytes());
        bytes[8] = 1;
        bytes[16..24].copy_from_slice(&32u64.to_le_bytes());
        for b in bytes.iter_mut().take(30).skip(24) {
            *b = 1;
        }
        bytes[32..40].copy_from_slice(&16u64.to_le_bytes());
        for b in bytes.iter_mut().take(46).skip(40) {
            *b = 1;
        }
        // Selection @48 stays null; unwrap/trim stay false.
        Self { bytes }
    }
}

extern "system" {
    fn LoadLibraryA(name: *const i8) -> Ptr;
    fn GetProcAddress(module: Ptr, name: *const i8) -> Ptr;
}

unsafe fn sym<T: Copy>(module: Ptr, name: &str) -> Option<T> {
    let c = CString::new(name).ok()?;
    let p = GetProcAddress(module, c.as_ptr());
    if p.is_null() {
        return None;
    }
    Some(std::mem::transmute_copy::<Ptr, T>(&p))
}

/// Shared, dynamically loaded handle to ghostty-vt.dll.
// ghostty-vt is thread-safe (each terminal is owned by one session); the raw DLL
// handle is only shared read-only through Arc.
unsafe impl Send for Vt {}
unsafe impl Sync for Vt {}

pub struct Vt {
    _module: Ptr,
    terminal_new: TerminalNewFn,
    terminal_vt_write: TerminalVtWriteFn,
    terminal_resize: TerminalResizeFn,
    terminal_free: TerminalFreeFn,
    formatter_terminal_new: FormatterTerminalNewFn,
    formatter_format_alloc: FormatterFormatAllocFn,
    formatter_free: FormatterFreeFn,
    alloc_free: AllocFreeFn,
}

impl Vt {
    /// Try candidate DLL locations. Returns None (without side effects) when unavailable.
    pub fn load() -> Option<Arc<Self>> {
        let mut candidates: Vec<String> = Vec::new();
        if let Ok(p) = std::env::var("OCTOPUS_GHOSTTY_DLL") {
            if !p.is_empty() {
                candidates.push(p);
            }
        }
        candidates.push("ghostty-vt.dll".into());
        if let Ok(exe) = std::env::current_exe() {
            if let Some(dir) = exe.parent() {
                candidates.push(dir.join("ghostty-vt.dll").to_string_lossy().into_owned());
            }
        }
        // Development fallback: a relative path under the project root.
        candidates.push(r"dist/ghostty-vt.dll".into());

        let mut module = ptr::null_mut();
        for path in &candidates {
            let c = CString::new(path.as_str()).ok()?;
            let h = unsafe { LoadLibraryA(c.as_ptr()) };
            if !h.is_null() {
                module = h;
                eprintln!("[vt] loaded ghostty-vt from {}", path);
                break;
            }
        }
        if module.is_null() {
            return None;
        }

        unsafe {
            Some(Arc::new(Self {
                _module: module,
                terminal_new: sym(module, "ghostty_terminal_new")?,
                terminal_vt_write: sym(module, "ghostty_terminal_vt_write")?,
                terminal_resize: sym(module, "ghostty_terminal_resize")?,
                terminal_free: sym(module, "ghostty_terminal_free")?,
                formatter_terminal_new: sym(module, "ghostty_formatter_terminal_new")?,
                formatter_format_alloc: sym(module, "ghostty_formatter_format_alloc")?,
                formatter_free: sym(module, "ghostty_formatter_free")?,
                alloc_free: sym(module, "ghostty_free")?,
            }))
        }
    }

    pub fn terminal(self: &Arc<Self>, cols: u16, rows: u16) -> Option<VtTerminal> {
        let mut raw: Ptr = ptr::null_mut();
        let rc = unsafe { (self.terminal_new)(ptr::null_mut(), &mut raw, cols, rows) };
        if rc != 0 || raw.is_null() {
            eprintln!("[vt] terminal_new failed: {rc}");
            return None;
        }
        Some(VtTerminal {
            vt: Arc::clone(self),
            raw,
        })
    }
}

unsafe impl Send for VtTerminal {}

pub struct VtTerminal {
    vt: Arc<Vt>,
    raw: Ptr,
}

impl VtTerminal {
    pub fn write(&self, data: &[u8]) {
        if data.is_empty() {
            return;
        }
        unsafe { (self.vt.terminal_vt_write)(self.raw, data.as_ptr(), data.len()) }
    }

    pub fn resize(&self, cols: u16, rows: u16) {
        unsafe {
            let _ = (self.vt.terminal_resize)(self.raw, cols, rows, 0, 0);
        }
    }

    /// Format the current screen as VT text (ghostty's FormatVt equivalent).
    pub fn snapshot_vt(&self) -> Option<Vec<u8>> {
        let opts = FormatterOptions::vt();
        let mut formatter: Ptr = ptr::null_mut();
        let rc = unsafe {
            (self.vt.formatter_terminal_new)(ptr::null_mut(), &mut formatter, self.raw, &opts)
        };
        if rc != 0 || formatter.is_null() {
            eprintln!("[vt] formatter_terminal_new failed: {rc}");
            return None;
        }
        let mut out: *mut u8 = ptr::null_mut();
        let mut len: usize = 0;
        let rc = unsafe {
            (self.vt.formatter_format_alloc)(formatter, ptr::null_mut(), &mut out, &mut len)
        };
        unsafe { (self.vt.formatter_free)(formatter) };
        if rc != 0 || out.is_null() {
            eprintln!("[vt] formatter_format_alloc failed: {rc}");
            return None;
        }
        let bytes = unsafe { std::slice::from_raw_parts(out, len) }.to_vec();
        unsafe { (self.vt.alloc_free)(ptr::null_mut(), out, len) };
        Some(bytes)
    }
}

impl Drop for VtTerminal {
    fn drop(&mut self) {
        unsafe { (self.vt.terminal_free)(self.raw) };
    }
}
