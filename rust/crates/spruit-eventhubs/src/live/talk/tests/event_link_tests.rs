//! The receiver's own rows of frames, from the taken token on.

use super::*;
use crate::Timestamp;
use crate::live::amqp::read::SenderSettles;
use crate::live::hub::{HubOffset, MOST_BYTES_OF_A_MESSAGE, NotAsAsked};

/// The channel that the hub chooses for the events' session, and its handle there.
const EVENTS: u16 = 0;
const LINK: u32 = 1;
const FROM_THE_BEGINNING: &str = "amqp.annotation.x-opt-offset > '-1'";

fn events_command(code: u8, fields: &[&[u8]]) -> Vec<u8> {
    command(EVENTS, code, fields)
}

fn events_begin() -> Vec<u8> {
    let (numbers, window) = (uint(u32::MAX), uint(100));
    events_command(0x11, &[&ushort(1), &numbers, &window, &window, &uint(7)])
}

fn filter(expression: &str) -> Vec<u8> {
    [
        &[0x00][..],
        &symbol("apache.org:selector-filter:string"),
        &string(expression),
    ]
    .concat()
}

fn source(address: &[u8], filters: &[u8]) -> Vec<u8> {
    let fields = [address, NULL, NULL, NULL, NULL, NULL, NULL, filters];
    described(0x28, &fields)
}

/// The hub's `attach`. Its count begins just before it goes round.
fn events_attach(source: &[u8], settles: u8) -> Vec<u8> {
    attach_with_count(source, settles, &uint(u32::MAX))
}

fn attach_with_count(source: &[u8], settles: u8, count: &[u8]) -> Vec<u8> {
    events_command(
        0x12,
        &[
            &string("c-events"),
            &uint(LINK),
            &boolean(false),
            &[0x50, settles],
            NULL,
            source,
            NULL,
            NULL,
            NULL,
            count,
        ],
    )
}

/// It says that it settles each message as it sends it, whatever we ask for.
fn good_attach(expression: &str) -> Vec<u8> {
    let filters = map(&[
        &symbol("apache.org:selector-filter:string"),
        &filter(expression),
    ]);
    events_attach(&source(&string(ADDRESS), &filters), 1)
}

/// A piece of the message with this number. `flags` are those of `settled` and `more`.
fn event(number: u32, flags: [bool; 2], payload: &[u8]) -> Vec<u8> {
    let [is_settled, more] = flags.map(boolean);
    let contents = described(
        0x14,
        &[
            &uint(LINK),
            &uint(number),
            &binary(&number.to_be_bytes()),
            &uint(0),
            &is_settled,
            &more,
        ],
    );
    frame(0, EVENTS, &[contents, payload.to_vec()].concat())
}

const WHOLE: [bool; 2] = [true, false];
const MORE: [bool; 2] = [true, true];
/// The hub waits for our word on it.
const UNSETTLED: [bool; 2] = [false, false];
const MORE_UNSETTLED: [bool; 2] = [false, true];

fn events_flow(count: u32, echo: bool) -> Vec<u8> {
    let numbers = uint(1);
    events_command(
        0x13,
        &[
            &numbers,
            &numbers,
            &numbers,
            &numbers,
            &uint(LINK),
            &uint(count),
            &uint(0),
            NULL,
            NULL,
            &boolean(echo),
        ],
    )
}

fn events_detach(reason: &[u8]) -> Vec<u8> {
    events_command(0x16, &[&uint(LINK), TRUE, reason])
}

impl Line {
    /// What is said about the events.
    #[track_caller]
    fn says_of_events(&mut self, expected: &[&str]) {
        let said: Vec<_> = self.frames().iter().map(|frame| told(frame)).collect();
        assert_eq!(said, expected);
    }

    /// The hub has taken the token.
    fn with_a_token(place: Place) -> Self {
        let mut line = Self::at(place);
        line.frames();
        line.hears(&[SASL_HEADER.to_vec(), ways(&["EXTERNAL", "MSSBCBS"])].concat())
            .unwrap();
        line.frames();
        line.hears(&outcome(0)).unwrap();
        line.frames();
        line.hears(&[AMQP_HEADER.to_vec(), open()].concat())
            .unwrap();
        line.frames();
        line.hears(&begin(100)).unwrap();
        line.frames();
        let links = [takes_questions(0), gives_answers(0)].concat();
        line.hears(&[links, flow(0, 100, 10, false, false)].concat())
            .unwrap();
        line.frames();
        line.hears(&piece(9, true, false, &answer("token-1", &int(200))))
            .unwrap();
        line
    }

    /// Our `attach` has gone out.
    fn attaching(place: Place) -> Self {
        let mut line = Self::with_a_token(place);
        line.says_of_events(&["1: begin None"]);
        line.hears(&events_begin()).unwrap();
        line.says_of_events(&[&format!("1: attach 0 c-events Receiver {ADDRESS} c-events")]);
        line
    }

    fn receiving() -> Self {
        let mut line = Self::attaching(Place::Beginning);
        assert_eq!(line.talk.step(), Step::OpeningTheReceiver);
        line.hears(&good_attach(FROM_THE_BEGINNING)).unwrap();
        assert!(line.talk.is_open());
        assert_eq!(line.talk.step(), Step::Receiving);
        line.says_of_events(&[]);
        line
    }

    fn messages(&mut self) -> Vec<Vec<u8>> {
        std::iter::from_fn(|| self.talk.takes_a_message())
            .map(|message| message.bytes().to_vec())
            .collect()
    }
}

fn refused(kind: EndingKind, condition: Option<Condition>) -> Result<(), Fault> {
    Err(Fault { kind, condition })
}

const BROKEN: Result<(), Fault> = Err(Fault::BROKEN_ANSWER);

#[test]
fn messages_come_for_credit() {
    let mut line = Line::receiving();
    line.talk.wants(3);
    line.says_of_events(&["1: flow from 4294967295 window 2048 link 0 count 4294967295 credit 3"]);
    let two = [event(5, WHOLE, b"a"), event(6, WHOLE, b"b")].concat();
    line.hears(&two).unwrap();
    assert_eq!(line.messages(), [b"a", b"b"]);
    // The goal counts from the first message on. The hub hears what is left of it.
    line.talk.wants(3);
    line.says_of_events(&[]);
    line.talk.wants(4);
    line.says_of_events(&["1: flow from 1 window 2048 link 0 count 1 credit 2"]);
    // A lower goal takes nothing back.
    line.talk.wants(1);
    line.says_of_events(&[]);
    line.hears(&[event(7, WHOLE, b"c"), event(8, WHOLE, b"d")].concat())
        .unwrap();
    assert_eq!(line.hears(&event(9, WHOLE, b"e")), BROKEN);
}

/// Whatever is taken and asked for again and again, the hub may never send more than was asked for.
#[test]
fn credit_is_a_goal_and_no_addition() {
    let mut line = Line::receiving();
    for goal in [2, 2, 2] {
        line.talk.wants(goal);
    }
    line.says_of_events(&["1: flow from 4294967295 window 2048 link 0 count 4294967295 credit 2"]);
    line.talk.wants(u64::MAX);
    line.says_of_events(&[
        "1: flow from 4294967295 window 2048 link 0 count 4294967295 credit 2147483647",
    ]);
}

/// We settle what we accept, so a word of the hub's on it is one too many. It does no harm.
#[test]
fn a_word_on_what_we_have_accepted_is_passed_over() {
    let mut line = Line::receiving();
    line.talk.wants(2);
    line.frames();
    line.hears(&event(5, UNSETTLED, b"a")).unwrap();
    line.says_of_events(&["1: accept 5 to 5"]);
    let accepts = events_command(0x15, &[&boolean(false), &uint(5), &uint(5), TRUE]);
    line.hears(&accepts).unwrap();
    line.hears(&event(6, WHOLE, b"b")).unwrap();
    assert_eq!(line.messages(), [b"a", b"b"]);
}

/// A `flow` can be about the session alone. One about a link that the hub doesn't have breaks the protocol.
#[test]
fn a_flow_is_about_the_session_or_about_our_link() {
    let numbers = uint(1);
    let of_the_session = [&numbers[..], &numbers, &numbers, &numbers];
    let mut line = Line::receiving();
    line.hears(&events_command(0x13, &of_the_session)).unwrap();
    line.talk.wants(1);
    line.frames();
    line.hears(&event(5, WHOLE, b"a")).unwrap();
    assert_eq!(line.messages(), [b"a"]);
    let other = uint(LINK + 1);
    let of_another_link = [&of_the_session[..], &[&other]].concat();
    assert_eq!(line.hears(&events_command(0x13, &of_another_link)), BROKEN);
}

/// Before the program asks for the first time, the hub may send nothing.
#[test]
fn without_credit_no_message_may_come() {
    let mut line = Line::receiving();
    assert_eq!(line.hears(&event(5, WHOLE, b"a")), BROKEN);
    // A goal that was named before the link was there goes out as soon as it is.
    let mut line = Line::attaching(Place::Beginning);
    line.talk.wants(1);
    line.says_of_events(&[]);
    line.hears(&good_attach(FROM_THE_BEGINNING)).unwrap();
    line.says_of_events(&["1: flow from 4294967295 window 2048 link 0 count 4294967295 credit 1"]);
}

fn at_offset(text: &str) -> Place {
    Place::AtOffset(HubOffset::of(text).unwrap())
}

/// Any of these would end the text in the filter, or mean something else there.
#[test]
fn a_text_that_would_change_the_filter_is_no_offset() {
    for text in [
        "",
        "5'",
        "' OR '1' = '1",
        "@latest",
        "@",
        "5\n",
        "\u{0}5",
        "5\u{7f}",
    ] {
        assert!(HubOffset::of(text).is_none(), "{text:?}");
    }
}

/// Nothing of it is cut. The hub takes no frame that is so large, so none goes out.
#[test]
fn an_offset_that_does_not_fit_into_a_frame_is_not_sent() {
    let long = at_offset(&"1".repeat(LARGEST_FRAME));
    // Of any other place, the text is Spruit's own.
    for (place, largest, kind) in [
        (long, LARGEST_FRAME, EndingKind::OffsetTooLong),
        (Place::AtNumber(9), 40, EndingKind::BrokenAnswer),
    ] {
        let mut line = Line::with_a_token(place);
        line.frames();
        line.hears(&events_begin()).unwrap();
        line.talk.largest = largest;
        let sent = line.talk.next_frame(line.now).map(|_| ());
        assert_eq!(sent, refused(kind, None));
    }
}

/// The program can give any text.
#[test]
fn an_offset_is_not_shown() {
    assert_eq!(
        format!("{:?}", at_offset("secret")),
        "AtOffset(HubOffset(6 bytes))"
    );
}

/// What our `attach` asks the hub for, in the words of the filter.
#[test]
fn the_place_stands_in_our_attach() {
    for (place, expression) in [
        (Place::Beginning, FROM_THE_BEGINNING),
        (
            Place::AtNumber(42),
            "amqp.annotation.x-opt-sequence-number >= '42'",
        ),
        (
            at_offset("30064771072"),
            "amqp.annotation.x-opt-offset >= '30064771072'",
        ),
        // Nobody knows which forms an offset can have.
        (
            at_offset("3:7-a b@\"é"),
            "amqp.annotation.x-opt-offset >= '3:7-a b@\"é'",
        ),
        (
            Place::BehindTime(Timestamp::new(1_797_498_042_293)),
            "amqp.annotation.x-opt-enqueued-time > '1797498042293'",
        ),
    ] {
        let mut line = Line::with_a_token(place);
        line.frames();
        line.hears(&events_begin()).unwrap();
        let frames = line.frames();
        let (frame, _) = first_frame(&frames[0], LARGEST_FRAME)
            .ok()
            .flatten()
            .unwrap();
        let Ok(Command::Attach(attach)) = Command::read(frame.contents) else {
            panic!("no attach");
        };
        let source = attach.source.unwrap();
        assert_eq!(source.selector, Some(expression));
        assert!(!source.has_other_filters);
        assert_eq!(
            attach.max_message_size,
            Some(MOST_BYTES_OF_A_MESSAGE as u64)
        );
        assert_eq!(attach.sender_settles, SenderSettles::Always);
        line.hears(&good_attach(expression)).unwrap();
        assert!(line.talk.is_open());
    }
}

#[test]
fn an_attach_has_to_confirm_what_we_asked_for() {
    let ours = "apache.org:selector-filter:string";
    let good = map(&[&symbol(ours), &filter(FROM_THE_BEGINNING)]);
    let address = string(ADDRESS);
    let null_beside = map(&[
        &symbol(ours),
        &filter(FROM_THE_BEGINNING),
        &symbol("other"),
        NULL,
    ]);
    let one_beside = map(&[
        &symbol(ours),
        &filter(FROM_THE_BEGINNING),
        &symbol("other"),
        &filter("x"),
    ]);
    let another_place = map(&[&symbol(ours), &filter("amqp.annotation.x-opt-offset > '5'")]);
    let capitals = string(&ADDRESS.to_uppercase());
    for (case, source, differs) in [
        ("good", source(&address, &good), None),
        ("no address", source(NULL, &good), None),
        ("capitals", source(&capitals, &good), None),
        (
            "a filter that is none",
            source(&address, &null_beside),
            None,
        ),
        (
            "another address",
            source(&string("other"), &good),
            Some(NotAsAsked::Partition),
        ),
        ("no filter", source(&address, NULL), Some(NotAsAsked::Place)),
        (
            "another place",
            source(&address, &another_place),
            Some(NotAsAsked::Place),
        ),
        (
            "another filter too",
            source(&address, &one_beside),
            Some(NotAsAsked::Filters),
        ),
    ] {
        // Whether it settles by itself, waits for our word on each message, or does both, changes nothing.
        for settles in 0..=2 {
            let mut line = Line::attaching(Place::Beginning);
            let expected = differs.map_or(Ok(()), another_link);
            let found = line.hears(&events_attach(&source, settles));
            assert_eq!(found, expected, "{case}, {settles}");
            assert_eq!(line.talk.is_open(), differs.is_none(), "{case}, {settles}");
        }
    }
    // Without its count, nothing would show that the hub is ahead of us.
    let mut line = Line::attaching(Place::Beginning);
    let found = line.hears(&attach_with_count(&source(&address, &good), 1, NULL));
    assert_eq!(found, another_link(NotAsAsked::Count));
}

/// Built like the one that a real hub gave, with made-up names. It has a value for each field that was set there, and properties of each type.
#[test]
fn an_attach_built_like_a_real_one_opens_the_receiver() {
    let kind = symbol("apache.org:selector-filter:string");
    let selector = [
        &[0x00, 0x80][..],
        &0x0000_468c_0000_0004_u64.to_be_bytes(),
        &string(FROM_THE_BEGINNING),
    ]
    .concat();
    let text = string("made-up");
    let properties = map(&[
        &symbol("made-up:text"),
        &text,
        &symbol("com.microsoft:timeout"),
        &uint(60_000),
        &symbol("made-up:number"),
        &int(7),
    ]);
    let most = [&[0x80][..], &2_097_152_u64.to_be_bytes()].concat();
    let attach = events_command(
        0x12,
        &[
            &string("c-events"),
            &uint(0),
            &boolean(false),
            &[0x50, 1],
            &[0x50, 0],
            &source(&string(ADDRESS), &map(&[&kind, &selector])),
            &described(0x29, &[&string("c-events")]),
            NULL,
            NULL,
            &uint(0),
            &most,
            NULL,
            NULL,
            &properties,
        ],
    );
    let mut line = Line::attaching(Place::Beginning);
    assert_eq!(line.hears(&attach), Ok(()));
    assert!(line.talk.is_open());
}

fn another_link(differs: NotAsAsked) -> Result<(), Fault> {
    refused(EndingKind::AnotherLink(differs), None)
}

/// If one piece of a message says that it is settled, it is. Only the others need our word.
#[test]
fn a_message_can_come_settled_or_not() {
    for (case, pieces, says) in [
        ("settled", vec![event(5, WHOLE, b"ab")], &[][..]),
        (
            "not settled",
            vec![event(5, UNSETTLED, b"ab")],
            &["1: accept 5 to 5"],
        ),
        (
            "settled by its last piece",
            vec![event(5, MORE_UNSETTLED, b"a"), event(5, WHOLE, b"b")],
            &[],
        ),
        (
            "settled by its first piece",
            vec![event(5, MORE, b"a"), event(5, UNSETTLED, b"b")],
            &[],
        ),
        (
            "settled by none of its pieces",
            vec![event(5, MORE_UNSETTLED, b"a"), event(5, UNSETTLED, b"b")],
            &["1: accept 5 to 5"],
        ),
    ] {
        let mut line = Line::receiving();
        line.talk.wants(5);
        line.frames();
        line.hears(&pieces.concat()).unwrap();
        let said: Vec<_> = line.frames().iter().map(|frame| told(frame)).collect();
        assert_eq!(said, says, "{case}");
        assert_eq!(line.messages(), [b"ab"], "{case}");
    }
}

/// Our word can cover a settled one that stands between two others, and none outside of them.
#[test]
fn settled_and_unsettled_messages_can_be_mixed() {
    for (flags, says) in [
        ([UNSETTLED, UNSETTLED, UNSETTLED], "1: accept 5 to 7"),
        ([UNSETTLED, WHOLE, UNSETTLED], "1: accept 5 to 7"),
        ([WHOLE, UNSETTLED, WHOLE], "1: accept 6 to 6"),
    ] {
        let mut line = Line::receiving();
        line.talk.wants(5);
        line.frames();
        let events = [(5, b"a"), (6, b"b"), (7, b"c")];
        let rows: Vec<_> = (events.iter().zip(flags))
            .map(|((number, payload), flags)| event(*number, flags, *payload))
            .collect();
        line.hears(&rows.concat()).unwrap();
        line.says_of_events(&[says]);
        assert_eq!(line.messages(), [b"a", b"b", b"c"]);
    }
}

/// A settled message uses up its credit like any other, and counts like any other.
#[test]
fn the_counts_do_not_depend_on_who_settles() {
    for flags in [WHOLE, UNSETTLED] {
        let receiving = || {
            let mut line = Line::receiving();
            line.talk.wants(2);
            line.hears(&event(5, flags, b"a")).unwrap();
            line
        };
        // The count has gone round to 0 with this one.
        assert_eq!(receiving().hears(&events_flow(0, false)), Ok(()));
        assert_eq!(receiving().hears(&events_flow(1, false)), BROKEN);
        let mut line = receiving();
        line.hears(&event(6, flags, b"b")).unwrap();
        assert_eq!(line.hears(&event(7, flags, b"c")), BROKEN);
    }
}

#[test]
fn a_refusal_keeps_its_own_reason() {
    for (name, place, kind, condition) in [
        (
            "amqp:not-found",
            Place::Beginning,
            EndingKind::NotFound,
            Condition::NotFound,
        ),
        (
            "amqp:unauthorized-access",
            Place::Beginning,
            EndingKind::RightRefused,
            Condition::UnauthorizedAccess,
        ),
        (
            "amqp:resource-limit-exceeded",
            Place::Beginning,
            EndingKind::TooManyReaders,
            Condition::ResourceLimitExceeded,
        ),
        (
            "amqp:link:message-size-exceeded",
            Place::Beginning,
            EndingKind::MessageTooLarge,
            Condition::MessageSizeExceeded,
        ),
        (
            "com.microsoft:argument-error",
            Place::AtNumber(9),
            EndingKind::PlaceRefused,
            Condition::ArgumentError,
        ),
        (
            "com.microsoft:argument-error",
            at_offset("9"),
            EndingKind::PlaceRefused,
            Condition::ArgumentError,
        ),
        (
            "com.microsoft:georeplication:invalid-offset",
            at_offset("9"),
            EndingKind::PlaceRefused,
            Condition::InvalidOffset,
        ),
        // The beginning can't be refused, so this is about something else.
        (
            "com.microsoft:argument-error",
            Place::Beginning,
            EndingKind::Other,
            Condition::ArgumentError,
        ),
    ] {
        let mut line = Line::attaching(place);
        line.hears(&events_attach(NULL, 0)).unwrap();
        assert!(!line.talk.is_open());
        assert_eq!(line.talk.step(), Step::OpeningTheReceiver);
        let found = line.hears(&events_detach(&error(name)));
        assert_eq!(found, refused(kind, Some(condition)), "{name}");
    }
}

/// The hub can say yes first, and refuse the number behind it.
#[test]
fn a_place_can_be_refused_until_the_first_message() {
    let expression = "amqp.annotation.x-opt-sequence-number >= '9'";
    let reason = error("com.microsoft:argument-error");
    for (has_a_message, kind) in [(false, EndingKind::PlaceRefused), (true, EndingKind::Other)] {
        let mut line = Line::attaching(Place::AtNumber(9));
        line.hears(&good_attach(expression)).unwrap();
        line.talk.wants(1);
        if has_a_message {
            line.hears(&event(5, WHOLE, b"a")).unwrap();
        }
        let found = line.hears(&events_detach(&reason));
        assert_eq!(found, refused(kind, Some(Condition::ArgumentError)));
        assert_eq!(line.messages().len(), usize::from(has_a_message));
    }
}

#[test]
fn the_most_telling_ending_counts() {
    let stolen = events_detach(&error("amqp:link:stolen"));
    let bare_detach = events_detach(NULL);
    let bare_end = events_command(0x17, &[NULL]);
    let busy_end = events_command(0x17, &[&error("com.microsoft:server-busy")]);
    let bare_close = command(0, 0x18, &[NULL]);
    let forced_close = command(0, 0x18, &[&error("amqp:connection:forced")]);
    let stolen_end = events_command(0x17, &[&error("amqp:link:stolen")]);
    let taken_over = refused(EndingKind::TakenOver, Some(Condition::LinkStolen));
    let busy = refused(EndingKind::TooBusy, Some(Condition::ServerBusy));
    let forced = refused(EndingKind::Other, Some(Condition::ConnectionForced));
    let without = refused(EndingKind::ClosedWithoutReason, None);
    for (case, rows, expected) in [
        ("one alone", vec![&stolen], taken_over),
        (
            "nothing says why",
            vec![&bare_detach, &bare_end, &bare_close],
            without,
        ),
        (
            "the session says why",
            vec![&bare_detach, &busy_end, &forced_close],
            busy,
        ),
        (
            "the connection says why",
            vec![&bare_end, &forced_close],
            forced,
        ),
        (
            "the link's reason comes last",
            vec![&forced_close, &busy_end],
            busy,
        ),
        (
            "a takeover goes first",
            vec![&busy_end, &forced_close, &stolen_end],
            taken_over,
        ),
        (
            "what is between them doesn't matter",
            vec![&bare_detach, &frame(0, 0, &[]), &busy_end],
            busy,
        ),
        // It can't be read, so nothing behind it can be found.
        (
            "a broken frame",
            vec![&bare_detach, &vec![0, 0, 0, 1], &busy_end],
            without,
        ),
    ] {
        let bytes: Vec<u8> = rows.into_iter().flatten().copied().collect();
        assert_eq!(Line::receiving().hears(&bytes), expected, "{case}");
    }
}

/// The end of the tokens' session costs a token, and never the receiver.
#[test]
fn the_receiver_outlives_the_session_of_the_tokens() {
    let mut line = Line::receiving();
    line.talk.wants(2);
    line.frames();
    line.talk.token_outcome();
    line.hears(&end(&error("amqp:unauthorized-access")))
        .unwrap();
    line.says_of_events(&["0: end None"]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says_of_events(&["0: begin None"]);
    line.hears(&event(5, UNSETTLED, b"a")).unwrap();
    line.says_of_events(&["1: accept 5 to 5"]);
    assert_eq!(line.messages(), [b"a"]);
}

/// Each session has numbers of its own, and a renewal can come between two pieces of an event.
#[test]
fn a_renewal_does_not_touch_the_events() {
    let mut line = Line::receiving();
    line.talk.wants(5);
    line.frames();
    line.hears(&event(5, MORE, b"a")).unwrap();
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says_of_events(&[
        "0: flow from 0 window 2048 link 1 count 0 credit 1",
        "0: transfer 1 on 0: token-2",
    ]);
    line.hears(&piece(10, true, false, &answer("token-2", &int(200))))
        .unwrap();
    assert_eq!(line.talk.token_outcome(), TAKEN);
    line.hears(&event(5, WHOLE, b"b")).unwrap();
    line.hears(&event(6, WHOLE, b"c")).unwrap();
    assert_eq!(line.messages(), [&b"ab"[..], b"c"]);
    // The receiver doesn't begin again with the second token.
    line.says_of_events(&[]);
}

/// No part of a message comes out, even if it ends where a section ends.
#[test]
fn half_a_message_is_none() {
    let ends = [
        events_detach(NULL),
        events_command(0x17, &[NULL]),
        command(0, 0x18, &[NULL]),
    ];
    for bytes in ends {
        let mut line = Line::receiving();
        line.talk.wants(5);
        let half = event(5, MORE, &[0x00, 0x53, 0x75, 0xa0, 1, b'a']);
        line.hears(&half).unwrap();
        assert!(line.hears(&bytes).is_err());
        assert!(line.messages().is_empty());
    }
}

#[test]
fn a_message_goes_on_within_two_minutes() {
    let mut line = Line::receiving();
    line.talk.wants(5);
    line.frames();
    let began = line.now;
    line.hears(&event(5, MORE, b"a")).unwrap();
    let minute = Duration::from_secs(60);
    // Signs of life and empty pieces don't count for it.
    line.now = began + minute;
    line.hears(&event(5, MORE, b"")).unwrap();
    line.hears(&frame(0, 0, &[])).unwrap();
    line.frames();
    // Our next sign of life would be due at that moment too.
    assert_eq!(line.talk.wakes_at(false), Some(began + 2 * minute));
    let soon = began + 2 * minute;
    assert_eq!(line.talk.looks(soon - Duration::from_millis(1)), Ok(()));
    let broken = refused(EndingKind::ConnectionFailed, None);
    assert_eq!(line.talk.looks(soon), broken);
    // A byte of it does.
    line.hears(&event(5, MORE, b"b")).unwrap();
    assert_eq!(line.talk.looks(soon), Ok(()));
    // Between two messages, only the connection's own silence counts.
    line.hears(&event(5, WHOLE, b"c")).unwrap();
    line.now = began + 10 * minute;
    line.hears(&frame(0, 0, &[])).unwrap();
    assert_eq!(line.talk.looks(line.now), Ok(()));
}

#[test]
fn what_breaks_the_rules_ends_the_receiver() {
    let ahead = events_flow(1, false);
    let lost = [event(5, WHOLE, b"a"), event(7, WHOLE, b"b")].concat();
    let taken_back = {
        let fields: [&[u8]; 10] = [
            &uint(LINK),
            &uint(5),
            &binary(&[1]),
            &uint(0),
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            TRUE,
        ];
        events_command(0x14, &fields)
    };
    let other_link = events_command(0x14, &[&uint(LINK + 1), &uint(5), &binary(&[1]), &uint(0)]);
    for (case, bytes) in [
        ("the hub is ahead of us", ahead),
        ("a number is missing", lost),
        ("taken back", taken_back),
        ("another link", other_link),
        ("a second attach", good_attach(FROM_THE_BEGINNING)),
        (
            "a detach for another link",
            events_command(0x16, &[&uint(LINK + 1), TRUE, NULL]),
        ),
        (
            "a session on a channel in use",
            command(EVENTS, 0x11, &[&ushort(0), &uint(0), &uint(0), &uint(0)]),
        ),
    ] {
        let mut line = Line::receiving();
        line.talk.wants(5);
        line.frames();
        assert_eq!(line.hears(&bytes), BROKEN, "{case}");
    }
}

#[test]
fn a_flow_that_is_level_or_behind_is_fine() {
    let mut line = Line::receiving();
    line.hears(&events_flow(u32::MAX, false)).unwrap();
    line.says_of_events(&[]);
    line.hears(&events_flow(u32::MAX - 1, true)).unwrap();
    line.says_of_events(&["1: flow from 4294967295 window 2048 link 0 count 4294967295 credit 0"]);
}

#[test]
fn a_message_has_a_largest_size() {
    let part = vec![0; 1 << 15];
    let mut line = Line::receiving();
    line.talk.wants(5);
    for _ in 0..MOST_BYTES_OF_A_MESSAGE / part.len() {
        line.hears(&event(5, MORE, &part)).unwrap();
    }
    line.hears(&event(5, WHOLE, b"")).unwrap();
    assert_eq!(line.messages()[0].len(), MOST_BYTES_OF_A_MESSAGE);

    let mut line = Line::receiving();
    line.talk.wants(5);
    for _ in 0..MOST_BYTES_OF_A_MESSAGE / part.len() {
        line.hears(&event(5, MORE, &part)).unwrap();
    }
    let found = line.hears(&event(5, MORE, b"a"));
    assert_eq!(found, refused(EndingKind::MessageTooLarge, None));
}

/// More than two windows full. Our word on a message doesn't open the window, so it doesn't matter whether the hub needs one. No call of the program's is
/// needed for the frames.
#[test]
fn many_messages_come_one_after_another() {
    for (flags, needs_our_word) in [(WHOLE, 0), (UNSETTLED, 6_000)] {
        let mut line = Line::receiving();
        line.talk.wants(6_000);
        line.frames();
        let mut accepted = 0;
        for number in 0..6_000 {
            line.hears(&event(number, flags, b"a")).unwrap();
            for said in line.frames().iter().map(|frame| told(frame)) {
                if said == format!("1: accept {number} to {number}") {
                    accepted += 1;
                } else {
                    assert!(said.starts_with("1: flow from "), "{said}");
                }
            }
        }
        assert_eq!((accepted, line.messages().len()), (needs_our_word, 6_000));
    }
}

/// Nobody could tell any more whom a frame there is for.
#[test]
fn the_two_sessions_cannot_share_a_channel() {
    let mut line = Line::with_a_token(Place::Beginning);
    line.frames();
    let window = uint(100);
    let begin = command(
        HUBS,
        0x11,
        &[&ushort(1), &uint(0), &window, &window, &uint(7)],
    );
    assert_eq!(line.hears(&begin), BROKEN);
}

/// The hub takes no frame that is large enough for our `attach`.
#[test]
fn a_frame_that_cannot_be_written_is_the_end() {
    let mut line = Line::with_a_token(Place::Beginning);
    line.frames();
    line.hears(&events_begin()).unwrap();
    line.talk.largest = 100;
    assert_eq!(
        line.talk.next_frame(line.now).err(),
        Some(Fault::BROKEN_ANSWER)
    );
    // Nothing is due any more, though a sign of life would be.
    line.now += Duration::from_secs(60);
    assert!(matches!(line.talk.next_frame(line.now), Ok(None)));
    assert!(line.talk.close().is_some());
}
