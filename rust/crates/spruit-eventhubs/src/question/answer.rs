//! Reads the body of an answer with the status 200 (ITEM-26).

use super::xml::{Document, Part};
use super::{NotValid, PartitionQuestion, PartitionRange, id};
use crate::Timestamp;
use crate::event::time;

/// The most bytes that an answer can have. The one that Microsoft shows has about 1,200. Whoever answers in the hub's place can
/// send more (decision 0077).
pub(super) const MOST_BYTES: usize = 64 * 1024;

const ATOM: &str = "http://www.w3.org/2005/Atom";
const SERVICE_BUS: &str = "http://schemas.microsoft.com/netservices/2010/10/servicebus/connect";

/// What stands for "no event" in both numbers and in the offset.
const NO_NUMBER: i64 = -1;
const NO_OFFSET: &str = "-1";
/// 0001-01-01T00:00:00Z, in milliseconds since 1970: the time beside them.
const NO_TIME: i64 = -62_135_596_800_000;

/// Reads the answer to this question.
pub(crate) fn read(
    body: &[u8],
    question: &PartitionQuestion<'_>,
) -> Result<PartitionRange, NotValid> {
    if body.len() > MOST_BYTES {
        return Err(NotValid::TooLong);
    }
    let text = str::from_utf8(body).map_err(|_| NotValid::NotXml)?;
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    // XML takes each of the three forms of a line end for the same.
    let text = text.replace("\r\n", "\n").replace('\r', "\n");
    let values = Values::of(&mut Document::new(&text)?)?;
    let is_about_it = id::is_about(&values.id, question)
        && values.title.is_none_or(|title| title == question.partition);
    if !is_about_it {
        return Err(NotValid::AnotherPartition);
    }
    range(
        number(&values.oldest)?,
        number(&values.newest)?,
        values.offset,
        enqueued_time(&values.time)?,
    )
}

/// Puts the four together. They say that the partition never had an event, or they are those of an event.
fn range(oldest: i64, newest: i64, offset: String, time: i64) -> Result<PartitionRange, NotValid> {
    let nothing = [
        oldest == NO_NUMBER,
        newest == NO_NUMBER,
        offset == NO_OFFSET,
        time == NO_TIME,
    ];
    if nothing == [true; 4] {
        return Ok(PartitionRange::NeverHadAnEvent);
    }
    let is_an_event = nothing == [false; 4] && (0..=newest).contains(&oldest) && !offset.is_empty();
    if !is_an_event {
        return Err(NotValid::WrongValue);
    }
    Ok(PartitionRange::HadEvents {
        oldest,
        newest,
        offset,
        enqueued_time: Timestamp::new(time),
    })
}

/// A number in the digits 0 to 9, with a minus sign if it is negative.
fn number(text: &str) -> Result<i64, NotValid> {
    let digits = text.strip_prefix('-').unwrap_or(text);
    let number = text.parse().ok().filter(|number| {
        // The standard library takes a plus sign and `-0` too.
        digits.bytes().all(|digit| digit.is_ascii_digit())
            && (*number != 0 || digits.len() == text.len())
    });
    number.ok_or(NotValid::WrongValue)
}

/// A time such as `2026-12-17T09:00:42.294Z`, in milliseconds since 1970. It can have fewer digits behind the second, or more if
/// those are zeros.
fn enqueued_time(text: &str) -> Result<i64, NotValid> {
    let time = text.strip_suffix('Z').and_then(|time| {
        let (seconds, fraction) = match time.split_once('.') {
            Some((_, "")) => return None,
            Some((seconds, fraction)) => (seconds, fraction.trim_end_matches('0')),
            None => (time, ""),
        };
        // An event's own time always has seven digits there, of which the last four are zeros (EVENT-10). More than three that
        // count make a longer text, which is no such time.
        time::parse(&format!("{seconds}.{fraction:0<3}0000Z"))
    });
    time.ok_or(NotValid::WrongValue)
}

/// The six values of an answer, as they are written there.
#[derive(Debug)]
struct Values {
    id: String,
    title: Option<String>,
    oldest: String,
    newest: String,
    offset: String,
    time: String,
}

/// Where in the answer an open element is.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Place {
    Entry,
    Content,
    Description,
    /// One of the six, by its index in [`Found`].
    Value(Name),
    /// An element that Spruit passes over, or one inside of it.
    Other,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Name {
    Id,
    Title,
    Oldest,
    Newest,
    Offset,
    Time,
}

#[derive(Debug, Default)]
struct Found {
    has_content: bool,
    has_description: bool,
    id: Option<String>,
    title: Option<String>,
    oldest: Option<String>,
    newest: Option<String>,
    offset: Option<String>,
    time: Option<String>,
}

impl Values {
    fn of(document: &mut Document<'_>) -> Result<Self, NotValid> {
        let mut found = Found::default();
        let mut open: Vec<Place> = Vec::new();
        while let Some(part) = document.next()? {
            match part {
                Part::Opens { namespace, name } => {
                    let place = found.opens(open.last().copied(), namespace, name)?;
                    open.push(place);
                }
                Part::Closes => {
                    open.pop();
                }
                Part::Text(text) => {
                    if let Some(Place::Value(name)) = open.last() {
                        found.value(*name).get_or_insert_default().push_str(&text);
                    }
                }
            }
        }
        found.whole().ok_or(NotValid::NotInTheForm)
    }
}

impl Found {
    fn opens(
        &mut self,
        outer: Option<Place>,
        namespace: &str,
        name: &str,
    ) -> Result<Place, NotValid> {
        let place = match (outer, namespace, name) {
            (None, ATOM, "entry") => Place::Entry,
            (None, _, _) | (Some(Place::Value(_)), _, _) => return Err(NotValid::NotInTheForm),
            (Some(Place::Entry), ATOM, "id") => Place::Value(Name::Id),
            (Some(Place::Entry), ATOM, "title") => Place::Value(Name::Title),
            (Some(Place::Entry), ATOM, "content") => {
                once(&mut self.has_content)?;
                Place::Content
            }
            (Some(Place::Content), SERVICE_BUS, "PartitionDescription") => {
                once(&mut self.has_description)?;
                Place::Description
            }
            (Some(Place::Description), SERVICE_BUS, name) => match name {
                "BeginSequenceNumber" => Place::Value(Name::Oldest),
                "EndSequenceNumber" => Place::Value(Name::Newest),
                "LastEnqueuedOffset" => Place::Value(Name::Offset),
                "LastEnqueuedTimeUtc" => Place::Value(Name::Time),
                _ => Place::Other,
            },
            (Some(Place::Entry | Place::Content | Place::Description | Place::Other), _, _) => {
                Place::Other
            }
        };
        if let Place::Value(name) = place
            && self.value(name).replace(String::new()).is_some()
        {
            return Err(NotValid::NotInTheForm);
        }
        Ok(place)
    }

    fn value(&mut self, name: Name) -> &mut Option<String> {
        match name {
            Name::Id => &mut self.id,
            Name::Title => &mut self.title,
            Name::Oldest => &mut self.oldest,
            Name::Newest => &mut self.newest,
            Name::Offset => &mut self.offset,
            Name::Time => &mut self.time,
        }
    }

    /// `None` if one is missing. Only the title can be.
    fn whole(self) -> Option<Values> {
        Some(Values {
            id: self.id?,
            title: self.title,
            oldest: self.oldest?,
            newest: self.newest?,
            offset: self.offset?,
            time: self.time?,
        })
    }
}

/// Marks what has come, if it has not come before.
fn once(has_come: &mut bool) -> Result<(), NotValid> {
    if *has_come {
        return Err(NotValid::NotInTheForm);
    }
    *has_come = true;
    Ok(())
}
