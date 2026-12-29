//! EDO Launcher shell (REWORK-SPEC.md section 3), the sptmm architecture: native splash, single instance, the window, and the
//! lifetime of the C# sidecar `edo-launcher-host` (random 127.0.0.1 port, per-run bearer token on its stdin). Rust also owns the
//! saved passwords (Windows Credential Manager) and the one call that carries a password to the sidecar. Passwords are never
//! logged, never returned to the WebView and never put in a URL.

use serde::Serialize;
use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::io::{BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};
use tauri::{Emitter, Manager};

pub mod vault;
use vault::{CredentialVault, Vault};

#[cfg(windows)]
mod splash;

// ---------------------------------------------------------------- sidecar

struct Sidecar {
    child: Child,
    stdin: Option<ChildStdin>,
    port: u16,
    token: String,
}

/// After this many failed sidecar starts the shell stops retrying until the user presses Restart («Перезапустить»).
pub const MAX_SPAWN_FAILURES: u32 = 3;

pub struct AppState {
    sidecar: Mutex<Option<Sidecar>>,
    /// Set when the window closes: no new sidecar is started after that.
    closing: AtomicBool,
    spawn_failures: AtomicU32,
    last_spawn_error: Mutex<String>,
    /// Server keys whose saved password the server refused this session: no more background sign-ins with it.
    rejected: Mutex<HashSet<String>>,
    args: Vec<String>,
    vault: Arc<dyn Vault>,
}

impl AppState {
    pub fn new(args: Vec<String>, vault: Arc<dyn Vault>) -> Self {
        AppState {
            sidecar: Mutex::new(None),
            closing: AtomicBool::new(false),
            spawn_failures: AtomicU32::new(0),
            last_spawn_error: Mutex::new(String::new()),
            rejected: Mutex::new(HashSet::new()),
            args,
            vault,
        }
    }
}

#[derive(Serialize, Clone)]
#[serde(rename_all = "camelCase")]
pub struct SidecarInfo {
    base_url: String,
    token: String,
}

/// 32 random bytes as 64 hex characters.
pub fn new_token() -> Result<String, String> {
    let mut bytes = [0u8; 32];
    getrandom::getrandom(&mut bytes).map_err(|e| format!("No source of random numbers: {e}"))?;
    Ok(bytes.iter().map(|b| format!("{b:02x}")).collect())
}

/// The launcher's own options that the sidecar understands; everything else on the command line is ignored.
pub fn sidecar_args<I: IntoIterator<Item = String>>(args: I) -> Vec<String> {
    let mut out = Vec::new();
    let mut it = args.into_iter();
    while let Some(arg) = it.next() {
        if matches!(arg.as_str(), "--profiles-dir" | "--merge-profiles" | "--seed-root") {
            if let Some(value) = it.next() {
                out.push(arg);
                out.push(value);
            }
        }
    }
    out
}

/// The sidecar's ready line: {"port":N}.
pub fn parse_port_line(line: &str) -> Option<u16> {
    let value: serde_json::Value = serde_json::from_str(line.trim()).ok()?;
    let port = value.get("port")?.as_u64()?;
    u16::try_from(port).ok().filter(|p| *p != 0)
}

fn sidecar_path() -> Result<PathBuf, String> {
    // Development only: a release build always uses the sidecar shipped next to its own exe.
    #[cfg(debug_assertions)]
    if let Ok(path) = std::env::var("EDO_LAUNCHER_HOST") {
        return Ok(PathBuf::from(path));
    }
    if let Some(dir) = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf)) {
        let candidate = dir.join("edo-launcher-host.exe");
        if candidate.is_file() {
            return Ok(candidate);
        }
    }
    #[cfg(debug_assertions)]
    {
        let dev = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../DangerouslyOffline.Launcher.Host/bin/Debug/net10.0/edo-launcher-host.exe");
        if dev.is_file() {
            return Ok(dev);
        }
    }
    Err("The launcher service edo-launcher-host.exe was not found next to the program.".into())
}

/// Only the packaged sidecar may request this during startup, before the WebView connects. Store first:
/// if setup is interrupted after registration, the next run needs the same credential to recover the pilot.
fn local_test_password(vault: &dyn Vault, key: &str) -> Result<String, String> {
    vault::check_key(key)?;
    if let Some(saved) = vault.get(key)? {
        if saved.len() != 64 || !saved.bytes().all(|c| c.is_ascii_hexdigit()) {
            return Err("Unexpected credential for the local test pilot.".into());
        }
        return Ok(saved);
    }
    let password = new_token()?;
    vault.set(key, &password)?;
    Ok(password)
}

fn startup_port(
    receiver: &mpsc::Receiver<String>, stdin: &mut impl Write, vault: &dyn Vault,
) -> Result<u16, String> {
    let read = |seconds| {
        receiver.recv_timeout(Duration::from_secs(seconds))
            .map_err(|_| "The launcher service did not answer in time.".to_string())
    };
    let mut line = read(30)?;
    if let Ok(request) = serde_json::from_str::<serde_json::Value>(&line) {
        if let Some(key) = request.get("localTestPilotKey").and_then(|v| v.as_str()) {
            let password = local_test_password(vault, key)?;
            writeln!(stdin, "{password}").and_then(|_| stdin.flush())
                .map_err(|_| "The launcher service did not accept the test pilot credential.".to_string())?;
            line = read(120)?;
        }
    }
    if let Some(port) = parse_port_line(&line) {
        return Ok(port);
    }
    let error = serde_json::from_str::<serde_json::Value>(&line).unwrap_or_default();
    Err(error.get("startupError").and_then(|v| v.as_str()).unwrap_or("Invalid launcher service reply.").to_string())
}

fn spawn_sidecar(args: &[String], vault: &dyn Vault) -> Result<Sidecar, String> {
    let token = new_token()?;
    let mut command = Command::new(sidecar_path()?);
    command.args(args).stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        // CREATE_NO_WINDOW only. No lower priority class: the bootstrapper and the game would inherit it.
        command.creation_flags(0x0800_0000);
    }
    let mut child = command.spawn().map_err(|e| format!("The launcher service did not start: {e}"))?;
    let mut stdin = child.stdin.take().ok_or("No channel to the launcher service")?;
    writeln!(stdin, "{token}").and_then(|_| stdin.flush()).map_err(|e| format!("The launcher service did not accept the key: {e}"))?;
    let stdout = child.stdout.take().ok_or("No output from the launcher service")?;
    let (sender, receiver) = mpsc::channel();
    std::thread::spawn(move || {
        let mut lines = BufReader::new(stdout).lines();
        for line in lines.by_ref().take(2).map_while(Result::ok) {
            let _ = sender.send(line);
        }
        for _ in lines {} // keep draining so the pipe never fills
    });
    let port = match startup_port(&receiver, &mut stdin, vault) {
        Ok(port) => port,
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            return Err(error);
        }
    };
    Ok(Sidecar { child, stdin: Some(stdin), port, token })
}

/// Closes the sidecar's stdin (it stops a running session gracefully and exits), waits, and kills only the sidecar itself
/// as a last resort (the bootstrapper then sees EOF and cleans up on its own).
fn shutdown_sidecar(mut sidecar: Sidecar, wait: Duration) {
    drop(sidecar.stdin.take());
    let deadline = Instant::now() + wait;
    while Instant::now() < deadline {
        if let Ok(Some(_)) = sidecar.child.try_wait() {
            return;
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    let _ = sidecar.child.kill();
}

/// The running sidecar's port and token, starting it when needed. Blocking: call from spawn_blocking or a thread.
/// After MAX_SPAWN_FAILURES failed starts it reports the last error instead of retrying (no restart loop).
fn connection(state: &AppState) -> Result<(u16, String), String> {
    if state.closing.load(Ordering::SeqCst) {
        return Err("The launcher is closing.".into());
    }
    let mut guard = state.sidecar.lock().map_err(|_| "The launcher service is unavailable")?;
    let alive = match guard.as_mut() {
        Some(s) => matches!(s.child.try_wait(), Ok(None)),
        None => false,
    };
    if !alive {
        if state.spawn_failures.load(Ordering::SeqCst) >= MAX_SPAWN_FAILURES {
            let last = state.last_spawn_error.lock().map(|e| e.clone()).unwrap_or_default();
            return Err(format!("The launcher service does not start: {last}"));
        }
        match spawn_sidecar(&state.args, state.vault.as_ref()) {
            Ok(sidecar) => {
                state.spawn_failures.store(0, Ordering::SeqCst);
                *guard = Some(sidecar);
            }
            Err(error) => {
                state.spawn_failures.fetch_add(1, Ordering::SeqCst);
                if let Ok(mut last) = state.last_spawn_error.lock() {
                    *last = error.clone();
                }
                return Err(error);
            }
        }
    }
    let s = guard.as_ref().expect("sidecar present");
    Ok((s.port, s.token.clone()))
}

fn sidecar_call(method: &str, port: u16, token: &str, path: &str, body: Option<serde_json::Value>, timeout: Duration) -> Result<serde_json::Value, String> {
    let agent = ureq::AgentBuilder::new().timeout(timeout).build();
    let request = agent.request(method, &format!("http://127.0.0.1:{port}{path}")).set("Authorization", &format!("Bearer {token}"));
    let response = match body {
        Some(body) => request.send_json(body),
        None => request.call(),
    };
    match response {
        Ok(response) if response.status() == 204 => Ok(serde_json::Value::Null),
        Ok(response) => response.into_json().map_err(|e| format!("Invalid reply from the launcher service: {e}")),
        Err(ureq::Error::Status(_, response)) => {
            let value: serde_json::Value = response.into_json().unwrap_or_default();
            Err(value.get("error").and_then(|e| e.as_str()).unwrap_or("Launcher service error").to_string())
        }
        Err(_) => Err("The launcher service does not respond.".into()),
    }
}

fn sidecar_post(port: u16, token: &str, path: &str, body: serde_json::Value, timeout: Duration) -> Result<serde_json::Value, String> {
    sidecar_call("POST", port, token, path, Some(body), timeout)
}

/// Runs blocking shell work (sidecar start, HTTP) off the window's main thread.
async fn blocking<T: Send + 'static>(work: impl FnOnce() -> Result<T, String> + Send + 'static) -> Result<T, String> {
    tauri::async_runtime::spawn_blocking(work).await.map_err(|e| e.to_string())?
}

// ---------------------------------------------------------------- commands

#[tauri::command]
async fn sidecar_info(app: tauri::AppHandle) -> Result<SidecarInfo, String> {
    blocking(move || {
        let (port, token) = connection(&app.state::<AppState>())?;
        Ok(SidecarInfo { base_url: format!("http://127.0.0.1:{port}"), token })
    })
    .await
}

/// The user's explicit restart: also clears the failed-start counter.
#[tauri::command]
async fn restart_sidecar(app: tauri::AppHandle) -> Result<(), String> {
    blocking(move || {
        let state = app.state::<AppState>();
        state.spawn_failures.store(0, Ordering::SeqCst);
        let old = state.sidecar.lock().map_err(|_| "The launcher service is unavailable")?.take();
        if let Some(old) = old {
            shutdown_sidecar(old, Duration::from_secs(5));
        }
        connection(&state).map(|_| ())
    })
    .await
}

/// The saved password for a profile, under its current key only (address + e-mail + certificate pin). An entry under the legacy
/// key (address + e-mail, from the first build) recorded no pin, so it is never offered to any profile: it would reach a server
/// with a different certificate. It is only removed after that profile's next server-accepted sign-in (see `play_with`).
pub fn saved_password(vault: &dyn Vault, key: Option<&str>) -> Result<Option<(String, String)>, String> {
    match key {
        Some(k) => Ok(vault.get(k)?.map(|p| (p, k.to_string()))),
        None => Ok(None),
    }
}

#[tauri::command]
fn vault_has(state: tauri::State<'_, AppState>, server_key: String, legacy_server_key: Option<String>) -> Result<bool, String> {
    let _ = legacy_server_key; // never offered (see saved_password)
    Ok(saved_password(state.vault.as_ref(), Some(&server_key))?.is_some())
}

#[tauri::command]
fn vault_forget(state: tauri::State<'_, AppState>, server_key: String) -> Result<(), String> {
    if let Ok(mut rejected) = state.rejected.lock() {
        rejected.remove(&server_key.to_ascii_lowercase());
    }
    state.vault.delete(&server_key)
}

/// Copies a generated password to the key its profile has after an edit (the sidecar names both). The old entry stays: nobody knows the
/// password, so no step may leave Windows without it. A password already saved under the new key wins.
pub fn copy_password(vault: &dyn Vault, from: &str, to: &str) -> Result<(), String> {
    match (vault.get(from)?, vault.get(to)?) {
        (Some(password), None) => vault.set(to, &password),
        _ => Ok(()),
    }
}

#[tauri::command]
fn vault_copy(state: tauri::State<'_, AppState>, from_server_key: String, server_key: String) -> Result<(), String> {
    copy_password(state.vault.as_ref(), &from_server_key, &server_key)
}

#[derive(Serialize, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct PlayResult {
    ok: bool,
    authenticated: bool,
    message: Option<String>,
    server_key: Option<String>,
    /// The game started, but the owner must know something (TEST still paired for mods after a stock fallback).
    warning: Option<String>,
}

/// Play: the typed password, else the one saved under this profile's current key. The sidecar runs the whole launch flow and
/// answers when the game started or the start failed. A password is saved only under the key the sidecar derived for the started
/// profile (never a key the WebView named), only after the server accepted it, and only when asked; a profile that still had a
/// legacy (pin-less) entry counts as "asked" (the player chose to remember before), and that legacy entry is deleted after this
/// server-accepted sign-in. `remember: false` never deletes a current saved password.
pub fn play_with(
    vault: &dyn Vault,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    name: String,
    server_key: Option<String>,
    legacy_server_key: Option<String>,
    password: Option<String>,
    remember: bool,
) -> Result<PlayResult, String> {
    let typed = password.filter(|p| !p.is_empty());
    let saved = match &typed {
        None => saved_password(vault, server_key.as_deref())?,
        Some(_) => None,
    };
    // A saved password travels with the key it was saved under; the sidecar refuses it for a profile of another account.
    let body = match (&typed, &saved) {
        (Some(p), _) => serde_json::json!({ "name": name, "password": p }),
        (None, Some((p, k))) => serde_json::json!({ "name": name, "password": p, "serverKey": k }),
        _ => serde_json::json!({ "name": name, "password": null }),
    };
    let reply = post(body)?;
    let mut result = PlayResult {
        ok: reply.get("ok").and_then(|v| v.as_bool()).unwrap_or(false),
        authenticated: reply.get("authenticated").and_then(|v| v.as_bool()).unwrap_or(false),
        message: reply.get("message").and_then(|v| v.as_str()).map(str::to_string),
        server_key: reply.get("serverKey").and_then(|v| v.as_str()).map(str::to_string),
        warning: reply.get("warning").and_then(|v| v.as_str()).map(str::to_string),
    };
    if result.authenticated {
        if let Some(key) = result.server_key.clone() {
            let legacy = legacy_server_key.filter(|l| !l.eq_ignore_ascii_case(&key));
            let had_legacy = legacy.as_deref().map(|l| vault.get(l).ok().flatten().is_some()).unwrap_or(false);
            let store = match &typed {
                Some(p) if remember || had_legacy && vault.get(&key).ok().flatten().is_none() => Some(p.clone()),
                _ => None,
            };
            if let Some(password) = store {
                // The game already runs: a vault failure must not turn the start into a failure.
                if let Err(error) = vault.set(&key, &password) {
                    result.message = Some(format!("The game started, but the password was not saved: {error}"));
                }
            }
            if had_legacy {
                let _ = vault.delete(legacy.as_deref().unwrap_or_default());
            }
        }
    }
    Ok(result)
}

#[tauri::command]
async fn play(
    app: tauri::AppHandle,
    name: String,
    server_key: Option<String>,
    legacy_server_key: Option<String>,
    password: Option<String>,
    remember: bool,
) -> Result<PlayResult, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let (port, token) = connection(&state)?;
        // The start answers when the game runs (or failed); it can take minutes on a cold start.
        let post = |body| sidecar_post(port, &token, "/api/session/start", body, Duration::from_secs(45 * 60));
        let result = play_with(state.vault.as_ref(), &post, name, server_key, legacy_server_key, password, remember)?;
        if result.authenticated {
            if let (Some(key), Ok(mut rejected)) = (&result.server_key, state.rejected.lock()) {
                rejected.remove(&key.to_ascii_lowercase());
            }
        }
        Ok(result)
    })
    .await
}

/// Path segment encoding for profile names: RFC 3986 unreserved characters except ".", so a name never forms a dot segment.
pub fn encode_segment(text: &str) -> String {
    text.bytes()
        .map(|b| if b.is_ascii_alphanumeric() || b"-_~".contains(&b) { (b as char).to_string() } else { format!("%{b:02X}") })
        .collect()
}

/// Refreshes the commander card with the saved password (the WebView never sees it). After the server refused that password
/// once, it is not tried again this session: no repeated failed sign-ins, no IP backoff.
pub fn refresh_with(
    vault: &dyn Vault,
    rejected: &Mutex<HashSet<String>>,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    server_key: &str,
    legacy_server_key: Option<&str>,
) -> Result<serde_json::Value, String> {
    let blocked = |k: &str| rejected.lock().map(|r| r.contains(&k.to_ascii_lowercase())).unwrap_or(false);
    let _ = legacy_server_key; // legacy entries are never offered (see saved_password)
    if blocked(server_key) {
        return Ok(serde_json::json!({ "summary": null, "savedPasswordRejected": true }));
    }
    let Some((password, key)) = saved_password(vault, Some(server_key))? else {
        return Ok(serde_json::json!({ "summary": null, "savedPasswordRejected": false }));
    };
    let reply = post(serde_json::json!({ "password": password, "serverKey": key }))?;
    let refused = reply.get("savedPasswordRejected").and_then(|v| v.as_bool()).unwrap_or(false);
    if refused {
        if let Ok(mut r) = rejected.lock() {
            r.insert(key.to_ascii_lowercase());
            r.insert(server_key.to_ascii_lowercase());
        }
    }
    Ok(serde_json::json!({ "summary": reply.get("summary").cloned().unwrap_or(serde_json::Value::Null), "savedPasswordRejected": refused }))
}

#[tauri::command]
async fn refresh_summary(app: tauri::AppHandle, name: String, server_key: String, legacy_server_key: Option<String>) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let path = format!("/api/profiles/{}/summary", encode_segment(&name));
        let connect = || connection(&state);
        let post = |body| {
            let (port, token) = connect()?;
            sidecar_post(port, &token, &path, body, Duration::from_secs(30))
        };
        refresh_with(state.vault.as_ref(), &state.rejected, &post, &server_key, legacy_server_key.as_deref())
    })
    .await
}

/// The server admin tab (docs/SERVER-ADMIN-TAB.md): the typed password, else the one saved under this profile's key. The password goes only
/// to the sidecar and never back to the WebView. After the server refused the saved password once, it is not tried again this session.
pub fn admin_with(
    vault: &dyn Vault,
    rejected: &Mutex<HashSet<String>>,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    server_key: Option<&str>,
    password: Option<String>,
    operation: String,
    arguments: Option<serde_json::Value>,
) -> Result<serde_json::Value, String> {
    with_password(vault, rejected, post, server_key, password, serde_json::json!({ "operation": operation, "arguments": arguments }))
}

/// Alarm mode (docs/ALARM-MODE.md): status, dry run or the executed rescue. Same password rule as the admin tab (typed, else saved; a saved
/// password the server refused is not tried again, and the refusal set is shared with the card refresh, so no repeated failed sign-ins).
/// `request_id` is generated by the WebView once per confirmation and passed through unchanged.
#[allow(clippy::too_many_arguments)]
pub fn alarm_with(
    vault: &dyn Vault,
    rejected: &Mutex<HashSet<String>>,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    server_key: Option<&str>,
    password: Option<String>,
    operation: String,
    dry_run: bool,
    request_id: Option<String>,
) -> Result<serde_json::Value, String> {
    let mut body = serde_json::json!({ "operation": operation, "dryRun": dry_run });
    if let Some(id) = request_id {
        body["requestId"] = serde_json::Value::String(id);
    }
    with_password(vault, rejected, post, server_key, password, body)
}

/// Adds the typed password (else the saved one with its key) to `body` and posts it. A 401 to the saved password blocks that key for the session.
fn with_password(
    vault: &dyn Vault,
    rejected: &Mutex<HashSet<String>>,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    server_key: Option<&str>,
    password: Option<String>,
    mut body: serde_json::Value,
) -> Result<serde_json::Value, String> {
    let refused = |code: &str, error: &str| Ok(serde_json::json!({ "ok": false, "status": 401, "code": code, "error": error }));
    let typed = password.filter(|p| !p.is_empty());
    let mut saved_key = None;
    match typed {
        Some(password) => body["password"] = serde_json::Value::String(password),
        None => {
            let Some(key) = server_key else { return refused("no_password", "Enter the password on the Starting tab."); };
            if rejected.lock().map(|r| r.contains(&key.to_ascii_lowercase())).unwrap_or(false) {
                return refused("password_rejected", "The server rejected the saved password. Enter a new one on the Starting tab.");
            }
            let Some((password, key)) = saved_password(vault, Some(key))? else { return refused("no_password", "Enter the password on the Starting tab."); };
            body["password"] = serde_json::Value::String(password);
            body["serverKey"] = serde_json::Value::String(key.clone());
            saved_key = Some(key);
        }
    }
    let reply = post(body)?;
    if let Some(key) = saved_key {
        if reply.get("status").and_then(|v| v.as_i64()) == Some(401) {
            if let Ok(mut r) = rejected.lock() {
                r.insert(key.to_ascii_lowercase());
            }
        }
    }
    Ok(reply)
}

fn director_with(
    vault: &dyn Vault,
    rejected: &Mutex<HashSet<String>>,
    post: &dyn Fn(serde_json::Value) -> Result<serde_json::Value, String>,
    server_key: &str,
    password: Option<String>,
    request: serde_json::Value,
) -> Result<serde_json::Value, String> {
    if !matches!(request.get("action").and_then(|a| a.as_str()), Some("map" | "detail" | "start" | "stop")) {
        return Err("Invalid director command.".into());
    }
    // Bind even a manually entered credential to the profile selected when the map opened.
    let body = serde_json::json!({ "serverKey": server_key, "request": request });
    with_password(vault, rejected, post, Some(server_key), password, body)
}

#[tauri::command]
async fn director(
    app: tauri::AppHandle,
    name: String,
    server_key: String,
    password: Option<String>,
    request: serde_json::Value,
) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let path = format!("/api/profiles/{}/director", encode_segment(&name));
        let post = |body| {
            let (port, token) = connection(&state)?;
            sidecar_post(port, &token, &path, body, Duration::from_secs(100))
        };
        director_with(state.vault.as_ref(), &state.rejected, &post, &server_key, password, request)
    })
    .await
}

#[tauri::command]
async fn admin_settings(
    app: tauri::AppHandle,
    name: String,
    server_key: Option<String>,
    password: Option<String>,
    operation: String,
    arguments: Option<serde_json::Value>,
) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let path = format!("/api/profiles/{}/admin", encode_segment(&name));
        let timeout = match operation.as_str() {
            "local.start" => 185,
            "local.stop" => 110,
            _ => 30,
        };
        let post = |body| {
            let (port, token) = connection(&state)?;
            sidecar_post(port, &token, &path, body, Duration::from_secs(timeout))
        };
        admin_with(state.vault.as_ref(), &state.rejected, &post, server_key.as_deref(), password, operation, arguments)
    })
    .await
}

#[tauri::command]
#[allow(clippy::too_many_arguments)]
async fn alarm_mode(
    app: tauri::AppHandle,
    name: String,
    server_key: Option<String>,
    password: Option<String>,
    operation: String,
    dry_run: bool,
    request_id: Option<String>,
) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let path = format!("/api/profiles/{}/alarm", encode_segment(&name));
        let post = |body| {
            let (port, token) = connection(&state)?;
            sidecar_post(port, &token, &path, body, Duration::from_secs(45))
        };
        alarm_with(state.vault.as_ref(), &state.rejected, &post, server_key.as_deref(), password, operation, dry_run, request_id)
    })
    .await
}

/// The pilot editor (docs/v2/TEST-PILOT-EDITOR.md): the typed password, else the one saved under this profile's key, always bound to the
/// profile that was selected when the editor opened. The sidecar checks that the profile names a pinned server on this PC and that the game
/// is closed; the server decides everything else.
fn test_pilot_body(
    server_key: &str, action: &str, query: Option<String>, version: Option<String>, changes: Option<serde_json::Value>,
) -> Result<serde_json::Value, String> {
    let mut body = match (action, query, version, changes) {
        ("read", None, None, None) => serde_json::json!({ "action": action }),
        ("search", Some(q), None, None) if (1..=96).contains(&q.trim().encode_utf16().count()) =>
            serde_json::json!({ "action": action, "query": q.trim() }),
        ("save", None, Some(v), Some(c)) if !v.is_empty() && c.as_object().is_some_and(|o| !o.is_empty()) =>
            serde_json::json!({ "action": action, "version": v, "changes": c }),
        _ => return Err("Invalid pilot editor request.".into()),
    };
    body["serverKey"] = serde_json::Value::String(server_key.into());
    Ok(body)
}

#[tauri::command]
async fn test_pilot(
    app: tauri::AppHandle,
    name: String,
    server_key: String,
    password: Option<String>,
    action: String,
    query: Option<String>,
    version: Option<String>,
    changes: Option<serde_json::Value>,
) -> Result<serde_json::Value, String> {
    blocking(move || {
        let body = test_pilot_body(&server_key, &action, query, version, changes)?;
        let state = app.state::<AppState>();
        let path = format!("/api/profiles/{}/test-pilot", encode_segment(&name));
        let post = |body| {
            let (port, token) = connection(&state)?;
            sidecar_post(port, &token, &path, body, Duration::from_secs(60))
        };
        with_password(state.vault.as_ref(), &state.rejected, &post, Some(&server_key), password, body)
    })
    .await
}

/// New player registration (MP-10). The password goes from the wizard to this command and on to the sidecar only; with
/// `remember` it is saved after the server created the account, under the key the sidecar derived for the new profile.
#[tauri::command]
#[allow(clippy::too_many_arguments)]
async fn register(
    app: tauri::AppHandle,
    address: String,
    pin: String,
    email: String,
    password: String,
    commander_name: String,
    gender: String,
    start_id: String,
    ship_id: String,
    invite_code: Option<String>,
    remember: bool,
    template_name: Option<String>,
    administrator: bool,
) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let (port, token) = connection(&state)?;
        let body = serde_json::json!({
            "address": address, "pin": pin, "email": email, "password": password, "commanderName": commander_name, "gender": gender,
            "startId": start_id, "shipId": ship_id, "inviteCode": invite_code, "templateName": template_name,
            "administrator": administrator
        });
        let mut reply = sidecar_post(port, &token, "/api/register", body, Duration::from_secs(120))?;
        Ok(save_registered(state.vault.as_ref(), &mut reply, &password, remember))
    })
    .await
}

/// The setup checklist's «I am this server's administrator» check (mode (c)): the typed password goes to the sidecar, which checks it against
/// the server; it is saved under the reply's serverKey only when the server confirmed an administrator and the player asked.
#[tauri::command]
async fn setup_admin(app: tauri::AppHandle, email: String, password: String, remember: bool) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let (port, token) = connection(&state)?;
        let body = serde_json::json!({ "email": email, "password": password });
        let mut reply = sidecar_post(port, &token, "/api/setup/server/admin", body, Duration::from_secs(60))?;
        Ok(save_registered(state.vault.as_ref(), &mut reply, &password, remember))
    })
    .await
}

/// Profiles of the old type on a PC with its own server (docs/release/OLD-PROFILES.md): the sidecar decides whether a pilot can be made.
/// The generated password is stored before the server hears it, so an interrupted run finds the same account again.
pub fn convert_old_profiles_with(
    vault: &dyn Vault,
    post: &dyn Fn(&str, serde_json::Value) -> Result<serde_json::Value, String>,
) -> Result<serde_json::Value, String> {
    let plan = post("/api/old-profiles/plan", serde_json::json!({}))?;
    let key = match plan.get("state").and_then(|v| v.as_str()) {
        Some("register") => plan.get("serverKey").and_then(|v| v.as_str()).ok_or("The launcher service gave no key for the pilot.")?,
        Some("tidy") => return post("/api/old-profiles/convert", serde_json::json!({})),
        _ => return Ok(plan),
    };
    let new = vault.get(key)?.is_none();
    let password = local_test_password(vault, key)?;
    let reply = post("/api/old-profiles/convert", serde_json::json!({ "password": password, "serverKey": key }))?;
    // The account exists and refused this password. One generated just now opens nothing, and it would stand in the way of the right one
    // when the profile moves to this address (copy_password). An older entry is never touched.
    if new && reply.get("code").and_then(|v| v.as_str()) == Some("duplicate") {
        let _ = vault.delete(key);   // the reply says what happened; a failed clean-up must not hide it
    }
    Ok(reply)
}

#[tauri::command]
async fn convert_old_profiles(app: tauri::AppHandle) -> Result<serde_json::Value, String> {
    blocking(move || {
        let state = app.state::<AppState>();
        let post = |path: &str, body| {
            let (port, token) = connection(&state)?;
            sidecar_post(port, &token, path, body, Duration::from_secs(120))
        };
        convert_old_profiles_with(state.vault.as_ref(), &post)
    })
    .await
}

/// Adds passwordSaved to a registration reply, saving the password under the reply's serverKey when asked and the account exists.
pub fn save_registered(vault: &dyn Vault, reply: &mut serde_json::Value, password: &str, remember: bool) -> serde_json::Value {
    let ok = reply.get("ok").and_then(|v| v.as_bool()).unwrap_or(false);
    let key = reply.get("serverKey").and_then(|v| v.as_str()).map(str::to_string);
    let saved = ok && remember && key.is_some_and(|k| vault.set(&k, password).is_ok());
    if let Some(object) = reply.as_object_mut() {
        object.insert("passwordSaved".into(), serde_json::Value::Bool(saved));
    }
    reply.clone()
}

#[tauri::command]
fn game_running() -> bool {
    process::running("EliteDangerous64.exe")
}

/// Local absolute folders only (a drive letter path): no UNC or device paths, nothing relative.
pub fn local_folder(path: &str) -> Option<PathBuf> {
    let bytes = path.as_bytes();
    let drive = bytes.len() >= 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && (bytes[2] == b'\\' || bytes[2] == b'/');
    if !drive || path.contains("..") {
        return None;
    }
    Some(PathBuf::from(path))
}

#[tauri::command]
fn open_folder(path: String) -> Result<(), String> {
    let dir = local_folder(&path).filter(|d| d.is_dir()).ok_or("Folder not found")?;
    Command::new("explorer.exe").arg(dir).spawn().map(|_| ()).map_err(|e| e.to_string())
}

#[tauri::command]
fn close_splash(app: tauri::AppHandle) {
    #[cfg(windows)]
    splash::close();
    show_main(&app);
}

fn show_main(app: &tauri::AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.unminimize();
        let _ = window.show();
        let _ = window.set_focus();
    }
}

/// Closing: with a game running (or starting) the window asks first (event "close-requested"); otherwise the sidecar is
/// stopped and the app exits. Runs on a thread: it calls the sidecar.
fn request_close(app: tauri::AppHandle) {
    std::thread::spawn(move || {
        let state = app.state::<AppState>();
        let live = state.sidecar.lock().ok().and_then(|g| g.as_ref().map(|s| (s.port, s.token.clone())));
        let busy = live
            .and_then(|(port, token)| sidecar_call("GET", port, &token, "/api/state", None, Duration::from_secs(5)).ok())
            .and_then(|s| s.pointer("/session/state").and_then(|v| v.as_str()).map(str::to_string))
            .is_some_and(|s| matches!(s.as_str(), "starting" | "running" | "stopping"));
        if busy {
            show_main(&app);
            let _ = app.emit("close-requested", ());
        } else {
            quit(app);
        }
    });
}

/// Stops the session gracefully (closing the sidecar's stdin), never kills the game, then exits.
fn quit(app: tauri::AppHandle) {
    std::thread::spawn(move || {
        if let Some(window) = app.get_webview_window("main") {
            let _ = window.hide();
        }
        let state = app.state::<AppState>();
        state.closing.store(true, Ordering::SeqCst);
        let sidecar = state.sidecar.lock().ok().and_then(|mut g| g.take());
        if let Some(sidecar) = sidecar {
            shutdown_sidecar(sidecar, Duration::from_secs(90));
        }
        app.exit(0);
    });
}

#[tauri::command]
fn confirm_close(app: tauri::AppHandle, action: String) -> Result<(), String> {
    match action.as_str() {
        "stop" => quit(app),
        "tray" => {
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.hide();
            }
        }
        "cancel" => {}
        _ => return Err("Unknown action".into()),
    }
    Ok(())
}

fn tray(app: &tauri::App) -> tauri::Result<()> {
    use tauri::menu::{Menu, MenuItem};
    use tauri::tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent};
    let open = MenuItem::with_id(app, "open", "Open launcher", true, None::<&str>)?;
    let exit = MenuItem::with_id(app, "exit", "Exit", true, None::<&str>)?;
    let menu = Menu::with_items(app, &[&open, &exit])?;
    let mut builder = TrayIconBuilder::with_id("main").tooltip("EDO Launcher").menu(&menu).show_menu_on_left_click(false)
        .on_menu_event(|app, event| match event.id.as_ref() {
            "open" => show_main(app),
            "exit" => request_close(app.clone()),
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                show_main(tray.app_handle());
            }
        });
    if let Some(icon) = app.default_window_icon() {
        builder = builder.icon(icon.clone());
    }
    builder.build(app)?;
    Ok(())
}

mod process {
    /// True when a process with this image name runs (read-only Toolhelp snapshot).
    #[cfg(windows)]
    pub fn running(image: &str) -> bool {
        use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
        use windows_sys::Win32::System::Diagnostics::ToolHelp::{
            CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
        };
        unsafe {
            let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if snapshot == INVALID_HANDLE_VALUE {
                return false;
            }
            let mut entry: PROCESSENTRY32W = std::mem::zeroed();
            entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
            let mut found = false;
            if Process32FirstW(snapshot, &mut entry) != 0 {
                loop {
                    let len = entry.szExeFile.iter().position(|&c| c == 0).unwrap_or(entry.szExeFile.len());
                    if String::from_utf16_lossy(&entry.szExeFile[..len]).eq_ignore_ascii_case(image) {
                        found = true;
                        break;
                    }
                    if Process32NextW(snapshot, &mut entry) == 0 {
                        break;
                    }
                }
            }
            CloseHandle(snapshot);
            found
        }
    }
    #[cfg(not(windows))]
    pub fn running(_image: &str) -> bool {
        false
    }
}

// ---------------------------------------------------------------- app

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    let args = sidecar_args(std::env::args().skip(1));
    tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _argv, _cwd| {
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.unminimize();
                let _ = window.show();
                let _ = window.set_focus();
            }
        }))
        .manage(AppState::new(args, Arc::new(CredentialVault)))
        .setup(|app| {
            #[cfg(windows)]
            splash::show();
            tray(app)?;
            // Start the sidecar early; the UI asks for it again (and restarts it if needed) through sidecar_info.
            let handle = app.handle().clone();
            std::thread::spawn(move || {
                let state = handle.state::<AppState>();
                let _ = connection(&state);
            });
            // Fallback: if the page never calls close_splash (a broken bundle or CSP), still show the window after 15 s.
            let fallback = app.handle().clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_secs(15));
                if let Some(window) = fallback.get_webview_window("main") {
                    if !window.is_visible().unwrap_or(true) {
                        #[cfg(windows)]
                        splash::close();
                        let _ = window.show();
                    }
                }
            });
            Ok(())
        })
        .on_window_event(|window, event| {
            if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                api.prevent_close();
                request_close(window.app_handle().clone());
            }
        })
        .invoke_handler(tauri::generate_handler![
            sidecar_info,
            restart_sidecar,
            vault_has,
            vault_forget,
            vault_copy,
            play,
            game_running,
            refresh_summary,
            director,
            admin_settings,
            alarm_mode,
            test_pilot,
            register,
            setup_admin,
            convert_old_profiles,
            confirm_close,
            open_folder,
            close_splash
        ])
        .run(tauri::generate_context!())
        .expect("error while running the EDO launcher");
}

#[cfg(test)]
mod tests {
    use super::*;
    use vault::MemoryVault;

    const KEY: &str = "0123456789abcdef0123456789abcdef";
    const LEGACY: &str = "fedcba9876543210fedcba9876543210";

    #[test]
    fn token_is_64_hex_and_random() {
        let a = new_token().unwrap();
        assert_eq!(a.len(), 64);
        assert!(a.chars().all(|c| c.is_ascii_hexdigit()));
        assert_ne!(a, new_token().unwrap());
    }

    #[test]
    fn only_known_options_reach_the_sidecar() {
        let args = ["--merge-profiles", "a.json", "--evil", "x", "--profiles-dir", "D:\\p", "--merge-profiles"].map(String::from);
        assert_eq!(sidecar_args(args), ["--merge-profiles", "a.json", "--profiles-dir", "D:\\p"].map(String::from));
    }

    #[test]
    fn profile_names_are_encoded_as_one_path_segment_and_dots_never_form_a_dot_segment() {
        assert_eq!(encode_segment("EDO remote (RU)/x"), "EDO%20remote%20%28RU%29%2Fx");
        assert_eq!(encode_segment("Тест"), "%D0%A2%D0%B5%D1%81%D1%82");
        assert_eq!(encode_segment(".."), "%2E%2E");
        assert_eq!(encode_segment("v1.2"), "v1%2E2");
    }

    #[test]
    fn port_line_is_parsed_strictly() {
        assert_eq!(parse_port_line("{\"port\":51234}\r\n"), Some(51234));
        assert_eq!(parse_port_line("{\"port\":0}"), None);
        assert_eq!(parse_port_line("{\"port\":70000}"), None);
        assert_eq!(parse_port_line("ready"), None);
    }

    #[test]
    fn only_test_startup_requests_a_stable_credential_over_stdin() {
        let vault = MemoryVault::default();
        let ready = r#"{"port":12345}"#.to_string();
        let (tx, rx) = mpsc::channel();
        let mut stdin = Vec::new();
        tx.send(ready.clone()).unwrap();
        assert_eq!(startup_port(&rx, &mut stdin, &vault).unwrap(), 12345);
        assert!(stdin.is_empty());
        assert!(vault.get(KEY).unwrap().is_none());
        for _ in 0..2 {
            tx.send(serde_json::json!({"localTestPilotKey":KEY}).to_string()).unwrap();
            tx.send(ready.clone()).unwrap();
            assert_eq!(startup_port(&rx, &mut stdin, &vault).unwrap(), 12345);
        }
        let saved = vault.get(KEY).unwrap().unwrap();
        assert_eq!(saved.len(), 64);
        assert!(stdin == format!("{saved}\n{saved}\n").as_bytes());
        assert!(local_test_password(&vault, "bad").is_err());
        vault.set(LEGACY, "unrelated").unwrap();
        assert!(local_test_password(&vault, LEGACY).is_err());
        assert_eq!(vault.get(LEGACY).unwrap().unwrap(), "unrelated");
    }

    #[test]
    fn open_folder_accepts_local_drive_paths_only() {
        assert!(local_folder("C:\\Users\\x").is_some());
        assert!(local_folder("D:/EDO/builds").is_some());
        assert!(local_folder("\\\\server\\share").is_none());
        assert!(local_folder("//server/share").is_none());
        assert!(local_folder("\\\\?\\C:\\x").is_none());
        assert!(local_folder("relative\\x").is_none());
        assert!(local_folder("C:x").is_none());
        assert!(local_folder("C:\\a\\..\\b").is_none());
    }

    #[test]
    fn director_binds_the_selected_profile_and_keeps_credentials_out_of_the_command() {
        let vault = MemoryVault::default();
        let rejected = Mutex::new(HashSet::new());
        let request = serde_json::json!({"action":"detail","system":"9007199254740993"});
        let no_post = |_| panic!("should not call the sidecar");
        assert_eq!(director_with(&vault, &rejected, &no_post, KEY, None, request.clone()).unwrap()["status"], 401);
        vault.set(KEY, "test-saved").unwrap();
        assert!(director_with(&vault, &rejected, &no_post, KEY, None, serde_json::json!({"action":"edit"})).is_err());
        for typed in [true, false] {
            let post = |body: serde_json::Value| {
                assert_eq!(body["request"], request);
                assert_eq!(body["serverKey"], KEY);
                assert_eq!(body["password"], if typed { "test-typed" } else { "test-saved" });
                Ok(serde_json::json!({"ok":false,"status":401}))
            };
            let supplied = typed.then(|| "test-typed".to_string());
            director_with(&vault, &rejected, &post, KEY, supplied, request.clone()).unwrap();
            assert_eq!(rejected.lock().unwrap().contains(KEY), !typed);
        }
        assert_eq!(director_with(&vault,&rejected,&no_post,KEY,None,request).unwrap()["code"],"password_rejected");
    }

    #[test]
    fn admin_uses_the_typed_password_else_the_saved_one_and_stops_after_a_401() {
        let vault = MemoryVault::default();
        vault.set(KEY, "fake-saved").unwrap();
        let rejected = Mutex::new(HashSet::new());
        let seen = Mutex::new(Vec::<serde_json::Value>::new());
        let ok = |body: serde_json::Value| { seen.lock().unwrap().push(body); Ok(serde_json::json!({ "ok": true, "status": 200 })) };
        admin_with(&vault, &rejected, &ok, Some(KEY), Some("fake-typed".into()), "read".into(), None).unwrap();
        admin_with(&vault, &rejected, &ok, Some(KEY), Some(String::new()), "read".into(), None).unwrap();
        {
            let calls = seen.lock().unwrap();
            assert_eq!(calls[0]["password"], "fake-typed");
            assert!(calls[0].get("serverKey").is_none());
            assert_eq!(calls[1]["password"], "fake-saved");
            assert_eq!(calls[1]["serverKey"], KEY);
        }
        let refused = |_: serde_json::Value| Ok(serde_json::json!({ "ok": false, "status": 401 }));
        admin_with(&vault, &rejected, &refused, Some(KEY), None, "read".into(), None).unwrap();
        let blocked = admin_with(&vault, &rejected, &ok, Some(KEY), None, "read".into(), None).unwrap();
        assert_eq!(blocked["code"], "password_rejected");
        assert_eq!(seen.lock().unwrap().len(), 2);
        // Nothing saved and nothing typed: the sidecar is not called.
        let none = admin_with(&MemoryVault::default(), &Mutex::new(HashSet::new()), &ok, Some(KEY), None, "read".into(), None).unwrap();
        assert_eq!(none["code"], "no_password");
        assert_eq!(seen.lock().unwrap().len(), 2);
    }

    #[test]
    fn test_pilot_accepts_only_scoped_actions_and_binds_the_vault_key() {
        let vault = MemoryVault::default();
        let rejected = Mutex::new(HashSet::new());
        let read = test_pilot_body(KEY, "read", None, None, None).unwrap();
        assert_eq!(read, serde_json::json!({"action":"read","serverKey":KEY}));
        let blocked = with_password(&vault, &rejected, &|_| panic!("unexpected call"), Some(KEY), None, read).unwrap();
        assert_eq!(blocked["code"], "no_password");
        let search = test_pilot_body(KEY, "search", Some("  Sol ".into()), None, None).unwrap();
        assert_eq!(search, serde_json::json!({"action":"search","query":"Sol","serverKey":KEY}));
        assert!(test_pilot_body(KEY, "save", None, None, Some(serde_json::json!({"name":"Pilot"}))).is_err());
        assert!(test_pilot_body(KEY, "read", None, None, Some(serde_json::json!({}))).is_err());
        assert!(test_pilot_body(KEY, "admin", None, None, None).is_err());
        vault.set(KEY, "fake-local").unwrap();
        // A pilot who does not keep the password in Windows edits with the typed one; both are bound to the opened profile.
        for typed in [Some("fake-typed".to_string()), None] {
            let body = test_pilot_body(KEY, "save", None, Some("v1".into()), Some(serde_json::json!({"name":"Pilot"}))).unwrap();
            let expected = typed.clone().unwrap_or("fake-local".into());
            let post = |body: serde_json::Value| {
                assert_eq!(body, serde_json::json!({"password":expected,"serverKey":KEY,"action":"save","version":"v1","changes":{"name":"Pilot"}}));
                Ok(serde_json::json!({"ok":true}))
            };
            let reply = with_password(&vault, &rejected, &post, Some(KEY), typed, body).unwrap();
            assert_eq!(reply, serde_json::json!({"ok":true}));
        }
    }

    #[test]
    fn alarm_carries_dry_run_and_request_id_and_shares_the_saved_password_block() {
        let vault = MemoryVault::default();
        vault.set(KEY, "fake-saved").unwrap();
        let rejected = Mutex::new(HashSet::new());
        let seen = Mutex::new(Vec::<serde_json::Value>::new());
        let ok = |body: serde_json::Value| { seen.lock().unwrap().push(body); Ok(serde_json::json!({ "ok": true, "status": 200 })) };
        alarm_with(&vault, &rejected, &ok, Some(KEY), None, "status".into(), true, None).unwrap();
        alarm_with(&vault, &rejected, &ok, Some(KEY), Some("fake-typed".into()), "rescue".into(), false, Some("abcdefgh-1".into())).unwrap();
        {
            let calls = seen.lock().unwrap();
            assert_eq!(calls[0]["operation"], "status");
            assert_eq!(calls[0]["password"], "fake-saved");
            assert_eq!(calls[0]["serverKey"], KEY);
            assert!(calls[0].get("requestId").is_none());
            assert_eq!(calls[1]["operation"], "rescue");
            assert_eq!(calls[1]["dryRun"], false);
            assert_eq!(calls[1]["requestId"], "abcdefgh-1");
            assert_eq!(calls[1]["password"], "fake-typed");
            assert!(calls[1].get("serverKey").is_none());
        }
        // A 401 to the saved password blocks the key for alarm and admin alike; the sidecar is not called again.
        let refused = |_: serde_json::Value| Ok(serde_json::json!({ "ok": false, "status": 401 }));
        alarm_with(&vault, &rejected, &refused, Some(KEY), None, "status".into(), true, None).unwrap();
        let blocked = alarm_with(&vault, &rejected, &ok, Some(KEY), None, "status".into(), true, None).unwrap();
        assert_eq!(blocked["code"], "password_rejected");
        let admin = admin_with(&vault, &rejected, &ok, Some(KEY), None, "read".into(), None).unwrap();
        assert_eq!(admin["code"], "password_rejected");
        assert_eq!(seen.lock().unwrap().len(), 2);
    }

    fn reply(ok: bool, authenticated: bool) -> impl Fn(serde_json::Value) -> Result<serde_json::Value, String> {
        move |_| Ok(serde_json::json!({ "ok": ok, "authenticated": authenticated, "message": null, "serverKey": KEY }))
    }

    #[test]
    fn typed_password_is_remembered_only_after_the_server_accepted_it_under_the_sidecars_key() {
        let vault = MemoryVault::default();
        play_with(&vault, &reply(false, false), "RU".into(), Some(KEY.into()), None, Some("fake-typo".into()), true).unwrap();
        assert_eq!(vault.get(KEY).unwrap(), None);
        play_with(&vault, &reply(true, true), "RU".into(), Some(KEY.into()), None, Some("fake-pass".into()), false).unwrap();
        assert_eq!(vault.get(KEY).unwrap(), None);
        // The WebView names another key: the password is still saved only under the key the sidecar returned.
        let r = play_with(&vault, &reply(true, true), "RU".into(), Some(LEGACY.into()), None, Some("fake-pass".into()), true).unwrap();
        assert_eq!(r.server_key.as_deref(), Some(KEY));
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some("fake-pass"));
        assert_eq!(vault.get(LEGACY).unwrap(), None);
    }

    #[test]
    fn empty_field_uses_the_saved_password_and_never_deletes_it() {
        let vault = MemoryVault::default();
        vault.set(KEY, "fake-saved").unwrap();
        let seen = Mutex::new(None);
        let post = |body: serde_json::Value| {
            *seen.lock().unwrap() = body.get("password").and_then(|p| p.as_str()).map(str::to_string);
            Ok(serde_json::json!({ "ok": false, "authenticated": false, "message": "Неверная почта или пароль", "serverKey": KEY }))
        };
        let result = play_with(&vault, &post, "RU".into(), Some(KEY.into()), None, None, false).unwrap();
        assert_eq!(seen.lock().unwrap().as_deref(), Some("fake-saved"));
        assert_eq!(result.message.as_deref(), Some("Неверная почта или пароль"));
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some("fake-saved"));
        play_with(&vault, &post, "Local".into(), None, None, Some(String::new()), true).unwrap();
        assert_eq!(seen.lock().unwrap().as_deref(), None);
    }

    #[test]
    fn a_legacy_entry_is_never_offered_and_is_replaced_after_the_profiles_next_accepted_sign_in() {
        let vault = MemoryVault::default();
        vault.set(LEGACY, "fake-old").unwrap();
        let bodies = Mutex::new(Vec::new());
        let accept = |body: serde_json::Value| {
            bodies.lock().unwrap().push(body);
            Ok(serde_json::json!({ "ok": true, "authenticated": true, "serverKey": KEY }))
        };
        let refuse = |body: serde_json::Value| {
            bodies.lock().unwrap().push(body);
            Ok(serde_json::json!({ "ok": false, "authenticated": false, "serverKey": KEY }))
        };
        // Empty field: the legacy password is not sent to anyone.
        play_with(&vault, &refuse, "RU".into(), Some(KEY.into()), Some(LEGACY.into()), None, false).unwrap();
        assert!(bodies.lock().unwrap()[0]["password"].is_null());
        // A refused typed password keeps the legacy entry (nothing proven).
        play_with(&vault, &refuse, "RU".into(), Some(KEY.into()), Some(LEGACY.into()), Some("fake-typo".into()), false).unwrap();
        assert_eq!(vault.get(LEGACY).unwrap().as_deref(), Some("fake-old"));
        // The server accepts the typed password: it is saved under the current key (the player had chosen to remember) and the
        // legacy entry is deleted.
        play_with(&vault, &accept, "RU".into(), Some(KEY.into()), Some(LEGACY.into()), Some("fake-typed".into()), false).unwrap();
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some("fake-typed"));
        assert_eq!(vault.get(LEGACY).unwrap(), None);
        assert!(!vault_has_impl(&vault, KEY.replace('0', "1").as_str()));
    }

    fn vault_has_impl(vault: &MemoryVault, key: &str) -> bool {
        saved_password(vault, Some(key)).unwrap().is_some()
    }

    #[test]
    fn a_refused_saved_password_is_not_tried_again_this_session() {
        let vault = MemoryVault::default();
        vault.set(KEY, "fake-stale").unwrap();
        let rejected = Mutex::new(HashSet::new());
        let calls = Mutex::new(0);
        let post = |_| {
            *calls.lock().unwrap() += 1;
            Ok(serde_json::json!({ "summary": null, "savedPasswordRejected": true }))
        };
        let first = refresh_with(&vault, &rejected, &post, KEY, None).unwrap();
        let second = refresh_with(&vault, &rejected, &post, KEY, None).unwrap();
        assert_eq!(first["savedPasswordRejected"], true);
        assert_eq!(second["savedPasswordRejected"], true);
        assert_eq!(*calls.lock().unwrap(), 1);
        let empty = refresh_with(&MemoryVault::default(), &Mutex::new(HashSet::new()), &post, KEY, None).unwrap();
        assert_eq!(empty["savedPasswordRejected"], false);
        assert_eq!(*calls.lock().unwrap(), 1);
    }

    #[test]
    fn registration_saves_the_password_only_when_asked_and_the_account_exists() {
        let vault = MemoryVault::default();
        let mut failed = serde_json::json!({ "ok": false, "error": "x", "code": "duplicateEmail" });
        assert_eq!(save_registered(&vault, &mut failed, "fake-new", true)["passwordSaved"], false);
        let mut ok = serde_json::json!({ "ok": true, "serverKey": KEY });
        assert_eq!(save_registered(&vault, &mut ok.clone(), "fake-new", false)["passwordSaved"], false);
        assert_eq!(vault.get(KEY).unwrap(), None);
        assert_eq!(save_registered(&vault, &mut ok, "fake-new", true)["passwordSaved"], true);
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some("fake-new"));
    }

    #[test]
    fn a_generated_password_follows_its_profile_to_another_key() {
        let vault = MemoryVault::default();
        let moved = "fedcba9876543210fedcba9876543210";
        assert_ne!(moved, KEY);
        copy_password(&vault, KEY, moved).unwrap();
        assert_eq!(vault.get(moved).unwrap(), None);
        vault.set(KEY, "generated").unwrap();
        copy_password(&vault, KEY, moved).unwrap();
        assert_eq!((vault.get(KEY).unwrap().as_deref(), vault.get(moved).unwrap().as_deref()), (Some("generated"), Some("generated")));
        vault.set(moved, "newer").unwrap();
        copy_password(&vault, KEY, moved).unwrap();
        assert_eq!(vault.get(moved).unwrap().as_deref(), Some("newer"));
    }

    #[test]
    fn old_profiles_are_converted_with_one_generated_password_saved_first() {
        let vault = MemoryVault::default();
        let sent = std::cell::RefCell::new(Vec::new());
        let post = |path: &str, body: serde_json::Value| -> Result<serde_json::Value, String> {
            if path.ends_with("/plan") {
                return Ok(serde_json::json!({ "state": "register", "serverKey": KEY }));
            }
            let password = body["password"].as_str().unwrap().to_string();
            assert_eq!(vault.get(KEY).unwrap().as_deref(), Some(password.as_str()), "saved before the server hears it");
            assert_eq!(body["serverKey"], KEY);
            sent.borrow_mut().push(password);
            Ok(serde_json::json!({ "state": "blocked", "retry": true }))
        };
        convert_old_profiles_with(&vault, &post).unwrap();
        let reply = convert_old_profiles_with(&vault, &post).unwrap();
        assert!(sent.borrow()[0].len() == 64 && sent.borrow()[0] == sent.borrow()[1], "a retry uses the same password");
        assert!(!reply.to_string().contains(&sent.borrow()[0]));

        let taken = |path: &str, _: serde_json::Value| -> Result<serde_json::Value, String> {
            Ok(if path.ends_with("/plan") { serde_json::json!({ "state": "register", "serverKey": KEY }) }
                else { serde_json::json!({ "state": "blocked", "code": "duplicate" }) })
        };
        convert_old_profiles_with(&vault, &taken).unwrap();
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some(sent.borrow()[0].as_str()), "an older password is never erased");
        let fresh = MemoryVault::default();
        convert_old_profiles_with(&fresh, &taken).unwrap();
        assert_eq!(fresh.get(KEY).unwrap(), None, "a password the server never accepted is not kept");

        let empty = MemoryVault::default();
        let none = |path: &str, _: serde_json::Value| -> Result<serde_json::Value, String> {
            if path.ends_with("/plan") { Ok(serde_json::json!({ "state": "none" })) } else { Err("not asked for".to_string()) }
        };
        assert_eq!(convert_old_profiles_with(&empty, &none).unwrap()["state"], "none");
        assert_eq!(empty.get(KEY).unwrap(), None);
    }

    #[test]
    fn vault_round_trip_and_key_validation() {
        let vault = MemoryVault::default();
        assert!(vault.set("../evil", "x").is_err());
        assert!(vault.get("short").is_err());
        vault.set(KEY, "fake-1").unwrap();
        vault.set(KEY, "fake-2").unwrap();
        assert_eq!(vault.get(KEY).unwrap().as_deref(), Some("fake-2"));
        vault.delete(KEY).unwrap();
        vault.delete(KEY).unwrap(); // forgetting twice is fine
        assert_eq!(vault.get(KEY).unwrap(), None);
    }
}
