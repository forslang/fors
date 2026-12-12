//! The time zone database Fors carries with it (`tzdata.bin`, made by
//! `tools/tzdata/build.py`), for std.time.zones: a zone's TZif bytes by
//! IANA name, the names, the release, and the machine's own zone where the
//! operating system names it in its own way (Windows) or the page does
//! (WebAssembly). std.time.zones reads the system's /usr/share/zoneinfo
//! first and parses the TZif data itself, in Fors; this is the copy for
//! where the system has none. The data is only linked into a program that
//! calls one of these functions.

use std::collections::HashMap;
use std::sync::OnceLock;

use crate::desc::Desc;
use crate::list::{self, List};
use crate::text::{self, Text};

static DATA: &[u8] = include_bytes!("../tzdata.bin");

struct Database {
    version: &'static str,
    zones: Vec<(&'static str, &'static [u8])>,
    by_name: HashMap<&'static str, &'static [u8]>,
    #[cfg_attr(not(windows), allow(dead_code))]
    windows: HashMap<&'static str, &'static str>,
}

fn database() -> &'static Database {
    static DATABASE: OnceLock<Database> = OnceLock::new();
    DATABASE.get_or_init(|| read(DATA))
}

/// Reads the file's layout (see build.py), which the build made, so a
/// mistake in it is a bug, not an input to report.
fn read(data: &'static [u8]) -> Database {
    assert!(
        data.starts_with(b"FTZ1"),
        "tzdata.bin isn't a Fors time zone database"
    );
    let mut at = 4;
    let u16 = |at: &mut usize| {
        let value = u16::from_le_bytes([data[*at], data[*at + 1]]) as usize;
        *at += 2;
        value
    };
    let u32 = |at: &mut usize| {
        let value = u32::from_le_bytes(data[*at..*at + 4].try_into().unwrap()) as usize;
        *at += 4;
        value
    };
    let text = |at: &mut usize| {
        let length = u16(at);
        let value = std::str::from_utf8(&data[*at..*at + length]).unwrap();
        *at += length;
        value
    };
    let version = text(&mut at);
    let count = u32(&mut at);
    let mut places = Vec::with_capacity(count);
    for _ in 0..count {
        let name = text(&mut at);
        let offset = u32(&mut at);
        let length = u32(&mut at);
        places.push((name, offset, length));
    }

    let mut windows = HashMap::new();
    for _ in 0..u32(&mut at) {
        let id = text(&mut at);
        let iana = text(&mut at);
        windows.insert(id, iana);
    }

    let length = u32(&mut at);
    let zones_data = &data[at..at + length];
    let zones: Vec<_> = places
        .into_iter()
        .map(|(name, offset, length)| (name, &zones_data[offset..offset + length]))
        .collect();
    let by_name = zones.iter().copied().collect();
    Database {
        version,
        zones,
        by_name,
        windows,
    }
}

/// `tz_embedded`: the TZif bytes of the zone of this name, or null.
///
/// # Safety
///
/// `name` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tz_embedded(name: *const Text) -> *mut Text {
    // SAFETY: the caller guarantees a live text
    let name = unsafe { crate::system::string(name) };
    database()
        .by_name
        .get(name)
        .map_or(std::ptr::null_mut(), |data| text::make(data))
}

/// `tz_embedded_names`: every name the database knows, in text order.
///
/// # Safety
///
/// `desc` must describe texts.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_tz_embedded_names(desc: *const Desc) -> *mut List {
    let made: Vec<*mut Text> = database()
        .zones
        .iter()
        .map(|(name, _)| text::make(name.as_bytes()))
        .collect();
    // SAFETY: the descriptor is of texts
    unsafe { list::from_values(desc, &made) }
}

/// `tz_embedded_version`: the tz database's release, such as "2026f".
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tz_embedded_version() -> *mut Text {
    text::make(database().version.as_bytes())
}

/// `tz_host_zone`: the IANA name of the machine's zone where the system
/// names it in its own way: on Windows its zone id (from
/// GetDynamicTimeZoneInformation) mapped through CLDR's table, on
/// WebAssembly the page's (Intl). Null elsewhere, where std.time.zones
/// reads /etc/localtime itself, and when it can't be told.
#[unsafe(no_mangle)]
pub extern "C" fn fors_sys_tz_host_zone() -> *mut Text {
    host_zone().map_or(std::ptr::null_mut(), |name| text::make(name.as_bytes()))
}

#[cfg(windows)]
fn host_zone() -> Option<String> {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetDynamicTimeZoneInformation(information: *mut u32) -> u32;
    }

    // DYNAMIC_TIME_ZONE_INFORMATION: 432 bytes, its TimeZoneKeyName (128
    // UTF-16 units) at byte 172
    let mut information = [0u32; 108];
    // SAFETY: the buffer is as large as the structure and aligned for it
    if unsafe { GetDynamicTimeZoneInformation(information.as_mut_ptr()) } == u32::MAX {
        return None;
    }

    // SAFETY: the buffer's bytes, read as UTF-16 units from the key name's place
    let units: &[u16] = unsafe {
        std::slice::from_raw_parts(
            (information.as_ptr() as *const u8).add(172) as *const u16,
            128,
        )
    };
    let length = units
        .iter()
        .position(|&unit| unit == 0)
        .unwrap_or(units.len());
    let id = String::from_utf16(&units[..length]).ok()?;
    database()
        .windows
        .get(id.as_str())
        .map(|name| name.to_string())
}

#[cfg(target_family = "wasm")]
fn host_zone() -> Option<String> {
    crate::js::time_zone()
}

#[cfg(not(any(windows, target_family = "wasm")))]
fn host_zone() -> Option<String> {
    None
}

/// `link_target`: what a symbolic link points to, as written in it, or
/// null when the path isn't a link.
///
/// # Safety
///
/// `path` must point to a live text.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn fors_sys_link_target(path: *const Text) -> *mut Text {
    #[cfg(target_family = "wasm")]
    {
        let _ = path;
        std::ptr::null_mut()
    }

    #[cfg(not(target_family = "wasm"))]
    {
        // SAFETY: the caller guarantees a live text
        let path = unsafe { crate::system::string(path) };
        match std::fs::read_link(path) {
            Ok(target) => target
                .to_str()
                .map_or(std::ptr::null_mut(), |target| text::make(target.as_bytes())),
            Err(_) => std::ptr::null_mut(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_database_reads() {
        let database = database();
        assert!(database.zones.len() > 500);
        let stockholm = database.by_name["Europe/Stockholm"];
        assert!(stockholm.starts_with(b"TZif"));
        assert!(database.zones.windows(2).all(|pair| pair[0].0 < pair[1].0));
        assert_eq!(database.windows["W. Europe Standard Time"], "Europe/Berlin");
    }
}
