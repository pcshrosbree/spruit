//! The name cases in `testdata/names/`, which both languages share, and what a case cannot show.

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;
use std::sync::Arc;

use proptest::prelude::*;
use proptest::sample::{select, subsequence};
use serde_json::Value;

use super::format::{DEFAULT, Field, FormatFault, NameFormat};
use super::listing::Listing;
use super::machine::{BehindSecond, Ending, Machine};
use super::partition_names::FileOrder;
use super::partition_names::{FileName, NameKind, PartitionNames};
use crate::canonical_form::json_of;

/// So that cases cannot get lost. There can be more, and each is read.
const FILES_AT_LEAST: usize = 24;
const FORMATS_AT_LEAST: usize = 51;
const FOLDERS_AT_LEAST: usize = 12;

const NAMESPACE: &str = "contoso";

/// Hubs whose names begin or end like each other.
const HUBS: [&str; 8] = ["o", "o1", "1o", "o_1", "1_o", "o-0", "0", "o.1"];
const PARTITIONS: [&str; 6] = ["0", "1", "2", "10", "11", "21"];
const ENDINGS: [&str; 9] = [
    "",
    "_1",
    "_2",
    "_9",
    "_10",
    "_11",
    "_999999999",
    "_1000000000",
    "_99999999999999999999",
];

/// What can stand between two fields. Short, and of characters that a hub's name can have too, so that names meet.
const BETWEEN: [&str; 8] = ["", "/", "_", "-", "1", "_1", "0", "o"];

/// A hub and a partition.
type Source = (&'static str, &'static str);

fn cases_in(file: &str) -> Vec<Value> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../../testdata/names")
        .join(file);
    json_of(&path).as_array().unwrap().clone()
}

fn text_of<'v>(case: &'v Value, key: &str) -> &'v str {
    case[key].as_str().unwrap()
}

fn names_of<'v>(case: &'v Value, key: &str) -> Vec<&'v str> {
    let names = case[key].as_array().unwrap();
    names.iter().map(|name| name.as_str().unwrap()).collect()
}

fn format_of(case: &Value) -> Result<NameFormat, FormatFault> {
    let format = case
        .get("format")
        .map_or(DEFAULT, |format| format.as_str().unwrap());
    NameFormat::new(format, text_of(case, "namespace"), text_of(case, "hub"))
}

#[test]
fn a_case_gives_its_files_in_order_and_the_names_that_almost_fit() {
    let cases = cases_in("files.json");
    assert!(cases.len() >= FILES_AT_LEAST);
    for case in &cases {
        let about = text_of(case, "name");
        let partition = PartitionNames::new(format_of(case).unwrap(), text_of(case, "partition"));
        let (mut files, mut almost) = (Vec::new(), BTreeSet::new());
        for name in names_of(case, "listed") {
            match partition.judge(name) {
                NameKind::File(file) => files.push(file),
                NameKind::AlmostFits => assert!(almost.insert(name)),
                NameKind::Other => {}
            }
        }
        files.sort_by_key(|file| place(*file));

        let found: Vec<&str> = files.iter().map(|file| file.name).collect();
        assert_eq!(found, names_of(case, "files"), "{about}");
        let expected: BTreeSet<&str> = names_of(case, "almost").into_iter().collect();
        assert_eq!(almost, expected, "{about}");
        if case.get("read").is_some() {
            let read = names_of(case, "read");
            let last = files.iter().rfind(|file| read.contains(&file.name));
            let last = place(*last.unwrap());
            let late: Vec<&str> = files
                .iter()
                .filter(|file| !read.contains(&file.name) && place(**file) < last)
                .map(|file| file.name)
                .collect();
            assert_eq!(late, names_of(case, "late"), "{about}");
        }
    }
}

#[test]
fn a_format_of_a_case_is_refused_or_not() {
    let cases = cases_in("formats.json");
    assert!(cases.len() >= FORMATS_AT_LEAST);
    for case in &cases {
        let about = text_of(case, "description");
        let fault = format_of(case).err();
        assert_eq!(
            fault.is_some(),
            case["refused"].as_bool().unwrap(),
            "{about}"
        );
        // The cases that name a shared name are those of a format that is one.
        assert_eq!(
            fault == Some(FormatFault::SharedName),
            case.get("shared").is_some(),
            "{about}"
        );
    }
}

/// `time` has the year, the month, the day, the hour, the minute and the second.
fn filled(format: &str, (hub, partition): Source, time: [u16; 6], ending: &str) -> String {
    let [year, month, day, hour, minute, second] = time;
    let name = format
        .replace("{Namespace}", NAMESPACE)
        .replace("{EventHub}", hub)
        .replace("{PartitionId}", partition)
        .replace("{Year}", &format!("{year:04}"))
        .replace("{Month}", &format!("{month:02}"))
        .replace("{Day}", &format!("{day:02}"))
        .replace("{Hour}", &format!("{hour:02}"))
        .replace("{Minute}", &format!("{minute:02}"))
        .replace("{Second}", &format!("{second:02}"));
    format!("{name}{ending}.avro")
}

/// These fields in any order, with something or nothing before, between and behind them.
fn formats(fields: Vec<Field>) -> impl Strategy<Value = String> {
    let count = fields.len();
    (
        subsequence(fields, count).prop_shuffle(),
        prop::collection::vec(select(&BETWEEN[..]), count + 1),
    )
        .prop_map(|(fields, between)| {
            let (last, before) = between.split_last().unwrap();
            let mut format: String = before
                .iter()
                .zip(fields)
                .flat_map(|(text, field)| [*text, field.text()])
                .collect();
            format.push_str(last);
            format
        })
}

fn sources() -> impl Strategy<Value = Source> {
    (select(&HUBS[..]), select(&PARTITIONS[..]))
}

/// Times whose fields can be taken for one another.
fn times() -> impl Strategy<Value = [u16; 6]> {
    (
        select(&[2026_u16, 1111][..]),
        prop::array::uniform5(select(&[1_u16, 10, 11, 12][..])),
    )
        .prop_map(|(year, [month, day, hour, minute, second])| {
            [year, month, day, hour, minute, second]
        })
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(5_000))]

    /// A name that Capture gives a file of another source is never one of this partition's. One of this hub causes no warning. That
    /// holds in any format that Spruit accepts.
    #[test]
    fn a_name_of_any_source_is_a_file_of_that_source_alone(
        text in formats(Field::ALL.to_vec()),
        mine in sources(),
        other in sources(),
        time in times(),
        ending in select(&ENDINGS[..]),
    ) {
        if let Ok(format) = NameFormat::new(&text, NAMESPACE, mine.0) {
            let partition = PartitionNames::new(format, mine.1);
            let own = filled(&text, mine, time, ending);
            prop_assert!(matches!(partition.judge(&own), NameKind::File(_)), "{own}");
            let name = filled(&text, other, time, ending);
            let kind = partition.judge(&name);
            if mine != other {
                prop_assert!(!matches!(kind, NameKind::File(_)), "{name}");
                prop_assert!(mine.0 != other.0 || kind == NameKind::Other, "{name}");
            }
        }
    }

    /// The order is that of the times and then of the numbers.
    #[test]
    fn two_files_are_ordered_by_time_and_then_by_number(
        one in (times(), select(&ENDINGS[..])),
        other in (times(), select(&ENDINGS[..])),
    ) {
        const FORMAT: &str =
            "{Second}/{Minute}/{Hour}/{Day}/{Month}/{Year}/{PartitionId}/{EventHub}/{Namespace}";
        let names = PartitionNames::new(NameFormat::new(FORMAT, NAMESPACE, "orders").unwrap(), "3");
        let [one_name, other_name] =
            [one, other].map(|(time, ending)| filled(FORMAT, ("orders", "3"), time, ending));
        let (NameKind::File(one_file), NameKind::File(other_file)) =
            (names.judge(&one_name), names.judge(&other_name))
        else {
            panic!("both are files: {one_name}, {other_name}");
        };
        prop_assert_eq!(
            place(one_file).cmp(&place(other_file)),
            (one.0, number_of(one.1)).cmp(&(other.0, number_of(other.1)))
        );
    }

    /// A name can be anything that storage lists. None may panic, also if it is cut inside a character.
    #[test]
    fn any_text_gets_an_answer(length in 0_usize..=36, rest in "[_019./éｘ\0]{0,12}", extension in any::<bool>()) {
        const FORMAT: &str =
            "{Namespace}/{EventHub}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}_{PartitionId}";
        let names = PartitionNames::new(NameFormat::new(FORMAT, NAMESPACE, "orders").unwrap(), "1");
        let sound = "contoso/orders/2026/12/17/22/21/14_1";
        let name = format!("{}{rest}{}", sound.get(..length).unwrap(), if extension { ".avro" } else { "" });
        if let NameKind::File(file) = names.judge(&name) {
            prop_assert_eq!(file.name, name.as_str());
        }
    }
}

fn place(file: FileName<'_>) -> FileOrder {
    FileOrder::of(file).unwrap()
}

/// The number at the end of a name. None is 0, and no name has that one.
fn number_of(ending: &str) -> u128 {
    ending
        .strip_prefix('_')
        .map_or(0, |number| number.parse().unwrap())
}

/// Any four digits for the year and two for each other field, also if they make no date.
fn any_digits() -> impl Strategy<Value = [u16; 6]> {
    let two_digits = prop_oneof![Just(0_u16), Just(99), 0_u16..100];
    (
        prop_oneof![Just(0_u16), Just(9_999), 0_u16..10_000],
        prop::array::uniform5(two_digits),
    )
        .prop_map(|(year, [month, day, hour, minute, second])| {
            [year, month, day, hour, minute, second]
        })
}

/// The greatest number that a place holds as one, its neighbours, and numbers of 19 to 22 digits.
fn any_ending() -> impl Strategy<Value = String> {
    prop_oneof![
        select(&ENDINGS[..]).prop_map(str::to_owned),
        select(
            &[
                "_18446744073709551614",
                "_18446744073709551615",
                "_18446744073709551616",
                "_184467440737095516150",
            ][..]
        )
        .prop_map(str::to_owned),
        "_[1-9][0-9]{18,21}",
    ]
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(5_000))]

    /// A list keeps no names, so each has to come back from its place, byte for byte.
    #[test]
    fn a_name_comes_back_from_its_place(
        text in formats(Field::ALL.to_vec()),
        source in sources(),
        time in any_digits(),
        ending in any_ending(),
    ) {
        if let Ok(format) = NameFormat::new(&text, NAMESPACE, source.0) {
            let partition = PartitionNames::new(format, source.1);
            let name = filled(&text, source, time, &ending);
            let NameKind::File(file) = partition.judge(&name) else {
                panic!("it is a file: {name}");
            };
            prop_assert_eq!(partition.name_of(&place(file)).unwrap(), name);
        }
    }

    /// Two places are the same only if the names are. They are ordered by the time, and then by the number.
    #[test]
    fn places_are_ordered_as_their_names(
        one in (any_digits(), any_ending()),
        other in (any_digits(), any_ending()),
        have_one_time in any::<bool>(),
    ) {
        let names = PartitionNames::new(NameFormat::new(DEFAULT, NAMESPACE, "orders").unwrap(), "3");
        let times = [one.0, if have_one_time { one.0 } else { other.0 }];
        let [one_name, other_name] = [(times[0], &one.1), (times[1], &other.1)]
            .map(|(time, ending)| filled(DEFAULT, ("orders", "3"), time, ending));
        let (NameKind::File(one_file), NameKind::File(other_file)) = (names.judge(&one_name), names.judge(&other_name)) else {
            panic!("both are files: {one_name}, {other_name}");
        };
        let places = [one_file, other_file].map(place);
        let expected = (times[0], number_of(&one.1)).cmp(&(times[1], number_of(&other.1)));
        prop_assert_eq!(places[0].cmp(&places[1]), expected);
        prop_assert_eq!(places[0] == places[1], one_name == other_name);
    }
}

/// So that ten million files have room.
#[test]
fn a_place_is_small() {
    assert!(size_of::<FileOrder>() <= 24);
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(500))]

    /// If two sources share a name, the format is refused for both hubs. Here all names of some small sources are written out for each
    /// format, and compared as they are.
    #[test]
    fn a_format_by_which_two_sources_share_a_name_is_refused(
        close in formats(vec![Field::EventHub, Field::PartitionId, Field::Second]),
    ) {
        let format = format!("{{Namespace}}/{{Year}}/{{Month}}/{{Day}}/{{Hour}}/{{Minute}}/{close}");
        for hub in hubs_with_a_shared_name(&format) {
            let fault = NameFormat::new(&format, NAMESPACE, hub).err();
            prop_assert_eq!(fault, Some(FormatFault::SharedName), "{} for {}", format, hub);
        }
    }
}

fn hubs_with_a_shared_name(format: &str) -> BTreeSet<&'static str> {
    let mut names: BTreeMap<String, BTreeSet<Source>> = BTreeMap::new();
    for source in HUBS
        .iter()
        .flat_map(|hub| PARTITIONS.iter().map(|partition| (*hub, *partition)))
    {
        for second in [1, 10, 11, 12] {
            for ending in ["", "_1", "_10", "_11"] {
                let name = filled(format, source, [2026, 12, 17, 22, 21, second], ending);
                names.entry(name).or_default().insert(source);
            }
        }
    }
    names
        .into_values()
        .filter(|sources| sources.len() > 1)
        .flatten()
        .map(|(hub, _)| hub)
        .collect()
}

/// The property above would hold for nothing if no two sources of it ever shared a name.
#[test]
fn some_of_the_small_sources_share_a_name() {
    let format =
        "{Namespace}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{EventHub}{PartitionId}/{Second}";
    assert!(hubs_with_a_shared_name(format).contains("o1"));
}

/// The digits of a date are 0 to 9. A parser of numbers would also take a sign.
#[test]
fn a_date_with_other_characters_is_no_file() {
    let names = PartitionNames::new(NameFormat::new(DEFAULT, NAMESPACE, "orders").unwrap(), "0");
    for time in [
        "2026/+1/17/22/21/14",
        "2026/-1/17/22/21/14",
        "2026/12/ 7/22/21/14",
        "2026/12/17/２２/21/14",
        "+026/12/17/22/21/14",
        "2026/1/17/22/21/14",
    ] {
        let name = format!("contoso/orders/0/{time}.avro");
        assert_eq!(names.judge(&name), NameKind::Other, "{name}");
    }
}

/// Crafted names of the greatest length that storage allows, 1,024 characters with `.avro`. The hub's name can end at 166 places, and
/// only the last one is right. None of them is tried by itself.
#[test]
fn a_long_name_with_many_splits_gets_the_right_answer() {
    let format = "{EventHub}-{PartitionId}/{Year}{Month}{Day}{Hour}{Minute}{Second}{Namespace}";
    let format = NameFormat::new(format, NAMESPACE, "orders").unwrap();
    let any = Machine::new(&format, None, None, BehindSecond::Nothing, Ending::Number);
    let begin = "1-1_1.".repeat(165);
    assert!(any.fits(&format!("{begin}1-1/20261217222114contoso_123")));
    assert!(!any.fits(&format!("{begin}1-1/20261217222114contoso_12x")));
}

/// What stands behind the format decides, also if the format itself ends with `.avro`, or with the namespace or the partition, which
/// another one can begin with. Only the digits 0 to 9 go on a number. `None` is a file.
#[test]
fn a_name_that_goes_on_behind_the_format_is_judged_by_what_follows() {
    let literal = format!("{DEFAULT}.avro");
    let last = "{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{Namespace}";
    let number =
        "{Namespace}/{EventHub}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{PartitionId}";
    let (file, almost, other) = (None, Some(NameKind::AlmostFits), Some(NameKind::Other));
    for (format, name, expected) in [
        (
            literal.as_str(),
            "contoso/orders/0/2026/12/17/22/21/14.avro",
            almost,
        ),
        (
            &literal,
            "contoso/orders/0/2026/12/17/22/21/14.avro.avro",
            file,
        ),
        (
            &literal,
            "contoso/orders/0/2026/12/17/22/21/14.avro_1.avro",
            file,
        ),
        (last, "orders/0/2026/12/17/22/21/14/contosoA.avro", other),
        (last, "orders/0/2026/12/17/22/21/14/contosoé.avro", almost),
        (
            DEFAULT,
            "contoso/orders/0/2026/12/17/22/21/14_１.avro",
            almost,
        ),
        (number, "contoso/orders/2026/12/17/22/21/14/10.avro", other),
        (
            number,
            "contoso/orders/2026/12/17/22/21/14/1０.avro",
            almost,
        ),
    ] {
        // No number begins with 0 and goes on.
        let partition = if format == number { "1" } else { "0" };
        let format = NameFormat::new(format, NAMESPACE, "orders").unwrap();
        let names = PartitionNames::new(format, partition);
        let kind = names.judge(name);
        let found = (!matches!(kind, NameKind::File(_))).then_some(kind);
        assert_eq!(found, expected, "{name}");
    }
}

/// The hub `1_orders` is refused here by a shared case: its files look like numbered ones of `orders`. But no number begins with 0,
/// and no hub's name begins with `_`.
#[test]
fn a_hub_that_only_looks_like_a_number_and_a_hub_shares_no_name() {
    let format =
        "{Namespace}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}_{EventHub}/{PartitionId}";
    for hub in ["0_orders", "01_orders", "1__orders"] {
        assert!(NameFormat::new(format, NAMESPACE, hub).is_ok(), "{hub}");
    }
}

/// Which names another hub can have decides which formats are clear: with a period in the middle, and with a letter or a digit at the
/// end.
#[test]
fn another_hub_can_have_any_name_that_event_hubs_allows() {
    let begin = "{Namespace}/{Year}/{Month}/{Day}/{Hour}";
    // `orders.eu1014.avro` is one of partition 10, or of partition 0 of the hub `orders.eu1`.
    let shared = format!("{begin}/{{Minute}}/{{EventHub}}{{PartitionId}}{{Second}}");
    let fault = NameFormat::new(&shared, NAMESPACE, "orders.eu").err();
    assert_eq!(fault, Some(FormatFault::SharedName));
    // `orders14_21_12.avro` would also be one of the hub `orders14_`, but no hub's name ends with `_`.
    let clear = format!("{begin}/{{PartitionId}}/{{EventHub}}{{Second}}_{{Minute}}");
    assert!(NameFormat::new(&clear, NAMESPACE, "orders").is_ok());
}

#[test]
fn a_format_that_is_refused_says_why() {
    let sound = DEFAULT;
    for (format, fault) in [
        (format!("{sound}?sig"), FormatFault::ForbiddenCharacter),
        (format!("&{sound}"), FormatFault::ForbiddenCharacter),
        (sound.replacen('/', ";", 1), FormatFault::ForbiddenCharacter),
        (
            sound.replacen('/', "%2F", 1),
            FormatFault::ForbiddenCharacter,
        ),
        (format!("{sound}\n"), FormatFault::ControlCharacter),
        (
            sound.replacen("{Year}", "{Ye\nar}", 1),
            FormatFault::ControlCharacter,
        ),
        (format!("{sound}?\n"), FormatFault::ControlCharacter),
        (format!("{sound}{{"), FormatFault::StrayBrace),
        (format!("}}{sound}"), FormatFault::StrayBrace),
        (
            sound.replace("{Namespace}", "{namespace}"),
            FormatFault::StrayBrace,
        ),
        (String::new(), FormatFault::MissingField),
        (sound.replace("/{Second}", ""), FormatFault::MissingField),
        (format!("{sound}/{{Day}}"), FormatFault::RepeatedField),
        (format!("../{sound}"), FormatFault::DotsAlone),
        (
            sound.replace("{EventHub}/", "{EventHub}"),
            FormatFault::SharedName,
        ),
    ] {
        let found = NameFormat::new(&format, NAMESPACE, "orders").err();
        assert_eq!(found, Some(fault), "{format}");
    }
}

#[test]
fn a_case_gives_the_names_in_doubt_and_the_files_without_the_folders() {
    let cases = cases_in("folders.json");
    assert!(cases.len() >= FOLDERS_AT_LEAST);
    for case in &cases {
        let about = text_of(case, "name");
        let partition = PartitionNames::new(format_of(case).unwrap(), text_of(case, "partition"));
        let listed = case["listed"].as_array().unwrap().iter();
        let listed = listed.map(|entry| (text_of(entry, "name"), entry["length"].as_u64()));
        let (mut asked, files) = settled(partition, listed, &names_of(case, "folders"));

        // A name that is asked about twice would stand here twice.
        asked.sort_unstable();
        let mut expected = names_of(case, "asked");
        expected.sort_unstable();
        assert_eq!(asked, expected, "{about}");
        let files: Vec<&str> = files.iter().map(|(name, _)| name.as_str()).collect();
        assert_eq!(files, names_of(case, "files"), "{about}");
    }
}

/// The names that are in doubt, and the files with the places of their entries in the listing, counted from zero, if these names are folders.
fn settled<'n>(
    names: PartitionNames,
    listed: impl IntoIterator<Item = (&'n str, Option<u64>)>,
    folders: &[&str],
) -> (Vec<String>, Vec<(String, usize)>) {
    let names = Arc::new(names);
    let mut listing = Listing::new(Arc::clone(&names));
    for (place, (name, length)) in listed.into_iter().enumerate() {
        listing.add(name, length, || place).unwrap();
    }
    let (mut listing, mut asked) = (listing.in_order(), Vec::new());
    while let Some(name) = listing.next_in_doubt().unwrap() {
        if folders.contains(&name.as_str()) {
            listing.is_a_folder();
        } else {
            listing.is_a_file().unwrap();
        }
        asked.push(name);
    }
    let files = listing.files();
    let files = files.map(|(order, place)| (names.name_of(&order).unwrap(), place));
    (asked, files.collect())
}

fn file(name: &str, place: usize) -> (String, usize) {
    (name.to_owned(), place)
}

/// Its version and its tier are those of the last entry (decision 0108, point 4), and its place leads there. Entries with other names count too.
#[test]
fn the_last_entry_of_a_name_counts() {
    let (first, second) = (HOUR.to_owned() + "14.avro", HOUR.to_owned() + "15.avro");
    let listed = [&first, "something else", &second, &first].map(|name| (name, Some(508)));
    let (asked, files) = settled(partition_zero(), listed, &[]);
    assert!(asked.is_empty());
    assert_eq!(files, [file(&first, 3), file(&second, 2)]);
}

/// The last entry can be a folder. If it is one, the last one that can't counts, and all others are out.
#[test]
fn an_entry_with_a_length_counts_beside_a_folder() {
    let name = HOUR.to_owned() + "14.avro";
    let lengths = [Some(0), Some(508), None, Some(509), Some(0), None];
    let listed = || lengths.map(|length| (name.as_str(), length));
    for (folders, place) in [(&[name.as_str()][..], 3), (&[], 5)] {
        let (asked, files) = settled(partition_zero(), listed(), folders);
        assert_eq!(asked, [name.as_str()]);
        assert_eq!(files, [file(&name, place)]);
    }
}

/// By the number behind the time, and not by the letters of the name.
#[test]
fn the_tenth_file_of_a_second_comes_behind_the_second_one() {
    let (tenth, second) = (
        HOUR.to_owned() + "14_10.avro",
        HOUR.to_owned() + "14_2.avro",
    );
    let listed = [&tenth, &second].map(|name| (name.as_str(), Some(508)));
    let (_, files) = settled(partition_zero(), listed, &[]);
    assert_eq!(files, [file(&second, 1), file(&tenth, 0)]);
}

#[test]
fn a_name_that_almost_fits_is_not_in_doubt() {
    let name = HOUR.to_owned() + "14";
    let mut listing = Listing::new(Arc::new(partition_zero()));
    let kind = listing.add(&name, Some(0), || ());
    assert_eq!(kind, Ok(NameKind::AlmostFits));
    assert_eq!(listing.len(), 0);
    let mut listing = listing.in_order();
    assert_eq!(listing.next_in_doubt(), Ok(None));
    assert_eq!(listing.files().count(), 0);
}

const HOUR: &str = "contoso/orders/0/2026/12/17/22/21/";

fn partition_zero() -> PartitionNames {
    PartitionNames::new(NameFormat::new(DEFAULT, NAMESPACE, "orders").unwrap(), "0")
}

proptest! {
    /// Whatever comes in whatever order: a name is left out only if storage calls it a folder and no entry of it has a byte. It is in doubt once,
    /// and only if its last entry has none.
    #[test]
    fn only_folders_are_missing(
        listed in prop::collection::vec((0_usize..6, select(vec![None, Some(0), Some(1), Some(508)])), 0..12),
        folders in prop::collection::btree_set(0_usize..6, 0..6),
    ) {
        let names: Vec<String> = (0..6).map(|second| format!("{HOUR}0{second}.avro")).collect();
        let mut expected_to_be_asked = Vec::new();
        for (which, name) in names.iter().enumerate() {
            let last = listed.iter().rfind(|(one, _)| *one == which);
            if last.is_some_and(|(_, length)| length.unwrap_or(0) == 0) {
                expected_to_be_asked.push(name.as_str());
            }
        }
        let folder_names: Vec<&str> = folders.iter().map(|which| names[*which].as_str()).collect();
        let entries = listed.iter().map(|(which, length)| (names[*which].as_str(), *length));
        let (asked, files) = settled(partition_zero(), entries, &folder_names);
        prop_assert_eq!(asked, expected_to_be_asked);

        let expected: Vec<(&str, usize)> = (0..6)
            .filter_map(|name| {
                let last = listed.iter().rposition(|(which, length)| *which == name && (length.unwrap_or(0) > 0 || !folders.contains(&name)));
                last.map(|place| (names[name].as_str(), place))
            })
            .collect();
        let files: Vec<_> = files.iter().map(|(name, place)| (name.as_str(), *place)).collect();
        prop_assert_eq!(files, expected);
    }
}
