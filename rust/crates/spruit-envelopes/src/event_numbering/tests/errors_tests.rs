//! What a program gets of its own error, what the texts say, and what can go to another thread.

use std::error::Error;
use std::fmt;
use std::future::ready;

use super::{EventNumbering, add_from, details, now};
use crate::{
    Added, EndRunError, EnvelopeRefusal, NotKnown, NumberedBatch, RunNameError, SendOutcome,
};

type AnyError = Box<dyn Error + Send + Sync>;

const SECRET: &str = "secret";

struct OwnError;

/// The secret is in both of its texts.
impl fmt::Debug for OwnError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(SECRET)
    }
}

impl fmt::Display for OwnError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(SECRET)
    }
}

impl Error for OwnError {}

fn with_an_event(numbering: &mut EventNumbering) -> NumberedBatch<'_> {
    let mut batch = numbering.begin_batch().unwrap();
    add_from(&mut batch, SECRET);
    batch
}

/// A program that passes every error on with `?`. Its caller can still tell the two kinds.
async fn send<E: Into<AnyError>>(end: Result<(), E>) -> Result<(), AnyError> {
    let mut numbering = EventNumbering::new("3");
    let mut batch = numbering.begin_batch()?;
    let added = batch
        .add(&details("a"), [], |_| true)
        .map_err(|_| "refused")?;
    assert_eq!(added, Added::InBatch);
    let outcome = batch.send(async || end).await?;
    assert_eq!(outcome, SendOutcome::Confirmed);
    let outcome = numbering
        .end_run(|_: crate::ClosingEvent<'_>| ready(Ok::<(), E>(())))
        .await?;
    assert_eq!(outcome, SendOutcome::Confirmed);
    Ok(())
}

fn inside(error: &AnyError) -> String {
    let not_known = error.downcast_ref::<NotKnown>().unwrap();
    not_known.source().unwrap().to_string()
}

#[test]
fn the_programs_error_can_have_any_usual_type() {
    assert!(now(send(Ok::<(), OwnError>(()))).is_ok());
    let own = now(send(Err(OwnError))).unwrap_err();
    assert_eq!(inside(&own), SECRET);
    assert!(own.source().unwrap().is::<OwnError>());
    let text = now(send(Err("a text".to_owned()))).unwrap_err();
    assert_eq!(inside(&text), "a text");
    let boxed: AnyError = Box::new(OwnError);
    let boxed = now(send(Err(boxed))).unwrap_err();
    assert!(boxed.source().unwrap().is::<OwnError>());
}

#[test]
fn the_error_of_a_closing_event_has_the_programs_error_inside() {
    let mut numbering = EventNumbering::new("3");
    let batch = with_an_event(&mut numbering);
    assert!(now(batch.send(async || Ok::<(), OwnError>(()))).is_ok());
    let error = now(numbering.end_run(async |_| Err(OwnError))).unwrap_err();
    assert!(error.source().unwrap().is::<OwnError>());
    assert!(matches!(error, EndRunError::NotKnown(_)));
}

#[test]
fn an_error_says_which_of_the_two_it_is() {
    let no_name = || RunNameError::new(getrandom::Error::UNSUPPORTED);
    let not_known = || NotKnown::new(OwnError);
    assert_eq!(
        no_name().to_string(),
        "there was no usable name for a new run"
    );
    assert_eq!(
        not_known().to_string(),
        "the send ended with an error, and it is not known whether the hub has the events"
    );
    let ends = [
        (EndRunError::NoRunName(no_name()), no_name().to_string()),
        (EndRunError::NotKnown(not_known()), not_known().to_string()),
    ];
    for (error, text) in ends {
        assert_eq!(error.to_string(), text);
        assert!(error.source().is_some());
    }
}

/// The id, the source, the key and the text of the program's error are all the same secret here.
#[test]
fn no_text_holds_what_is_the_programs() {
    let mut numbering = EventNumbering::new(SECRET);
    let mut texts = vec![format!("{numbering:?}")];
    let mut batch = numbering.begin_batch().unwrap();
    let mut details = details(SECRET);
    details.partition_key = Some(SECRET);
    let added = batch.add(&details, [], |written| {
        texts.push(format!("{written:?}"));
        true
    });
    assert_eq!(added, Ok(Added::InBatch));
    texts.push(format!("{batch:?} {details:?}"));
    let error = now(batch.send(async || Err(OwnError))).unwrap_err();
    texts.push(format!("{error:?} {error}"));
    let error = now(numbering.end_run(async |event| {
        texts.push(format!("{event:?}"));
        Err(OwnError)
    }));
    let error = error.unwrap_err();
    texts.push(format!("{error:?} {error} {numbering:?}"));
    for text in texts {
        assert!(!text.contains(SECRET), "{text}");
    }
}

#[test]
fn it_gives_the_partition_id_back() {
    let mut numbering = EventNumbering::new("3");
    assert_eq!(numbering.partition_id(), "3");
    let batch = with_an_event(&mut numbering);
    assert!(now(batch.send(async || Ok::<(), String>(()))).is_ok());
    assert_eq!(numbering.partition_id(), "3");
}

/// The compiler checks this. The functions of the program wait here, so that what they hold is part of the future.
#[test]
fn the_futures_can_go_to_another_thread_if_the_programs_can() {
    fn check<T: Send>(value: T) -> T {
        value
    }
    fn check_shared<T: Send + Sync + 'static>() {}
    check_shared::<EventNumbering>();
    check_shared::<EndRunError>();
    check_shared::<EnvelopeRefusal<'static>>();
    let mut numbering = EventNumbering::new("3");
    let batch = check(with_an_event(&mut numbering));
    let sending = batch.send(async || {
        ready(()).await;
        Ok::<(), String>(())
    });
    assert_eq!(now(check(sending)).unwrap(), SendOutcome::Confirmed);
    let ending = numbering.end_run(async |event| {
        ready(()).await;
        assert_eq!(event.body, b"{}");
        Ok::<(), String>(())
    });
    assert_eq!(now(check(ending)).unwrap(), SendOutcome::Confirmed);
}
