//! The way from the fuzzer's bytes to an event. The bytes are a list of changes to a sound event, since plain noise would hardly ever
//! get past the first missing field. Any bytes are a script. Where they end, the changes end too, and
//! a text is cut short. Within a change, each single byte that is missing counts as zero.

use crate::event::{CONTENT_TYPE, Event, FIELDS, PREFIXES, Value};
use crate::rules::{OWN, check_value};

/// The run of the sound event.
const RUN: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d852";

/// More changes than this only make a run slower.
const CHANGES: usize = 24;

/// The greatest number of the format.
const GREATEST: i128 = i64::MAX as i128;

/// The rest of the fuzzer's bytes.
pub struct Script<'i>(&'i [u8]);

impl<'i> Script<'i> {
    pub fn new(input: &'i [u8]) -> Self {
        Self(input)
    }

    pub fn byte(&mut self) -> u8 {
        self.0.split_off_first().copied().unwrap_or(0)
    }

    /// A number from 0 up to and without `limit`.
    pub fn below(&mut self, limit: usize) -> usize {
        usize::from(self.byte()) % limit
    }

    /// A place in something of `length` bytes, which isn't empty.
    pub fn place(&mut self, length: usize) -> usize {
        usize::from(u16::from_le_bytes([self.byte(), self.byte()])) % length
    }

    fn is_one_in(&mut self, count: usize) -> bool {
        self.below(count) == count - 1
    }

    fn take(&mut self) -> &'i [u8] {
        let length = usize::from(self.byte()).min(self.0.len());
        self.0.split_off(..length).unwrap_or_default()
    }

    fn text(&mut self) -> String {
        String::from_utf8_lossy(self.take()).into_owned()
    }

    fn value(&mut self) -> Value {
        match self.below(5) {
            0 | 1 => Value::Text(self.text()),
            2 | 3 => Value::Bytes(self.take().to_vec()),
            _ => Value::NotText,
        }
    }

    /// The name of a field under one of the prefixes.
    fn name(&mut self) -> String {
        let field = FIELDS[self.below(FIELDS.len())];
        format!("{}{field}", PREFIXES[self.below(PREFIXES.len())])
    }

    /// A name under which the event has a field, if it has one.
    fn name_in(&mut self, event: &Event) -> Option<String> {
        let names: Vec<_> = FIELDS
            .iter()
            .flat_map(|field| event.names_of(field))
            .collect();
        if names.is_empty() {
            return None;
        }
        Some(names[self.below(names.len())].clone())
    }

    /// A number inside or outside the format.
    fn number(&mut self) -> i128 {
        let small = i128::from(self.byte());
        match self.below(4) {
            0 => small,
            1 => GREATEST + 1 - small,
            2 => 10_i128.pow(18) + small,
            _ => i128::from(u64::from_le_bytes([(); 8].map(|()| self.byte()))),
        }
    }

    /// The event of the whole script.
    pub fn event(&mut self) -> Event {
        let mut event = self.sound_event();
        for _ in 0..CHANGES {
            if self.0.is_empty() {
                break;
            }
            self.change(&mut event);
        }
        event
    }

    /// An event with a right check value, one with none of Spruit's own fields or with the number alone, or an empty one.
    fn sound_event(&mut self) -> Event {
        let kind = self.below(8);
        if kind == 7 {
            return Event::default();
        }
        let prefix = PREFIXES[self.below(PREFIXES.len())];
        match kind {
            5 => event_with_the_number_alone(prefix),
            6 => other_cloud_event(prefix),
            _ => sound_event(prefix),
        }
    }

    fn change(&mut self, event: &mut Event) {
        match self.below(13) {
            0 => {
                let (name, value) = (self.name(), self.value());
                event.set(&name, value);
            }
            1 => {
                let name = self.name();
                event.remove(&name);
            }
            2 => self.edit(event),
            3 => self.move_to_another_name(event),
            4 => self.set_number(event, "spruitnumber"),
            5 => self.set_number(event, "spruitconfirmed"),
            6 => {
                // The script can have changed it by now.
                let runs = event.values_of("spruitrun");
                let own = runs.first().and_then(|run| run.text()).unwrap_or(RUN);
                let ended = self.ended(own);
                // Only the first event of a run can have this field.
                if !self.is_one_in(8) {
                    set(event, "spruitnumber", padded(1));
                    set(event, "spruitconfirmed", padded(0));
                }
                set(event, "spruitended", ended);
            }
            7 => set(event, "spruitclosing", "true".to_owned()),
            8 => {
                let text = self.text();
                set(event, "partitionkey", text);
            }
            9 => event.content_type = self.content_type(),
            10 => self.set_content_type_property(event),
            11 => self.set_no_field(event),
            _ => {
                let (name, value) = (self.text(), self.value());
                event.set(&name, value);
            }
        }
    }

    /// Changes, adds or takes away one byte of a value, or repeats the value. Its kind stays the same where that is possible.
    fn edit(&mut self, event: &mut Event) {
        let Some(name) = self.name_in(event) else {
            return;
        };
        let Some(value) = event.get(&name).cloned() else {
            return;
        };
        let Some(old) = value.bytes() else {
            return;
        };
        let mut bytes = old.to_vec();
        let (how, new) = (self.below(6), self.byte());
        let place = self.place(bytes.len() + 1);
        match how {
            0 if place < bytes.len() => bytes[place] = new,
            1 => bytes.insert(place, new),
            2 if place < bytes.len() => drop(bytes.remove(place)),
            3 => bytes.truncate(place),
            // A capital letter for a small one, or the other way round.
            4 if place < bytes.len() => bytes[place] ^= 0x20,
            // Long values, but none that makes a run slow.
            5 if bytes.len() < 64 => bytes = bytes.repeat(usize::from(new)),
            _ => {}
        }
        let changed = match value {
            Value::Text(_) => String::from_utf8(bytes)
                .map_or_else(|error| Value::Bytes(error.into_bytes()), Value::Text),
            Value::Bytes(_) | Value::NotText => Value::Bytes(bytes),
        };
        event.set(&name, changed);
    }

    /// The same value under another prefix, or under a name that only looks like a field's. The old name can stay beside it.
    fn move_to_another_name(&mut self, event: &mut Event) {
        let Some(old) = self.name_in(event) else {
            return;
        };
        let Some(value) = event.get(&old).cloned() else {
            return;
        };
        if !self.is_one_in(4) {
            event.remove(&old);
        }
        let field = PREFIXES.iter().find_map(|prefix| old.strip_prefix(prefix));
        let field = field.expect("it is a name of a field");
        let mut new = format!("{}{field}", PREFIXES[self.below(PREFIXES.len())]);
        if self.is_one_in(4) {
            let place = self.place(new.len());
            let letter = new[place..=place].to_owned();
            let other = if self.is_one_in(2) {
                String::new()
            } else {
                letter.to_ascii_uppercase()
            };
            new.replace_range(place..=place, &other);
        }
        event.set(&new, value);
    }

    fn set_number(&mut self, event: &mut Event, field: &str) {
        let number = self.number();
        set(event, field, padded(number));
    }

    /// Gives the event an attribute of CloudEvents that is no field of the format, under one prefix or two.
    fn set_no_field(&mut self, event: &mut Event) {
        let name = ["sequence", "sequence", "sequencetype"][self.below(3)];
        for _ in 0..=self.below(2) {
            let prefix = PREFIXES[self.below(PREFIXES.len())];
            let value = if self.is_one_in(4) {
                self.value()
            } else {
                Value::Text(padded(self.number()))
            };
            event.set(&format!("{prefix}{name}"), value);
        }
    }

    fn content_type(&mut self) -> Option<String> {
        match self.below(4) {
            0 => None,
            1 => Some(self.text()),
            _ => Some(self.structured()),
        }
    }

    fn set_content_type_property(&mut self, event: &mut Event) {
        let value = match self.below(4) {
            0 => self.value(),
            1 => Value::Text(self.structured()),
            // What follows can make the whole no text.
            _ => Value::Bytes([self.structured().as_bytes(), self.take()].concat()),
        };
        event.set(CONTENT_TYPE, value);
    }

    /// A content type of the structured mode, or nearly one.
    fn structured(&mut self) -> String {
        let blanks = match self.below(8) {
            0 => String::new(),
            1 => " ".to_owned(),
            2 => "\t".to_owned(),
            3 => " \t ".to_owned(),
            4 => "\n".to_owned(),
            5 => "\u{a0}".to_owned(),
            // From 128 to 383: any number is passed over, also one that doesn't fit a byte.
            6 => " ".repeat(128 + usize::from(self.byte())),
            _ => "\t".repeat(128 + usize::from(self.byte())),
        };
        let mut text = "application/cloudevents+json".to_owned();
        text.truncate(28 - self.below(8));
        if self.is_one_in(2) {
            text.make_ascii_uppercase();
        }
        if self.is_one_in(4) {
            let place = self.place(text.len());
            text.replace_range(place..=place, "x");
        }
        format!("{blanks}{text}")
    }

    /// A text of ENV-4 with one deliberate change at most: a wrong first part, a ninth run, or a change in one run. With more, each would
    /// hide the others. One change can still break two rules. `own` is the name of the event's run.
    fn ended(&mut self, own: &str) -> String {
        let word = ["all", "more", "all", "more", "all", "ALL", ""][self.below(7)];
        let is_sound = matches!(word, "all" | "more");
        let count = 1 + self.below(if is_sound { 9 } else { 8 });
        let (at, mut fault) = (self.below(count), self.fault());
        if !is_sound || count > 8 {
            fault = Fault::None;
        }
        let mut text = word.to_owned();
        for index in 0..count {
            let fault = if index == at { fault } else { Fault::None };
            text += &format!(";{}", self.ended_run(index, fault, own));
        }
        text
    }

    fn fault(&mut self) -> Fault {
        match self.below(16) {
            1 => Fault::OwnRun,
            2 => Fault::SameRun,
            3 => Fault::LastNumber(-1),
            4 => Fault::LastNumber(1),
            5 => Fault::OneRangeMore,
            6 => Fault::Start(self.below(17), 1),
            7 => Fault::Start(self.below(17), -1),
            8 => Fault::EndBeforeStart(self.below(17)),
            9 => Fault::Front(self.below(35), "0"),
            10 => Fault::Front(self.below(35), "+"),
            11 => Fault::Front(self.below(35), " "),
            12 => Fault::AboveTheGreatest,
            13 => Fault::NoNumber,
            _ => Fault::None,
        }
    }

    fn ended_run(&mut self, index: usize, fault: Fault, own: &str) -> String {
        let run = match fault {
            Fault::OwnRun => own.to_owned(),
            Fault::SameRun => format!("{:032x}", 1),
            _ => format!("{:032x}", index + 1),
        };
        let count = match fault {
            Fault::OneRangeMore => 17,
            Fault::NoNumber => 0,
            _ => self.below(17),
        };
        // First as if every number up to 0 was confirmed. Then all of them move.
        let mut ranges = Vec::new();
        let mut before = 0;
        for index in 0..count {
            let mut start = before + if index == 0 { 1 } else { 2 };
            if let Fault::Start(at, change) = fault
                && at == index
            {
                start += change;
            }
            let mut end = start + i128::from(self.byte() >> 4);
            if matches!(fault, Fault::EndBeforeStart(at) if at == index) {
                end = start - 1;
            }
            ranges.push((start, end));
            before = end;
        }
        let last = match fault {
            Fault::LastNumber(change) => before + change,
            _ => before,
        };
        let highest = ranges.iter().map(|(start, end)| *start.max(end));
        // The confirmed number, still 0 here, is one of them.
        let highest = highest.fold(last.max(0), i128::max);
        let confirmed = match (fault, self.below(3)) {
            (Fault::NoNumber, _) => 0,
            (Fault::AboveTheGreatest, _) => GREATEST + 1 - highest,
            // The last number is 1 at least.
            (_, 0) => i128::from(self.byte()).max(1 - last),
            (_, 1) => 10_i128.pow(18),
            _ => GREATEST - highest,
        };
        let mut place = 0;
        let mut written = |number: i128| {
            let front = match fault {
                Fault::Front(at, front) if at == place => front,
                _ => "",
            };
            place += 1;
            format!("{front}{}", number + confirmed)
        };
        let mut text = format!("{run},{},{}", written(0), written(last));
        for (start, end) in ranges {
            text += &format!(",{}-{}", written(start), written(end));
        }
        text
    }
}

/// A deliberate change to one run in a text of ENV-4. The places count from 0, and a change at one that the run doesn't have is none.
#[derive(Clone, Copy)]
enum Fault {
    None,
    /// It has the name that the event's own run has at that moment.
    OwnRun,
    /// It has the name of the first run. For the first one, that is right.
    SameRun,
    /// The last number is this much away from the end of the last range. More is right if there is a range.
    LastNumber(i128),
    /// Its highest number is one above the greatest of the format. No other change leads there.
    AboveTheGreatest,
    /// Its last number is 0, and it has no range.
    NoNumber,
    /// It has 17 ranges.
    OneRangeMore,
    /// The range at this place starts this much away from the lowest start. More is right for all but the first.
    Start(usize, i128),
    EndBeforeStart(usize),
    /// The number at this place has something in front that a parser might pass over.
    Front(usize, &'static str),
}

/// An event in which every field is right that has to be there.
pub fn sound_event(prefix: &str) -> Event {
    let mut event = Event::default();
    for (field, text) in [
        ("specversion", "1.0"),
        ("type", "com.example.reading"),
        ("source", "/plant-7/line-2"),
        ("id", "a-7"),
        ("spruitnumber", "00000000000000000007"),
        ("spruitrun", RUN),
        ("spruitconfirmed", "00000000000000000006"),
        // So that `seal` finds it under this prefix.
        ("spruitcheck", ""),
    ] {
        event.set(&format!("{prefix}{field}"), Value::Text(text.to_owned()));
    }
    seal(&mut event);
    event
}

/// The same event without Spruit's own fields.
pub fn other_cloud_event(prefix: &str) -> Event {
    let mut event = sound_event(prefix);
    for field in OWN {
        event.remove(&format!("{prefix}{field}"));
    }
    event
}

/// The same event with the number as the only field of Spruit's own.
pub fn event_with_the_number_alone(prefix: &str) -> Event {
    let mut event = other_cloud_event(prefix);
    let number = Value::Text(padded(7));
    event.set(&format!("{prefix}spruitnumber"), number);
    event
}

/// Puts a text into a field, under the first name that it has already.
fn set(event: &mut Event, field: &str, text: String) {
    let name = event.names_of(field).into_iter().next();
    let name = name.unwrap_or_else(|| format!("{}{field}", PREFIXES[0]));
    event.set(&name, Value::Text(text));
}

fn padded(number: i128) -> String {
    format!("{number:020}")
}

/// Gives the event the right check value for its fields, under one name.
pub fn seal(event: &mut Event) {
    let names = event.names_of("spruitcheck");
    for name in names.iter().skip(1) {
        event.remove(name);
    }
    let check = check_value(event);
    set(event, "spruitcheck", check);
}
