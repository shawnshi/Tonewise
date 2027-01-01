// Native AirPlay 2 realtime lossless (ALAC 16-bit / 44.1 kHz) streaming crate for Tonewise.

pub mod crypto;
#[cfg(feature = "discovery")]
pub mod discovery;
pub mod ptp;
pub mod rtsp;
pub mod session;
pub mod srp;
pub mod tlv8;

#[cfg(feature = "discovery")]
pub use discovery::{
    AirPlayDevice, AirPlayDiscovery, add_global_manual_device, global_discovery_generation,
    list_global_devices, resolve_global_device, start_global_discovery, stop_global_discovery,
};
pub use session::{
    AirPlaySession, AirPlaySessionConfig, AirPlayStatus, FRAMES_PER_PACKET, WIRE_CHANNELS,
    WIRE_SAMPLE_RATE, local_ipv4_for_target,
};
