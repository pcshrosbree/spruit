//! Rows of frames. The hub's side is written by hand here, and ours is told in words, so that a row reads like a conversation.

use azure_core::credentials::Secret;

use super::session::room_left;
use super::token_exchange::{HubToken, TokenOutcome};
use super::*;
use crate::live::amqp::read::Role;
use crate::live::hub::Place;
use crate::live::items::Items;
use crate::live::sections::{Body, Sections};
use crate::live::tests::bytes::{NULL, TRUE, binary, list, map, string, symbol};
use crate::live::tests::frames::{
    SECRET, answer, boolean, command, described, error, frame, int, open, open_with, outcome, uint,
    ushort, ways,
};
use crate::live::value::Value;

mod event_link_tests;

const TOKEN: &str = "made-up-token";
const ADDRESS: &str = "hub/ConsumerGroups/$Default/Partitions/0";
const RUNS_OUT: Duration = Duration::from_secs(1_800_000_000);
const TAKEN: Option<TokenOutcome> = Some(TokenOutcome::Taken { runs_out: RUNS_OUT });
/// The channel that the hub chooses for the tokens' session, and its handles there. Both are the other way round than ours.
const HUBS: u16 = 1;
const QUESTIONS: u32 = 1;
const ANSWERS: u32 = 0;

/// The hub's answer to our `begin`. Its numbers begin just before they go round.
fn begin(window: u32) -> Vec<u8> {
    command(
        HUBS,
        0x11,
        &[
            &ushort(0),
            &uint(u32::MAX),
            &uint(window),
            &uint(5_000),
            &uint(255),
        ],
    )
}

/// The hub's end of our link for questions.
fn takes_questions(pair: u64) -> Vec<u8> {
    let target = described(0x29, &[&string("$cbs")]);
    attach(&format!("c-tokens-{pair}"), QUESTIONS, true, NULL, &target)
}

/// The hub's end of our link for answers.
fn gives_answers(pair: u64) -> Vec<u8> {
    let source = described(0x28, &[&string("$cbs")]);
    attach(&format!("c-answers-{pair}"), ANSWERS, false, &source, NULL)
}

fn attach(name: &str, handle: u32, is_receiver: bool, source: &[u8], target: &[u8]) -> Vec<u8> {
    let count = uint(u32::MAX);
    command(
        HUBS,
        0x12,
        &[
            &string(name),
            &uint(handle),
            &boolean(is_receiver),
            NULL,
            NULL,
            source,
            target,
            NULL,
            NULL,
            if is_receiver { NULL } else { &count },
        ],
    )
}

/// The hub has seen `seen` frames and messages of ours, and gives room for so many more.
fn flow(seen: u32, window: u32, credit: u32, drain: bool, echo: bool) -> Vec<u8> {
    flow_of(QUESTIONS, seen, window, credit, drain, echo)
}

/// Nobody looks at the number of the hub's own next frame in it.
fn flow_of(handle: u32, seen: u32, window: u32, credit: u32, drain: bool, echo: bool) -> Vec<u8> {
    command(
        HUBS,
        0x13,
        &[
            &uint(seen),
            &uint(window),
            &uint(0),
            &uint(5_000),
            &uint(handle),
            &uint(seen),
            &uint(credit),
            NULL,
            &boolean(drain),
            &boolean(echo),
        ],
    )
}

/// A piece of a message on the link for answers.
fn piece(number: u32, is_settled: bool, more: bool, payload: &[u8]) -> Vec<u8> {
    let contents = described(
        0x14,
        &[
            &uint(ANSWERS),
            &uint(number),
            &binary(&[1]),
            &uint(0),
            &boolean(is_settled),
            &boolean(more),
        ],
    );
    frame(0, HUBS, &[contents, payload.to_vec()].concat())
}

fn detach(handle: u32, reason: &[u8]) -> Vec<u8> {
    command(HUBS, 0x16, &[&uint(handle), TRUE, reason])
}

fn end(reason: &[u8]) -> Vec<u8> {
    command(HUBS, 0x17, &[reason])
}

/// What a frame of ours says.
fn told(bytes: &[u8]) -> String {
    if bytes == SASL_HEADER {
        return "header of the login".to_owned();
    }
    if bytes == AMQP_HEADER {
        return "header".to_owned();
    }
    let (frame, size) = first_frame(bytes, LARGEST_FRAME).ok().flatten().unwrap();
    assert_eq!(size, bytes.len());
    let channel = frame.channel;
    if frame.kind == FrameKind::Sasl {
        let text = String::from_utf8_lossy(frame.contents);
        let way = ["MSSBCBS", "ANONYMOUS"]
            .into_iter()
            .find(|way| text.contains(way));
        return format!("log in with {}", way.unwrap());
    }
    if frame.contents.is_empty() {
        return "sign of life".to_owned();
    }
    let says = match Command::read(frame.contents).ok().unwrap() {
        Command::Open(open) => format!(
            "open {} {} {:?}",
            open.max_frame_size, open.channel_max, open.idle_time_out
        ),
        Command::Begin(begin) => format!("begin {:?}", begin.remote_channel),
        Command::Attach(attach) => {
            let source = attach.source.unwrap().address.unwrap_or("-").to_owned();
            let target = attach.target.unwrap().address.unwrap_or("-");
            let role = attach.role;
            format!(
                "attach {} {} {role:?} {source} {target}",
                attach.handle, attach.name
            )
        }
        Command::Flow(flow) => {
            let link = flow.link.map(|link| {
                let drain = if link.drain { " drained" } else { "" };
                format!(
                    " link {} count {} credit {}{drain}",
                    link.handle,
                    link.delivery_count.unwrap(),
                    link.credit.unwrap()
                )
            });
            format!(
                "flow from {} window {}{}",
                flow.next_incoming_id.unwrap(),
                flow.incoming_window,
                link.unwrap_or_default()
            )
        }
        Command::Transfer(piece) => {
            assert_eq!(piece.settled, Some(true));
            assert!(!piece.more);
            let sections = Sections::split(piece.payload).unwrap();
            let mut fields = Items::new(sections.properties.unwrap());
            let Some(Value::String(name)) = fields.next().unwrap() else {
                panic!("a question without a name");
            };
            format!(
                "transfer {} on {}: {name}",
                piece.delivery_id.unwrap(),
                piece.handle
            )
        }
        Command::Disposition(said) => {
            assert!(said.is_settled && said.role == Role::Receiver);
            format!("accept {} to {}", said.first, said.last)
        }
        Command::Detach(detach) => format!("detach {}", detach.handle),
        Command::End(reason) => format!("end {reason:?}"),
        Command::Close(reason) => return format!("close {reason:?}"),
    };
    format!("{channel}: {says}")
}

struct Line {
    talk: Talk,
    now: Instant,
    /// What the talk hasn't used yet.
    rest: Vec<u8>,
}

impl Line {
    fn new() -> Self {
        Self::at(Place::Beginning)
    }

    fn at(place: Place) -> Self {
        let names = Names {
            container: "c".to_owned(),
            host: "namespace.example".to_owned(),
            audience: "amqp://namespace.example/hub".to_owned(),
        };
        let now = Instant::now();
        Self {
            talk: Talk::new(names, wanted(place), token(TOKEN, RUNS_OUT), now),
            now,
            rest: Vec::new(),
        }
    }

    fn hears(&mut self, bytes: &[u8]) -> Result<(), Fault> {
        self.rest.extend_from_slice(bytes);
        let used = self.talk.hears(&self.rest, self.now)?;
        self.rest = self.rest[used..].to_vec();
        Ok(())
    }

    /// All that is due now.
    fn frames(&mut self) -> Vec<Vec<u8>> {
        std::iter::from_fn(|| self.talk.next_frame(self.now).unwrap())
            .map(|frame| frame.bytes().to_vec())
            .collect()
    }

    /// But for what is said about the events, which has tests of its own.
    #[track_caller]
    fn says(&mut self, expected: &[&str]) {
        let said = self.frames().into_iter().map(|frame| told(&frame));
        let said: Vec<_> = said.filter(|said| !said.starts_with("1: ")).collect();
        assert_eq!(said, expected);
    }

    /// The hub says this, and nothing is wrong with it.
    #[track_caller]
    fn after(&mut self, bytes: &[u8], expected: &[&str]) {
        self.hears(bytes).unwrap();
        self.says(expected);
    }

    /// Up to the hub's `open`.
    fn opened() -> Self {
        let mut line = Self::new();
        line.frames();
        let first = [SASL_HEADER.to_vec(), ways(&["EXTERNAL", "MSSBCBS"])].concat();
        line.hears(&first).unwrap();
        line.frames();
        line.hears(&outcome(0)).unwrap();
        line.frames();
        line.hears(&[AMQP_HEADER.to_vec(), open()].concat())
            .unwrap();
        line
    }

    /// Up to the hub's two `attach`.
    fn attached() -> Self {
        let mut line = Self::opened();
        line.says(&["0: begin None"]);
        line.hears(&begin(100)).unwrap();
        line.frames();
        line.hears(&[takes_questions(0), gives_answers(0)].concat())
            .unwrap();
        line.says(&["0: flow from 4294967295 window 2048 link 1 count 4294967295 credit 1"]);
        line
    }

    /// The token has gone out.
    fn asked() -> Self {
        let mut line = Self::attached();
        line.after(
            &flow(0, 100, 10, false, false),
            &["0: transfer 0 on 0: token-1"],
        );
        line
    }

    /// The token has been taken.
    fn signed_in() -> Self {
        let mut line = Self::asked();
        line.after(
            &piece(9, true, false, &answer("token-1", &int(200))),
            &[] as &[&str],
        );
        assert_eq!(line.talk.token_outcome(), TAKEN);
        line
    }
}

fn wanted(place: Place) -> Wanted {
    Wanted {
        address: ADDRESS.to_owned(),
        place,
    }
}

fn token(text: &str, runs_out: Duration) -> HubToken {
    HubToken {
        token: Secret::new(text.to_owned()),
        runs_out,
    }
}

fn not_taken(kind: EndingKind, condition: Option<Condition>) -> Option<TokenOutcome> {
    Some(TokenOutcome::NotTaken(Fault { kind, condition }))
}

#[test]
fn a_token_goes_out_once_all_before_it_is_good() {
    let mut line = Line::new();
    line.says(&["header of the login"]);
    line.after(&SASL_HEADER, &[]);
    line.after(&ways(&["ANONYMOUS", "MSSBCBS"]), &["log in with MSSBCBS"]);
    line.after(&outcome(0), &["header", "0: open 65536 1 Some(60000)"]);
    line.after(&AMQP_HEADER, &[]);
    line.after(&open(), &["0: begin None"]);
    line.after(
        &begin(100),
        &[
            "0: attach 0 c-tokens-0 Sender c-address-0 $cbs",
            "0: attach 1 c-answers-0 Receiver $cbs c-address-0",
        ],
    );
    line.after(&takes_questions(0), &[]);
    // Room for a token alone isn't enough: its answer needs a link.
    line.after(&flow(0, 100, 10, false, false), &[]);
    line.after(
        &gives_answers(0),
        &[
            "0: flow from 4294967295 window 2048 link 1 count 4294967295 credit 1",
            "0: transfer 0 on 0: token-1",
        ],
    );
    assert_eq!(line.talk.token_outcome(), None);
    line.after(&piece(9, true, false, &answer("token-1", &int(202))), &[]);
    assert_eq!(line.talk.token_outcome(), TAKEN);
    assert_eq!(line.talk.token_outcome(), None);

    // The next one goes over the same links, with a credit of its own for the answer. The hub's counts have gone round.
    let later = RUNS_OUT + Duration::from_secs(3_600);
    line.talk.takes_a_token(token(TOKEN, later));
    line.says(&[
        "0: flow from 0 window 2048 link 1 count 0 credit 1",
        "0: transfer 1 on 0: token-2",
    ]);
    line.after(
        &piece(10, false, false, &answer("token-2", &int(200))),
        &["0: accept 10 to 10"],
    );
    let taken = TokenOutcome::Taken { runs_out: later };
    assert_eq!(line.talk.token_outcome(), Some(taken));
}

#[test]
fn the_message_with_the_token_has_what_a_hub_wants() {
    let mut line = Line::attached();
    line.hears(&flow(0, 100, 10, false, false)).unwrap();
    let frames = line.frames();
    let (frame, _) = first_frame(&frames[0], LARGEST_FRAME)
        .ok()
        .flatten()
        .unwrap();
    let Ok(Command::Transfer(transfer)) = Command::read(frame.contents) else {
        panic!("no message");
    };
    let sections = Sections::split(transfer.payload).unwrap();
    let mut properties = Items::new(sections.properties.unwrap());
    for expected in [
        Value::String("token-1"),
        Value::Null,
        Value::Null,
        Value::Null,
        Value::String("c-address-0"),
    ] {
        assert!(properties.next().unwrap() == Some(expected));
    }
    let mut entries = Items::new(sections.application_properties.unwrap());
    for (key, value) in [
        ("operation", Value::String("put-token")),
        ("type", Value::String("jwt")),
        ("name", Value::String("amqp://namespace.example/hub")),
        ("expiration", Value::Timestamp(1_800_000_000_000)),
    ] {
        assert!(entries.next_entry().unwrap() == Some((Value::String(key), value)));
    }
    assert!(entries.next_entry().unwrap().is_none());
    let Body::Encoded(body) = sections.body else {
        panic!("the body is no value");
    };
    assert!(body.ends_with(TOKEN.as_bytes()));
}

#[test]
fn it_is_the_same_byte_by_byte() {
    let row = [
        SASL_HEADER.to_vec(),
        ways(&["EXTERNAL", "MSSBCBS"]),
        outcome(0),
        AMQP_HEADER.to_vec(),
        open(),
        begin(100),
        [takes_questions(0), gives_answers(0)].concat(),
        flow(0, 100, 10, false, false),
        frame(0, 0, &[]),
        piece(9, true, false, &answer("token-1", &int(200))),
    ];
    let mut line = Line::new();
    line.frames();
    for part in row {
        for byte in part {
            line.hears(&[byte]).unwrap();
        }
        assert!(line.rest.is_empty());
        line.frames();
    }
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

#[test]
fn a_login_that_we_do_not_expect_ends_the_connection() {
    let broken = Fault::BROKEN_ANSWER;
    let other = Fault::of(EndingKind::Other);
    let login = |rows: &[&[u8]]| {
        let mut line = Line::new();
        line.frames();
        for bytes in rows {
            line.hears(bytes)?;
            line.frames();
        }
        Ok(())
    };
    let good = ways(&["EXTERNAL", "MSSBCBS"]);
    let in_the_wrong_frame = [&good[..5], &[0], &good[6..]].concat();
    let rows: [(&str, &[&[u8]], Fault); 12] = [
        (
            "the ways in a frame of AMQP",
            &[&SASL_HEADER, &in_the_wrong_frame],
            broken,
        ),
        ("another header", &[&AMQP_HEADER], broken),
        (
            "no way",
            &[&SASL_HEADER, &ways(&["EXTERNAL", "PLAIN"])],
            broken,
        ),
        ("a sign of life", &[&SASL_HEADER, &frame(1, 0, &[])], broken),
        ("AMQP too early", &[&SASL_HEADER, &open()], broken),
        ("an outcome too early", &[&SASL_HEADER, &outcome(0)], broken),
        ("the ways twice", &[&SASL_HEADER, &good, &good], broken),
        ("refused", &[&SASL_HEADER, &good, &outcome(1)], other),
        (
            "a fault of the hub's",
            &[&SASL_HEADER, &good, &outcome(4)],
            other,
        ),
        (
            "no such outcome",
            &[&SASL_HEADER, &good, &outcome(5)],
            broken,
        ),
        (
            "another second header",
            &[&SASL_HEADER, &good, &outcome(0), &SASL_HEADER],
            broken,
        ),
        (
            "the login goes on",
            &[&SASL_HEADER, &good, &outcome(0), &AMQP_HEADER, &outcome(0)],
            broken,
        ),
    ];
    for (case, row, expected) in rows {
        assert_eq!(login(row), Err(expected), "{case}");
    }
}

#[test]
fn without_the_first_way_the_second_one_does() {
    let mut line = Line::new();
    line.frames();
    line.hears(&SASL_HEADER).unwrap();
    line.after(
        &ways(&["ANONYMOUS", "EXTERNAL"]),
        &["log in with ANONYMOUS"],
    );
}

fn at_the_open() -> Line {
    let mut line = Line::new();
    line.frames();
    line.hears(&[SASL_HEADER.to_vec(), ways(&["MSSBCBS", "EXTERNAL"])].concat())
        .unwrap();
    line.frames();
    line.hears(&outcome(0)).unwrap();
    line.frames();
    line.hears(&AMQP_HEADER).unwrap();
    line
}

#[test]
fn an_open_is_held_against_our_needs() {
    let on_another_channel = [&open()[..6], &[0, 1], &open()[8..]].concat();
    for (case, bytes) in [
        ("frames that are too small", open_with(511, 1, 0)),
        ("one channel alone", open_with(512, 0, 0)),
        ("too impatient", open_with(512, 1, 4_999)),
        ("another channel", on_another_channel),
        ("no open", begin(100)),
        ("a sign of life", frame(0, 0, &[])),
        ("a close", command(0, 0x18, &[NULL])),
    ] {
        let mut line = at_the_open();
        assert_eq!(line.hears(&bytes), Err(Fault::BROKEN_ANSWER), "{case}");
        assert!(line.talk.close().is_none(), "{case}");
    }
    for bytes in [open_with(512, 1, 5_000), open_with(u32::MAX, 1, 0)] {
        let mut line = at_the_open();
        line.after(&bytes, &["0: begin None"]);
        assert_eq!(told(line.talk.close().unwrap().bytes()), "close None");
    }
    assert_eq!(Line::opened().hears(&open()), Err(Fault::BROKEN_ANSWER));
}

#[test]
fn an_open_that_is_none_has_its_reason_in_the_close() {
    let failed = map(&[&symbol("amqp:connection-establishment-failed"), TRUE]);
    let open = command(
        0,
        0x10,
        &[
            &string(SECRET),
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            NULL,
            &failed,
        ],
    );
    let mut line = at_the_open();
    line.after(&open, &[]);
    line.after(&frame(0, 0, &[]), &[]);
    let expected = Fault {
        kind: EndingKind::TooBusy,
        condition: Some(Condition::ServerBusy),
    };
    let close = command(0, 0x18, &[&error("com.microsoft:server-busy")]);
    assert_eq!(line.hears(&close), Err(expected));

    let mut line = at_the_open();
    line.hears(&open).unwrap();
    assert_eq!(line.hears(&begin(100)), Err(Fault::BROKEN_ANSWER));
}

#[test]
fn a_close_ends_all_with_its_reason() {
    for (reason, kind, condition) in [
        (NULL.to_vec(), EndingKind::ClosedWithoutReason, None),
        (
            error("amqp:connection:forced"),
            EndingKind::Other,
            Some(Condition::ConnectionForced),
        ),
        (
            error("amqp:unauthorized-access"),
            EndingKind::RightRefused,
            Some(Condition::UnauthorizedAccess),
        ),
        (error(SECRET), EndingKind::Other, Some(Condition::Unknown)),
    ] {
        // On the channel of a session it is the connection's all the same.
        for channel in [0, HUBS] {
            let close = command(channel, 0x18, &[&reason]);
            let found = Line::signed_in().hears(&close);
            assert_eq!(found, Err(Fault { kind, condition }));
            // Until the hub has taken a token, it is that token which gives no right.
            let kind = if kind == EndingKind::RightRefused {
                EndingKind::TokenRefused
            } else {
                kind
            };
            let found = Line::asked().hears(&close);
            assert_eq!(found, Err(Fault { kind, condition }));
        }
    }
}

#[test]
fn signs_of_life_go_out_and_are_wanted() {
    let mut line = Line::signed_in();
    let began = line.now;
    assert_eq!(
        line.talk.wakes_at(true),
        Some(began + Duration::from_secs(60))
    );
    line.now += Duration::from_millis(59_999);
    line.says(&[]);
    line.now += Duration::from_millis(1);
    line.says(&["sign of life"]);
    // Half of the hub's time has begun again. Ours goes on.
    line.now = began + Duration::from_millis(119_999);
    assert_eq!(line.talk.looks(line.now), Ok(()));
    line.now += Duration::from_millis(1);
    let silent = Err(Fault::of(EndingKind::ConnectionFailed));
    assert_eq!(line.talk.looks(line.now), silent);
    // A part of a frame is a sign too.
    line.hears(&[0]).unwrap();
    assert_eq!(line.talk.looks(line.now), Ok(()));
}

#[test]
fn a_hub_that_names_no_time_gets_no_sign_of_life() {
    let mut line = at_the_open();
    line.after(&open_with(512, 1, 0), &["0: begin None"]);
    line.now += Duration::from_secs(3_600);
    line.says(&[]);
}

#[test]
fn a_no_costs_the_session_of_the_token() {
    for (status, kind) in [
        (int(401), EndingKind::TokenRefused),
        (int(404), EndingKind::NotFound),
        (int(500), EndingKind::Other),
        (int(0), EndingKind::Other),
        (string("200"), EndingKind::BrokenAnswer),
        (NULL.to_vec(), EndingKind::BrokenAnswer),
    ] {
        let mut line = Line::asked();
        line.after(
            &piece(9, false, false, &answer("token-1", &status)),
            &["0: accept 9 to 9", "0: end None"],
        );
        assert_eq!(line.talk.token_outcome(), not_taken(kind, None));
    }
}

#[test]
fn an_answer_to_another_question_is_passed_over() {
    let mut line = Line::asked();
    for (number, message) in [
        (9, answer("token-0", &int(401))),
        (10, answer("token-11", &int(401))),
        // Without the name of a question, or without anything.
        (11, described(0x73, &[&string("token-1")])),
        (12, vec![]),
    ] {
        let credit = format!(
            "0: flow from {} window 2048 link 1 count {} credit 1",
            number - 9,
            number - 9
        );
        line.after(&piece(number, true, false, &message), &[&credit]);
        assert_eq!(line.talk.token_outcome(), None);
    }
    line.hears(&piece(13, true, false, &answer("token-1", &int(200))))
        .unwrap();
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

#[test]
fn an_answer_that_is_no_message_costs_the_exchange() {
    let mut line = Line::asked();
    line.hears(&piece(9, true, false, &[0xff])).unwrap();
    let expected = not_taken(EndingKind::BrokenAnswer, None);
    assert_eq!(line.talk.token_outcome(), expected);
}

/// Our question has gone out settled, so a word on it is one too many. It does no harm.
#[test]
fn a_word_on_our_question_is_passed_over() {
    let mut line = Line::asked();
    let accepts = command(
        HUBS,
        0x15,
        &[TRUE, &uint(0), &uint(0), TRUE, &described(0x24, &[])],
    );
    line.after(&accepts, &[]);
    line.after(&piece(9, true, false, &answer("token-1", &int(200))), &[]);
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

#[test]
fn only_the_connection_has_an_open_and_a_close() {
    for (code, field) in [(0x10, string("hub")), (0x18, NULL.to_vec())] {
        let mut line = Line::asked();
        let on_the_session = command(HUBS, code, &[&field]);
        let found = line.hears(&on_the_session);
        if code == 0x10 {
            assert_eq!(found, Err(Fault::BROKEN_ANSWER));
        } else {
            // A `close` ends the connection wherever it comes.
            assert_eq!(found, Err(Fault::of(EndingKind::ClosedWithoutReason)));
        }
    }
}

/// The token has been let go of, and the hub has no link for the next one either.
#[test]
fn a_refused_link_is_no_news_if_no_token_waits() {
    let mut line = Line::opened();
    line.frames();
    line.hears(&begin(100)).unwrap();
    line.frames();
    line.talk.lets_go_of_the_token();
    line.after(&attach("c-tokens-0", QUESTIONS, true, NULL, NULL), &[]);
    line.after(&gives_answers(0), &[]);
    line.after(
        &detach(QUESTIONS, &error("amqp:not-found")),
        &["0: end None"],
    );
    assert_eq!(line.talk.token_outcome(), None);
    // The next one gets a session of its own.
    line.after(&end(NULL), &[]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&["0: begin None"]);
}

/// Its time was over before the hub's `open` had come.
#[test]
fn a_session_can_be_given_up_before_it_begins() {
    let mut line = Line::opened();
    line.talk.gives_the_token_up();
    line.says(&[]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&["0: begin None"]);
}

/// The hub's refusal of a link has two parts. The token never goes out.
#[test]
fn a_link_that_the_hub_refuses_gets_no_token() {
    let refused = |attach: Vec<u8>, handle: u32, reason: &str| {
        let mut line = Line::opened();
        line.frames();
        line.hears(&begin(100)).unwrap();
        line.frames();
        line.hears(&attach).unwrap();
        // It isn't kept until the reason comes.
        assert!(!line.talk.tokens.holds_a_token());
        let other = if handle == QUESTIONS {
            gives_answers(0)
        } else {
            [takes_questions(0), flow(0, 100, 10, false, false)].concat()
        };
        line.after(&other, &[]);
        line.after(&detach(handle, &error(reason)), &["0: end None"]);
        line.talk.token_outcome()
    };
    let questions = attach("c-tokens-0", QUESTIONS, true, NULL, NULL);
    let expected = not_taken(EndingKind::NotFound, Some(Condition::NotFound));
    assert_eq!(refused(questions, QUESTIONS, "amqp:not-found"), expected);
    let answers = attach("c-answers-0", ANSWERS, false, NULL, NULL);
    let expected = not_taken(
        EndingKind::TokenRefused,
        Some(Condition::UnauthorizedAccess),
    );
    assert_eq!(
        refused(answers, ANSWERS, "amqp:unauthorized-access"),
        expected
    );
}

#[test]
fn a_link_to_somewhere_else_gets_no_token() {
    let target = |address: &[u8]| described(0x29, &[address]);
    let source = |address: &[u8]| described(0x28, &[address]);
    for (attach, is_good) in [
        (
            attach("c-tokens-0", QUESTIONS, true, NULL, &target(&string("hub"))),
            false,
        ),
        (
            attach("c-tokens-0", QUESTIONS, true, NULL, &target(NULL)),
            true,
        ),
        (
            attach(
                "c-tokens-0",
                QUESTIONS,
                true,
                NULL,
                &target(&string("$CBS")),
            ),
            true,
        ),
        (
            attach("c-answers-0", ANSWERS, false, &source(&string("hub")), NULL),
            false,
        ),
        (
            attach("c-answers-0", ANSWERS, false, &source(NULL), NULL),
            true,
        ),
    ] {
        let mut line = Line::opened();
        line.frames();
        line.hears(&begin(100)).unwrap();
        line.frames();
        line.hears(&attach).unwrap();
        let expected = (!is_good).then_some(TokenOutcome::NotTaken(Fault::BROKEN_ANSWER));
        assert_eq!(line.talk.token_outcome(), expected);
    }
}

#[test]
fn what_nobody_asked_for_ends_the_connection() {
    let cbs = described(0x28, &[&string("$cbs")]);
    let other_link = frame(
        0,
        HUBS,
        &described(0x14, &[&uint(QUESTIONS), &uint(9), &binary(&[1]), &uint(0)]),
    );
    let ours = |channel: u16| {
        command(
            channel,
            0x11,
            &[&ushort(0), &uint(0), &uint(1), &uint(1), &uint(1)],
        )
    };
    let ours_to_none = command(3, 0x11, &[NULL, &uint(0), &uint(1), &uint(1), &uint(1)]);
    for (case, bytes) in [
        ("a session of the hub's", ours_to_none),
        ("a second answer to our begin", ours(8)),
        ("the same once more", ours(HUBS)),
        ("a channel that is nobody's", command(3, 0x17, &[NULL])),
        ("a link that is there", gives_answers(0)),
        (
            "the same link under another handle",
            attach("c-answers-0", 5, false, &cbs, NULL),
        ),
        (
            "a link that nobody knows",
            attach("other", 42, false, &cbs, NULL),
        ),
        ("a message on the other link", other_link),
        ("a flow for no link", flow_of(42, 0, 1, 1, false, false)),
        ("a detach for no link", detach(42, NULL)),
        ("a login", outcome(0)),
        (
            "a command in a frame of the login",
            frame(1, HUBS, &described(0x17, &[NULL])),
        ),
        ("no command", frame(0, HUBS, &[0x40])),
        ("a frame that is too large", vec![0, 1, 0, 1]),
    ] {
        let mut line = Line::asked();
        assert_eq!(line.hears(&bytes), Err(Fault::BROKEN_ANSWER), "{case}");
    }
}

#[test]
fn the_same_handle_or_channel_cannot_be_two_things() {
    let mut line = Line::opened();
    line.frames();
    line.hears(&begin(100)).unwrap();
    line.frames();
    line.hears(&takes_questions(0)).unwrap();
    let source = described(0x28, &[&string("$cbs")]);
    let second = attach("c-answers-0", QUESTIONS, false, &source, NULL);
    assert_eq!(line.hears(&second), Err(Fault::BROKEN_ANSWER));

    // The right name at the wrong end.
    let mut line = Line::opened();
    line.frames();
    line.hears(&begin(100)).unwrap();
    line.frames();
    let wrong = attach("c-tokens-0", QUESTIONS, false, &source, NULL);
    assert_eq!(line.hears(&wrong), Err(Fault::BROKEN_ANSWER));
}

/// Neither handle is in use, so only the name can tell.
#[test]
fn a_link_cannot_be_there_twice() {
    let mut line = Line::opened();
    line.frames();
    line.hears(&begin(100)).unwrap();
    line.frames();
    line.hears(&gives_answers(0)).unwrap();
    let source = described(0x28, &[&string("$cbs")]);
    let again = attach("c-answers-0", QUESTIONS, false, &source, NULL);
    assert_eq!(line.hears(&again), Err(Fault::BROKEN_ANSWER));
}

#[test]
fn a_token_waits_for_credit_and_for_room() {
    let mut line = Line::attached();
    line.after(&flow(0, 100, 0, false, false), &[]);
    line.after(&flow(0, 0, 1, false, false), &[]);
    line.after(
        &flow(0, 1, 1, false, false),
        &["0: transfer 0 on 0: token-1"],
    );
    line.hears(&piece(9, true, false, &answer("token-1", &int(200))))
        .unwrap();
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    let credit = "0: flow from 0 window 2048 link 1 count 0 credit 1";
    line.says(&[credit]);
    // It is about the time before the first token: that one has used up what it gives.
    line.after(&flow(0, 1, 1, false, false), &[]);
    line.after(
        &flow(1, 1, 1, false, false),
        &["0: transfer 1 on 0: token-2"],
    );
}

#[test]
fn the_room_that_is_left_is_never_below_nothing() {
    assert_eq!(room_left(5, 3, 10), 8);
    assert_eq!(room_left(5, 3, 1), 0);
    assert_eq!(room_left(1, u32::MAX, 10), 8);
    assert_eq!(room_left(0, 0, u32::MAX), u32::MAX);
    // The hub says that it has seen what never went out.
    assert_eq!(room_left(5, 6, 10), 0);
}

#[test]
fn a_hub_that_asks_gets_an_answer() {
    let mut line = Line::signed_in();
    line.after(
        &flow(1, 100, 9, false, true),
        &["0: flow from 0 window 2048 link 0 count 1 credit 9"],
    );
    // The credit counts as used up, since we have nothing to send.
    line.after(
        &flow(1, 100, 9, true, false),
        &["0: flow from 0 window 2048 link 0 count 10 credit 0 drained"],
    );
    let of_the_session = |echo: bool| {
        command(
            HUBS,
            0x13,
            &[
                &uint(1),
                &uint(100),
                &uint(0),
                &uint(1),
                NULL,
                NULL,
                NULL,
                NULL,
                NULL,
                &boolean(echo),
            ],
        )
    };
    line.after(&of_the_session(false), &[]);
    line.after(&of_the_session(true), &["0: flow from 0 window 2048"]);
}

#[test]
fn an_answer_can_come_in_pieces() {
    let message = answer("token-1", &int(200));
    let mut line = Line::asked();
    line.after(&piece(9, false, true, &message[..5]), &[]);
    // A later piece can leave out what the first one has said.
    let contents = described(0x14, &[&uint(ANSWERS), NULL, NULL, NULL, NULL, TRUE]);
    let second = frame(0, HUBS, &[contents, message[5..9].to_vec()].concat());
    line.after(&second, &[]);
    assert_eq!(line.talk.token_outcome(), None);
    line.after(
        &piece(9, false, false, &message[9..]),
        &["0: accept 9 to 9"],
    );
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

#[test]
fn a_piece_that_does_not_fit_ends_the_connection() {
    let piece_with = |fields: &[&[u8]]| frame(0, HUBS, &described(0x14, fields));
    let (handle, number, tag, format) = (uint(ANSWERS), uint(9), binary(&[1]), uint(0));
    let good: [&[u8]; 6] = [&handle, &number, &tag, &format, NULL, TRUE];
    let first = |place: usize, value: &[u8]| {
        let mut fields = good.to_vec();
        fields[place] = value;
        piece_with(&fields)
    };
    let last_with_a_flag = |place: usize| {
        let mut fields = good.to_vec();
        fields[5] = NULL;
        fields.resize(10, NULL);
        fields[place] = TRUE;
        piece_with(&fields)
    };
    let with_a_flag = |place: usize| {
        let mut fields = good.to_vec();
        fields.resize(10, NULL);
        fields[place] = TRUE;
        piece_with(&fields)
    };
    let begun = piece_with(&good);
    let then = |second: Vec<u8>| [begun.clone(), second].concat();
    for (case, bytes) in [
        ("no number", first(1, NULL)),
        ("no tag", first(2, NULL)),
        ("no format", first(3, NULL)),
        ("another format", first(3, &uint(1))),
        ("it goes on with something else", with_a_flag(8)),
        ("it is taken back", with_a_flag(9)),
        ("another number", then(first(1, &uint(10)))),
        ("another tag", then(first(2, &binary(&[2])))),
        ("another format later", then(first(3, &uint(1)))),
        ("taken back later", then(with_a_flag(9))),
        ("it is taken back, and whole", last_with_a_flag(9)),
        ("taken back with the last piece", then(last_with_a_flag(9))),
    ] {
        let mut line = Line::asked();
        assert_eq!(line.hears(&bytes), Err(Fault::BROKEN_ANSWER), "{case}");
    }
    let mut line = Line::asked();
    line.hears(&begun).unwrap();
}

#[test]
fn an_answer_has_a_largest_size() {
    let half = vec![0; 32 << 10];
    let mut line = Line::asked();
    line.hears(&piece(9, true, true, &half)).unwrap();
    line.hears(&piece(9, true, true, &half)).unwrap();
    let one_more = line.hears(&piece(9, true, true, &[0]));
    assert_eq!(one_more, Err(Fault::BROKEN_ANSWER));
}

#[test]
fn an_answer_needs_our_credit() {
    let mut line = Line::signed_in();
    let second = line.hears(&piece(10, true, false, &answer("token-1", &int(200))));
    assert_eq!(second, Err(Fault::BROKEN_ANSWER));
}

#[test]
fn the_hub_gets_room_for_frames_again_in_time() {
    let mut line = Line::asked();
    let empty = piece(9, true, true, &[]);
    for _ in 0..1_023 {
        line.after(&empty, &[]);
    }
    // Half of it is used.
    line.after(&empty, &["0: flow from 1023 window 2048"]);
    // Nobody writes now, so the hub never hears of new room.
    for _ in 0..2_048 {
        line.hears(&empty).unwrap();
    }
    assert_eq!(line.hears(&empty), Err(Fault::BROKEN_ANSWER));
}

#[test]
fn after_a_failure_the_next_token_gets_a_new_session() {
    let reason = error("com.microsoft:server-busy");
    for (case, bytes, says) in [
        (
            "a link ends",
            detach(ANSWERS, &reason),
            &["0: end None"][..],
        ),
        ("the session ends", end(&reason), &["0: end None"]),
    ] {
        let mut line = Line::asked();
        line.after(&bytes, says);
        let expected = not_taken(EndingKind::TooBusy, Some(Condition::ServerBusy));
        assert_eq!(line.talk.token_outcome(), expected, "{case}");
        line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
        if case == "a link ends" {
            // Whatever still comes for the old session is passed over, and the new one waits for its end.
            line.after(&gives_answers(0), &[]);
            line.after(&piece(77, false, false, &[0xff]), &[]);
            line.after(&frame(0, HUBS, &[]), &[]);
            line.after(&end(&reason), &["0: begin None"]);
        } else {
            line.says(&["0: begin None"]);
        }
        assert_eq!(line.talk.token_outcome(), None);
        line.after(
            &begin(100),
            &[
                "0: attach 0 c-tokens-1 Sender c-address-1 $cbs",
                "0: attach 1 c-answers-1 Receiver $cbs c-address-1",
            ],
        );
        line.after(
            &[takes_questions(1), gives_answers(1)].concat(),
            &["0: flow from 4294967295 window 2048 link 1 count 4294967295 credit 1"],
        );
        // The name of a question is never used again, also on another session.
        line.after(
            &flow(0, 100, 10, false, false),
            &["0: transfer 0 on 0: token-2"],
        );
        line.after(&piece(3, true, false, &answer("token-2", &int(200))), &[]);
        assert_eq!(line.talk.token_outcome(), TAKEN);
    }
}

#[test]
fn a_token_that_is_given_up_does_not_go_out() {
    let mut line = Line::attached();
    line.talk.gives_the_token_up();
    line.says(&["0: end None"]);
    line.after(&flow(0, 100, 10, false, false), &[]);
    assert_eq!(line.talk.token_outcome(), None);
    line.after(&end(NULL), &[]);

    // The hub hasn't answered our `begin` yet. Its answer comes late.
    let mut line = Line::opened();
    line.says(&["0: begin None"]);
    line.talk.gives_the_token_up();
    line.says(&["0: end None"]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.after(&begin(100), &[]);
    line.after(&end(NULL), &["0: begin None"]);
}

#[test]
fn a_link_that_ends_while_no_token_is_under_way_is_no_news() {
    for bytes in [detach(QUESTIONS, NULL), end(NULL)] {
        let mut line = Line::signed_in();
        line.after(&bytes, &["0: end None"]);
        assert_eq!(line.talk.token_outcome(), None);
    }
}

#[test]
fn a_token_that_no_frame_can_hold_is_not_written() {
    let mut line = at_the_open();
    line.hears(&open_with(512, 1, 0)).unwrap();
    line.talk.takes_a_token(token(&"t".repeat(512), RUNS_OUT));
    line.frames();
    line.hears(&begin(100)).unwrap();
    line.frames();
    line.hears(&[takes_questions(0), gives_answers(0)].concat())
        .unwrap();
    line.frames();
    line.hears(&flow(0, 100, 10, false, false)).unwrap();
    line.says(&["0: end None"]);
    let expected = not_taken(EndingKind::BrokenAnswer, None);
    assert_eq!(line.talk.token_outcome(), expected);
}

/// The hub names the largest message that it takes on a link.
#[test]
fn a_token_has_to_fit_the_link() {
    // That of this token has so many bytes: 50 for the properties, 130 for what the hub is to do, and 28 for the token.
    let length = 208;
    for (largest, is_good) in [(length - 1, false), (length, true), (0, true)] {
        let mut line = Line::opened();
        line.frames();
        line.hears(&begin(100)).unwrap();
        line.frames();
        let target = described(0x29, &[&string("$cbs")]);
        let largest = [&[0x80][..], &u64::to_be_bytes(largest)].concat();
        let fields: [&[u8]; 11] = [
            &string("c-tokens-0"),
            &uint(QUESTIONS),
            TRUE,
            NULL,
            NULL,
            NULL,
            &target,
            NULL,
            NULL,
            NULL,
            &largest,
        ];
        line.hears(&command(HUBS, 0x12, &fields)).unwrap();
        line.hears(&gives_answers(0)).unwrap();
        line.frames();
        let goes_on = if is_good {
            "0: transfer 0 on 0: token-1"
        } else {
            "0: end None"
        };
        line.after(&flow(0, 100, 10, false, false), &[goes_on]);
        let outcome = line.talk.token_outcome();
        assert_eq!(outcome.is_none(), is_good);
    }
}

#[test]
fn nothing_shows_the_token_or_a_text_of_the_hubs() {
    let mut line = Line::asked();
    let shown = format!("{:?}", line.talk);
    assert_eq!(shown, "Talk { stage: Talking, .. }");
    line.hears(&detach(ANSWERS, &error(SECRET))).unwrap();
    let outcome = line.talk.token_outcome();
    assert_eq!(
        outcome,
        not_taken(EndingKind::Other, Some(Condition::Unknown))
    );
    let shown = format!("{outcome:?}");
    assert!(!shown.contains(SECRET) && !shown.contains(TOKEN));
}

/// The one list that is short enough for the shortest form.
#[test]
fn a_short_list_is_a_list_too() {
    let mut line = Line::asked();
    let end = [&[0x00, 0x53, 0x17][..], &list(&[NULL])].concat();
    line.after(&frame(0, HUBS, &end), &["0: end None"]);
}

#[test]
fn a_message_has_the_number_behind_the_last_one() {
    for (number, is_good) in [(10, true), (9, false), (11, false)] {
        let mut line = Line::asked();
        // It is the answer to no question, so there is credit for another.
        line.hears(&piece(9, true, false, &[])).unwrap();
        line.frames();
        let expected = if is_good {
            Ok(())
        } else {
            Err(Fault::BROKEN_ANSWER)
        };
        assert_eq!(line.hears(&piece(number, true, true, &[])), expected);
    }
}

/// The hub can say some things before we have, but no answer.
#[test]
fn an_answer_to_what_we_have_not_said_ends_the_connection() {
    let both = [SASL_HEADER.to_vec(), ways(&["EXTERNAL", "MSSBCBS"])].concat();
    // Our header has gone out, and our choice hasn't. A no is as impossible as a yes.
    for code in [0, 1] {
        let mut line = Line::new();
        line.frames();
        let early = line.hears(&[both.clone(), outcome(code)].concat());
        assert_eq!(early, Err(Fault::BROKEN_ANSWER), "{code}");
    }

    // The hub says its `open` before it can have read ours. That is allowed. Without ours, there is nothing to close.
    for has_said_ours in [false, true] {
        let mut line = Line::new();
        line.frames();
        line.hears(&both).unwrap();
        line.frames();
        line.hears(&outcome(0)).unwrap();
        line.hears(&[AMQP_HEADER.to_vec(), open()].concat())
            .unwrap();
        if has_said_ours {
            line.says(&["header", "0: open 65536 1 Some(60000)", "0: begin None"]);
        }
        assert_eq!(line.talk.close().is_some(), has_said_ours);
        line.says(&[]);
    }
}

/// It doesn't have to wait for our header before it sends its own, and its ways to log in (part 2, section 2.2).
#[test]
fn a_hub_may_speak_first() {
    let header = ["header of the login", "log in with MSSBCBS"];
    let mut line = Line::new();
    line.after(&SASL_HEADER, &header[..1]);
    line.after(&ways(&["EXTERNAL", "MSSBCBS"]), &header[1..]);

    let mut line = Line::new();
    let both = [SASL_HEADER.to_vec(), ways(&["EXTERNAL", "MSSBCBS"])].concat();
    line.after(&both, &header);
    line.after(&outcome(0), &["header", "0: open 65536 1 Some(60000)"]);

    // Its outcome still has to be an answer.
    let mut line = Line::new();
    line.hears(&both).unwrap();
    assert_eq!(line.hears(&outcome(0)), Err(Fault::BROKEN_ANSWER));
}

#[test]
fn nothing_comes_behind_our_last_word() {
    let mut line = Line::attached();
    line.hears(&flow(0, 100, 10, false, true)).unwrap();
    assert!(line.talk.tokens.holds_a_token());
    assert_eq!(told(line.talk.close().unwrap().bytes()), "close None");
    assert!(!line.talk.tokens.holds_a_token());
    // The token, an answer to the hub's question and a sign of life were due, or would be.
    line.now += Duration::from_secs(100);
    line.says(&[]);
    assert!(line.talk.wakes_at(true).unwrap() > line.now);
    assert!(line.talk.close().is_none());
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&[]);
    assert!(!line.talk.tokens.holds_a_token());
    // Whatever the hub says is passed over, but for its own last word.
    line.after(&detach(42, NULL), &[]);
    line.after(&frame(0, HUBS, &[]), &[]);
    line.after(&frame(0, HUBS, &[0x40]), &[]);
    let close = command(0, 0x18, &[NULL]);
    // The same bytes in a frame of the login are none.
    let mut of_the_login = close.clone();
    of_the_login[5] = 1;
    line.after(&of_the_login, &[]);
    let ended = Err(Fault::of(EndingKind::ClosedWithoutReason));
    assert_eq!(line.hears(&close), ended);
}

/// As soon as a connection can't go on, a token that waits is let go of, and not only as the connection goes.
#[test]
fn a_token_does_not_outlive_a_fault() {
    let failed = map(&[&symbol("amqp:connection-establishment-failed"), TRUE]);
    let mut fields = vec![NULL; 10];
    let name = string(SECRET);
    fields[0] = &name;
    fields[9] = &failed;
    let mut line = at_the_open();
    assert!(line.talk.tokens.holds_a_token());
    line.hears(&command(0, 0x10, &fields)).unwrap();
    assert!(!line.talk.tokens.holds_a_token());
    // While we wait for the hub's reason, none comes in either.
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    assert!(!line.talk.tokens.holds_a_token());

    // The hub has room and credit for a token, and its question is still without an answer.
    let mut line = Line::attached();
    assert!(line.talk.tokens.holds_a_token());
    let both = [flow(0, 100, 10, false, true), detach(42, NULL)].concat();
    line.hears(&both).unwrap_err();
    assert!(!line.talk.tokens.holds_a_token());
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.now += Duration::from_secs(100);
    line.says(&[]);
    assert!(line.talk.wakes_at(true).unwrap() > line.now);
    assert!(line.talk.close().is_some());

    let mut line = Line::attached();
    line.now += Duration::from_secs(120);
    line.talk.looks(line.now).unwrap_err();
    assert!(!line.talk.tokens.holds_a_token());
}

#[test]
fn an_end_that_crosses_ours_is_answered_by_ours() {
    let mut line = Line::attached();
    line.talk.gives_the_token_up();
    // Ours is due still.
    line.after(&end(NULL), &["0: end None"]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&["0: begin None"]);
}

/// A piece that doesn't say whether it is settled is as those before it, and one that says so settles the whole answer.
#[test]
fn one_piece_settles_an_answer() {
    let message = answer("token-1", &int(200));
    let (front, back) = (&message[..20], &message[20..]);
    let says_nothing = frame(
        0,
        HUBS,
        &[
            described(
                0x14,
                &[&uint(ANSWERS), NULL, NULL, NULL, NULL, &boolean(false)],
            ),
            back.to_vec(),
        ]
        .concat(),
    );
    for (first, second, says) in [
        (true, says_nothing.clone(), &[][..]),
        (false, piece(9, true, false, back), &[]),
        (false, says_nothing, &["0: accept 9 to 9"]),
    ] {
        let mut line = Line::asked();
        line.after(&piece(9, first, true, front), &[]);
        line.after(&second, says);
        assert_eq!(line.talk.token_outcome(), TAKEN);
    }
}

#[test]
fn the_numbers_of_the_hubs_messages_go_round() {
    let mut line = Line::asked();
    let last = piece(u32::MAX, true, false, &answer("token-1", &int(200)));
    line.after(&last, &[] as &[&str]);
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&[
        "0: flow from 0 window 2048 link 1 count 0 credit 1",
        "0: transfer 1 on 0: token-2",
    ]);
    line.after(&piece(0, true, false, &answer("token-2", &int(200))), &[]);
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

#[test]
fn any_frame_of_ours_is_a_sign_of_life() {
    let mut line = Line::signed_in();
    let began = line.now;
    line.now = began + Duration::from_secs(50);
    line.after(
        &flow(1, 100, 9, false, true),
        &["0: flow from 0 window 2048 link 0 count 1 credit 9"],
    );
    line.now = began + Duration::from_millis(109_999);
    line.says(&[]);
    line.now += Duration::from_millis(1);
    line.says(&["sign of life"]);
}

/// The hub can leave out what it hasn't seen of us yet. Without a credit, there is none.
#[test]
fn a_flow_can_leave_its_numbers_out() {
    let flow = |credit: &[u8]| {
        let (window, number) = (uint(100), uint(0));
        let fields: [&[u8]; 7] = [
            NULL,
            &window,
            &number,
            &window,
            &uint(QUESTIONS),
            NULL,
            credit,
        ];
        command(HUBS, 0x13, &fields)
    };
    let mut line = Line::attached();
    line.after(&flow(&uint(1)), &["0: transfer 0 on 0: token-1"]);
    // Credit without room, and then room without credit.
    let mut line = Line::attached();
    line.after(&self::flow(0, 0, 5, false, false), &[]);
    line.after(&flow(NULL), &[]);
}

#[test]
fn a_begin_has_to_be_an_answer_with_room_for_our_links() {
    let begin = |ours: &[u8], highest: u32| {
        let number = uint(1);
        let fields: [&[u8]; 5] = [ours, &number, &number, &number, &uint(highest)];
        command(HUBS, 0x11, &fields)
    };
    let ours = ushort(0);
    for (ours, highest, is_good) in [
        (&ours[..], 1, true),
        (&ours, 0, false),
        (NULL, 1, false),
        (&ushort(5), 1, false),
    ] {
        let mut line = Line::opened();
        line.frames();
        let expected = if is_good {
            Ok(())
        } else {
            Err(Fault::BROKEN_ANSWER)
        };
        assert_eq!(line.hears(&begin(ours, highest)), expected);
    }
}

/// It had begun before the question went out, so it can't be the answer, whatever it says.
#[test]
fn an_answer_that_is_too_early_is_none() {
    let message = answer("token-1", &int(200));
    let mut line = Line::attached();
    line.hears(&piece(9, true, true, &message[..9])).unwrap();
    line.hears(&flow(0, 100, 10, false, false)).unwrap();
    line.says(&["0: transfer 0 on 0: token-1"]);
    line.after(
        &piece(9, true, false, &message[9..]),
        &["0: flow from 1 window 2048 link 1 count 0 credit 1"],
    );
    assert_eq!(line.talk.token_outcome(), None);
    line.hears(&piece(10, true, false, &message)).unwrap();
    assert_eq!(line.talk.token_outcome(), TAKEN);
}

/// The hub wants its credit used or given back at once. Both happen.
#[test]
fn a_token_that_waits_uses_the_credit_first() {
    let mut line = Line::attached();
    line.after(
        &flow(0, 100, 3, true, false),
        &[
            "0: transfer 0 on 0: token-1",
            "0: flow from 4294967295 window 2048 link 0 count 3 credit 0 drained",
        ],
    );
}

#[test]
fn a_hub_that_asks_about_the_answers_hears_their_credit() {
    let asks = flow_of(ANSWERS, u32::MAX, 100, 0, false, true);
    let mut line = Line::asked();
    line.after(
        &asks,
        &["0: flow from 4294967295 window 2048 link 1 count 4294967295 credit 1"],
    );
    let mut line = Line::signed_in();
    line.after(
        &asks,
        &["0: flow from 0 window 2048 link 1 count 0 credit 0"],
    );
}

#[test]
fn an_answer_with_two_statuses_is_none() {
    let properties = described(0x73, &[NULL, NULL, NULL, NULL, NULL, &string("token-1")]);
    let (key, no, yes) = (string("status-code"), int(401), int(200));
    for second in [&yes[..], &string("200")] {
        let statuses = map(&[&key, &no, &key, second]);
        let message = [&properties[..], &[0x00, 0x53, 0x74], &statuses].concat();
        let mut line = Line::asked();
        line.hears(&piece(9, true, false, &message)).unwrap();
        let expected = not_taken(EndingKind::BrokenAnswer, None);
        assert_eq!(line.talk.token_outcome(), expected);
    }
}

#[test]
fn no_byte_is_no_sign_of_the_hub() {
    let mut line = Line::signed_in();
    line.now += Duration::from_secs(120);
    line.hears(&[]).unwrap();
    let silent = Err(Fault::of(EndingKind::ConnectionFailed));
    assert_eq!(line.talk.looks(line.now), silent);
}

/// The hub's window counts our frames, whatever credit it has given.
#[test]
fn a_frame_of_ours_uses_room() {
    let mut line = Line::attached();
    line.after(
        &flow(0, 1, 10, false, false),
        &["0: transfer 0 on 0: token-1"],
    );
    line.hears(&piece(9, true, false, &answer("token-1", &int(200))))
        .unwrap();
    line.talk.takes_a_token(token(TOKEN, RUNS_OUT));
    line.says(&["0: flow from 0 window 2048 link 1 count 0 credit 1"]);
    line.after(
        &flow(1, 1, 10, false, false),
        &["0: transfer 1 on 0: token-2"],
    );
}

#[test]
fn an_answer_without_a_status_is_none() {
    let properties = described(0x73, &[NULL, NULL, NULL, NULL, NULL, &string("token-1")]);
    let other = map(&[&string("status-description"), &string(SECRET)]);
    let with_another = [&properties[..], &[0x00, 0x53, 0x74], &other].concat();
    for message in [properties, with_another] {
        let mut line = Line::asked();
        line.hears(&piece(9, true, false, &message)).unwrap();
        let expected = not_taken(EndingKind::BrokenAnswer, None);
        assert_eq!(line.talk.token_outcome(), expected);
    }
}

/// Both ends are free, so the name alone tells that it isn't ours.
#[test]
fn a_link_with_another_name_is_not_ours() {
    let (source, target) = (described(0x28, &[NULL]), described(0x29, &[NULL]));
    for attach in [
        attach("other", QUESTIONS, true, NULL, &target),
        attach("other", ANSWERS, false, &source, NULL),
    ] {
        let mut line = Line::opened();
        line.frames();
        line.hears(&begin(100)).unwrap();
        line.frames();
        assert_eq!(line.hears(&attach), Err(Fault::BROKEN_ANSWER));
    }
}
