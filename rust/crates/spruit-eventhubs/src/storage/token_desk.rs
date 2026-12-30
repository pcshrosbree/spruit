//! What the requests of a hub share of a token for storage: the one that is held, the fetch of a new one, and who waits for it.
//!
//! All of it is one state. Each step gets one [`Look`] at the clocks, changes the state at once, and says what follows. It waits for nothing
//! and calls nobody. Whoever takes a step holds a lock around it, and has a [`Delivery`] outside of that: the answers go out from there, once
//! the lock is free.

use std::time::Duration;

use tokio::time::Instant;

use super::token::{Mark, Token};
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::run::SharedPanic;
use crate::retry::steps::{RequestTime, WhyNoToken};
use crate::retry::{RetryFailure, StorageMemory, TryResult};

/// So long an attempt for a new token can last while the old one is good (decision 0107, point 4).
pub(super) const LONGEST_ATTEMPT: Duration = Duration::from_secs(30);

/// So long after an attempt that went out, the next early one begins at the earliest (decision 0133, point 5).
const PAUSE: Duration = Duration::from_secs(30);

/// A request with no more left than that begins no attempt and joins none, if there is a good token (decision 0107, point 4).
const LITTLE_TIME: Duration = Duration::from_secs(30);

/// The time at one moment, read once for a whole step.
#[derive(Debug, Clone, Copy)]
pub(super) struct Look {
    pub(super) now: Instant,
    /// By the clock of the machine.
    pub(super) since_1970: Duration,
}

/// What a request asks the desk for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Need {
    /// Before the strategy is asked about the request: a token with five minutes or more left, if there is time to get one.
    Fresh,
    /// After the granted wait: any that is good.
    Good,
}

/// What a request remembers of its last look for its present try, and what became of the try so far. It keeps no token: the one that is held counts, at
/// each look and as the try goes out (decision 0146, point 1).
#[derive(Debug, Clone)]
pub(super) struct Own {
    /// Of the token that the look was about.
    pub(super) mark: Mark,
    /// That one had run out already.
    pub(super) had_run_out: bool,
    /// The strategy has said no to the try. If requests fetched anew after that only since their tokens had run out as they came, they would do so
    /// in turn, each for the one that another has replaced (decision 0133, point 7).
    pub(super) heard_a_no: bool,
    /// The try has had its second fetch for a token that came too old.
    pub(super) has_fetched_anew: bool,
    /// This one doesn't do: it had run out when it came, and the second fetch is due. Only a newer one saves that.
    pub(super) needs_a_newer_one: bool,
}

/// What a request gets when it asks.
#[derive(Debug)]
pub(super) enum Asked {
    /// The one that is held will do.
    Has {
        mark: Mark,
        /// It is not good, and the try goes out with it all the same: it had run out when it came.
        had_run_out: bool,
    },
    TimeIsUp,
    Waits(Member),
    /// The same, and somebody has to carry out the fetch.
    Begins(Member),
}

/// What a request does once a token has come for it.
#[derive(Debug)]
pub(super) enum Taken {
    /// The one that is held will do. That can be another one than has come for it.
    Has { mark: Mark, had_run_out: bool },
    /// It asks once more, with this.
    NeedsAnother(Own),
    /// It asks once more as before. Storage has refused what came or what is held, and that uses up no second fetch. Or the request has had that already.
    AsksAgain,
}

/// What a try goes out with.
#[derive(Debug)]
pub(super) struct GoesOut {
    pub(super) token: Token,
    /// If not, it has run out, or storage has refused it to another request.
    pub(super) is_good: bool,
}

/// When a request is about to go out with a token that has run out.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum When {
    ItAsks,
    /// It takes what a fetch has brought. That can be late, and another request can have brought a newer one by then.
    ItTakes,
}

/// A request that waits for a fetch.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Member {
    pub(super) fetch: u64,
    place: u64,
}

/// What one that waits is told. It is settled in the step that ends its waiting, and nothing changes it after that.
#[derive(Debug, Clone)]
pub(super) enum Answer {
    /// The fetch was early to its end, and no token came.
    LookAtTheDesk,
    /// A token has come. This is its mark, also if the one that was held stays.
    Came(Mark),
    /// The limit is over, or the wait that the strategy has granted doesn't end before it.
    TimeIsUp,
    NoToken(WhyNoToken),
    /// The strategy has panicked. It counts also after the request's limit if that has run out during the call: nobody else can take it then.
    StrategyPanicked {
        panic: SharedPanic,
        also_after_the_limit: bool,
    },
    /// It had joined after the end of a try that was decided without it.
    AskAgain,
    /// The runtime of the fetch has ended.
    Lost,
    SpruitIsAtFault,
}

/// The way to one that waits.
pub(super) trait Reply {
    fn send(self, answer: Answer);

    /// Nobody listens any more, so its place counts as left.
    fn is_gone(&self) -> bool;
}

/// What has come of the credential's task, and when.
#[derive(Debug, Clone)]
pub(super) struct Came {
    pub(super) at: Instant,
    pub(super) what: Outcome,
}

#[derive(Debug, Clone)]
pub(super) enum Outcome {
    Token(Token),
    None,
    /// The task is gone, since its runtime ends.
    Lost,
    SpruitIsAtFault,
}

/// Whether the fetch goes on after a step.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Goes {
    On,
    /// It has ended, by this step or before. Whoever carries it out tells the strategy what it is owed.
    Over,
}

/// What the look at a try has come to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum TryLook {
    /// Nothing yet.
    GoesOn,
    /// A token has come. Everybody waits until the strategy has heard of it.
    TokenCame,
    /// The try has failed, and there can be another one.
    Failed,
    /// The fetch has ended, and the try had failed.
    EndedFailed,
    /// The fetch has ended without an outcome of the try.
    EndedAbandoned,
}

/// Why the one who carries out a fetch is gone without its end.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum HowGone {
    Lost,
    SpruitIsAtFault,
}

/// The state. See the module.
#[derive(Debug)]
pub(super) struct TokenDesk<R> {
    held: Option<Token>,
    pause_until: Option<Instant>,
    /// One at most. One that has ended is not here.
    fetch: Option<Fetch<R>>,
    /// The numbers of fetches and places. Nobody asks so often that they run out.
    given: u64,
}

#[derive(Debug)]
struct Fetch<R> {
    number: u64,
    began: Instant,
    /// When a look first found that no good token is held. From then on, the fetch is one that is needed, whatever the clock says later (decision 0107,
    /// point 4).
    needed_since: Option<Instant>,
    /// A try has gone on past its 30 seconds. Nothing cuts it off any more, nor a later one.
    is_past_the_mark: bool,
    /// What the credential has answered in the present try. The attempt has ended with that.
    known: Option<Known>,
    wait: Option<GrantedWait>,
    places: Vec<Place<R>>,
}

/// What has come of a try, from the moment when Spruit has received it.
#[derive(Debug, Clone, Copy)]
struct Known {
    at: Instant,
    result: TryResult,
    /// It has brought no token, and there can be no other try.
    was_the_last: bool,
}

#[derive(Debug)]
struct Place<R> {
    number: u64,
    limit: TimeLimit,
    joined: Instant,
    answer: Option<Answer>,
    reply: R,
}

/// The answers of a step on their way. They go out when this is dropped, and that has to happen without the desk's lock.
#[derive(Debug)]
pub(super) struct Delivery<R: Reply> {
    places: Vec<Place<R>>,
    /// Whatever else must not go under the lock.
    leftover: Vec<Answer>,
    /// A copy of the strategy's panic, so that no request that is gone gives back the last one in the middle.
    panic: Option<SharedPanic>,
}

impl<R: Reply> Default for Delivery<R> {
    fn default() -> Self {
        Self {
            places: Vec::new(),
            leftover: Vec::new(),
            panic: None,
        }
    }
}

impl<R: Reply> Drop for Delivery<R> {
    fn drop(&mut self) {
        for place in std::mem::take(&mut self.places) {
            if let Some(answer) = place.answer {
                place.reply.send(answer);
            }
        }
        self.leftover.clear();
        self.panic = None;
    }
}

impl<R> Default for TokenDesk<R> {
    fn default() -> Self {
        Self {
            held: None,
            pause_until: None,
            fetch: None,
            given: 0,
        }
    }
}

impl<R> Place<R> {
    fn is_over_at(&self, now: Instant) -> bool {
        self.limit.left_at(now) == Some(Duration::ZERO)
    }
}

impl<R: Reply> TokenDesk<R> {
    /// S1. A request asks. Only one that has to wait uses up its `reply`.
    pub(super) fn asks(
        &mut self,
        need: Need,
        own: Option<&Own>,
        limit: TimeLimit,
        reply: &mut Option<R>,
        look: Look,
    ) -> Asked {
        let left = limit.left_at(look.now);
        if left == Some(Duration::ZERO) {
            return Asked::TimeIsUp;
        }
        let is_good = self.request_finds_it_good(look);
        let is_too_long = |fetch: &Fetch<R>| fetch.wait.is_some_and(|wait| limit.is_over_by(wait));
        let is_too_long = self.fetch.as_ref().is_some_and(is_too_long);
        if let Some(held) = self.held.as_ref().filter(|_| is_good) {
            // The fetch may not have looked at it yet. The pause counts from when it came all the same (decision 0133, point 5).
            let known = self.fetch.as_ref().and_then(|fetch| fetch.known);
            let next_pause = known.and_then(|known| known.at.checked_add(PAUSE));
            let is_paused = self.pause_until.max(next_pause) > Some(look.now);
            // Such a fetch has nothing more to give but a wait for the strategy, and that can hang (point 1).
            let has_a_token = known.is_some_and(|known| known.result == TryResult::Answered);
            // It has looked for the five minutes before its first fetch (decision 0124, point 4).
            let is_on_its_way = own.is_some_and(|own| own.needs_a_newer_one);
            let is_enough = need == Need::Good
                || is_on_its_way
                || has_a_token
                || is_too_long
                || !held.has_little_time(look.since_1970)
                || is_paused
                || left.is_some_and(|left| left <= LITTLE_TIME);
            if is_enough {
                return Asked::Has {
                    mark: held.mark(),
                    had_run_out: false,
                };
            }
        } else if let Some(mark) = own.and_then(|own| self.goes_out_all_the_same(own, When::ItAsks))
        {
            return Asked::Has {
                mark,
                had_run_out: true,
            };
        }
        if is_too_long {
            return Asked::TimeIsUp;
        }
        let Some(reply) = reply.take() else {
            return Asked::TimeIsUp;
        };
        let begins = self.fetch.is_none();
        let number = self.next_number();
        let fetch_number = if begins { self.next_number() } else { 0 };
        let fetch = self.fetch.get_or_insert_with(|| Fetch {
            number: fetch_number,
            began: look.now,
            needed_since: (!is_good).then_some(look.now),
            is_past_the_mark: false,
            known: None,
            wait: None,
            places: Vec::new(),
        });
        fetch.places.push(Place {
            number,
            limit,
            joined: look.now,
            answer: None,
            reply,
        });
        let member = Member {
            fetch: fetch.number,
            place: number,
        };
        if begins {
            Asked::Begins(member)
        } else {
            Asked::Waits(member)
        }
    }

    /// S2. A request waits no more: it was dropped, or its limit is over. If it was the last, the fetch goes too.
    pub(super) fn leaves(&mut self, member: Member, out: &mut Delivery<R>) -> Goes {
        let Some(fetch) = self.fetch(member.fetch) else {
            return Goes::Over;
        };
        let is_it = |place: &mut Place<R>| place.number == member.place;
        out.places.extend(fetch.places.extract_if(.., is_it));
        self.goes_unless_empty(out)
    }

    /// S3. The strategy has granted a wait. Any wait holds an early fetch back (decision 0107, point 3). Otherwise, it can be too long for some of those that
    /// wait. Whether a good token is held as such a one goes on is for its own look (decision 0144, point 1).
    pub(super) fn wait_is_granted(
        &mut self,
        number: u64,
        wait: GrantedWait,
        look: Look,
        out: &mut Delivery<R>,
    ) -> Goes {
        let Some(fetch) = self.fetch(number) else {
            return Goes::Over;
        };
        fetch.wait = Some(wait);
        if self.is_early(look) && !wait.is_zero() {
            return self.ends(out, |_| Answer::LookAtTheDesk);
        }
        let has_no_time = |place: &Place<R>| place.limit.is_over_by(wait);
        self.leaves_out(out, || Answer::TimeIsUp, has_no_time)
    }

    /// S4. The strategy grants no wait. After a fetch that was needed, whoever has waited hears why. A good token that is held as it goes on is used all the
    /// same, and that look is its own (decision 0144, point 1).
    pub(super) fn strategy_gives_up(
        &mut self,
        number: u64,
        why: WhyNoToken,
        look: Look,
        out: &mut Delivery<R>,
    ) -> Goes {
        if self.fetch(number).is_none() {
            return Goes::Over;
        }
        let is_early = self.is_early(look);
        self.ends(out, |_| {
            if is_early {
                Answer::LookAtTheDesk
            } else {
                Answer::NoToken(why)
            }
        })
    }

    /// S5. The strategy says no to a try.
    pub(super) fn try_may_not_go(
        &mut self,
        number: u64,
        look: Look,
        out: &mut Delivery<R>,
    ) -> Goes {
        if self.fetch(number).is_none() {
            return Goes::Over;
        }
        if self.is_early(look) {
            return self.ends(out, |_| Answer::LookAtTheDesk);
        }
        if self.all_are_over(look.now) {
            return self.ends(out, |_| Answer::TimeIsUp);
        }
        Goes::On
    }

    /// The good token that is held, until when the pause lasts, and whether there is a fetch. No look: the fetch notes nothing.
    #[cfg(test)]
    pub(super) fn shown(&self, look: Look) -> (Option<&Token>, Option<Instant>, bool) {
        let held = self
            .held
            .as_ref()
            .filter(|held| held.is_good(look.since_1970));
        let pause = self.pause_until.filter(|end| *end > look.now);
        (held, pause, self.fetch.is_some())
    }

    /// S6. The strategy has said yes, and the credential is called next. That call can have taken time, so the limits are looked at first.
    pub(super) fn try_begins(&mut self, number: u64, look: Look, out: &mut Delivery<R>) -> Goes {
        let goes = self.limits_are_over(number, look, out);
        if goes == Goes::On {
            self.fetch_sees_it_good(look);
        }
        goes
    }

    /// The credential has answered, and Spruit has just received that. If a request still waits for it, it is known from now on, whatever stops the fetch.
    /// And a hub has had a token from then on, whatever becomes of that (decision 0133, point 6): that stands here and nowhere else.
    pub(super) fn answer_is_received(&mut self, number: u64, came: &Came, hub: &StorageMemory) {
        let result = match came.what {
            Outcome::Token(_) => TryResult::Answered,
            Outcome::None => TryResult::Failed,
            Outcome::Lost | Outcome::SpruitIsAtFault => return,
        };
        let listens = |place: &Place<R>| !place.reply.is_gone();
        let is_waited_for = |fetch: &&mut Fetch<R>| fetch.places.iter().any(listens);
        let Some(fetch) = self.fetch(number).filter(is_waited_for) else {
            return;
        };
        if result == TryResult::Answered {
            hub.token_came();
        }
        fetch.known = Some(Known {
            at: came.at,
            result,
            was_the_last: !hub.allows_another_try(RetryFailure::NoToken),
        });
    }

    /// S7. One look at a try, whatever has woken who makes it. The first line that fits counts (decision 0126, point 7).
    pub(super) fn looks_at_the_try(
        &mut self,
        number: u64,
        called: Instant,
        came: Option<&Came>,
        hub: &StorageMemory,
        look: Look,
        out: &mut Delivery<R>,
    ) -> TryLook {
        // If nobody listens any more, the try is given up, whatever has come of it.
        if self.fetch(number).is_none() || self.goes_unless_empty(out) == Goes::Over {
            return TryLook::EndedAbandoned;
        }
        let mark = called.checked_add(LONGEST_ATTEMPT);
        if let Some(came) = came
            && mark.is_none_or(|mark| came.at <= mark)
        {
            return self.counts(number, came, hub, look, out);
        }
        // However late this look is, the token counts as it is now. If it is bad, the try goes on, but not for nobody (decision 0152, point 3).
        let mark = mark.filter(|mark| look.now >= *mark && self.has_to_look_at(*mark));
        if let Some(mark) = mark
            && (self.is_early(look) || self.all_are_over(look.now))
        {
            return self.cuts_off(number, mark, look, out);
        }
        if let Some(came) = came {
            return self.counts(number, came, hub, look, out);
        }
        if self.all_are_over(look.now) {
            self.ends(out, |_| Answer::TimeIsUp);
            return TryLook::EndedAbandoned;
        }
        self.fetch_sees_it_good(look);
        if let Some(fetch) = self.fetch(number).filter(|_| mark.is_some()) {
            fetch.is_past_the_mark = true;
        }
        TryLook::GoesOn
    }

    /// Whether the end of the 30 seconds still counts for the try. It does until somebody has looked at it, unless the fetch was a needed one before that.
    fn has_to_look_at(&self, mark: Instant) -> bool {
        let is_open = |fetch: &Fetch<R>| {
            !fetch.is_past_the_mark && fetch.needed_since.is_none_or(|since| since >= mark)
        };
        self.fetch.as_ref().is_some_and(is_open)
    }

    /// Whether somebody has to wake the try at the end of its 30 seconds. They are only for a fetch that isn't needed yet.
    pub(super) fn waits_for_the_mark(&mut self, number: u64) -> bool {
        self.fetch(number)
            .is_some_and(|fetch| fetch.needed_since.is_none())
    }

    /// S8. Whoever has no time left waits no more.
    pub(super) fn limits_are_over(
        &mut self,
        number: u64,
        look: Look,
        out: &mut Delivery<R>,
    ) -> Goes {
        if self.fetch(number).is_none() {
            return Goes::Over;
        }
        self.leaves_out(out, || Answer::TimeIsUp, |place| place.is_over_at(look.now))
    }

    /// S9 and S11. A call of the strategy has panicked, which began at `called`. Whoever still has time gets the panic. If nobody has, it goes to
    /// those whose limit has run out during the call.
    pub(super) fn strategy_panicked(
        &mut self,
        number: u64,
        panic: &SharedPanic,
        called: Instant,
        now: Instant,
        out: &mut Delivery<R>,
    ) -> Goes {
        out.panic = Some(panic.clone());
        let nobody_has_time = self.all_are_over(now);
        if self.fetch(number).is_none() {
            return Goes::Over;
        }
        self.ends(out, |place| {
            let is_over = if nobody_has_time {
                place.is_over_at(called)
            } else {
                place.is_over_at(now)
            };
            if is_over {
                Answer::TimeIsUp
            } else {
                Answer::StrategyPanicked {
                    panic: panic.clone(),
                    also_after_the_limit: nobody_has_time,
                }
            }
        })
    }

    /// S10. The strategy has heard of the token that came. It is held from now on, unless a good one is held that lasts as long or longer
    /// (decision 0133, point 9).
    pub(super) fn token_is_stored(
        &mut self,
        number: u64,
        token: &Token,
        look: Look,
        out: &mut Delivery<R>,
    ) -> Goes {
        if self.fetch(number).is_none() {
            return Goes::Over;
        }
        // By the machine's clock as it is now, also if the fetch is not early any more (decision 0126, point 2).
        let is_good = self.fetch_sees_it_good(look);
        let is_held = |held: &Token| is_good && token.ends_no_later_than(held);
        let stays = self.held.as_ref().is_some_and(is_held);
        if !stays {
            if is_good {
                // It takes the place of a good one and ends later, so it is good. That counts, whenever those who have waited look at it (decision 0142, point 1).
                token.was_found_good();
            }
            self.held = Some(token.clone());
        }
        self.ends(out, |_| Answer::Came(token.mark()))
    }

    /// A request goes on after its fetch has brought a token. That one wasn't stored if a good one stayed, or another one can have taken its place by now. The one
    /// that is held counts (decision 0144, point 3, and decision 0146, point 1).
    pub(super) fn token_is_taken(
        &mut self,
        came: Mark,
        heard_a_no: bool,
        has_fetched_anew: bool,
        look: Look,
    ) -> Taken {
        if let Some(mark) = self.good_one(look) {
            return Taken::Has {
                mark,
                had_run_out: false,
            };
        }
        let own = Own {
            mark: came,
            had_run_out: true,
            heard_a_no,
            has_fetched_anew,
            needs_a_newer_one: !has_fetched_anew,
        };
        if let Some(mark) = self.goes_out_all_the_same(&own, When::ItTakes) {
            return Taken::Has {
                mark,
                had_run_out: true,
            };
        }
        // A token has come, and no good one is held. So the next fetch is the second one, whether the new token was stored or not, and whoever has brought the
        // one that is held (decision 0152, point 1). It isn't after a refusal (decision 0144, point 3). After a "no", another can follow the second one.
        if has_fetched_anew || own.mark.is_refused() || self.one_not_refused().is_none() {
            Taken::AsksAgain
        } else {
            Taken::NeedsAnother(own)
        }
    }

    /// The try goes out, with the token that is held now, in whatever state. Nothing is fetched any more (decision 0146, points 1 to 3). This is a look like
    /// every other one, so it counts for whether the token was good once.
    pub(super) fn try_goes_out(&mut self, look: Look) -> Option<GoesOut> {
        let is_good = self.request_finds_it_good(look);
        let token = self.held.clone()?;
        Some(GoesOut { token, is_good })
    }

    /// S12. Nobody carries the fetch out any more. The clock of the machine is not asked: it can be what is broken.
    ///
    /// What was known of the present try by then comes back, for the strategy (decision 0132, points 3 and 4). For those who wait, it is lost with the fetch,
    /// but for one thing: after a mistake, they hear first that the last try that was allowed has failed (decision 0133, point 3).
    pub(super) fn is_gone(
        &mut self,
        number: u64,
        how: HowGone,
        now: Instant,
        out: &mut Delivery<R>,
    ) -> Option<TryResult> {
        let known = self.fetch(number)?.known;
        self.pauses_from(now);
        let was_the_last = known.is_some_and(|known| known.was_the_last);
        self.ends(out, |_| match how {
            HowGone::Lost => Answer::Lost,
            HowGone::SpruitIsAtFault if was_the_last => Answer::NoToken(WhyNoToken::Failed),
            HowGone::SpruitIsAtFault => Answer::SpruitIsAtFault,
        });
        known.map(|known| known.result)
    }

    /// Spruit has made a mistake in the step that was to end the fetch. A pause follows, whatever those who wait hear.
    pub(super) fn has_broken(&mut self, number: u64, now: Instant) {
        if self.fetch(number).is_some() {
            self.pauses_from(now);
        }
    }

    /// The token that is held, if it is good.
    pub(super) fn good_one(&mut self, look: Look) -> Option<Mark> {
        let is_good = self.request_finds_it_good(look);
        self.held.as_ref().filter(|_| is_good).map(Token::mark)
    }

    /// The same look, and the token itself.
    #[cfg(test)]
    pub(super) fn good_token(&mut self, look: Look) -> Option<Token> {
        self.good_one(look)?;
        self.held.clone()
    }

    /// The token that is held, in whatever state. No look.
    #[cfg(test)]
    pub(super) fn held_token(&self) -> Option<Token> {
        self.held.clone()
    }

    /// Whether a token is held at all, whatever its state is. That needs no clock.
    pub(super) fn holds_one(&self) -> bool {
        self.held.is_some()
    }

    fn one_not_refused(&self) -> Option<&Token> {
        self.held.as_ref().filter(|held| !held.is_refused())
    }

    /// The time of the fetch, for the strategy: whoever waits longest sets the limit. `None` if the fetch has ended.
    pub(super) fn time(&mut self, number: u64, look: Look) -> Option<RequestTime> {
        let fetch = self.fetch(number)?;
        let mut waiting = fetch.places.iter().filter(|place| !place.reply.is_gone());
        let left = waiting.try_fold(Duration::ZERO, |longest, place| {
            place.limit.left_at(look.now).map(|left| longest.max(left))
        });
        Some(RequestTime {
            elapsed: look.now.saturating_duration_since(fetch.began),
            left,
        })
    }

    /// The one that is held, if the request goes on with it though it has run out. `None` if it needs a new one. No good one is held.
    ///
    /// - Before a "no", it goes once the request has had its second fetch, whoever has brought it (decision 0144, point 3). At a later look, it has to be the
    ///   one of the look before, and has to have run out then already (decision 0124, point 4).
    /// - After a "no", what the second fetch has brought goes if it is still held. Otherwise, what became of the one that is held counts, whoever has
    ///   fetched it (decision 0133, point 7): it goes if no look has ever found it good (decision 0142). If the second fetch is still due, it has to be a newer
    ///   one.
    ///
    /// One that storage has refused counts as missing.
    fn goes_out_all_the_same(&self, own: &Own, when: When) -> Option<Mark> {
        let held = self.one_not_refused()?;
        let is_own = held.is(&own.mark);
        let goes = match (own.heard_a_no, when) {
            (false, When::ItTakes) => !own.needs_a_newer_one,
            (false, When::ItAsks) => is_own && own.had_run_out && !own.needs_a_newer_one,
            (true, When::ItTakes) if is_own => !own.needs_a_newer_one,
            (true, _) => !held.was_good() && !(is_own && own.needs_a_newer_one),
        };
        goes.then(|| held.mark())
    }

    fn next_number(&mut self) -> u64 {
        self.given = self.given.saturating_add(1);
        self.given
    }

    /// A step for a fetch that has ended does nothing.
    fn fetch(&mut self, number: u64) -> Option<&mut Fetch<R>> {
        self.fetch.as_mut().filter(|fetch| fetch.number == number)
    }

    /// The look for a request: it asks, it goes on after its fetch, or its try goes out. If the token is good, it was found good once (decision 0142,
    /// point 1). It is the look of the fetch too.
    fn request_finds_it_good(&mut self, look: Look) -> bool {
        let is_good = self.fetch_sees_it_good(look);
        if let Some(held) = self.held.as_ref().filter(|_| is_good) {
            held.was_found_good();
        }
        is_good
    }

    /// The look for the fetch. If the token isn't good, the fetch is a needed one from now on (decision 0144, point 2). A good one isn't found good by that.
    fn fetch_sees_it_good(&mut self, look: Look) -> bool {
        let is_good = |held: &Token| held.is_good(look.since_1970);
        let is_good = self.held.as_ref().is_some_and(is_good);
        if let Some(fetch) = self.fetch.as_mut().filter(|_| !is_good) {
            fetch.needed_since.get_or_insert(look.now);
        }
        is_good
    }

    /// Whether the fetch is there for a token that is good all the while. For one that is needed, this is settled, and nobody looks at the token: what it is by
    /// now is for each request's own look (decision 0144, point 1).
    fn is_early(&mut self, look: Look) -> bool {
        let is_not_needed = |fetch: &Fetch<R>| fetch.needed_since.is_none();
        self.fetch.as_ref().is_some_and(is_not_needed) && self.fetch_sees_it_good(look)
    }

    /// The 30 seconds are over. What comes of the try later changes nothing.
    fn cuts_off(
        &mut self,
        number: u64,
        mark: Instant,
        look: Look,
        out: &mut Delivery<R>,
    ) -> TryLook {
        let was_there = |place: &Place<R>| place.joined < mark;
        let had_time = |place: &Place<R>| {
            was_there(place) && !place.is_over_at(mark) && !place.reply.is_gone()
        };
        let places = self.fetch(number).map(|fetch| &fetch.places);
        if places.is_some_and(|places| places.iter().any(had_time)) {
            // The attempt ends now: before, the thread that makes this look was not free (decision 0126, point 6).
            self.pauses_from(look.now);
            self.ends(out, |_| Answer::LookAtTheDesk);
            return TryLook::EndedFailed;
        }
        self.ends(out, |place| {
            if was_there(place) {
                Answer::TimeIsUp
            } else {
                Answer::AskAgain
            }
        });
        TryLook::EndedAbandoned
    }

    /// The credential's answer counts.
    fn counts(
        &mut self,
        number: u64,
        came: &Came,
        hub: &StorageMemory,
        look: Look,
        out: &mut Delivery<R>,
    ) -> TryLook {
        match &came.what {
            Outcome::Token(_) => {
                self.pauses_from(came.at);
                TryLook::TokenCame
            }
            Outcome::None => self.no_token_came(came.at, hub, look, out),
            Outcome::Lost => {
                self.is_gone(number, HowGone::Lost, look.now, out);
                TryLook::EndedAbandoned
            }
            Outcome::SpruitIsAtFault => {
                self.is_gone(number, HowGone::SpruitIsAtFault, look.now, out);
                TryLook::EndedAbandoned
            }
        }
    }

    /// A good token that is held is used at the end of a fetch, also if no other try is allowed (decision 0133, point 4). That needs no line of its own:
    /// whoever holds one has had one, and then another try is allowed.
    fn no_token_came(
        &mut self,
        at: Instant,
        hub: &StorageMemory,
        look: Look,
        out: &mut Delivery<R>,
    ) -> TryLook {
        self.pauses_from(at);
        if self.is_early(look) {
            self.ends(out, |_| Answer::LookAtTheDesk);
        } else if !hub.allows_another_try(RetryFailure::NoToken) {
            // Also for those whose limit is over by now (decision 0133, point 3).
            self.ends(out, |_| Answer::NoToken(WhyNoToken::Failed));
        } else if self.all_are_over(look.now) {
            self.ends(out, |_| Answer::TimeIsUp);
        } else {
            // A mistake in the next try has nothing to do with this one.
            if let Some(fetch) = &mut self.fetch {
                fetch.known = None;
            }
            return TryLook::Failed;
        }
        TryLook::EndedFailed
    }

    /// Whether nobody who still listens has any time.
    fn all_are_over(&self, now: Instant) -> bool {
        let has_time = |place: &Place<R>| !place.reply.is_gone() && !place.is_over_at(now);
        let places = self.fetch.iter().flat_map(|fetch| &fetch.places);
        !places.into_iter().any(has_time)
    }

    /// After each attempt that went out, whatever it has brought, the next early one begins 30 seconds later at the earliest (decision 0133, point 5).
    /// Only one that is given up since nobody waits any more brings no pause. A newer attempt always ends later, so its pause does too. It counts only
    /// while a good token is held.
    fn pauses_from(&mut self, since: Instant) {
        self.pause_until = since.checked_add(PAUSE);
    }

    /// Leaves the fetch as a step would that has written this answer down for one that waits, and has panicked then.
    #[cfg(test)]
    pub(super) fn keeps_an_answer(&mut self, answer: Answer) {
        let mut places = self.fetch.iter_mut().flat_map(|fetch| &mut fetch.places);
        if let Some(place) = places.next() {
            place.answer = Some(answer);
        }
    }

    /// The end of the fetch. Everything is worked out and written down first, and then the fetch is taken, in one move.
    fn ends(&mut self, out: &mut Delivery<R>, answer: impl Fn(&Place<R>) -> Answer) -> Goes {
        if let Some(fetch) = &mut self.fetch {
            for place in &mut fetch.places {
                let answer = answer(place);
                // If a step has panicked in the middle, there is one already.
                out.leftover.extend(place.answer.replace(answer));
            }
        }
        if let Some(fetch) = self.fetch.take() {
            out.places = fetch.places;
        }
        Goes::Over
    }

    /// This answer for these. If those are all, that is the end of the fetch. A place where nobody listens goes too.
    fn leaves_out(
        &mut self,
        out: &mut Delivery<R>,
        answer: impl Fn() -> Answer,
        who: impl Fn(&Place<R>) -> bool,
    ) -> Goes {
        if let Some(fetch) = &mut self.fetch {
            for place in fetch.places.iter_mut().filter(|place| who(place)) {
                out.leftover.extend(place.answer.replace(answer()));
            }
            let is_done = |place: &mut Place<R>| place.answer.is_some() || place.reply.is_gone();
            out.places.extend(fetch.places.extract_if(.., is_done));
        }
        self.goes_unless_empty(out)
    }

    /// If nobody listens any more, the fetch goes.
    fn goes_unless_empty(&mut self, out: &mut Delivery<R>) -> Goes {
        let listens = |place: &Place<R>| !place.reply.is_gone();
        let is_waited_for = |fetch: &mut Fetch<R>| fetch.places.iter().any(listens);
        match self.fetch.take_if(|fetch| !is_waited_for(fetch)) {
            Some(fetch) => out.places.extend(fetch.places),
            None if self.fetch.is_some() => return Goes::On,
            None => {}
        }
        Goes::Over
    }
}
