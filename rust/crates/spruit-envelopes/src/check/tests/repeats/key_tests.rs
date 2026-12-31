//! The secret key: where it comes from, and that neither it nor a hash leaves the check.

use std::error::Error;
use std::fmt::{Debug, Display};

use super::{
    Check, DeliveredEvents, Dropped, EventCheck, KeyedHash, Parts, another_key,
    check_with_room_for, give, name, plain, shared_key,
};
use crate::check::repeats::content::Content;
use crate::check::repeats::keyed_hash::EventHash;
use crate::check::repeats::places::Places;

/// What the list keeps of one event, and the homes of its two places, with this key.
fn kept_with(
    source: impl FnOnce(&mut [u8]) -> Result<(), getrandom::Error>,
) -> ([u8; 16], [u16; 2]) {
    let mut list = DeliveredEvents::new(KeyedHash::draw(source).unwrap(), 1);
    Parts::default().with(false, Dropped::Nothing, |content| {
        list.take(name(1), 1, content)
    });
    let homes = list.tables().map(|table| table.entries()[0].0);
    (list.in_order()[0].2, homes)
}

#[test]
fn without_random_bits_there_is_no_check() {
    let source = |_: &mut [u8]| Err(getrandom::Error::UNSUPPORTED);
    let Err(error) = EventCheck::with(Check::new(), 1, source) else {
        panic!("there is a check without a key");
    };
    assert_eq!(
        error.to_string(),
        "the system gave no random bits, which the check for repeated events needs"
    );
    assert!(error.source().unwrap().is::<getrandom::Error>());
}

/// Even a source that wrote a part of a key before it failed.
#[test]
fn the_error_has_nothing_of_a_key() {
    let source = |bytes: &mut [u8]| {
        bytes.fill(0xa7);
        Err(getrandom::Error::UNSUPPORTED)
    };
    let error = EventCheck::with(Check::new(), 1, source).err().unwrap();
    let inside = getrandom::Error::UNSUPPORTED;
    assert_eq!(format!("{error:?}"), format!("NoRandomBits({inside:?})"));
}

#[test]
fn the_source_is_asked_once_for_32_bytes() {
    let mut lengths = Vec::new();
    let source = |bytes: &mut [u8]| {
        lengths.push(bytes.len());
        Ok(())
    };
    EventCheck::with(Check::new(), 1, source).unwrap();
    assert_eq!(lengths, [32]);
}

/// A table whose homes don't change with the key could be made slow by a stranger.
#[test]
fn the_hash_and_the_homes_in_both_tables_depend_on_the_key() {
    let (hash, homes) = kept_with(shared_key);
    let (another_hash, another_homes) = kept_with(another_key);
    assert_ne!(hash, another_hash);
    assert_ne!(homes[0], another_homes[0]);
    assert_ne!(homes[1], another_homes[1]);
}

/// Each byte of the key counts.
#[test]
fn another_byte_anywhere_in_the_key_gives_another_hash() {
    let (hash, _) = kept_with(shared_key);
    for changed in 0..32 {
        let source = |bytes: &mut [u8]| {
            shared_key(bytes)?;
            bytes[changed] ^= 1;
            Ok(())
        };
        assert_ne!(kept_with(source).0, hash, "{changed}");
    }
}

/// Two checks from the system's source differ, as they would not with a fixed key.
#[test]
fn each_check_draws_a_key_of_its_own() {
    let hash = || {
        let mut check = EventCheck::new().unwrap();
        give(
            &mut check,
            &plain(1, 1, 0),
            &Parts::default(),
            Dropped::Nothing,
        );
        check.delivered().in_order()[0].2
    };
    assert_ne!(hash(), hash());
}

/// All that can be printed of a check. The rest is said by the two dots.
#[test]
fn the_debug_view_has_the_counts_alone() {
    let mut check = check_with_room_for(4);
    give(
        &mut check,
        &plain(1, 1, 0),
        &Parts::default(),
        Dropped::Nothing,
    );
    let counts = check.counts();
    assert_eq!(
        format!("{check:?}"),
        format!("EventCheck {{ counts: {counts:?}, .. }}")
    );
}

/// Is there for every type once, and once more for a type that can be printed. So a call that doesn't say which one compiles only if the type
/// can't be printed.
trait NeverPrinted<Marker> {
    fn is_never_printed() {}
}

struct AsDebug;
struct AsText;

impl<T: ?Sized> NeverPrinted<()> for T {}
impl<T: ?Sized + Debug> NeverPrinted<AsDebug> for T {}
impl<T: ?Sized + Display> NeverPrinted<AsText> for T {}

/// This test fails by not compiling.
#[test]
fn what_holds_a_secret_or_a_content_cannot_be_printed() {
    <KeyedHash as NeverPrinted<_>>::is_never_printed();
    <EventHash as NeverPrinted<_>>::is_never_printed();
    <DeliveredEvents as NeverPrinted<_>>::is_never_printed();
    <Places as NeverPrinted<_>>::is_never_printed();
    <Content<'_> as NeverPrinted<_>>::is_never_printed();
}
