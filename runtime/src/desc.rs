//! What a container knows about the values it holds.
//!
//! The compiled code knows every value's type, but a list (and later a map
//! or a set) is handled here, for values of any type. So each container
//! keeps a pointer to a [`Desc`] of its items, a constant the compiler
//! writes once per type (`@desc.N` in the IR): their size, and functions
//! that retain, release, compare and write one. Each function takes the
//! address of a value (a slot), never the value itself, so one signature
//! serves an int, a text, a tuple or a struct alike.

use crate::builder::Builder;

/// A type's size and what can be done with a value of it.
#[repr(C)]
pub struct Desc {
    /// The bytes a value takes, which is also how far apart a list's items
    /// are.
    pub size: i64,
    /// Takes another reference to whatever the value holds (nothing for an
    /// int).
    pub retain: unsafe extern "C" fn(*mut u8),
    /// Gives up the references the value holds.
    pub release: unsafe extern "C" fn(*mut u8),
    /// Whether two values are equal, as `==` says.
    pub equal: unsafe extern "C" fn(*const u8, *const u8) -> bool,
    /// The order of two values, as `<` and `sort` say: -1, 0 or 1.
    pub compare: unsafe extern "C" fn(*const u8, *const u8) -> i64,
    /// Writes the value as it shows inside a list (texts quoted).
    pub write: unsafe extern "C" fn(*mut Builder, *const u8),
    /// With `freeze` false, writes a copy of the value at the second
    /// address to the first, for another task; with `freeze` true, makes
    /// the value a constant in place (see the tasks module).
    pub share: unsafe extern "C" fn(*mut u8, *const u8, bool),
}

impl Desc {
    /// The bytes a value takes.
    pub(crate) fn size(&self) -> usize {
        self.size as usize
    }
}
