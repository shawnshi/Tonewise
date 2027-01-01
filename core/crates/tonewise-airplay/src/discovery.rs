// Pure-Rust mDNS discovery for AirPlay 2 receivers (_airplay._tcp / _raop._tcp).

use mdns_sd::{ServiceDaemon, ServiceEvent};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::net::{IpAddr, Ipv4Addr};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};
use std::thread::{self, JoinHandle};
use std::time::Duration;

const AIRPLAY_SERVICE_TYPE: &str = "_airplay._tcp.local.";
const RAOP_SERVICE_TYPE: &str = "_raop._tcp.local.";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AirPlayDevice {
    pub id: String,
    pub name: String,
    pub host: String,
    pub port: u16,
    pub model: Option<String>,
    pub firmware: Option<String>,
    pub srcvers: Option<String>,
    pub features: Option<String>,
    pub supports_alac: bool,
    pub is_manual: bool,
}

#[derive(Debug, Default)]
struct RegistryInner {
    by_id: HashMap<String, AirPlayDevice>,
    airplay_fullname_to_id: HashMap<String, String>,
    raop_fullname_to_id: HashMap<String, String>,
}

pub struct AirPlayDiscovery {
    daemon: Option<ServiceDaemon>,
    stop: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
    registry: Arc<Mutex<RegistryInner>>,
    generation: Arc<AtomicU64>,
}

impl AirPlayDiscovery {
    pub fn start() -> Result<Self, String> {
        let daemon =
            ServiceDaemon::new().map_err(|e| format!("failed to start mDNS daemon: {e}"))?;
        let airplay_rx = daemon
            .browse(AIRPLAY_SERVICE_TYPE)
            .map_err(|e| format!("failed to browse {AIRPLAY_SERVICE_TYPE}: {e}"))?;
        let raop_rx = daemon
            .browse(RAOP_SERVICE_TYPE)
            .map_err(|e| format!("failed to browse {RAOP_SERVICE_TYPE}: {e}"))?;

        let stop = Arc::new(AtomicBool::new(false));
        let stop_bg = Arc::clone(&stop);
        let registry = Arc::new(Mutex::new(RegistryInner::default()));
        let reg_bg = Arc::clone(&registry);
        let generation = Arc::new(AtomicU64::new(1));
        let gen_bg = Arc::clone(&generation);

        let thread = thread::Builder::new()
            .name("tonewise-airplay-mdns".to_string())
            .spawn(move || {
                while !stop_bg.load(Ordering::Acquire) {
                    let mut handled = false;
                    while let Ok(ev) = airplay_rx.try_recv() {
                        handled = true;
                        handle_airplay_event(ev, &reg_bg, &gen_bg);
                    }
                    while let Ok(ev) = raop_rx.try_recv() {
                        handled = true;
                        handle_raop_event(ev, &reg_bg, &gen_bg);
                    }
                    if !handled {
                        thread::sleep(Duration::from_millis(120));
                    }
                }
            })
            .map_err(|e| format!("failed to spawn mDNS thread: {e}"))?;

        Ok(Self {
            daemon: Some(daemon),
            stop,
            thread: Some(thread),
            registry,
            generation,
        })
    }

    pub fn generation(&self) -> u64 {
        self.generation.load(Ordering::Acquire)
    }

    pub fn snapshot(&self) -> Vec<AirPlayDevice> {
        let guard = self.registry.lock().unwrap_or_else(|e| e.into_inner());
        let mut list: Vec<AirPlayDevice> = guard.by_id.values().cloned().collect();
        list.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
        list
    }

    pub fn resolve(&self, id: &str) -> Option<AirPlayDevice> {
        let guard = self.registry.lock().unwrap_or_else(|e| e.into_inner());
        guard.by_id.get(id).cloned()
    }

    pub fn add_manual(&self, name: String, host: String, port: u16) -> AirPlayDevice {
        let id = format!("manual:{host}:{port}");
        let dev = AirPlayDevice {
            id: id.clone(),
            name,
            host,
            port,
            model: None,
            firmware: None,
            srcvers: None,
            features: None,
            supports_alac: true,
            is_manual: true,
        };
        let mut guard = self.registry.lock().unwrap_or_else(|e| e.into_inner());
        guard.by_id.insert(id, dev.clone());
        self.generation.fetch_add(1, Ordering::Release);
        dev
    }

    pub fn stop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(d) = self.daemon.take() {
            let _ = d.shutdown();
        }
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

impl Drop for AirPlayDiscovery {
    fn drop(&mut self) {
        self.stop();
    }
}

fn pick_preferred_ipv4(addrs: &std::collections::HashSet<IpAddr>) -> Option<String> {
    let mut ipv4s: Vec<Ipv4Addr> = addrs
        .iter()
        .filter_map(|a| match a {
            IpAddr::V4(v4) if !v4.is_loopback() && !v4.is_link_local() => Some(*v4),
            _ => None,
        })
        .collect();
    ipv4s.sort();
    ipv4s.first().map(|ip| ip.to_string())
}

fn normalize_device_id(raw: &str) -> String {
    raw.trim()
        .to_ascii_uppercase()
        .replace('-', ":")
}

fn extract_instance_name(fullname: &str, suffix: &str) -> String {
    let stripped = fullname
        .strip_suffix(suffix)
        .unwrap_or(fullname)
        .trim_end_matches('.');
    // Strip leading "<MAC>@" prefix on _raop._tcp names.
    if let Some((_, rest)) = stripped.split_once('@') {
        rest.to_string()
    } else {
        stripped.to_string()
    }
}

fn txt_value(info: &mdns_sd::ServiceInfo, key: &str) -> Option<String> {
    info.get_property_val_str(key).map(|s| s.to_string())
}

fn handle_airplay_event(
    ev: ServiceEvent,
    registry: &Arc<Mutex<RegistryInner>>,
    generation: &Arc<AtomicU64>,
) {
    match ev {
        ServiceEvent::ServiceResolved(info) => {
            let Some(host) = pick_preferred_ipv4(info.get_addresses()) else {
                return;
            };
            let fullname = info.get_fullname().to_string();
            let name = extract_instance_name(&fullname, AIRPLAY_SERVICE_TYPE);
            let raw_id = txt_value(&info, "deviceid")
                .or_else(|| txt_value(&info, "pi"))
                .unwrap_or_else(|| format!("{host}:{}", info.get_port()));
            let id = normalize_device_id(&raw_id);
            let port = info.get_port();
            let model = txt_value(&info, "model");
            let firmware = txt_value(&info, "fv");
            let srcvers = txt_value(&info, "srcvers");
            let features = txt_value(&info, "features");

            let mut guard = registry.lock().unwrap_or_else(|e| e.into_inner());
            let prev = guard.by_id.get(&id).cloned();
            let dev = AirPlayDevice {
                id: id.clone(),
                name: if name.is_empty() {
                    prev.as_ref().map(|p| p.name.clone()).unwrap_or_else(|| host.clone())
                } else {
                    name
                },
                host,
                port,
                model: model.or_else(|| prev.as_ref().and_then(|p| p.model.clone())),
                firmware: firmware.or_else(|| prev.as_ref().and_then(|p| p.firmware.clone())),
                srcvers: srcvers.or_else(|| prev.as_ref().and_then(|p| p.srcvers.clone())),
                features: features.or_else(|| prev.as_ref().and_then(|p| p.features.clone())),
                supports_alac: prev.as_ref().map(|p| p.supports_alac).unwrap_or(true),
                is_manual: false,
            };
            guard.airplay_fullname_to_id.insert(fullname, id.clone());
            guard.by_id.insert(id, dev);
            generation.fetch_add(1, Ordering::Release);
        }
        ServiceEvent::ServiceRemoved(_, fullname) => {
            let mut guard = registry.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(id) = guard.airplay_fullname_to_id.remove(&fullname) {
                if let Some(dev) = guard.by_id.get(&id) {
                    if !dev.is_manual {
                        guard.by_id.remove(&id);
                        generation.fetch_add(1, Ordering::Release);
                    }
                }
            }
        }
        _ => {}
    }
}

fn handle_raop_event(
    ev: ServiceEvent,
    registry: &Arc<Mutex<RegistryInner>>,
    generation: &Arc<AtomicU64>,
) {
    if let ServiceEvent::ServiceResolved(info) = ev {
        let fullname = info.get_fullname().to_string();
        let stripped = fullname
            .strip_suffix(RAOP_SERVICE_TYPE)
            .unwrap_or(&fullname)
            .trim_end_matches('.');
        let id_from_mac = stripped.split_once('@').map(|(mac, _)| {
            if mac.len() == 12 && mac.chars().all(|c| c.is_ascii_hexdigit()) {
                let pairs: Vec<&str> = (0..12).step_by(2).map(|i| &mac[i..i + 2]).collect();
                pairs.join(":").to_ascii_uppercase()
            } else {
                normalize_device_id(mac)
            }
        });
        let Some(id) = id_from_mac else {
            return;
        };
        let cn = txt_value(&info, "cn").unwrap_or_default();
        let supports_alac = cn.is_empty() || cn.split(',').any(|tok| tok.trim() == "1");
        let firmware = txt_value(&info, "fv");

        let mut guard = registry.lock().unwrap_or_else(|e| e.into_inner());
        guard.raop_fullname_to_id.insert(fullname, id.clone());
        if let Some(existing) = guard.by_id.get_mut(&id) {
            let changed = existing.supports_alac != supports_alac
                || (existing.firmware.is_none() && firmware.is_some());
            existing.supports_alac = supports_alac;
            if existing.firmware.is_none() {
                existing.firmware = firmware;
            }
            if changed {
                generation.fetch_add(1, Ordering::Release);
            }
        }
    }
}

static GLOBAL_DISCOVERY: OnceLock<Mutex<Option<AirPlayDiscovery>>> = OnceLock::new();

fn global_slot() -> &'static Mutex<Option<AirPlayDiscovery>> {
    GLOBAL_DISCOVERY.get_or_init(|| Mutex::new(None))
}

pub fn start_global_discovery() -> Result<(), String> {
    let mut guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    if guard.is_some() {
        return Ok(());
    }
    let disc = AirPlayDiscovery::start()?;
    *guard = Some(disc);
    Ok(())
}

pub fn stop_global_discovery() {
    let mut guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(mut disc) = guard.take() {
        disc.stop();
    }
}

pub fn global_discovery_generation() -> u64 {
    let guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    guard.as_ref().map(|d| d.generation()).unwrap_or(0)
}

pub fn list_global_devices() -> Vec<AirPlayDevice> {
    let guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    guard.as_ref().map(|d| d.snapshot()).unwrap_or_default()
}

pub fn resolve_global_device(id: &str) -> Option<AirPlayDevice> {
    let guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    guard.as_ref().and_then(|d| d.resolve(id))
}

pub fn add_global_manual_device(name: String, host: String, port: u16) -> Result<AirPlayDevice, String> {
    start_global_discovery()?;
    let guard = global_slot().lock().unwrap_or_else(|e| e.into_inner());
    guard
        .as_ref()
        .map(|d| d.add_manual(name, host, port))
        .ok_or_else(|| "discovery not running".to_string())
}

/// Finds the local IPv4 address used to reach `target_ip` without sending network traffic.
pub fn local_ipv4_for_target(target_ip: IpAddr) -> Option<Ipv4Addr> {
    let sock = std::net::UdpSocket::bind("0.0.0.0:0").ok()?;
    sock.connect((target_ip, 7000)).ok()?;
    match sock.local_addr().ok()?.ip() {
        IpAddr::V4(ip) => Some(ip),
        IpAddr::V6(_) => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn extract_instance_name_handles_airplay_and_raop() {
        assert_eq!(
            extract_instance_name("Xiaomi Sound-2980._airplay._tcp.local.", AIRPLAY_SERVICE_TYPE),
            "Xiaomi Sound-2980"
        );
        assert_eq!(
            extract_instance_name("5E02142A6A02@Xiaomi Sound-2980._raop._tcp.local.", RAOP_SERVICE_TYPE),
            "Xiaomi Sound-2980"
        );
    }

    #[test]
    fn normalize_device_id_uppercases_and_normalizes_separators() {
        assert_eq!(normalize_device_id("5e-02-14-2a-6a-02"), "5E:02:14:2A:6A:02");
    }
}
