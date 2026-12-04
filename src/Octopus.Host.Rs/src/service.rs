//! Windows service support for octopus-host-rs.
//!
//! The binary keeps its old behaviour when launched without arguments. With
//! `install` / `uninstall` it manages an SCM entry, and with `--service` it is
//! launched by the SCM, runs the exact same host loop as foreground mode and
//! redirects output to `<data dir>\host.log` because a service has no console.

use std::ffi::{c_void, OsString};
use std::fs::OpenOptions;
use std::os::windows::io::AsRawHandle;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use windows_service::define_windows_service;
use windows_service::service::{
    ServiceAccess, ServiceAction, ServiceActionType, ServiceControl, ServiceControlAccept,
    ServiceErrorControl, ServiceExitCode, ServiceFailureActions, ServiceFailureResetPeriod,
    ServiceInfo, ServiceStartType, ServiceState, ServiceStatus, ServiceType,
};
use windows_service::service_control_handler::{
    self, ServiceControlHandlerResult, ServiceStatusHandle,
};
use windows_service::service_manager::{ServiceManager, ServiceManagerAccess};

pub const SERVICE_NAME: &str = "OctopusHost";
const DISPLAY_NAME: &str = "Octopus Host (Rust)";
const DESCRIPTION: &str = "Octopus remote host (Rust) - LAN 0.0.0.0:47600/octopus/v1";
const CFG_NAME: &str = "octopus-host.cfg";
const DEFAULT_DATA_DIR: &str = r"C:\ProgramData\octopus-host-data";

const STD_OUTPUT_HANDLE: u32 = -11i32 as u32;
const STD_ERROR_HANDLE: u32 = -12i32 as u32;
extern "system" {
    fn SetStdHandle(n_std_handle: u32, handle: *mut c_void) -> i32;
}

define_windows_service!(ffi_service_main, service_main);

/// Register with the service dispatcher. Blocks until the service stops.
pub fn run_service() -> Result<(), String> {
    windows_service::service_dispatcher::start(SERVICE_NAME, ffi_service_main)
        .map_err(|e| format!("service_dispatcher::start: {e}"))
}

/// Create (or update) the AutoStart service entry.
pub fn install_service() -> Result<(), String> {
    let manager = ServiceManager::local_computer(
        None::<&str>,
        ServiceManagerAccess::CONNECT | ServiceManagerAccess::CREATE_SERVICE,
    )
    .map_err(|e| format!("open service manager: {e}"))?;

    let exe = std::env::current_exe().map_err(|e| format!("current_exe: {e}"))?;
    let info = ServiceInfo {
        name: OsString::from(SERVICE_NAME),
        display_name: OsString::from(DISPLAY_NAME),
        service_type: ServiceType::OWN_PROCESS,
        start_type: ServiceStartType::AutoStart,
        error_control: ServiceErrorControl::Normal,
        executable_path: exe,
        launch_arguments: vec![OsString::from("--service")],
        dependencies: vec![],
        account_name: None, // LocalSystem
        account_password: None,
    };
    let access = ServiceAccess::QUERY_CONFIG
        | ServiceAccess::CHANGE_CONFIG
        | ServiceAccess::START
        | ServiceAccess::DELETE;

    let service = match manager.create_service(&info, access) {
        Ok(s) => s,
        Err(e) => {
            println!("[info] create service failed ({e}); updating existing service");
            let s = manager
                .open_service(SERVICE_NAME, access)
                .map_err(|e2| format!("create service: {e}; open service: {e2}"))?;
            s.change_config(&info)
                .map_err(|e| format!("change service config: {e}"))?;
            s
        }
    };
    service
        .set_description(DESCRIPTION)
        .map_err(|e| format!("set description: {e}"))?;

    // Crash recovery: first failure restarts after 5s, second does nothing.
    // Failure count resets after 1 day without failures.
    let failure_actions = ServiceFailureActions {
        reset_period: ServiceFailureResetPeriod::After(Duration::from_secs(86400)),
        reboot_msg: None,
        command: None,
        actions: Some(vec![
            ServiceAction {
                action_type: ServiceActionType::Restart,
                delay: Duration::from_secs(5),
            },
            ServiceAction {
                action_type: ServiceActionType::None,
                delay: Duration::default(),
            },
        ]),
    };
    service
        .update_failure_actions(failure_actions)
        .map_err(|e| format!("set failure actions: {e}"))?;
    service
        .set_failure_actions_on_non_crash_failures(true)
        .map_err(|e| format!("set non-crash failure actions: {e}"))?;

    println!("[ok] service {SERVICE_NAME} installed/updated");
    println!("     display name : {DISPLAY_NAME}");
    println!("     start type   : AutoStart");
    println!("     account      : LocalSystem");
    println!("     recovery     : restart after 5s (reset after 1 day)");
    println!("     start with   : sc start {SERVICE_NAME}");
    Ok(())
}

/// Remove the SCM entry (the exe file is left untouched).
pub fn uninstall_service() -> Result<(), String> {
    let manager = ServiceManager::local_computer(None::<&str>, ServiceManagerAccess::CONNECT)
        .map_err(|e| format!("open service manager: {e}"))?;
    match manager.open_service(SERVICE_NAME, ServiceAccess::DELETE) {
        Ok(service) => {
            service.delete().map_err(|e| format!("delete service: {e}"))?;
            println!("[ok] service {SERVICE_NAME} removed");
        }
        Err(e) => println!("[info] service {SERVICE_NAME} not present ({e})"),
    }
    Ok(())
}

/// SCM callback: set up logging + STOP handling, then run the host loop.
fn service_main(_arguments: Vec<OsString>) {
    if let Err(e) = service_main_inner() {
        eprintln!("[fatal] service: {e}");
    }
}

fn service_main_inner() -> Result<(), String> {
    apply_cfg_file().map_err(|e| format!("load cfg: {e}"))?;

    let data_dir = PathBuf::from(
        std::env::var("OCTOPUS_DATA_DIR").unwrap_or_else(|_| DEFAULT_DATA_DIR.to_string()),
    );
    std::fs::create_dir_all(&data_dir).map_err(|e| format!("create data dir {}: {e}", data_dir.display()))?;
    let log_path = data_dir.join("host.log");
    redirect_stdio(&log_path).map_err(|e| format!("open log {}: {e}", log_path.display()))?;

    println!("=== octopus-host-rs service started ===");
    println!("  data dir : {}", data_dir.display());
    println!("  log file : {}", log_path.display());
    println!("  cfg file : {}", exe_dir().join(CFG_NAME).display());

    let stop_flag = Arc::new(AtomicBool::new(false));
    let status_handle = register_control_handler(Arc::clone(&stop_flag))
        .map_err(|e| format!("register control handler: {e}"))?;
    set_status(&status_handle, ServiceState::Running);

    let runtime = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .map_err(|e| format!("build tokio runtime: {e}"))?;
    runtime.block_on(crate::host_main(Some(Arc::clone(&stop_flag))));

    println!("=== octopus-host-rs service stopping ===");
    set_status(&status_handle, ServiceState::StopPending);
    set_status(&status_handle, ServiceState::Stopped);
    Ok(())
}

/// Read `<exe dir>\octopus-host.cfg` (KEY=VALUE, `#`/`;` comments) into the
/// environment so the existing config code in `host_main` keeps working.
fn apply_cfg_file() -> Result<(), String> {
    let path = exe_dir().join(CFG_NAME);
    if !path.exists() {
        // Service defaults: LAN on, persistent data dir next to ProgramData.
        if std::env::var("OCTOPUS_DATA_DIR").is_err() {
            std::env::set_var("OCTOPUS_DATA_DIR", DEFAULT_DATA_DIR);
        }
        return Ok(());
    }
    let text = std::fs::read_to_string(&path).map_err(|e| format!("{}: {e}", path.display()))?;
    for line in text.lines() {
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') || line.starts_with(';') {
            continue;
        }
        if let Some((key, value)) = line.split_once('=') {
            let key = key.trim();
            let value = value.trim().trim_matches('"').trim_matches('\'');
            if key.starts_with("OCTOPUS_") && !key.is_empty() {
                std::env::set_var(key, value);
            }
        }
    }
    if std::env::var("OCTOPUS_DATA_DIR").is_err() {
        std::env::set_var("OCTOPUS_DATA_DIR", DEFAULT_DATA_DIR);
    }
    Ok(())
}

fn exe_dir() -> PathBuf {
    std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|p| p.to_path_buf()))
        .unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"))
}

/// Point process stdout/stderr at a log file. All existing `println!` /
/// `eprintln!` calls (including library warnings) then land in the file.
fn redirect_stdio(path: &PathBuf) -> Result<(), String> {
    let file = OpenOptions::new()
        .create(true)
        .append(true)
        .open(path)
        .map_err(|e| e.to_string())?;
    let handle = file.as_raw_handle() as *mut c_void;
    // Keep the file alive: the OS handle stored by SetStdHandle must not close.
    std::mem::forget(file);
    let out = unsafe { SetStdHandle(STD_OUTPUT_HANDLE, handle) };
    let err = unsafe { SetStdHandle(STD_ERROR_HANDLE, handle) };
    if out == 0 || err == 0 {
        return Err(format!("SetStdHandle failed (out={out}, err={err})"));
    }
    Ok(())
}

fn register_control_handler(
    stop_flag: Arc<AtomicBool>,
) -> Result<ServiceStatusHandle, windows_service::Error> {
    service_control_handler::register(SERVICE_NAME, move |control| match control {
        ServiceControl::Stop | ServiceControl::Shutdown => {
            println!("[service] STOP received; shutting down");
            stop_flag.store(true, Ordering::Relaxed);
            ServiceControlHandlerResult::NoError
        }
        ServiceControl::Interrogate => ServiceControlHandlerResult::NoError,
        _ => ServiceControlHandlerResult::NotImplemented,
    })
}

fn set_status(handle: &ServiceStatusHandle, state: ServiceState) {
    let status = ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: state,
        controls_accepted: if state == ServiceState::Running {
            ServiceControlAccept::STOP | ServiceControlAccept::SHUTDOWN
        } else {
            ServiceControlAccept::empty()
        },
        exit_code: ServiceExitCode::NO_ERROR,
        checkpoint: 0,
        wait_hint: Duration::from_secs(0),
        process_id: None,
    };
    if let Err(e) = handle.set_service_status(status) {
        eprintln!("[warn] set service status {state:?}: {e}");
    }
}
