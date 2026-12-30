//! The look for one application property, with its three answers.

use super::{Entry, NO_LIMIT};
use crate::capture::PropertyValue;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::{DroppedPlace, FoundProperty};

const ONE: PropertyValue<'_> = PropertyValue::Long(1);

fn event_with(system: &[Entry<'_>], own: &[Entry<'_>]) -> EventBatch {
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    super::add(batch.stored_mut(), 1, true, system, own);
    batch.resolve(&mut ReadState::default()).unwrap();
    batch
}

/// What the look for a name finds in the one event.
fn found<'b>(batch: &'b EventBatch, name: &str) -> FoundProperty<'b> {
    batch.events().next().unwrap().find_property(name)
}

#[test]
fn a_property_that_is_there_comes_with_its_value() {
    let batch = event_with(&[], &[("a", ONE), ("b", PropertyValue::String("text"))]);
    let text = FoundProperty::Present(PropertyValue::String("text"));
    assert_eq!(found(&batch, "b"), text);
}

#[test]
fn a_null_that_the_sender_gave_is_there() {
    let batch = event_with(&[], &[("a", PropertyValue::Null)]);
    let null = FoundProperty::Present(PropertyValue::Null);
    assert_eq!(found(&batch, "a"), null);
}

#[test]
fn a_property_of_an_event_that_lost_nothing_is_absent() {
    let batch = event_with(&[], &[("a", ONE)]);
    assert_eq!(found(&batch, "b"), FoundProperty::Absent);
}

#[test]
fn a_name_is_compared_exactly() {
    let batch = event_with(&[], &[("aa", ONE), ("bb", ONE), ("bb", ONE)]);
    for name in ["AA", "a", "aaa", "BB", "b", "bbb"] {
        assert_eq!(found(&batch, name), FoundProperty::Absent, "{name}");
    }
}

/// The dropped annotation `a` precedes the dropped property `a`.
#[test]
fn each_property_whose_value_was_lost_is_dropped() {
    let own = [("a", ONE), ("a", ONE), ("b", ONE), ("b", ONE), ("c", ONE)];
    let batch = event_with(&[("a", ONE), ("a", ONE)], &own);
    assert_eq!(found(&batch, "a"), FoundProperty::Dropped);
    assert_eq!(found(&batch, "b"), FoundProperty::Dropped);
    assert_eq!(found(&batch, "c"), FoundProperty::Present(ONE));
}

/// The annotation with its name was lost too. The same entry must match both place and name.
#[test]
fn a_property_is_absent_though_another_was_lost() {
    let batch = event_with(&[("b", ONE), ("b", ONE)], &[("a", ONE), ("a", ONE)]);
    assert_eq!(found(&batch, "b"), FoundProperty::Absent);
}

#[test]
fn an_annotation_or_a_field_that_was_lost_is_no_property() {
    let system = [
        ("note", ONE),
        ("note", ONE),
        ("subject", ONE),
        ("subject", ONE),
    ];
    let batch = event_with(&system, &[]);
    assert_eq!(batch.events().next().unwrap().dropped().count(), 2);
    assert_eq!(found(&batch, "note"), FoundProperty::Absent);
    assert_eq!(found(&batch, "subject"), FoundProperty::Absent);
}

#[test]
fn an_annotation_that_is_there_is_no_property() {
    let batch = event_with(&[("note", ONE)], &[]);
    assert_eq!(found(&batch, "note"), FoundProperty::Absent);
}

/// An empty name is a name. The entry for names that could not be used has none.
#[test]
fn an_entry_without_a_key_fits_no_name() {
    let mut batch = EventBatch::new();
    batch.stored_mut().clear(NO_LIMIT);
    super::add(batch.stored_mut(), 1, true, &[], &[]);
    batch.resolve(&mut ReadState::default()).unwrap();
    batch.drop_unnamed(DroppedPlace::Property).unwrap();
    let event = batch.events().next().unwrap();
    assert_eq!(event.dropped().count(), 1);
    assert_eq!(event.find_property(""), FoundProperty::Absent);

    let batch = event_with(&[], &[("", ONE), ("", ONE)]);
    assert_eq!(found(&batch, ""), FoundProperty::Dropped);
}
