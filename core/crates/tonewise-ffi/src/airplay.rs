#[cfg(not(target_os = "android"))]
use std::ffi::{CStr, CString, c_char, c_void};
#[cfg(not(target_os = "android"))]
use std::panic::{AssertUnwindSafe, catch_unwind};
#[cfg(not(target_os = "android"))]
use std::slice;
#[cfg(not(target_os = "android"))]
use tonewise_airplay::{
    AirPlaySession, AirPlaySessionConfig, WIRE_CHANNELS, add_global_manual_device,
    global_discovery_generation, list_global_devices, start_global_discovery,
    stop_global_discovery,
};

#[cfg(not(target_os = "android"))]
fn write_err_buf(err_buf: *mut u8, err_buf_len: usize, msg: &str) {
    if err_buf.is_null() || err_buf_len == 0 {
        return;
    }
    let bytes = msg.as_bytes();
    let copy_len = bytes.len().min(err_buf_len.saturating_sub(1));
    unsafe {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), err_buf, copy_len);
        *err_buf.add(copy_len) = 0;
    }
}

#[cfg(not(target_os = "android"))]
fn into_c_json(s: String) -> *mut c_char {
    CString::new(s)
        .unwrap_or_else(|_| CString::new("{\"error\":\"nul byte in json\"}").unwrap())
        .into_raw()
}

#[cfg(not(target_os = "android"))]
unsafe fn cstr_to_string(ptr: *const c_char) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    unsafe { CStr::from_ptr(ptr) }
        .to_str()
        .ok()
        .map(|s| s.to_string())
}

#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub extern "C" fn tonewise_airplay_start_discovery() -> i32 {
    catch_unwind(|| match start_global_discovery() {
        Ok(()) => 0,
        Err(_) => -1,
    })
    .unwrap_or(-2)
}

#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub extern "C" fn tonewise_airplay_stop_discovery() {
    let _ = catch_unwind(stop_global_discovery);
}

#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub extern "C" fn tonewise_airplay_discovery_generation() -> u64 {
    catch_unwind(global_discovery_generation).unwrap_or(0)
}

#[cfg(not(target_os = "android"))]
#[unsafe(no_mangle)]
pub extern "C" fn tonewise_airplay_list_devices_json() -> *mut c_char {
    let json = catch_unwind(|| {
        let devices = list_global_devices();
        serde_json::to_string(&devices).unwrap_or_else(|_| "[]".to_string())
    })
    .unwrap_or_else(|_| "[]".to_string());
    into_c_json(json)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `name_utf8` and `host_utf8` must be null or valid NUL-terminated UTF-8 strings.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_add_manual_device_json(
    name_utf8: *const c_char,
    host_utf8: *const c_char,
    port: u16,
) -> *mut c_char {
    let json = catch_unwind(AssertUnwindSafe(|| {
        let name = unsafe { cstr_to_string(name_utf8) }.unwrap_or_else(|| "AirPlay".to_string());
        let Some(host) = (unsafe { cstr_to_string(host_utf8) }) else {
            return "{\"error\":\"missing host\"}".to_string();
        };
        let p = if port == 0 { 7000 } else { port };
        match add_global_manual_device(name, host, p) {
            Ok(dev) => serde_json::to_string(&dev).unwrap_or_else(|_| "{}".to_string()),
            Err(e) => serde_json::json!({ "error": e }).to_string(),
        }
    }))
    .unwrap_or_else(|_| "{\"error\":\"panic in add_manual_device\"}".to_string());
    into_c_json(json)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `host_utf8` and `name_utf8` must be null or valid NUL-terminated UTF-8 strings;
/// `err_buf` must be writable for `err_buf_len` bytes when non-null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_open(
    host_utf8: *const c_char,
    port: u16,
    name_utf8: *const c_char,
    latency_ms: u32,
    err_buf: *mut u8,
    err_buf_len: usize,
) -> *mut c_void {
    let result = catch_unwind(AssertUnwindSafe(|| {
        let Some(host) = (unsafe { cstr_to_string(host_utf8) }) else {
            return Err("host pointer is null or invalid UTF-8".to_string());
        };
        let name = unsafe { cstr_to_string(name_utf8) }.unwrap_or_else(|| host.clone());
        let cfg = AirPlaySessionConfig::new(host, if port == 0 { 7000 } else { port }, name, latency_ms);
        AirPlaySession::open(cfg)
    }));

    match result {
        Ok(Ok(session)) => Box::into_raw(Box::new(session)) as *mut c_void,
        Ok(Err(msg)) => {
            write_err_buf(err_buf, err_buf_len, &msg);
            std::ptr::null_mut()
        }
        Err(_) => {
            write_err_buf(err_buf, err_buf_len, "panic while opening AirPlay 2 session");
            std::ptr::null_mut()
        }
    }
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be a valid session handle from `tonewise_airplay_open`, and
/// `pcm_ptr` must be aligned and readable for `frames * 2` `i16` samples when `frames > 0`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_write_pcm16(
    handle: *mut c_void,
    pcm_ptr: *const i16,
    frames: usize,
) -> i32 {
    if handle.is_null() || (frames > 0 && pcm_ptr.is_null()) {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    let Some(sample_count) = frames.checked_mul(WIRE_CHANNELS) else {
        return -1;
    };
    if sample_count > (isize::MAX as usize) / std::mem::size_of::<i16>()
        || !(pcm_ptr as usize).is_multiple_of(std::mem::align_of::<i16>())
    {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let session = unsafe { &*(handle as *const AirPlaySession) };
        let samples = unsafe { slice::from_raw_parts(pcm_ptr, sample_count) };
        match session.write_pcm16(samples) {
            Ok(written) => written.min(i32::MAX as usize) as i32,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be null or a valid session handle from `tonewise_airplay_open`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_set_volume_db(handle: *mut c_void, db: f32) -> i32 {
    if handle.is_null() {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let session = unsafe { &*(handle as *const AirPlaySession) };
        match session.set_volume_db(db) {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be null or a valid session handle from `tonewise_airplay_open`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_set_paused(handle: *mut c_void, paused: i32) -> i32 {
    if handle.is_null() {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let session = unsafe { &*(handle as *const AirPlaySession) };
        match session.set_paused(paused != 0) {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be null or a valid session handle from `tonewise_airplay_open`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_flush(handle: *mut c_void) -> i32 {
    if handle.is_null() {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let session = unsafe { &*(handle as *const AirPlaySession) };
        match session.flush() {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be null or a valid session handle from `tonewise_airplay_open`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_get_status_json(handle: *mut c_void) -> *mut c_char {
    if handle.is_null() {
        return into_c_json("{\"connected\":false,\"last_error\":\"null handle\"}".to_string());
    }
    let json = catch_unwind(AssertUnwindSafe(|| {
        let session = unsafe { &*(handle as *const AirPlaySession) };
        serde_json::to_string(&session.status())
            .unwrap_or_else(|_| "{\"connected\":false}".to_string())
    }))
    .unwrap_or_else(|_| "{\"connected\":false,\"last_error\":\"panic\"}".to_string());
    into_c_json(json)
}

#[cfg(not(target_os = "android"))]
/// # Safety
/// `handle` must be null or a valid unclosed session handle from `tonewise_airplay_open`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn tonewise_airplay_close(handle: *mut c_void) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let mut session = unsafe { Box::from_raw(handle as *mut AirPlaySession) };
        session.close();
    }));
}

// =========================================================================
// Cross-platform JNI exports (Android + host JVM) for TonewiseCoreJNI
// =========================================================================

use jni::JNIEnv;
use jni::objects::{JByteBuffer, JClass, JString};
use jni::sys::{jboolean, jfloat, jint, jlong, jstring as jni_jstring};
use std::panic::{AssertUnwindSafe as JniAssertUnwindSafe, catch_unwind as jni_catch_unwind};
use std::sync::{Mutex, OnceLock};
use tonewise_airplay::{
    AirPlaySession as JniAirPlaySession, AirPlaySessionConfig as JniAirPlaySessionConfig,
    WIRE_CHANNELS as JNI_WIRE_CHANNELS,
};

static LAST_AIRPLAY_OPEN_ERROR: OnceLock<Mutex<Option<String>>> = OnceLock::new();

fn set_last_open_error(msg: Option<String>) {
    let slot = LAST_AIRPLAY_OPEN_ERROR.get_or_init(|| Mutex::new(None));
    *slot.lock().unwrap_or_else(|e| e.into_inner()) = msg;
}

fn get_last_open_error() -> String {
    let slot = LAST_AIRPLAY_OPEN_ERROR.get_or_init(|| Mutex::new(None));
    slot.lock()
        .unwrap_or_else(|e| e.into_inner())
        .clone()
        .unwrap_or_default()
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayOpen<'local>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    host: JString<'local>,
    port: jint,
    name: JString<'local>,
    latency_ms: jint,
) -> jlong {
    let host_str = match crate::jstring_to_rust(&mut env, &host) {
        Ok(h) => h,
        Err(e) => {
            set_last_open_error(Some(e));
            return 0;
        }
    };
    let name_str = crate::jstring_to_rust(&mut env, &name).unwrap_or_else(|_| host_str.clone());
    let resolved_port = if port <= 0 || port > 65535 { 7000 } else { port as u16 };
    let resolved_latency = if latency_ms <= 0 { 250 } else { latency_ms as u32 };

    let res = jni_catch_unwind(JniAssertUnwindSafe(|| {
        #[cfg_attr(not(target_os = "android"), allow(unused_mut))]
        let mut cfg = JniAirPlaySessionConfig::new(host_str, resolved_port, name_str, resolved_latency);
        // Non-rooted Android cannot bind PTP UDP 319/320; prefer non-privileged NTP when on Android.
        #[cfg(target_os = "android")]
        {
            cfg.force_ntp = true;
        }
        JniAirPlaySession::open(cfg)
    }));

    match res {
        Ok(Ok(session)) => {
            set_last_open_error(None);
            Box::into_raw(Box::new(session)) as usize as jlong
        }
        Ok(Err(msg)) => {
            set_last_open_error(Some(msg));
            0
        }
        Err(_) => {
            set_last_open_error(Some("panic while opening AirPlay 2 session".to_string()));
            0
        }
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayLastError<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
) -> jni_jstring {
    let msg = get_last_open_error();
    crate::rust_to_jstring(&mut env, &msg)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayWritePcm16Direct<
    'local,
>(
    env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
    direct_buf: JByteBuffer<'local>,
    frames: jint,
) -> jint {
    if handle == 0 || frames < 0 {
        return -1;
    }
    if frames == 0 {
        return 0;
    }
    let Ok(ptr) = env.get_direct_buffer_address(&direct_buf) else {
        return -1;
    };
    let Ok(cap_bytes) = env.get_direct_buffer_capacity(&direct_buf) else {
        return -1;
    };
    let sample_count = match (frames as usize).checked_mul(JNI_WIRE_CHANNELS) {
        Some(n) => n,
        None => return -1,
    };
    let needed_bytes = match sample_count.checked_mul(std::mem::size_of::<i16>()) {
        Some(n) => n,
        None => return -1,
    };
    if ptr.is_null() || !(ptr as usize).is_multiple_of(std::mem::align_of::<i16>()) || needed_bytes > cap_bytes {
        return -1;
    }
    jni_catch_unwind(JniAssertUnwindSafe(|| {
        let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
        let samples = unsafe { std::slice::from_raw_parts(ptr as *const i16, sample_count) };
        match session.try_write_pcm16(samples) {
            Ok(written) => written.min(i32::MAX as usize) as jint,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplaySetVolumeDb(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    db: jfloat,
) -> jint {
    if handle == 0 {
        return -1;
    }
    jni_catch_unwind(JniAssertUnwindSafe(|| {
        let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
        match session.set_volume_db(db) {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplaySetPaused(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
    paused: jboolean,
) -> jint {
    if handle == 0 {
        return -1;
    }
    jni_catch_unwind(JniAssertUnwindSafe(|| {
        let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
        match session.set_paused(paused != 0) {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayFlush(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) -> jint {
    if handle == 0 {
        return -1;
    }
    jni_catch_unwind(JniAssertUnwindSafe(|| {
        let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
        match session.flush() {
            Ok(()) => 0,
            Err(_) => -2,
        }
    }))
    .unwrap_or(-3)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayGetStatusJson<
    'local,
>(
    mut env: JNIEnv<'local>,
    _cls: JClass<'local>,
    handle: jlong,
) -> jni_jstring {
    let json = if handle == 0 {
        "{\"connected\":false,\"last_error\":\"null handle\"}".to_string()
    } else {
        jni_catch_unwind(JniAssertUnwindSafe(|| {
            let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
            serde_json::to_string(&session.status())
                .unwrap_or_else(|_| "{\"connected\":false}".to_string())
        }))
        .unwrap_or_else(|_| "{\"connected\":false,\"last_error\":\"panic\"}".to_string())
    };
    crate::rust_to_jstring(&mut env, &json)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayQueuedFrames(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) -> jlong {
    if handle == 0 {
        return 0;
    }
    jni_catch_unwind(JniAssertUnwindSafe(|| {
        let session = unsafe { &*(handle as usize as *const JniAirPlaySession) };
        session.queued_frames().min(i64::MAX as u64) as jlong
    }))
    .unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "system" fn Java_org_oxycblt_musikr_core_TonewiseCoreJNI_nativeAirplayClose(
    _env: JNIEnv,
    _cls: JClass,
    handle: jlong,
) {
    if handle == 0 {
        return;
    }
    let _ = jni_catch_unwind(JniAssertUnwindSafe(|| {
        let mut session = unsafe { Box::from_raw(handle as usize as *mut JniAirPlaySession) };
        session.close();
    }));
}
