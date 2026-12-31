//! The task that holds a connection: a thin part around [`Talk`], with the socket, the clocks and the credential.
//!
//! It never waits for one thing alone. All that it waits for comes together in [`Talking::goes_on`].

use std::future::{pending, poll_fn};
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;

use tokio::io::{AsyncRead, AsyncWrite};
use tokio::time::{Instant, sleep_until, timeout, timeout_at};

use super::Dial;
use super::desk::Desk;
use super::line::{Broken, Line, Moved};
use super::renewal::{Due, Renewal};
use crate::live::hub::{Ending, EndingKind, Step};
use crate::live::hub_tokens::{Given, HubTokens};
use crate::live::talk::event_link::Wanted;
use crate::live::talk::token_exchange::{HubToken, TokenOutcome};
use crate::live::talk::written::Written;
use crate::live::talk::{Fault, Names, Talk};

/// So long a try has, from the look-up of the host's name to the open receiver (decision 0110, point 4).
const LONGEST_TRY: Duration = Duration::from_secs(30);
/// So long the connection stays for our last word and the hub's.
const LONGEST_GOODBYE: Duration = Duration::from_secs(5);

/// See the module.
pub(super) struct Task<D> {
    pub(super) dial: D,
    pub(super) names: Names,
    pub(super) wanted: Wanted,
    pub(super) tokens: HubTokens,
    pub(super) desk: Arc<Desk>,
}

impl<D: Dial> Task<D> {
    pub(super) async fn runs(self) {
        let desk = Arc::clone(&self.desk);
        let connected = tokio::select! {
            biased;
            () = desk.has_no_reader() => return,
            connected = self.connects() => connected,
        };
        let mut talking = match connected {
            Ok(talking) => talking,
            Err(ending) => return desk.ends(ending),
        };
        if let Some(ending) = talking.goes_on().await {
            desk.ends(ending);
        }
        talking.says_goodbye().await;
    }

    /// No connection opens without a token.
    async fn connects(self) -> Result<Talking<D::Bytes>, Ending> {
        let progress = self.desk.progress();
        let failed = |kind| progress.ending(kind, None);
        // It has no limit of its own: whoever opens the receiver has one for all tries, and drops the opening then.
        let Given { token, is_fresh } = self.tokens.for_an_opening(&[]).await.map_err(failed)?;
        let began = Instant::now();
        let ends_at = began.checked_add(LONGEST_TRY).unwrap_or(began);
        let bytes = timeout_at(ends_at, self.dial.dial(progress))
            .await
            .map_err(|_| failed(EndingKind::OpeningTookTooLong))??;
        progress.is_at(Step::SigningIn);
        let now = Instant::now();
        let line = Line::new(bytes, now).ok_or_else(|| failed(EndingKind::OutOfMemory))?;
        Ok(Talking {
            line,
            talk: Talk::new(self.names, self.wanted, token.clone(), now),
            opening: Some(Opening {
                ends_at,
                token,
                is_fresh,
                refused: Vec::new(),
                asks_since: None,
            }),
            renewal: None,
            fetch: None,
            tokens: self.tokens,
            desk: self.desk,
        })
    }
}

/// An opening that isn't done.
struct Opening {
    ends_at: Instant,
    /// The one that the hub has to take now.
    token: HubToken,
    /// Whether it was fetched for this try.
    is_fresh: bool,
    /// The ones before it in this try, two at most.
    refused: Vec<HubToken>,
    /// Since when it has been waiting for the credential, once the hub has refused its token. The try's time stands still.
    asks_since: Option<Instant>,
}

impl Opening {
    /// When it has to be done. While the credential is asked, only whoever opens the receiver has a limit.
    fn limit(&self) -> Option<Instant> {
        self.asks_since.is_none().then_some(self.ends_at)
    }
}

type Fetch = Pin<Box<dyn Future<Output = Result<Given, EndingKind>> + Send>>;

/// A connection, from the login on.
struct Talking<B> {
    line: Line<B>,
    talk: Talk,
    /// `None` once the receiver is open.
    opening: Option<Opening>,
    /// `None` until the hub has taken the first token.
    renewal: Option<Renewal>,
    /// Of the next token, for the opening or for a renewal.
    fetch: Option<Fetch>,
    tokens: HubTokens,
    desk: Arc<Desk>,
}

/// What the task waits for.
enum Came {
    /// The desk has something new, or it is time to look.
    ALook,
    Bytes(Result<Moved, Broken>),
    Token(Result<Given, EndingKind>),
}

impl<B: AsyncRead + AsyncWrite + Unpin> Talking<B> {
    /// Goes on until the receiver ends, or until the program wants nothing more. Then there is no ending.
    async fn goes_on(&mut self) -> Option<Ending> {
        while !self.desk.has_been_left() {
            let now = Instant::now();
            if let Err(fault) = self.looks(now) {
                return Some(self.ending(fault));
            }
            let wakes_at = self.wakes_at(now);
            let (line, fetch) = (&mut self.line, &mut self.fetch);
            let came = tokio::select! {
                biased;
                () = self.desk.changes() => Came::ALook,
                token = fetched(fetch) => Came::Token(token),
                moved = poll_fn(|context| line.poll_moves(context)) => Came::Bytes(moved),
                () = sleep_until(wakes_at) => Came::ALook,
            };
            let done = match came {
                Came::ALook | Came::Bytes(Ok(Moved::Wrote)) => Ok(()),
                Came::Bytes(Ok(Moved::Read)) => self.hears(Instant::now()),
                Came::Bytes(Err(Broken)) => Err(Fault::of(EndingKind::ConnectionFailed)),
                Came::Token(token) => self.token_came(token, Instant::now()),
            };
            if let Err(fault) = done {
                return Some(self.ending(fault));
            }
        }
        None
    }

    /// Does all that is due now.
    fn looks(&mut self, now: Instant) -> Result<(), Fault> {
        self.talk.looks(now)?;
        let is_over = |end: Option<Instant>| end.is_some_and(|end| end <= now);
        if is_over(self.line.end_of_the_wait()) {
            return Err(Fault::of(EndingKind::ConnectionFailed));
        }
        if is_over(self.opening.as_ref().and_then(Opening::limit)) {
            return Err(Fault::of(EndingKind::OpeningTookTooLong));
        }
        self.renews(now);
        self.sends_no_refused_token(now)?;
        self.talk.wants(self.desk.goal());
        if self.line.is_free()
            && let Some(frame) = self.talk.next_frame(now)?
        {
            self.line.takes(frame, now);
        }
        Ok(())
    }

    fn wakes_at(&self, now: Instant) -> Instant {
        let renewal = self
            .renewal
            .as_ref()
            .map(|renewal| renewal.wakes_at(now, self.tokens.since_1970()));
        let moments = [
            self.talk.wakes_at(self.line.is_free()),
            self.line.end_of_the_wait(),
            self.opening.as_ref().and_then(Opening::limit),
            renewal,
        ];
        // The connection's silence always has an end.
        moments.into_iter().flatten().min().unwrap_or(now)
    }

    fn renews(&mut self, now: Instant) {
        let Some(renewal) = &mut self.renewal else {
            return;
        };
        match renewal.looks(now, self.tokens.since_1970()) {
            Due::Nothing => {}
            Due::Fetch => {
                let (tokens, runs_out) = (self.tokens.clone(), renewal.runs_out());
                self.fetch = Some(Box::pin(async move { tokens.later_than(runs_out).await }));
            }
            // Either the credential or the hub is late.
            Due::GiveUp if self.fetch.take().is_some() => {}
            Due::GiveUp => self.talk.gives_the_token_up(),
        }
    }

    /// Another receiver's hub can have refused the token since this one got it.
    fn sends_no_refused_token(&mut self, now: Instant) -> Result<(), Fault> {
        let is_refused = |token: &HubToken| self.tokens.is_refused(token);
        if !self.talk.waiting_token().is_some_and(is_refused) {
            return Ok(());
        }
        self.talk.lets_go_of_the_token();
        if let Some(renewal) = &mut self.renewal {
            renewal.has_failed(now);
            return Ok(());
        }
        self.asks_for_another(Fault::of(EndingKind::TokenRefused), now)
    }

    /// The hub has refused the token of the opening. If that wasn't fetched for this try, another one can help (ITEM-25).
    fn asks_for_another(&mut self, fault: Fault, now: Instant) -> Result<(), Fault> {
        let Some(opening) = &mut self.opening else {
            return Err(fault);
        };
        self.tokens.was_refused(&opening.token);
        if opening.is_fresh {
            return Err(fault);
        }
        opening.refused.push(opening.token.clone());
        opening.asks_since = Some(now);
        let (tokens, refused) = (self.tokens.clone(), opening.refused.clone());
        self.fetch = Some(Box::pin(
            async move { tokens.for_an_opening(&refused).await },
        ));
        Ok(())
    }

    fn token_came(&mut self, given: Result<Given, EndingKind>, now: Instant) -> Result<(), Fault> {
        self.fetch = None;
        if let Some(renewal) = &mut self.renewal {
            if let Ok(Given { token, .. }) = given {
                self.talk.takes_a_token(token.clone());
                renewal.goes_to_the_hub(token);
            } else {
                renewal.has_failed(now);
            }
        } else if let Some(opening) = &mut self.opening
            && let Some(since) = opening.asks_since.take()
        {
            let Given { token, is_fresh } = given.map_err(Fault::of)?;
            let waited = now.saturating_duration_since(since);
            opening.ends_at = opening.ends_at.checked_add(waited).unwrap_or(now);
            opening.token = token.clone();
            opening.is_fresh = is_fresh;
            self.talk.takes_a_token(token);
        }
        Ok(())
    }

    /// Something new has come.
    fn hears(&mut self, now: Instant) -> Result<(), Fault> {
        let heard = self.talk.hears(self.line.came(), now);
        // All that came before an ending counts before it, also if both came at once: a token that the hub has refused, the open receiver, and its
        // messages. The outcome is taken before the next token goes in, which would clear it.
        if let Some(outcome) = self.talk.token_outcome() {
            self.hears_of_a_token(outcome, now)?;
        }
        self.desk.progress().is_at(self.talk.step());
        if self.talk.is_open() && self.opening.take().is_some() {
            self.desk.opens();
        }
        while let Some(message) = self.talk.takes_a_message() {
            self.desk.puts(message);
        }
        self.line.uses(heard?);
        Ok(())
    }

    fn hears_of_a_token(&mut self, outcome: TokenOutcome, now: Instant) -> Result<(), Fault> {
        let since_1970 = self.tokens.since_1970();
        match (outcome, &mut self.renewal) {
            (TokenOutcome::Taken { runs_out }, None) => {
                self.renewal = Some(Renewal::new(runs_out, now));
            }
            (TokenOutcome::Taken { runs_out }, Some(renewal)) => {
                if let Some(token) = renewal.is_taken(runs_out, now, since_1970) {
                    self.tokens.was_taken(&token);
                }
            }
            // The first one. Without it, nothing opens.
            (TokenOutcome::NotTaken(fault), None) => {
                if fault.kind != EndingKind::TokenRefused {
                    return Err(fault);
                }
                if !self.talk.token_had_gone_out() {
                    // The hub refuses all tokens on this link, and none of them more than another.
                    self.opening = None;
                    return Err(fault);
                }
                return self.asks_for_another(fault, now);
            }
            // The read goes on with the one that the hub has.
            (TokenOutcome::NotTaken(fault), Some(renewal)) => {
                // Another receiver's hub can have taken it, so it is the one that is held.
                if let Some(token) = renewal.has_failed(now)
                    && fault.kind == EndingKind::TokenRefused
                    && self.talk.token_had_gone_out()
                {
                    self.tokens.was_refused(&token);
                }
            }
        }
        Ok(())
    }

    /// What the program hears of the end.
    fn ending(&self, fault: Fault) -> Ending {
        let progress = self.desk.progress();
        progress.is_at(self.talk.step());
        if fault.kind == EndingKind::TokenRefused
            && let Some(opening) = &self.opening
        {
            self.tokens.was_refused(&opening.token);
        }
        let has_run_out = self
            .renewal
            .as_ref()
            .is_some_and(|renewal| renewal.runs_out() <= self.tokens.since_1970());
        let is_break = self.opening.is_none() && has_run_out && is_by_the_hub(fault.kind);
        let kind = if is_break {
            EndingKind::TokenRanOut
        } else {
            fault.kind
        };
        progress.ending(kind, fault.condition)
    }

    /// Our last word, and the hub's. Without ours, the hub would count the receiver for minutes. Before both sides have said their `open`, the
    /// connection just goes.
    async fn says_goodbye(&mut self) {
        self.fetch = None;
        if let Some(close) = self.talk.close() {
            // Nobody has to hear how that went.
            drop(
                timeout(
                    LONGEST_GOODBYE,
                    last_words(&mut self.line, &mut self.talk, close),
                )
                .await,
            );
        }
    }
}

/// A frame that has begun goes out whole before the `close`. What still comes is thrown away.
async fn last_words<B: AsyncRead + AsyncWrite + Unpin>(
    line: &mut Line<B>,
    talk: &mut Talk,
    close: Written,
) -> Result<(), Broken> {
    let mut close = Some(close);
    let mut has_closed = false;
    loop {
        if line.is_free()
            && let Some(close) = close.take()
        {
            line.takes(close, Instant::now());
        }
        // From now on, a fault is the hub's `close`, or something that nobody can read on after.
        let (length, now) = (line.came().len(), Instant::now());
        let used = talk.hears(line.came(), now).ok();
        has_closed |= used.is_none();
        line.uses(used.unwrap_or(length));
        if has_closed && close.is_none() && line.is_done() {
            return Ok(());
        }
        poll_fn(|context| line.poll_moves(context)).await?;
    }
}

/// Whether the hub itself has ended the receiver with this, for a reason that can come from a token that has run out.
const fn is_by_the_hub(kind: EndingKind) -> bool {
    match kind {
        EndingKind::RightRefused
        | EndingKind::TokenRefused
        | EndingKind::PlaceRefused
        | EndingKind::NotFound
        | EndingKind::TooManyReaders
        | EndingKind::TooBusy
        | EndingKind::ClosedWithoutReason
        | EndingKind::Other => true,
        EndingKind::TakenOver
        | EndingKind::NoToken
        | EndingKind::TokenRanOut
        | EndingKind::ConnectionFailed
        | EndingKind::OutOfMemory
        | EndingKind::OffsetTooLong
        | EndingKind::BrokenAnswer
        | EndingKind::AnotherLink(_)
        | EndingKind::MessageTooLarge
        | EndingKind::OpeningTookTooLong
        | EndingKind::NoRuntime
        | EndingKind::SpruitIsAtFault => false,
    }
}

async fn fetched(fetch: &mut Option<Fetch>) -> Result<Given, EndingKind> {
    match fetch {
        Some(fetch) => fetch.await,
        None => pending().await,
    }
}
