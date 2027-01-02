//! Where a read goes on behind a search for its start, and what comes out first.

use super::Gap;
use super::files_error::FilesError;
use super::resume::Side;
use super::search::Place;
use crate::event::position::EventPosition;

#[derive(Default)]
pub(super) struct Begun<'f> {
    /// For a probable match. It names the first event that comes out, and so waits until that is there, or none is.
    pub(super) unproven: Option<Gap>,
    pub(super) gap: Option<Gap>,
    /// The event behind which the read goes on: that of a checkpoint or of an offset. The next one is compared with it. The program needn't have had it.
    pub(super) reference: Option<EventPosition>,
    /// The first event that comes out, in its open file, or the place behind the last one of its block. `None` if the read goes on with the next file of the list.
    pub(super) place: Option<Place<'f>>,
    /// The read ends with this.
    pub(super) error: Option<FilesError>,
}

impl<'f> Begun<'f> {
    /// With this event, which is still to be judged in full.
    pub(super) fn at(place: Place<'f>) -> Self {
        Self {
            place: Some(place),
            ..Self::default()
        }
    }

    /// Behind this event.
    pub(super) fn after(mut place: Place<'f>) -> Result<Self, FilesError> {
        let reference = place
            .event()
            .map(|event| EventPosition::of(event).map_err(|fault| place.unusable(event, fault)));
        let reference = reference.transpose()?;
        place.goes_behind();
        Ok(Self {
            reference,
            ..Self::at(place)
        })
    }

    pub(super) fn on(side: Side, place: Place<'f>) -> Result<Self, FilesError> {
        match side {
            Side::After { .. } => Self::after(place),
            Side::At => Ok(Self::at(place)),
        }
    }

    pub(super) fn failed(error: FilesError) -> Self {
        Self {
            error: Some(error),
            ..Self::default()
        }
    }
}
