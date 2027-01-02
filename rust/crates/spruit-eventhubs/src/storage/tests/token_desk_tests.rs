//! The token desk beside a model of it: the same steps in both, in random orders, and after each step the same must be true of both.
//!
//! The model was first written from the decision records, by another author than the desk, and before the desk's code. What later records have changed
//! in it was written by the desk's author, so for those points the two are not independent. Here, a test plays everybody: the requests, the one who
//! carries out a fetch, the strategy, the credential and the clocks.

use std::cell::RefCell;
use std::collections::{BTreeMap, BTreeSet};
use std::rc::Rc;
use std::time::Duration;

use azure_core::credentials::AccessToken;
use azure_core::time::OffsetDateTime;
use proptest::prelude::*;
use tokio::runtime::Builder;
use tokio::time::Instant;

use super::token_model::{self as model, Answer as Said, Call, Event, Model};
use crate::retry::clock::{GrantedWait, TimeLimit};
use crate::retry::run::{SharedPanic, caught};
use crate::retry::steps::WhyNoToken;
use crate::retry::{StorageMemory, TryResult};
use crate::storage::token::{Mark, Token};
use crate::storage::token_desk::{
    Answer, Asked, Came, Delivery, Goes, HowGone, LONGEST_ATTEMPT, Look, Member, Need, Outcome,
    Own, Reply, Taken, TokenDesk, TryLook,
};

const MARK: u64 = 30_000;
const FIVE_MINUTES: u64 = 300_000;
const HOLD: u64 = 100;

type Mail = Rc<RefCell<BTreeMap<u32, Answer>>>;

/// Puts the answer into the test's own box, where the request takes it later.
#[derive(Debug)]
struct Slot {
    request: u32,
    mail: Mail,
}

impl Reply for Slot {
    fn send(self, answer: Answer) {
        let earlier = self.mail.borrow_mut().insert(self.request, answer);
        assert!(earlier.is_none(), "two answers");
    }

    fn is_gone(&self) -> bool {
        false
    }
}

/// Which look of a try comes next.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Stage {
    BeforeTheQuestion,
    AfterTheWait,
}

/// What a request keeps for itself while it looks for a token.
#[derive(Debug)]
struct Asker {
    limit: Option<u64>,
    stage: Stage,
    own: Option<Own>,
    has_used_expiry: bool,
    /// The same, in any look for this try.
    had_used_expiry: bool,
    heard_a_no: bool,
    has_used_loss: bool,
    waits_at: Option<Member>,
    is_ready: bool,
}

/// Where the one who carries out a fetch stands.
#[derive(Debug)]
enum Phase {
    Start,
    InWaitBefore,
    Waits(u64),
    InMaySend,
    Sends,
    Tries(Option<Came>),
    Owes(After),
    InEnded(After),
    EndedReturned(After, u64),
    Holds(u64),
}

#[derive(Debug, Clone)]
enum After {
    Stores(Token),
    AsksAgain,
    Holds,
}

impl After {
    /// What the strategy hears before that.
    fn outcome(&self) -> model::Outcome {
        match self {
            Self::Stores(_) => model::Outcome::Answered,
            Self::AsksAgain => model::Outcome::Failed,
            Self::Holds => model::Outcome::Abandoned,
        }
    }
}

#[derive(Debug)]
struct Run {
    fetch: u64,
    /// The model's number of it.
    number: model::Fetch,
    phase: Phase,
    failures: u32,
    /// When the last call began.
    called: u64,
}

struct World {
    base: Instant,
    now: u64,
    /// When the machine's clock was set last, and to what.
    clock: (u64, u64),
    desk: TokenDesk<Slot>,
    hub: StorageMemory,
    mail: Mail,
    askers: BTreeMap<u32, Asker>,
    tokens: BTreeMap<u32, Token>,
    went_out: BTreeSet<u32>,
    given: u32,
    run: Option<Run>,
    model: Model,
    /// No move follows, by `is_over_with_a_refused_token`.
    is_over: bool,
    /// What has happened, for a test that has failed.
    log: Vec<String>,
}

fn millis(count: u64) -> Duration {
    Duration::from_millis(count)
}

fn refusal(why: WhyNoToken) -> model::WhyNone {
    match why {
        WhyNoToken::Refused => model::WhyNone::Refused,
        WhyNoToken::GivenUp => model::WhyNone::GaveUp,
        WhyNoToken::Failed | WhyNoToken::StrategyPanicked | WhyNoToken::SpruitIsAtFault => {
            model::WhyNone::Failed
        }
    }
}

impl World {
    fn new() -> Self {
        Self {
            base: Instant::now(),
            now: 0,
            clock: (0, 0),
            desk: TokenDesk::default(),
            hub: StorageMemory::default(),
            mail: Mail::default(),
            askers: BTreeMap::new(),
            tokens: BTreeMap::new(),
            went_out: BTreeSet::new(),
            given: 0,
            run: None,
            model: Model::manual(),
            is_over: false,
            log: Vec::new(),
        }
    }

    fn wall(&self) -> u64 {
        self.clock.1 + self.now - self.clock.0
    }

    fn at(&self, millis_since_base: u64) -> Instant {
        self.base + millis(millis_since_base)
    }

    fn look(&self) -> Look {
        Look {
            now: self.at(self.now),
            since_1970: millis(self.wall()),
        }
    }

    fn number_of(&self, mark: &Mark) -> u32 {
        let mut all = self.tokens.iter();
        *all.find(|(_, one)| one.is(mark)).unwrap().0
    }

    /// The end of a limit counts from the start of the test, when the clock stands still.
    fn limit(&self, request: u32) -> TimeLimit {
        TimeLimit::starting_now(self.askers[&request].limit.map(millis))
    }

    fn is_over(&self, request: u32) -> bool {
        self.askers[&request]
            .limit
            .is_some_and(|end| end <= self.now)
    }

    fn asker(&mut self, request: u32) -> &mut Asker {
        self.askers.get_mut(&request).unwrap()
    }

    // What a request does, by section 2 and 5 of the design.

    fn asks(&mut self, request: u32) -> Option<Said> {
        let asker = &self.askers[&request];
        let need = match asker.stage {
            Stage::BeforeTheQuestion => Need::Fresh,
            Stage::AfterTheWait => Need::Good,
        };
        let mut reply = Some(Slot {
            request,
            mail: Rc::clone(&self.mail),
        });
        let limit = self.limit(request);
        let look = self.look();
        let own = asker.own.clone();
        let asked = self.desk.asks(need, own.as_ref(), limit, &mut reply, look);
        match asked {
            Asked::Has { mark, had_run_out } => {
                let token = &self.tokens[&self.number_of(&mark)];
                assert_eq!(had_run_out, !token.is_good(look.since_1970));
                Some(self.has(request, &mark))
            }
            Asked::TimeIsUp => Some(Said::TimeIsUp),
            Asked::Waits(member) => {
                self.asker(request).waits_at = Some(member);
                None
            }
            Asked::Begins(member) => {
                self.asker(request).waits_at = Some(member);
                assert!(self.run.is_none(), "two fetches");
                self.run = Some(Run {
                    fetch: member.fetch,
                    number: 0,
                    phase: Phase::Start,
                    failures: 0,
                    called: self.now,
                });
                None
            }
        }
    }

    fn has(&mut self, request: u32, mark: &Mark) -> Said {
        let number = self.number_of(mark);
        let has_run_out = !self.tokens[&number].is_good(millis(self.wall()));
        let asker = self.asker(request);
        asker.had_used_expiry |= asker.has_used_expiry;
        asker.own = Some(Own {
            mark: mark.clone(),
            had_run_out: has_run_out,
            heard_a_no: asker.heard_a_no,
            has_fetched_anew: asker.had_used_expiry,
            needs_a_newer_one: false,
        });
        asker.has_used_loss = false;
        asker.is_ready = true;
        Said::Takes(number)
    }

    fn takes(&mut self, request: u32) -> Option<Said> {
        let answer = self.mail.borrow_mut().remove(&request)?;
        self.asker(request).waits_at = None;
        let look = self.look();
        if self.is_over(request) {
            return Some(match answer {
                Answer::StrategyPanicked {
                    panic,
                    also_after_the_limit: true,
                } => Self::takes_the_panic(&panic),
                Answer::NoToken(why) if self.desk.good_one(look).is_none() => {
                    Said::NoToken(refusal(why))
                }
                _ => Said::TimeIsUp,
            });
        }
        let goes_first = matches!(
            answer,
            Answer::StrategyPanicked { .. } | Answer::Came(_) | Answer::AskAgain
        );
        if !goes_first && let Some(mark) = self.desk.good_one(look) {
            return Some(self.has(request, &mark));
        }
        match answer {
            Answer::Came(came) => {
                let asker = self.asker(request);
                let (heard_a_no, has_fetched) = (asker.heard_a_no, asker.has_used_expiry);
                let taken = self
                    .desk
                    .token_is_taken(came, heard_a_no, has_fetched, look);
                match taken {
                    Taken::Has { mark, .. } => Some(self.has(request, &mark)),
                    Taken::NeedsAnother(own) => {
                        let asker = self.asker(request);
                        asker.has_used_expiry = true;
                        asker.own = Some(own);
                        self.asks(request)
                    }
                    Taken::AsksAgain => self.asks(request),
                }
            }
            Answer::TimeIsUp => Some(Said::TimeIsUp),
            Answer::NoToken(why) => Some(Said::NoToken(refusal(why))),
            Answer::StrategyPanicked { panic, .. } => Some(Self::takes_the_panic(&panic)),
            Answer::LookAtTheDesk | Answer::AskAgain => self.asks(request),
            Answer::Lost if self.askers[&request].has_used_loss => {
                Some(Said::NoToken(model::WhyNone::FetchWasLost))
            }
            Answer::Lost => {
                let asker = self.asker(request);
                asker.has_used_loss = true;
                asker.own = None;
                self.asks(request)
            }
            Answer::SpruitIsAtFault => Some(Said::SpruitIsAtFault),
        }
    }

    fn takes_the_panic(panic: &SharedPanic) -> Said {
        match panic.take() {
            Some(_) => Said::StrategyPanicked,
            None => Said::NoToken(model::WhyNone::Failed),
        }
    }

    // The steps, each in both.

    /// Whatever the model still has for the request until it has said something or waits.
    fn model_says(&mut self, mut step: model::Step, request: u32) -> Option<Said> {
        while step.answers.is_empty() && self.model.is_possible(self.now, Event::Take(request)) {
            step = self.model.step(self.now, Event::Take(request));
        }
        assert!(step.answers.len() <= 1);
        step.answers.pop().map(|(whose, said)| {
            assert_eq!(whose, request);
            said
        })
    }

    fn both_say(&mut self, request: u32, ours: Option<Said>, step: model::Step) {
        let theirs = self.model_says(step, request);
        self.log.push(format!("  request {request}: {ours:?}"));
        assert_eq!(ours, theirs, "desk and model, {:#?}", self.log);
        if ours.is_some_and(|said| !matches!(said, Said::Takes(_))) {
            self.askers.remove(&request);
        }
        if let Some(run) = self.run.as_mut().filter(|run| run.number == 0) {
            run.number = self.model.number().unwrap();
        }
    }

    fn request_asks(&mut self, request: u32, need: model::Need) {
        let asker = self.asker(request);
        asker.is_ready = false;
        asker.stage = match need {
            model::Need::Good => Stage::AfterTheWait,
            model::Need::Fresh | model::Need::AfterNo => Stage::BeforeTheQuestion,
        };
        match need {
            model::Need::Fresh => {
                asker.own = None;
                (asker.had_used_expiry, asker.heard_a_no) = (false, false);
            }
            model::Need::AfterNo => {
                asker.heard_a_no = true;
                if let Some(own) = &mut asker.own {
                    own.heard_a_no = true;
                }
            }
            model::Need::Good => {}
        }
        asker.has_used_expiry = asker.heard_a_no && asker.had_used_expiry;
        let limit = asker.limit;
        let ours = self.asks(request);
        let event = Event::Asks {
            request,
            need,
            limit,
        };
        let step = self.model.step(self.now, event);
        self.both_say(request, ours, step);
    }

    fn new_request(&mut self, limit: Option<u64>) {
        self.given += 1;
        let asker = Asker {
            limit,
            stage: Stage::BeforeTheQuestion,
            own: None,
            has_used_expiry: false,
            had_used_expiry: false,
            heard_a_no: false,
            has_used_loss: false,
            waits_at: None,
            is_ready: true,
        };
        self.askers.insert(self.given, asker);
        self.request_asks(self.given, model::Need::Fresh);
    }

    fn takes_its_answer(&mut self, request: u32) {
        if self.mail.borrow().contains_key(&request) {
            let ours = self.takes(request);
            let step = self.model.step(self.now, Event::Take(request));
            self.both_say(request, ours, step);
        }
    }

    /// It is dropped, or its own timer has seen the end of its limit.
    fn leaves(&mut self, request: u32, is_dropped: bool) {
        let has_mail = self.mail.borrow().contains_key(&request);
        if !is_dropped && (!self.is_over(request) || self.askers[&request].is_ready) {
            return;
        }
        if !is_dropped && has_mail {
            let ours = self.takes(request);
            let step = self.model.step(self.now, Event::Limit(request));
            self.both_say(request, ours, step);
            return;
        }
        self.mail.borrow_mut().remove(&request);
        let member = self.askers.remove(&request).unwrap().waits_at;
        let mut goes = Goes::On;
        let owed = self.is_owed();
        if let Some(member) = member.filter(|_| !has_mail) {
            goes = self.desk.leaves(member, &mut Delivery::default());
        }
        let event = if is_dropped {
            Event::IsDropped(request)
        } else {
            Event::Limit(request)
        };
        let step = self.model.step(self.now, event);
        assert_eq!(step.answers.len(), usize::from(!is_dropped));
        if goes == Goes::Over {
            self.is_done(owed);
        }
    }

    /// What the strategy hears if the fetch ends now, between two steps of its own. `None` if no call is owed.
    fn is_owed(&self) -> Option<model::Outcome> {
        match &self.run.as_ref()?.phase {
            Phase::Start
            | Phase::InWaitBefore
            | Phase::InEnded(_)
            | Phase::EndedReturned(..)
            | Phase::Holds(_) => None,
            Phase::Waits(_) | Phase::InMaySend | Phase::Sends | Phase::Tries(_) => {
                Some(model::Outcome::Abandoned)
            }
            Phase::Owes(after) => Some(after.outcome()),
        }
    }

    /// The fetch has ended here. In the model too, and the strategy hears the same of it: nothing more if that is `None`.
    fn is_done(&mut self, outcome: Option<model::Outcome>) {
        let told = self.model_ends();
        assert_eq!(told, Vec::from_iter(outcome), "{:#?}", self.log);
    }

    /// What the model still tells the strategy of a fetch that has ended.
    fn model_ends(&mut self) -> Vec<model::Outcome> {
        let run = self.run.take().unwrap();
        self.both_show_the_same();
        let mut told = Vec::new();
        let rest = [
            Event::Run,
            Event::RefusesOrGivesUp,
            Event::MaySend(false),
            Event::EndedReturns,
            Event::NoTokenComes,
        ];
        while let Some(event) = rest
            .into_iter()
            .find(|event| self.model.is_possible_for(self.now, run.number, *event))
        {
            let step = self.model.step_for(self.now, run.number, event);
            told.extend(step.calls.into_iter().filter_map(|call| match call {
                Call::Ended(outcome) => Some(outcome),
                _ => None,
            }));
        }
        told
    }

    fn goes(&mut self, goes: Goes, next: Phase, outcome: Option<model::Outcome>) {
        match goes {
            Goes::On => self.run.as_mut().unwrap().phase = next,
            Goes::Over => self.is_done(outcome),
        }
    }

    /// The strategy is asked: the same time in both.
    fn asks_the_strategy(&mut self, fetch: u64, call: Call, step: &model::Step) {
        assert_eq!(step.calls, [call]);
        let time = self.desk.time(fetch, self.look()).unwrap();
        let (_, context) = self.model.strategy_calls()[0];
        assert_eq!(time.elapsed, millis(context.elapsed), "{:#?}", self.log);
        assert_eq!(time.left, context.remaining.map(millis), "{:#?}", self.log);
        let run = self.run.as_mut().unwrap();
        run.called = self.now;
        assert_eq!(u128::from(run.failures), context.failed_tries);
    }

    /// The fetch is about to look at an early try whose 30 seconds are over, and no answer came within them. Storage refused the held token
    /// within them, no look found it bad before they were over, and all who wait for this fetch have no time left. What the strategy hears then can depend on
    /// whether a look had found it bad in time. The model takes the refusal itself for such a look, so the game ends here. In some of these games the two
    /// would still say the same, and they end here too.
    fn is_over_with_a_refused_token(&mut self) -> bool {
        let Some(run) = &self.run else { return false };
        let (fetch, mark) = (run.fetch, run.called + MARK);
        let came_in_time = |came: &Came| came.at <= self.at(mark);
        let is_at_the_mark = matches!(&run.phase, Phase::Tries(came)
            if self.now >= mark && !came.as_ref().is_some_and(came_in_time));
        let waits = |asker: &&Asker| asker.waits_at.is_some_and(|member| member.fetch == fetch);
        let has_time = |asker: &Asker| asker.limit.is_none_or(|limit| limit > self.now);
        let is_refused = |held: Token| held.is_refused();
        is_at_the_mark
            && !self.askers.values().filter(waits).any(has_time)
            && self.desk.held_token().is_some_and(is_refused)
            && self.desk.has_to_look_at(self.at(mark))
            && !self.model.would_be_cut_off()
    }

    /// The one who carries out the fetch looks at what there is to do.
    fn runs(&mut self) {
        self.is_over = self.is_over_with_a_refused_token();
        if !self.is_over {
            self.goes_a_step();
        }
    }

    fn goes_a_step(&mut self) {
        let look = self.look();
        let Some(run) = self.run.as_mut() else { return };
        let (fetch, called) = (run.fetch, run.called);
        let phase = std::mem::replace(&mut run.phase, Phase::Start);
        if matches!(
            phase,
            Phase::InWaitBefore | Phase::InMaySend | Phase::InEnded(_)
        ) {
            run.phase = phase;
            return;
        }
        let mut out = Delivery::default();
        let abandoned = Some(model::Outcome::Abandoned);
        let step = self.model.step(self.now, Event::Run);
        match phase {
            Phase::Start => {
                let goes = self.desk.limits_are_over(fetch, look, &mut out);
                if goes == Goes::On {
                    self.asks_the_strategy(fetch, Call::WaitBefore, &step);
                }
                drop(out);
                self.goes(goes, Phase::InWaitBefore, None);
            }
            Phase::Waits(end) => {
                let goes = self.desk.limits_are_over(fetch, look, &mut out);
                let mut next = Phase::Waits(end);
                if goes == Goes::On && end <= self.now {
                    self.asks_the_strategy(fetch, Call::MaySend, &step);
                    next = Phase::InMaySend;
                }
                drop(out);
                self.goes(goes, next, abandoned);
            }
            Phase::Sends => {
                let goes = self.desk.try_begins(fetch, look, &mut out);
                self.run.as_mut().unwrap().called = self.now;
                drop(out);
                self.goes(goes, Phase::Tries(None), abandoned);
            }
            Phase::Tries(came) => {
                let began = self.at(called);
                let desk = &mut self.desk;
                let said =
                    desk.looks_at_the_try(fetch, began, came.as_ref(), &self.hub, look, &mut out);
                self.log.push(format!("  the try: {said:?}"));
                drop(out);
                self.has_looked(said, came);
            }
            Phase::Owes(after) => {
                assert_eq!(step.calls, [Call::Ended(after.outcome())]);
                let run = self.run.as_mut().unwrap();
                run.called = self.now;
                run.phase = Phase::InEnded(after);
            }
            Phase::EndedReturned(After::AsksAgain, _) => {
                let run = self.run.as_mut().unwrap();
                run.failures += 1;
                run.phase = Phase::Start;
            }
            Phase::EndedReturned(After::Holds, returned) => {
                self.run.as_mut().unwrap().phase = Phase::Holds(returned + HOLD);
            }
            Phase::EndedReturned(After::Stores(token), _) => {
                let goes = self.desk.token_is_stored(fetch, &token, look, &mut out);
                assert_eq!(goes, Goes::Over);
                drop(out);
                self.is_done(None);
            }
            Phase::Holds(end) => {
                let goes = self.desk.limits_are_over(fetch, look, &mut out);
                let next = if end <= self.now {
                    Phase::Start
                } else {
                    Phase::Holds(end)
                };
                drop(out);
                self.goes(goes, next, None);
            }
            Phase::InWaitBefore | Phase::InMaySend | Phase::InEnded(_) => panic!("in a call"),
        }
    }

    fn has_looked(&mut self, said: TryLook, came: Option<Came>) {
        let after = match said {
            TryLook::GoesOn => {
                self.run.as_mut().unwrap().phase = Phase::Tries(came);
                return;
            }
            TryLook::EndedFailed => return self.is_done(Some(model::Outcome::Failed)),
            TryLook::EndedAbandoned => return self.is_done(Some(model::Outcome::Abandoned)),
            TryLook::Failed => After::AsksAgain,
            TryLook::TokenCame => {
                let Outcome::Token(token) = came.unwrap().what else {
                    panic!("no token")
                };
                After::Stores(token)
            }
        };
        self.run.as_mut().unwrap().phase = Phase::Owes(after);
    }

    /// The strategy's call comes back, or the credential's.
    fn call_returns(&mut self, how: u8, size: u64) {
        let look = self.look();
        let Some(run) = self.run.as_mut() else { return };
        let (fetch, failures) = (run.fetch, run.failures);
        let mut out = Delivery::default();
        let abandoned = Some(model::Outcome::Abandoned);
        match (&run.phase, how % 8) {
            (Phase::InWaitBefore | Phase::InMaySend | Phase::InEnded(_), 0) => self.panics(),
            (Phase::InWaitBefore, 1) => {
                let why = if failures == 0 {
                    WhyNoToken::Refused
                } else {
                    WhyNoToken::GivenUp
                };
                let goes = self.desk.strategy_gives_up(fetch, why, look, &mut out);
                assert_eq!(goes, Goes::Over);
                self.model.step(self.now, Event::RefusesOrGivesUp);
                drop(out);
                self.is_done(None);
            }
            (Phase::InWaitBefore, _) => {
                let wait = GrantedWait::new(look.now, millis(size));
                let goes = self.desk.wait_is_granted(fetch, wait, look, &mut out);
                self.model.step(self.now, Event::WaitIsGranted(size));
                drop(out);
                self.goes(goes, Phase::Waits(self.now + size), abandoned);
            }
            (Phase::InMaySend, 1 | 2) => {
                let goes = self.desk.try_may_not_go(fetch, look, &mut out);
                self.model.step(self.now, Event::MaySend(false));
                drop(out);
                self.goes(goes, Phase::Owes(After::Holds), abandoned);
            }
            (Phase::InMaySend, _) => {
                self.model.step(self.now, Event::MaySend(true));
                self.run.as_mut().unwrap().phase = Phase::Sends;
            }
            (Phase::InEnded(after), _) => {
                let after = after.clone();
                self.model.step(self.now, Event::EndedReturns);
                self.run.as_mut().unwrap().phase = Phase::EndedReturned(after, self.now);
            }
            (Phase::Tries(None), _) => self.credential_answers(how, size),
            _ => {}
        }
    }

    /// The rest of the fetch goes well and takes no time but for the waits, and everybody takes the answer.
    fn a_token_comes_at_once(&mut self, life: u64) {
        while let Some(run) = self.run.as_ref().filter(|_| !self.is_over) {
            match run.phase {
                Phase::InWaitBefore | Phase::InMaySend | Phase::InEnded(_) => {
                    self.call_returns(3, 0);
                }
                Phase::Tries(None) => self.call_returns(4, life),
                Phase::Waits(end) | Phase::Holds(end) if end > self.now => {
                    self.time_goes_on(end - self.now);
                }
                _ => self.runs(),
            }
        }
        let all: Vec<_> = self.askers.keys().copied().collect();
        for request in all {
            self.takes_its_answer(request);
        }
    }

    fn credential_answers(&mut self, how: u8, size: u64) {
        let (what, event) = match how % 8 {
            0 | 1 => (Outcome::None, Event::NoTokenComes),
            2 => (Outcome::Lost, Event::CredentialIsLost),
            3 => (Outcome::SpruitIsAtFault, Event::CredentialTaskFails),
            _ => {
                let runs_out_at = self.wall() + size;
                let id = u32::try_from(self.tokens.len()).unwrap() + 1;
                let until = OffsetDateTime::UNIX_EPOCH + millis(runs_out_at);
                // All have the same text.
                let token = Token::of(&AccessToken::new("text", until)).unwrap();
                self.tokens.insert(id, token.clone());
                (Outcome::Token(token), Event::TokenComes { id, runs_out_at })
            }
        };
        let at = self.at(self.now);
        self.model.step(self.now, event);
        let run = self.run.as_mut().unwrap();
        let came = Came { at, what };
        self.desk.answer_is_received(run.fetch, &came, &self.hub);
        run.phase = Phase::Tries(Some(came));
    }

    fn panics(&mut self) {
        let run = self.run.as_ref().unwrap();
        let event = match run.phase {
            Phase::InWaitBefore => Event::WaitBeforePanics,
            Phase::InMaySend => Event::MaySendPanics,
            _ => Event::EndedPanics,
        };
        let (fetch, called, owed) = (run.fetch, self.at(run.called), self.is_owed());
        let payload = caught(|| panic!("made up")).unwrap_err();
        let panic = SharedPanic::of(payload);
        let mut out = Delivery::default();
        let look = self.look();
        let goes = self
            .desk
            .strategy_panicked(fetch, &panic, called, look.now, &mut out);
        assert_eq!(goes, Goes::Over);
        self.model.step(self.now, event);
        drop(out);
        self.is_done(owed);
    }

    /// The strategy is called in one piece with the run. So whatever ends the run without its doing comes before such a call or after it.
    fn run_is_gone(&mut self, how: HowGone) {
        let Some(run) = self.run.as_ref() else { return };
        if matches!(
            run.phase,
            Phase::InWaitBefore | Phase::InMaySend | Phase::InEnded(_)
        ) {
            return;
        }
        // What is known of the try by then, whatever a look would have made of it (decision 0132, points 3 and 4).
        let (came_at, known) = match &run.phase {
            Phase::Tries(Some(came)) => {
                let known = match came.what {
                    Outcome::Token(_) => Some(model::Outcome::Answered),
                    Outcome::None => Some(model::Outcome::Failed),
                    Outcome::Lost | Outcome::SpruitIsAtFault => None,
                };
                (Some(came.at), known)
            }
            Phase::Owes(after) => (None, Some(after.outcome())),
            _ => (None, None),
        };
        let is_owed_nothing = self.is_owed().is_none();
        let run_knows = matches!(run.phase, Phase::Owes(_));
        let fetch = run.fetch;
        let mark = run.called + MARK;
        let owed = self.is_owed();
        let now = self.at(self.now);
        let result = self.desk.is_gone(fetch, how, now, &mut Delivery::default());
        let event = match how {
            HowGone::Lost => Event::FetchIsLost,
            HowGone::SpruitIsAtFault => Event::SpruitFails,
        };
        // The model still finds out then whether the try was cut off. The desk would need the machine's clock for it.
        let could_be_cut_off =
            came_at.is_some_and(|at| at > self.at(mark)) && self.model.would_be_cut_off();
        self.model.step(self.now, event);
        let result = result.map(|result| match result {
            TryResult::Answered => model::Outcome::Answered,
            TryResult::Failed => model::Outcome::Failed,
            TryResult::Abandoned => model::Outcome::Abandoned,
        });
        // If the strategy has heard of the try already, it doesn't matter what the desk says. Once a look has seen the end of the try, the run itself holds what it
        // owes, and the desk can be silent.
        let can_be_silent = run_knows && result.is_none();
        assert!(
            is_owed_nothing || can_be_silent || result == known,
            "{result:?}, {known:?}, {:#?}",
            self.log
        );
        if could_be_cut_off {
            let told = self.model_ends();
            let is_right = matches!(
                told.as_slice(),
                [model::Outcome::Failed | model::Outcome::Abandoned]
            );
            assert!(is_right, "{told:?}, {:#?}", self.log);
        } else {
            self.is_done(owed.map(|owed| result.unwrap_or(owed)));
        }
    }

    /// The try of a request that has made its look goes out.
    fn goes_out(&mut self, pick: usize) {
        let ready = self.askers.iter().filter(|(_, asker)| asker.is_ready);
        let Some(request) = pick_from(ready.map(|(request, _)| *request), pick) else {
            return;
        };
        let out = self.desk.try_goes_out(self.look()).unwrap();
        let number = self.number_of(&out.token.mark());
        self.went_out.insert(number);
        let step = self.model.step(self.now, Event::GoesOut(request));
        let ours = [(request, number, out.is_good)];
        assert_eq!(ours.as_slice(), step.sent, "{:#?}", self.log);
    }

    fn is_refused(&mut self, pick: usize) {
        let Some(id) = pick_from(self.went_out.iter().copied(), pick) else {
            return;
        };
        self.tokens[&id].was_refused();
        self.model.step(self.now, Event::IsRefused(id));
    }

    fn clock_is_set(&mut self, to: u64) {
        self.clock = (self.now, to);
        self.model.step(self.now, Event::MachineClock(to));
    }

    fn time_goes_on(&mut self, by: u64) {
        self.now += by;
        self.model.step(self.now, Event::TimeGoesOn);
    }

    /// To a moment at which something ends, or one millisecond beside it.
    fn time_goes_to_a_border(&mut self, pick: usize, beside: u64) {
        let mut ends: Vec<_> = self
            .askers
            .values()
            .filter_map(|asker| asker.limit)
            .collect();
        if let Some(run) = &self.run {
            ends.push(match run.phase {
                Phase::Waits(end) | Phase::Holds(end) => end,
                _ => run.called + MARK,
            });
        }
        let look = self.look();
        let (_, pause, _) = self.desk.shown(look);
        ends.extend(
            pause.map(|end| u64::try_from(end.duration_since(self.base).as_millis()).unwrap()),
        );
        if let Some(end) = pick_from(ends.into_iter(), pick) {
            let end = (end + beside).saturating_sub(1);
            self.time_goes_on(end.saturating_sub(self.now));
        }
    }

    fn both_show_the_same(&self) {
        let (held, pause, has_fetch) = self.desk.shown(self.look());
        let held = held.map(|token| self.number_of(&token.mark()));
        assert_eq!(held, self.model.held(), "held, {:#?}", self.log);
        // A pause counts only while a good token is held.
        let pause = pause.filter(|_| held.is_some());
        let theirs = self.model.pause_until().map(|end| self.at(end));
        assert_eq!(pause, theirs, "pause, {:#?}", self.log);
        assert_eq!(has_fetch, self.model.fetch_is_there(), "{:#?}", self.log);
        assert_eq!(has_fetch, self.run.is_some(), "{:#?}", self.log);
        for request in self.askers.keys() {
            let ours = self.mail.borrow().contains_key(request);
            let theirs = self.model.is_possible(self.now, Event::Take(*request));
            assert_eq!(ours, theirs, "answer for {request}, {:#?}", self.log);
        }
    }

    fn moves(&mut self, (what, how, pick, size): Move) {
        let limits = [1, 100, 5_000, 30_000, 30_001, 60_000, 700_000];
        let waits = [0, 0, 1, 100, 10_000, 30_000, 40_000];
        let lives = [0, 1, 100, MARK, FIVE_MINUTES - 1, FIVE_MINUTES, 600_000];
        let jumps = [1, 99, 1_000, 29_999, 30_000, FIVE_MINUTES, 600_000];
        let request = pick_from(self.askers.keys().copied(), pick);
        self.log
            .push(format!("{} ms: {:?}", self.now, (what, how, pick, size)));
        match what {
            0..=29 => self.runs(),
            47..=54 => self.a_token_comes_at_once(lives[size]),
            30..=46 => {
                let sizes = match self.run.as_ref().map(|run| &run.phase) {
                    Some(Phase::InWaitBefore) => waits,
                    _ => lives,
                };
                self.call_returns(how, sizes[size]);
            }
            55..=62 if self.askers.len() < 4 => {
                let limit = (how % 3 != 0).then(|| self.now + limits[size]);
                self.new_request(limit);
            }
            72..=74 => self.goes_out(pick),
            55..=71 => {
                let ready = self.askers.iter().filter(|(_, asker)| asker.is_ready);
                let ready: Vec<_> = ready
                    .map(|(request, asker)| (*request, asker.stage))
                    .collect();
                if let Some((request, stage)) = pick_from(ready.into_iter(), pick) {
                    self.request_asks(
                        request,
                        match (stage, how % 4) {
                            (Stage::BeforeTheQuestion, _) => model::Need::Good,
                            (Stage::AfterTheWait, 0) => model::Need::Fresh,
                            (Stage::AfterTheWait, _) => model::Need::AfterNo,
                        },
                    );
                }
            }
            75..=84 => {
                if let Some(request) = request {
                    self.takes_its_answer(request);
                }
            }
            85..=87 => {
                if let Some(request) = request {
                    self.leaves(request, false);
                }
            }
            88 => {
                if let Some(request) = request {
                    self.leaves(request, true);
                }
            }
            89 => self.is_refused(pick),
            90..=92 => {
                let wall = self.wall();
                let to = if how % 2 == 0 {
                    wall.saturating_sub(lives[size])
                } else {
                    wall + lives[size]
                };
                self.clock_is_set(to);
            }
            93 => {
                let look = self.look();
                self.desk.good_token(look);
                self.model.step(self.now, Event::ObserveHeld);
            }
            94 => self.run_is_gone(if how % 2 == 0 {
                HowGone::Lost
            } else {
                HowGone::SpruitIsAtFault
            }),
            95 => self.time_goes_on(jumps[size]),
            _ => self.time_goes_to_a_border(pick, u64::from(how % 3)),
        }
        self.both_show_the_same();
    }
}

fn pick_from<T>(all: impl Iterator<Item = T>, pick: usize) -> Option<T> {
    let all: Vec<_> = all.collect();
    let at = pick.checked_rem(all.len())?;
    all.into_iter().nth(at)
}

/// What happens, how, to whom, and how long something is.
type Move = (u8, u8, usize, usize);

/// The strategy grants no wait and lets the try go, and the credential is called.
const A_TRY: [Move; 5] = [
    (0, 0, 0, 0),
    (30, 2, 0, 0),
    (0, 0, 0, 0),
    (30, 3, 0, 0),
    (0, 0, 0, 0),
];

/// It brings a token for a millisecond less than five minutes, and the one that has waited takes it.
const A_TOKEN: [Move; 6] = [
    (30, 4, 0, 4),
    (0, 0, 0, 0),
    (0, 0, 0, 0),
    (30, 1, 0, 0),
    (0, 0, 0, 0),
    (75, 0, 0, 0),
];

/// Where the moves begin. Most of what a desk decides lies deep, and a random order from nothing seldom gets there.
#[derive(Debug, Clone, Copy)]
enum Start {
    Nothing,
    /// One token is held. The pause after it is over, and it is due for renewal.
    OldToken,
    /// Its renewal is under way, and one request waits.
    EarlyTry,
    /// The same with two more requests, whose limits are over a millisecond after the end of the 30 seconds and long after it.
    EarlyTryForThree,
    /// The same, but the first of those limits is over at the very end of the 30 seconds.
    EarlyTryToTheMark,
    /// The old token has run out, so the three need the new one.
    NeededTryForThree,
}

impl World {
    fn begins_with(&mut self, start: Start) {
        if matches!(start, Start::Nothing) {
            return;
        }
        self.new_request(None);
        for one in A_TRY.into_iter().chain(A_TOKEN) {
            self.moves(one);
        }
        assert!(self.run.is_none() && self.model.held().is_some());
        self.time_goes_on(MARK);
        if matches!(start, Start::OldToken) {
            return;
        }
        if matches!(start, Start::NeededTryForThree) {
            self.clock_is_set(self.wall() + FIVE_MINUTES);
        }
        self.new_request(None);
        if !matches!(start, Start::EarlyTry) {
            self.new_request(Some(self.now + MARK + 1));
            self.new_request(Some(self.now + 2 * MARK));
        }
        if matches!(start, Start::EarlyTryToTheMark) {
            // With no more than 30 seconds left, it would not have joined.
            self.time_goes_on(1);
        }
        let waiting = self
            .askers
            .values()
            .filter(|asker| asker.waits_at.is_some());
        let expected = if matches!(start, Start::EarlyTry) {
            1
        } else {
            3
        };
        assert_eq!(waiting.count(), expected);
        for one in A_TRY {
            self.moves(one);
        }
        assert!(matches!(
            self.run.as_ref().unwrap().phase,
            Phase::Tries(None)
        ));
        let first_limit = self.askers.values().filter_map(|asker| asker.limit).min();
        let after_the_mark =
            first_limit.map(|limit| limit - (self.run.as_ref().unwrap().called + MARK));
        let expected = match start {
            Start::EarlyTry => None,
            Start::EarlyTryToTheMark => Some(0),
            _ => Some(1),
        };
        assert_eq!(after_the_mark, expected);
    }
}

/// Plays the moves in a runtime whose clock stands still. Whether the game ended early, at the moment that the model doesn't know.
fn plays(start: Start, moves: Vec<Move>) -> bool {
    let runtime = Builder::new_current_thread()
        .enable_time()
        .start_paused(true)
        .build()
        .unwrap();
    let _guard = runtime.enter();
    assert_eq!(LONGEST_ATTEMPT, millis(MARK));
    let mut world = World::new();
    world.begins_with(start);
    world.both_show_the_same();
    for one in moves {
        world.moves(one);
        if world.is_over {
            return true;
        }
    }
    false
}

/// The random test below once failed at these moves. What each of them does may have changed since, before the desk was finished. So this shows that the two agree here, and not
/// that the old fault would be noticed.
#[test]
fn ten_moves_that_once_showed_a_difference() {
    let moves = [
        (55, 33, 0, 0),
        (55, 0, 0, 0),
        (47, 0, 0, 1),
        (96, 0, 0, 0),
        (55, 0, 0, 0),
        (47, 0, 0, 1),
        (89, 0, 1, 0),
        (63, 0, 0, 0),
        (90, 30, 0, 3),
        (47, 0, 0, 0),
    ];
    plays(Start::Nothing, moves.to_vec());
}

/// Storage refuses the old token during an early try, and by the next step of the fetch, the only one who waits has no time left. The game ends there if
/// storage refused the token before the 30 seconds were over and no look found it bad before then. If a look has found it bad in time, or if storage
/// refuses it only after the 30 seconds, desk and model say the same, and the game goes on.
#[test]
fn the_game_ends_early_if_no_look_found_a_refusal_within_the_thirty_seconds() {
    // One more request waits, for 60 seconds at most, and the other one that waited is dropped. Then the try of the first request goes out with the old token.
    let begins = [(55, 1, 0, 5), (88, 0, 1, 0), (72, 0, 0, 0)];
    let refused = (89, 0, 0, 0);
    // The same try goes out once more. With that, a look finds the token bad.
    let looks = (72, 0, 0, 0);
    let half_a_minute = (95, 0, 0, 4);
    let the_fetch_goes_on = (0, 0, 0, 0);
    for (rest, ends_early) in [
        ([refused, half_a_minute, half_a_minute, looks], true),
        ([refused, looks, half_a_minute, half_a_minute], false),
        ([half_a_minute, half_a_minute, refused, looks], false),
    ] {
        let moves = [&begins[..], &rest, &[the_fetch_goes_on]].concat();
        assert_eq!(plays(Start::EarlyTry, moves), ends_early, "{rest:?}");
    }
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(20_000))]

    #[test]
    fn the_desk_does_what_the_model_does(
        start in proptest::sample::select(vec![
            Start::Nothing,
            Start::OldToken,
            Start::EarlyTry,
            Start::EarlyTryForThree,
            Start::EarlyTryToTheMark,
            Start::NeededTryForThree,
        ]),
        moves in proptest::collection::vec((0_u8..100, any::<u8>(), 0_usize..12, 0_usize..7), 1..=120),
    ) {
        plays(start, moves);
    }
}
