//! Tells the names of one partition's files from all others.

use std::cmp::Ordering;
use std::collections::TryReserveError;
use std::fmt::Write as _;

use super::format::{Field, NameFormat, Part};
use super::machine::{BehindSecond, Ending, Machine};

/// What a name in a listing is for a partition.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum NameKind<'n> {
    /// That of a file of the partition.
    File(FileName<'n>),
    /// It almost fits, so the reader passes it over and warns.
    AlmostFits,
    /// Any other name, which is passed over without a word.
    Other,
}

/// The name of a file of a partition.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct FileName<'n> {
    pub(super) name: &'n str,
    /// The date and time in it as one number, from the year down to the second.
    time: u64,
    /// The `_` and the number of a further file of that second, or nothing.
    ending: &'n str,
}

/// The place of a file among those of its partition: by the date and time, and within a second by the number, where a file without one is the first.
///
/// Two files have the same place only if they have the same name, and [`PartitionNames::name_of`] gives that name. It says nothing about files of another partition, or
/// in another format of names, though such places can be compared too.
///
/// A list can have ten million files, so this is small, and has memory of its own only for a number that no file of Capture's has.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) struct FileOrder {
    time: u64,
    further: Further,
}

/// Which file of its second it is. The order of the two cases counts.
#[derive(Debug, Clone, PartialEq, Eq, PartialOrd, Ord)]
enum Further {
    /// 0 stands for the first one, whose name has no number: none has a 0 there.
    Number(u64),
    /// The digits of a number that is greater than each of those.
    Long(LongNumber),
}

/// It has no leading zero, so a longer one is greater.
#[derive(Debug, Clone, PartialEq, Eq)]
struct LongNumber(Box<str>);

impl Ord for LongNumber {
    fn cmp(&self, other: &Self) -> Ordering {
        (self.0.len(), &self.0).cmp(&(other.0.len(), &other.0))
    }
}

impl PartialOrd for LongNumber {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

#[cfg(all(test, feature = "storage"))]
impl FileOrder {
    /// That of the first file of a second, counted from anywhere.
    pub(crate) fn of_a_second(second: u64) -> Self {
        Self {
            time: second,
            further: Further::Number(0),
        }
    }

    pub(crate) fn second(&self) -> u64 {
        self.time
    }
}

impl FileOrder {
    /// # Errors
    ///
    /// There is no memory for a very long number.
    pub(crate) fn of(name: FileName<'_>) -> Result<Self, TryReserveError> {
        let digits = name.ending.strip_prefix('_').unwrap_or("0");
        let further = if let Ok(number) = digits.parse() {
            Further::Number(number)
        } else {
            let mut copy = String::new();
            copy.try_reserve_exact(digits.len())?;
            copy.push_str(digits);
            Further::Long(LongNumber(copy.into_boxed_str()))
        };
        Ok(Self {
            time: name.time,
            further,
        })
    }
}

#[cfg(feature = "storage")]
impl FileName<'_> {
    /// How many digits the number behind the time has. 0 if there is none.
    pub(crate) fn digits(&self) -> usize {
        self.ending.strip_prefix('_').map_or(0, str::len)
    }
}

/// The names of one partition.
pub(crate) struct PartitionNames {
    format: NameFormat,
    partition: String,
    /// The names of all partitions of this hub.
    hubs: Machine,
    /// The names of this partition if a number stood behind the second.
    behind_second: Machine,
    /// The names of all sources of the namespace.
    any: Machine,
}

impl PartitionNames {
    /// For a partition, by its number without a leading zero.
    pub(crate) fn new(format: NameFormat, partition: &str) -> Self {
        let hub = Some(format.hub());
        let nothing = BehindSecond::Nothing;
        Self {
            hubs: Machine::new(&format, hub, None, nothing, Ending::Number),
            behind_second: Machine::new(
                &format,
                hub,
                Some(partition),
                BehindSecond::Digits,
                Ending::Number,
            ),
            any: Machine::new(&format, None, None, nothing, Ending::Number),
            partition: partition.to_owned(),
            format,
        }
    }

    pub(crate) fn judge<'n>(&self, name: &'n str) -> NameKind<'n> {
        let begun = self.begin(name);
        if let Some(without) = name.strip_suffix(".avro") {
            // What the whole name has behind the format has to end with `.avro`, too.
            if let Some((rest, time)) = begun
                && let Some(ending) = rest.strip_suffix(".avro")
                && is_number_or_nothing(ending)
            {
                return NameKind::File(FileName { name, time, ending });
            }
            if self.hubs.fits(without) {
                return NameKind::Other;
            }
            if self.behind_second.fits(without) {
                return NameKind::AlmostFits;
            }
            if self.any.fits(without) {
                return NameKind::Other;
            }
        }
        match begun {
            Some((rest, _)) if !self.can_go_on(rest) => NameKind::AlmostFits,
            _ => NameKind::Other,
        }
    }

    /// The name of the file with this place, byte for byte as it was listed. The place has to come from a name that these names have judged.
    ///
    /// The fields can stand in any order, and their numbers need not make a date.
    ///
    /// # Errors
    ///
    /// There is no memory for it.
    pub(crate) fn name_of(&self, place: &FileOrder) -> Result<String, TryReserveError> {
        let mut name = String::new();
        for part in self.format.parts() {
            match part {
                Part::Text(text) => adds(&mut name, text)?,
                Part::Field(Field::Namespace) => adds(&mut name, self.format.namespace())?,
                Part::Field(Field::EventHub) => adds(&mut name, self.format.hub())?,
                Part::Field(Field::PartitionId) => adds(&mut name, &self.partition)?,
                Part::Field(field) => {
                    let above = (place.time.checked_div(unit(*field))).unwrap_or_default();
                    // The year is the first field of the time, so nothing stands above it.
                    let value = if *field == Field::Year {
                        above
                    } else {
                        above % 100
                    };
                    adds_number(&mut name, value, field.digits())?;
                }
            }
        }
        match &place.further {
            Further::Number(0) => {}
            Further::Number(number) => {
                adds(&mut name, "_")?;
                adds_number(&mut name, *number, 1)?;
            }
            Further::Long(LongNumber(number)) => {
                adds(&mut name, "_")?;
                adds(&mut name, number)?;
            }
        }
        adds(&mut name, ".avro")?;
        Ok(name)
    }

    /// If the name begins with the format, filled in for this partition: what follows, and the date and time as one number, from the
    /// year down to the second.
    fn begin<'n>(&self, name: &'n str) -> Option<(&'n str, u64)> {
        let (mut rest, mut time) = (name, 0_u64);
        for part in self.format.parts() {
            rest = match part {
                Part::Text(text) => rest.strip_prefix(text.as_str())?,
                Part::Field(Field::Namespace) => rest.strip_prefix(self.format.namespace())?,
                Part::Field(Field::EventHub) => rest.strip_prefix(self.format.hub())?,
                Part::Field(Field::PartitionId) => rest.strip_prefix(self.partition.as_str())?,
                Part::Field(field) => {
                    let (digits, behind) = rest.split_at_checked(field.digits())?;
                    // A number can be parsed with a sign too.
                    if !digits.bytes().all(|byte| byte.is_ascii_digit()) {
                        return None;
                    }
                    let value: u64 = digits.parse().ok()?;
                    time = time.saturating_add(value.saturating_mul(unit(*field)));
                    behind
                }
            };
        }
        Some((rest, time))
    }

    /// Whether a name that goes on like this behind the format can be another source's, because the last field goes on. A format that
    /// ends with the hub is refused.
    fn can_go_on(&self, rest: &str) -> bool {
        let Some(next) = rest.bytes().next() else {
            return false;
        };
        match self.format.last() {
            Some(Field::Namespace) => next.is_ascii_alphanumeric() || next == b'-',
            // No number begins with 0 and goes on.
            Some(Field::PartitionId) => self.partition != "0" && next.is_ascii_digit(),
            _ => false,
        }
    }
}

fn adds(name: &mut String, text: &str) -> Result<(), TryReserveError> {
    name.try_reserve(text.len())?;
    name.push_str(text);
    Ok(())
}

/// With zeros in front, if it has fewer digits than `least`.
fn adds_number(name: &mut String, number: u64, least: usize) -> Result<(), TryReserveError> {
    /// No number has more.
    const MOST_DIGITS: usize = 20;

    name.try_reserve(MOST_DIGITS.max(least))?;
    let written = write!(name, "{number:0least$}");
    debug_assert!(written.is_ok(), "a text takes whatever comes");
    Ok(())
}

/// What a field counts in the date and time as one number, which has two digits for each field behind the year.
fn unit(field: Field) -> u64 {
    match field {
        Field::Year => 10_000_000_000,
        Field::Month => 100_000_000,
        Field::Day => 1_000_000,
        Field::Hour => 10_000,
        Field::Minute => 100,
        Field::Second => 1,
        Field::Namespace | Field::EventHub | Field::PartitionId => 0,
    }
}

/// Whether a further file of one second ends so: with `_` and a number from 1 on, without a leading zero.
fn is_number_or_nothing(ending: &str) -> bool {
    let Some(number) = ending.strip_prefix('_') else {
        return ending.is_empty();
    };
    !number.is_empty()
        && !number.starts_with('0')
        && number.bytes().all(|byte| byte.is_ascii_digit())
}
