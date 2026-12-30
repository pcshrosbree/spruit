// MODEL
// Rust 2024. One open hub, storage tokens only.
// Times are milliseconds. Request limits and elapsed time are monotonic.
// Token expiry is expressed in the machine clock's time.
//
// Model::new() runs ready work immediately.
// Model::manual() exposes the separate run, timer and recipient steps.
// A timestamp alone does not mean that a particular task has run.
//
// TokenId identifies a delivery, not the text of a token.
// Fetch numbers in this single-hub model stand for distinct process-wide
// request numbers. A comparison with a real keeper may rename them.

use std::collections::{BTreeMap, BTreeSet};

pub type Request = u32;
pub type TokenId = u32;
pub type Fetch = u128;

const EARLY: u64 = 300_000;
const THIRTY: u64 = 30_000;
const HOLD: u64 = 100;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Need {
    // First look, before the storage strategy is asked.
    Fresh,
    // 0133, point 7: the first look after the storage strategy's "no" to the
    // same try.
    AfterNo,
    // Look after the storage strategy's granted wait.
    Good,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Event {
    Asks {
        request: Request,
        need: Need,
        limit: Option<u64>,
    },
    // Supply the storage request's own information, independently
    // of the token fetch's strategy context.
    RequestInfo {
        request: Request,
        began: u64,
        tries: u128,
    },
    // The same part, fetched ahead, becomes needed.
    BecomesNeeded {
        request: Request,
        limit: Option<u64>,
    },
    IsDropped(Request),
    // The request's try goes out (0146): possible once the request has
    // made its look (`Answer::Takes`), and until it asks again.
    GoesOut(Request),
    IsRefused(TokenId),
    WaitIsGranted(u64),
    RefusesOrGivesUp,
    WaitBeforePanics,
    MaySend(bool),
    MaySendPanics,
    TokenComes {
        id: TokenId,
        runs_out_at: u64,
    },
    NoTokenComes,
    CredentialPanics,
    CredentialIsLost,
    CredentialTaskFails,
    EndedReturns,
    EndedPanics,
    FetchIsLost,
    SpruitFails,
    TimeGoesOn,

    // Manual scheduling.
    Run,
    Limit(Request),
    Take(Request),
    // Accept the panic in the request task, without polling its stream.
    AcceptPanic(Request),
    // Change machine time. Elapsed time is unchanged.
    MachineClock(u64),
    // A real observation of the held token, for example by another try.
    ObserveHeld,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Outcome {
    Answered,
    Failed,
    Abandoned,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Call {
    WaitBefore,
    MaySend,
    Credential,
    StopCredential,
    Ended(Outcome),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WhyNone {
    Refused,
    GaveUp,
    Failed,
    FetchWasLost,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Answer {
    // The request has made its look, and this is the token that the look
    // was about: the one that Spruit held then. The request doesn't keep
    // it (0146, point 1). `Event::GoesOut` says with which one it goes out.
    Takes(TokenId),
    NoToken(WhyNone),
    TimeIsUp,
    StrategyPanicked,
    SpruitIsAtFault,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Step {
    pub answers: Vec<(Request, Answer)>,
    pub calls: Vec<Call>,
    // A try that goes out: with which token, and whether that token was
    // good at the look as it went out (0146, points 1 to 3). Good means
    // that it had not run out and that storage had not refused it.
    pub sent: Vec<(Request, TokenId, bool)>,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Context {
    pub number: Fetch,
    pub failed_tries: u128,
    pub elapsed: u64,
    pub remaining: Option<u64>,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ErrorInfo {
    pub elapsed: u64,
    pub tries: u128,
    pub last_token_failure: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Notices {
    pub unreported_strategy_failures: u128,
    pub unreported_spruit_faults: u128,
}

#[derive(Clone, Copy, Debug)]
struct Own {
    id: TokenId,
    expired: bool,
}

#[derive(Clone, Copy, Debug)]
struct Ticket {
    need: Need,
    limit: Option<u64>,
    joined: u64,
    began: u64,
    tries: u128,
    promoted: bool,
    used_loss: bool,
    /// What the request's last look was about: the token that was held then, and whether it
    /// had run out. It is no token of the request's own (0146, point 1), and only R4 reads it.
    keep: Option<Own>,
    /// The strategy has said "no" to the try that the request waits to send.
    no: bool,
    /// The request has had a second fetch since this look began.
    second_in_look: bool,
    /// The request has had a second fetch since it began to wait for a token before this try.
    second_in_try: bool,
    /// The held token that had run out at the request's first look, while its second fetch is due.
    second_for: Option<TokenId>,
    /// At its last look, the request began or joined a fetch.
    waited: bool,
}

/// The moment of a look of a request.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum At {
    /// The request asks, or looks anew.
    Asks,
    /// The request takes a mail that names a token: the one that its fetch has stored, or
    /// the one that its ask was about.
    Takes(TokenId),
    /// The request takes the end of a fetch whose token was not stored.
    TakesKept,
}

/// What the rule says at one look of a request.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Rule {
    /// The request goes on with this token, which is good.
    Good(TokenId),
    /// The request goes on with this token, although it has run out.
    RunOut(TokenId),
    /// The request needs a fetch: it begins one, or waits for the one that is there.
    Fetch,
}

impl Ticket {
    /// Whether the request still has its second fetch.
    ///
    /// 0133, point 7: it has one for each time that it waits for a token before a try, and the
    /// look after a granted wait has one of its own, as long as no "no" was said to the try.
    /// After a "no", ITEM-24 counts every second fetch since the wait before the try began.
    fn second_left(self) -> bool {
        if self.no {
            !self.second_in_try
        } else {
            !self.second_in_look
        }
    }

    fn over(self, now: u64) -> bool {
        self.limit.is_some_and(|end| end <= now)
    }

    fn fits(self, end: u128) -> bool {
        self.limit.is_none_or(|limit| end < u128::from(limit))
    }

    fn entitled(self, mark: u128) -> bool {
        u128::from(self.joined) < mark && self.fits(mark)
    }
}

#[derive(Clone, Copy, Debug)]
struct Token {
    end: u64,
    // Some look has found it good.
    was_good: bool,
    refused: bool,
}

#[derive(Clone, Copy, Debug)]
struct Gift {
    id: TokenId,
    given: u64,
}

#[derive(Clone, Copy, Debug)]
enum ResultAt {
    Token(Gift),
    None(u64),
    Lost(u64),
    Fault(u64),
}

impl ResultAt {
    fn at(self) -> u64 {
        match self {
            Self::Token(g) => g.given,
            Self::None(t) | Self::Lost(t) | Self::Fault(t) => t,
        }
    }

    fn outcome(self) -> Outcome {
        match self {
            Self::Token(_) => Outcome::Answered,
            Self::None(_) => Outcome::Failed,
            Self::Lost(_) | Self::Fault(_) => Outcome::Abandoned,
        }
    }
}

#[derive(Clone, Copy, Debug)]
enum After {
    Store(Gift),
    Retry,
    Hold,
}

#[derive(Clone, Copy, Debug, Default)]
enum Phase {
    #[default]
    Idle,
    Start,
    Before,
    Granted(u128),
    May,
    Send,
    Trying(u128),
    // The outcome is known. Ended has not been called.
    Owed(Outcome, After),
    // Ended has been called. Its return may still matter.
    Ending(After),
    // Ended has returned. Storage or the next action is still due.
    Returned(After, u64),
    Holding(u128),
}

#[derive(Clone, Copy, Debug)]
enum Tail {
    Before(Context),
    May(Context),
    Owed(Outcome, Context),
    Ending,
}

#[derive(Clone, Copy, Debug)]
enum Mail {
    Final(Answer),
    // The fetch has ended without a token, and none follows for this
    // request. 0144, point 1: if a good token is held as the request
    // takes this, it uses that one. Otherwise it ends with "no token".
    NoToken(WhyNone),
    // The request has left an ordinary fetch since a granted wait doesn't
    // end before its limit. 0144, point 1: Spruit looks at the held token
    // "just before that request would end", which is as it takes this.
    TooLong,
    Look,
    // A token came, and the held one stayed (0133.9). The request takes
    // this as its first look since it waited.
    Kept,
    New(TokenId),
    // The exception before the look after a granted wait.
    Keep(TokenId),
    Again,
    // The fetch was lost, or a mistake stopped it. 0144, point 1: the
    // token that is held as the request takes this counts, and not one
    // that was held when the fetch stopped.
    Lost,
    Fault(Fetch),
    // A true bit permits receipt after the limit.
    Panic(Fetch, bool),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
enum NoticeKey {
    Panic(Fetch),
    Fault(Fetch),
}

impl Mail {
    fn notice(self) -> Option<NoticeKey> {
        match self {
            Self::Panic(n, _) => Some(NoticeKey::Panic(n)),
            Self::Fault(n) => Some(NoticeKey::Fault(n)),
            _ => None,
        }
    }
}

#[derive(Clone, Default)]
pub struct Model {
    manual: bool,
    now: u64,

    // The last setting of the machine's clock: the monotonic instant, and
    // the machine time that was set then. 0152.3 asks the clock only as
    // it is at a look, so no history is kept.
    clock: Option<(u64, u64)>,
    tokens: BTreeMap<TokenId, Token>,
    handed_out: BTreeSet<TokenId>,
    held_id: Option<TokenId>,
    // The last token that Spruit has stored, also if storage has refused
    // it since. `held_id` is empty then: at every look, a refused token
    // counts as missing. Only a try that goes out takes this one
    // (0146, point 1).
    stored: Option<TokenId>,
    pause: Option<u128>,
    ever: bool,

    tickets: BTreeMap<Request, Ticket>,
    waiting: BTreeSet<Request>,
    mail: BTreeMap<Request, Mail>,
    ready: BTreeSet<Request>,
    finished: BTreeSet<Request>,
    dropped: BTreeSet<Request>,
    supplied: BTreeMap<Request, (u64, u128)>,

    phase: Phase,
    number: Fetch,
    began: u64,
    failures: u128,
    last_question: Context,
    called: u64,
    old: Option<TokenId>,
    // A look has found the old token run out, or storage has refused it.
    // The fetch is an ordinary one from then on, and stays one, also if
    // the clock is then set back (0144.2, 0152.3). This belongs to the
    // current fetch alone.
    seen_bad: bool,
    // The current try is not cut off at the end of its 30 seconds: the
    // fetch was an ordinary one before they were over (0107.4, 0126.4),
    // or Spruit has noticed their end and let the attempt go on (0152.3).
    no_cut: bool,
    result: Option<ResultAt>,

    // A return is addressed to its own fetch.
    tails: BTreeMap<Fetch, Tail>,
    stopped: BTreeSet<Fetch>,

    // Owners of failures that the program has not yet received.
    unclaimed: BTreeSet<NoticeKey>,
    contexts: Vec<(Call, Context)>,
    errors: Vec<(Request, ErrorInfo)>,
    notices: Notices,
}

impl Model {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn manual() -> Self {
        Self {
            manual: true,
            ..Self::default()
        }
    }

    pub fn number(&self) -> Option<Fetch> {
        self.fetch_is_there().then_some(self.number)
    }

    // Public inspectors do not constitute observations by the reader.
    pub fn held(&self) -> Option<TokenId> {
        self.held_id.filter(|&id| self.good_without_look(id))
    }

    pub fn held_delivery(&self) -> Option<TokenId> {
        self.held_id
    }

    pub fn pause_until(&self) -> Option<u64> {
        self.held()?;
        self.pause
            .filter(|&end| end > u128::from(self.now))
            .map(|end| end.min(u128::from(u64::MAX)) as u64)
    }

    pub fn fetch_is_there(&self) -> bool {
        !matches!(self.phase, Phase::Idle)
    }

    pub fn strategy_calls(&self) -> &[(Call, Context)] {
        &self.contexts
    }

    pub fn error_details(&self) -> &[(Request, ErrorInfo)] {
        &self.errors
    }

    pub fn notices(&self) -> Notices {
        self.notices
    }

    pub fn is_possible(&self, at: u64, e: Event) -> bool {
        self.clone().apply(at, None, e).is_some()
    }

    pub fn is_possible_for(&self, at: u64, n: Fetch, e: Event) -> bool {
        self.clone().apply(at, Some(n), e).is_some()
    }

    pub fn step(&mut self, at: u64, e: Event) -> Step {
        self.checked(at, None, e)
    }

    pub fn step_for(&mut self, at: u64, n: Fetch, e: Event) -> Step {
        self.checked(at, Some(n), e)
    }

    fn checked(&mut self, at: u64, n: Option<Fetch>, e: Event) -> Step {
        let mut copy = self.clone();
        let step = copy.apply(at, n, e).expect("impossible event");
        *self = copy;
        step
    }

    // The machine's clock at this moment.
    fn wall(&self) -> u128 {
        match self.clock {
            Some((base, value)) => u128::from(value) + u128::from(self.now - base),
            None => u128::from(self.now),
        }
    }

    fn good_without_look(&self, id: TokenId) -> bool {
        let t = self.tokens[&id];
        !t.refused && self.wall() < u128::from(t.end)
    }

    // A look for a request: as it asks, as it goes on after a fetch, and
    // as its try goes out. 0142.1: the token was good if it was found
    // good once "at any look for a request". 0144.2: any look that finds
    // the old token run out makes an early fetch an ordinary one.
    fn good(&mut self, id: TokenId) -> bool {
        let good = self.sees(id);
        self.tokens.get_mut(&id).unwrap().was_good |= good;
        good
    }

    // The fetch's own look. It is no look for a request, so a token is
    // not found good by it (0142.1; 0146.2 names the one look that was
    // added). It still sees that the old token has run out (0144.2).
    fn sees(&mut self, id: TokenId) -> bool {
        let good = self.good_without_look(id);
        if !good && self.fetch_is_there() && self.held_id == Some(id) && self.old == Some(id) {
            self.seen_bad = true;
            // Seen before the 30 seconds of this try are over: they hold
            // no more. Seen later, the look at their end decides (0152.3).
            if matches!(self.phase, Phase::Trying(mark) if u128::from(self.now) < mark) {
                self.no_cut = true;
            }
        }
        good
    }

    fn held_good(&mut self) -> Option<TokenId> {
        let id = self.held_id?;
        self.good(id).then_some(id)
    }

    // The held token, at a look of the fetch's own.
    fn held_seen(&mut self) -> Option<TokenId> {
        let id = self.held_id?;
        self.sees(id).then_some(id)
    }

    // The fetch looks whether it is still an early one. 0152.2 and 0152.3:
    // it does so when the strategy has answered in `WaitBefore` or
    // `MaySend`, when an early attempt has failed, and when it notices
    // that the 30 seconds are over, each time before it acts on that.
    fn early(&mut self) -> bool {
        let Some(id) = self.old else { return false };
        self.sees(id) && !self.seen_bad
    }

    // Whether the fetch is still an early one at this moment, without a
    // look: it began with a good token, no look has found that one run
    // out, storage hasn't refused it, and it is good by the clock now.
    fn still_early(&self) -> bool {
        self.old.is_some_and(|id| self.good_without_look(id)) && !self.seen_bad
    }

    /// Whether the attempt that is trying would be over, with an answer after its 30 seconds
    /// dropped, if Spruit noticed at this moment that the 30 seconds have passed.
    ///
    /// That is so if the 30 seconds are over and still hold for this try, and the fetch is
    /// still an early one by the clock as it is now, or nobody waits with time left (0152,
    /// point 3). It takes the place of `good_at_mark(mark)`: when the old token ran out
    /// counts no more, so the mark is no argument. It notes nothing.
    pub fn would_be_cut_off(&self) -> bool {
        let Phase::Trying(mark) = self.phase else {
            return false;
        };
        u128::from(self.now) >= mark && !self.no_cut && (self.still_early() || !self.live())
    }

    fn pause_from(&mut self, from: u64) {
        let end = u128::from(from) + u128::from(THIRTY);
        if end > u128::from(self.now) {
            self.pause = Some(self.pause.unwrap_or(0).max(end));
        }
    }

    fn context(&self) -> Context {
        let mut remaining = Some(0);
        for r in &self.waiting {
            let t = self.tickets[r];
            match t.limit {
                None => {
                    remaining = None;
                    break;
                }
                Some(end) => {
                    remaining = Some(remaining.unwrap().max(end.saturating_sub(self.now)));
                }
            }
        }
        Context {
            number: self.number,
            failed_tries: self.failures,
            elapsed: self.now - self.began,
            remaining,
        }
    }

    fn question(&mut self, call: Call, s: &mut Step) {
        self.last_question = self.context();
        self.called = self.now;
        self.contexts.push((call, self.last_question));
        s.calls.push(call);
    }

    fn report(&mut self, outcome: Outcome, c: Context, s: &mut Step) {
        let call = Call::Ended(outcome);
        self.contexts.push((call, c));
        s.calls.push(call);
    }

    fn stop(&mut self, s: &mut Step) {
        self.stopped.insert(self.number);
        s.calls.push(Call::StopCredential);
    }

    fn send_one(&mut self, r: Request, m: Mail) {
        assert!(self.waiting.remove(&r));
        assert!(self.mail.insert(r, m).is_none());
    }

    fn send_all(&mut self, m: Mail) {
        let rs: Vec<_> = self.waiting.iter().copied().collect();
        for r in rs {
            self.send_one(r, m);
        }
    }

    fn emit(&mut self, r: Request, a: Answer, s: &mut Step) {
        let expired = match a {
            Answer::Takes(id) => !self.good_without_look(id),
            _ => false,
        };
        let t = self.tickets.get_mut(&r).unwrap();
        match a {
            Answer::Takes(id) => {
                self.handed_out.insert(id);
                t.keep = Some(Own { id, expired });
                // The request has made its look: no second fetch is due any more, and its
                // next look begins without a fetch that it has waited for.
                t.second_for = None;
                t.waited = false;
                t.used_loss = false;
                self.ready.insert(r);
            }
            _ => {
                self.errors.push((
                    r,
                    ErrorInfo {
                        elapsed: self.now - t.began,
                        tries: t.tries,
                        last_token_failure: a == Answer::NoToken(WhyNone::GaveUp),
                    },
                ));
                self.finished.insert(r);
            }
        }
        s.answers.push((r, a));
    }

    fn finish_notice(&mut self, key: NoticeKey) {
        if self.unclaimed.contains(&key) && !self.mail.values().any(|m| m.notice() == Some(key)) {
            self.unclaimed.remove(&key);
            match key {
                NoticeKey::Panic(_) => {
                    self.notices.unreported_strategy_failures += 1;
                }
                NoticeKey::Fault(_) => {
                    self.notices.unreported_spruit_faults += 1;
                }
            }
        }
    }

    fn start(&mut self) {
        assert!(!self.fetch_is_there());
        self.number += 1;
        self.began = self.now;
        self.failures = 0;
        self.seen_bad = false;
        self.old = self.held_seen();
        self.result = None;
        self.phase = Phase::Start;
    }

    /// With which token a request goes on, and when it needs a fetch.
    ///
    /// The token that Spruit holds counts at each look, and no other. 0146, point 1: "A
    /// request keeps no token of its own beside it, also not one that it has waited for."
    /// `at` says whether the request asks or takes what came, and which token its mail
    /// names. That one says only whether the held token is the one that the request's own
    /// fetch brought, which counts after a "no" alone (R6), and whether storage has refused
    /// it. Every look asks the clock and what is held as they are at that moment (0133,
    /// point 4). The first branch that fits counts. There is no R1 any more: it gave a
    /// request the token that was sent to it.
    fn rule(&mut self, r: Request, at: At) -> Rule {
        let t = self.tickets[&r];
        let asks = at == At::Asks;
        let came = match at {
            At::Takes(id) => Some(id),
            At::Asks | At::TakesKept => None,
        };

        // R2. A good token is held. The request goes on with it, unless this is a look before
        // the strategy is asked and the token is due for an early fetch (E1 to E5).
        // 0146, point 1: "At a look before `MaySend`, if Spruit holds a good one, the request
        // goes on with it." 0144, point 3: "If it is good, the request uses it, as before."
        // 0124, point 4: a second fetch comes only "if Spruit holds no valid one".
        // 0107, point 6: after a granted wait, "Spruit does not look for the five minutes
        // again". 0133, point 7: after a "no", "Spruit also renews a good one early, as before".
        // When the request takes what came, it looks for the five minutes no more: that look
        // was "before each try, and before it asks the retry strategy" (0107, point 1).
        // A request whose second fetch is due has made that look already: it uses a good
        // token that has come meanwhile (0124, point 4; 0107, point 5).
        if let Some(id) = self.held_good() {
            let asks_strategy_next = asks && t.need != Need::Good && t.second_for.is_none();
            if asks_strategy_next && self.renews_early(t, id) {
                return Rule::Fetch;
            }
            return Rule::Good(id);
        }

        // R3. No token is held: none has come yet, or storage has refused the last one.
        // 0146, point 1: "At every look before `MaySend`, a marked token counts as missing
        // (0124, point 5)." 0124, point 5: "The next request that needs a token fetches one,
        // as if there had been none." 0133, point 7: "Spruit does fetch if a token ... was
        // refused." This fetch is never the request's second one, whatever came for the
        // request before: 0144, point 3, lets a request whose second fetch is used up fetch
        // here too ("If Spruit holds none, the request fetches anew").
        let Some(id) = self.held_id else {
            return Rule::Fetch;
        };

        // From here on, `id` is held and has run out.

        // R4. The look after a granted wait, before any "no": the look before the wait was
        // about this very token, and it had run out then already. The request goes on with it.
        // 0090, point 5: "If a token runs out during a wait, Spruit gets a new one before it
        // calls `MaySend`". 0124, point 4, calls that fetch one "for a token that runs out
        // during a wait", and this one did not. It is the held token, so 0146, point 1, holds.
        // After a "no", R7 and R8 decide at this look too: 0133, point 7, holds "however long
        // the strategy then holds that try back", and names the look after a granted wait.
        if t.need == Need::Good && !t.no && t.keep.is_some_and(|own| own.id == id && own.expired) {
            return Rule::RunOut(id);
        }

        // R5. The request has found this token run out at its first look, and its second
        // fetch for it has not brought a token yet. That fetch comes first, and only a newer
        // token takes its place. 0124, point 4: it "is fetched once more". It matters after a
        // "no" alone, where R7 would go on with this token: 0133, point 7, takes over "a newer
        // token that another request has fetched".
        // Only as the request asks, on its way into that fetch. Once the fetch has ended, R6
        // decides: its token may not have been stored, and then this token is still held.
        if asks && t.second_for == Some(id) {
            return Rule::Fetch;
        }

        // R6. The request has waited for a fetch, and this is its first look since. The held
        // token has run out, so it had run out when it came. 0126, point 1: "when it comes"
        // "is the moment when a request that waits for the token first looks at it".
        // Before any "no", the held token counts whoever has brought it (0146, point 1). After
        // a "no", this branch is only for the token that the request's own fetch brought: a
        // newer one of another request goes by R7 and R8. 0144, point 3: "After a "no" of the
        // strategy, 0133, point 7, and 0142 hold as before."
        // The end of a fetch whose token was not stored is such a first look too. 0152, point
        // 1: "A token that Spruit accepts as the result of the fetch counts, even if it keeps
        // the old one", and the next fetch is the request's second one, "if it still has that".
        if t.waited && !asks && (!t.no || came == Some(id)) {
            // The second fetch is used up. 0144, point 3: "If it has run out, the request goes
            // out with it all the same, whether it was good before or not, and fetches no
            // further one for that." That is "the token ... that Spruit holds as the request
            // takes the end of that fetch", which "can be a newer one that another request
            // has brought".
            if !t.second_left() {
                return Rule::RunOut(id);
            }
            // Storage refused the token that the request had waited for before the request
            // looked. 0144, point 3: "A fetch that follows a refusal isn't that second
            // fetch", and the request "fetches as if none had come (0124, point 5), also if
            // Spruit holds a newer token that has run out. That holds as long as the
            // strategy hasn't said "no" to the try". After a "no", the token that came is
            // the held one here, and a held token is never a refused one.
            if came.is_some_and(|came| self.tokens[&came].refused) {
                return Rule::Fetch;
            }
            // The second fetch is left. 0126, point 1: "A token that runs out in between is
            // fetched once more, and only once." 0132, point 2: a request that joins late
            // "has a second chance of its own". 0142, point 3: "each request that waits goes
            // by its own first look, and has it once".
            self.second_begins(r, id);
            return Rule::Fetch;
        }

        // R7. A "no" was said to this try, and Spruit has never found this token good: it had
        // run out when it came. The request goes on with it, also if another request has
        // fetched it. 0133, point 7: "After a "no", Spruit doesn't fetch anew only because its
        // token had run out when it came", and "a newer token that another request has fetched
        // is taken over, also if that one had run out when it came". 0142, point 2: "If Spruit
        // has never found it good, it had run out when it came, and Spruit goes on with it."
        // By 0133's head ("0090 (point 5), after a "no""), this holds at the look after a
        // granted wait too, once a "no" was said.
        if t.no && !self.tokens[&id].was_good {
            return Rule::RunOut(id);
        }

        // R8. Every other token that has run out is fetched for.
        // Fresh: 0107, point 1: "If less than five minutes are left by the machine's clock, it
        // fetches a new one." 0133, point 5: a request without a good token never waits for
        // the pause. After a "no": 0133, point 7: "Spruit does fetch if a token was good and
        // has run out since", and 0142, point 1: "a token was good if Spruit has found it good
        // once", also if this request's second fetch is used up. After a granted wait: 0107,
        // point 6: "only a token that has run out counts".
        //
        // 0152, point 1: "If a token has come for a request, and the one that Spruit holds has
        // run out as the request goes on, the next fetch of this request is its second one, if
        // it still has that. It makes no difference whether Spruit had stored the token that
        // came, or whether another request has brought the held one meanwhile." Before a "no",
        // R6 has seen to that. Here it is the fetch after a "no" for a token that was good and
        // that the request's own fetch didn't bring. "If storage has refused the token that
        // came before the request looked, the fetch that follows isn't the second one ... That
        // is so after a "no" too."
        let refused = came.is_some_and(|came| self.tokens[&came].refused);
        if t.waited && !asks && !refused && t.second_left() {
            self.second_begins(r, id);
        }
        Rule::Fetch
    }

    /// The request uses its second fetch, for the held token that had run out at its first look.
    fn second_begins(&mut self, r: Request, for_token: TokenId) {
        let t = self.tickets.get_mut(&r).unwrap();
        t.second_in_look = true;
        t.second_in_try = true;
        t.second_for = Some(for_token);
    }

    /// Whether a request that looks before the strategy is asked begins or joins an early
    /// fetch for the good token `id` that is held.
    fn renews_early(&self, t: Ticket, id: TokenId) -> bool {
        let now = u128::from(self.now);

        // E1. 0107, point 1: "If less than five minutes are left by the machine's clock, it
        // fetches a new one." With five minutes or more, it doesn't.
        if self.wall() + u128::from(EARLY) <= u128::from(self.tokens[&id].end) {
            return false;
        }

        // E2. The pause. 0107, point 4: "Until then, requests use the old token without
        // asking." 0133, point 5: "After each attempt to fetch a token for storage that went
        // out, the next early one begins 30 seconds later at the earliest".
        if self.pause.is_some_and(|end| end > now) {
            return false;
        }

        // E2, before the fetch's own step. 0133, point 5: "This pause counts from the end of
        // the attempt, and if a token came, from when it came ... It begins with that moment".
        // So it holds from the credential's answer on, and not only from the step in which
        // the fetch takes that answer up and the model notes the pause. That is so for an
        // answer after the attempt's 30 seconds too: "whatever the attempt brought and
        // whatever became of that".
        let answer = self.answer_that_ends();
        if answer.is_some_and(|a| u128::from(a.at()) + u128::from(THIRTY) > now) {
            return false;
        }

        // E3. 0107, point 4: "A request that has 30 seconds or less left of its limit doesn't
        // begin or join an attempt. It uses the old token."
        if !t.fits(now + u128::from(THIRTY)) {
            return false;
        }

        // E4. 0133, point 1: "a request that comes only once a new token has come, while
        // `Ended` still runs, doesn't join that fetch if Spruit holds a good token. It uses
        // that at once". Read as: from the moment when the credential gives a token, however
        // late, until the fetch stores or drops it. "Has come" is the credential's moment, as
        // in point 5 ("from when it came"), and the way that the record turns down is to
        // "join a fetch whose token has come already".
        if matches!(answer, Some(ResultAt::Token(_)))
            || matches!(
                self.phase,
                Phase::Owed(_, After::Store(_))
                    | Phase::Ending(After::Store(_))
                    | Phase::Returned(After::Store(_), _)
            )
        {
            return false;
        }

        // E5. The fetch is in a granted wait that this request has no time for. With a good
        // token it doesn't end by that, as `granted` has it for those that wait already.
        // 0133, point 4: "At every end of a fetch that brings no token, a good token that
        // Spruit holds is used". 0107, point 3: if the strategy "asks for a wait of more than
        // zero", "the old token is used at once".
        if matches!(self.phase, Phase::Granted(end) if !t.fits(end)) {
            return false;
        }

        // Otherwise: 0107, point 1: "all requests of the hub that need one share that fetch".
        true
    }

    /// The answer with which the credential has ended the attempt, while the fetch's own step
    /// has not taken it up yet: a token, or that there is none.
    ///
    /// An answer ends the attempt, however late it comes. 0107, point 4: "An attempt gets at
    /// most 30 seconds". 0133, point 5: "the end of an attempt can be later than the end of
    /// its 30 seconds", and that is so here, since nobody has cut the attempt off. So no
    /// request joins it any more, and the pause counts from the answer.
    ///
    /// That is so too if the answer came after the 30 seconds, and no request that waits had time left when they were over.
    /// By 0133, point 5, first exception, no pause follows then, once the fetch has seen it. Until that late step, a pause
    /// is added, and 0129, point 1, allows it. The product does it so.
    fn answer_that_ends(&self) -> Option<ResultAt> {
        if !matches!(self.phase, Phase::Trying(_)) {
            return None;
        }
        self.result
            .filter(|a| matches!(a, ResultAt::Token(_) | ResultAt::None(_)))
    }

    /// The request takes what was sent to it: the rule, at this later moment.
    fn takes(&mut self, r: Request, at: At, s: &mut Step) {
        match self.rule(r, at) {
            Rule::Good(id) | Rule::RunOut(id) => self.emit(r, Answer::Takes(id), s),
            Rule::Fetch => self.enter(r),
        }
    }

    /// The request comes to wait. False if its limit is over: then it is told so.
    fn arrives(&mut self, r: Request) -> bool {
        let t = self.tickets[&r];
        assert!(self.waiting.insert(r));
        self.tickets.get_mut(&r).unwrap().joined = self.now;

        if t.over(self.now) {
            self.send_one(r, Mail::Final(Answer::TimeIsUp));
            return false;
        }
        true
    }

    /// The request looks, and begins or joins a fetch if the rule says so.
    fn enter(&mut self, r: Request) {
        if !self.arrives(r) {
            return;
        }

        let rule = self.rule(r, At::Asks);
        match rule {
            Rule::Good(id) => {
                self.tickets.get_mut(&r).unwrap().waited = false;
                self.send_one(r, Mail::New(id));
            }
            Rule::RunOut(id) => {
                self.tickets.get_mut(&r).unwrap().waited = false;
                self.send_one(r, Mail::Keep(id));
            }
            Rule::Fetch => self.joins(r),
        }
    }

    /// The request begins a fetch, or joins the one that is there.
    fn joins(&mut self, r: Request) {
        let t = self.tickets[&r];
        self.tickets.get_mut(&r).unwrap().waited = true;

        match self.phase {
            Phase::Idle => self.start(),
            // For a request that joins, "what counts is the rest of the wait" (0093,
            // point 1). A wait above zero is one of an ordinary fetch (0144, point 1,
            // third item).
            Phase::Granted(end) if !t.fits(end) => {
                self.send_one(r, Mail::TooLong);
            }
            _ => {}
        }
    }

    fn ask(&mut self, r: Request, need: Need, limit: Option<u64>) -> bool {
        if self.dropped.contains(&r)
            || self.finished.contains(&r)
            || self.waiting.contains(&r)
            || self.mail.contains_key(&r)
        {
            return false;
        }

        if self.ready.remove(&r) {
            let t = self.tickets.get_mut(&r).unwrap();
            if t.limit != limit {
                return false;
            }
            t.need = need;
            match need {
                // Good: the look after a granted wait. Add fields to Ticket, and see `emit`, where a request takes a token.
                //
                // `keep`, the token that the request took at its last look and whether it had
                // run out then, stays as `emit` wrote it.
                Need::Fresh => {
                    // 0133, point 7: one second fetch "for each time that a request waits for
                    // a token before a try". A new try begins a new wait.
                    t.no = false;
                    t.second_in_look = false;
                    t.second_in_try = false;
                }
                Need::AfterNo => {
                    // 0133, point 7: the same wait goes on, "however long the strategy then
                    // holds that try back". So no second fetch comes back.
                    t.no = true;
                }
                Need::Good => {
                    // 0133, point 7: "The look after a granted wait has one of its own ... as
                    // long as the strategy hasn't said "no" to the try."
                    if !t.no {
                        t.second_in_look = false;
                    }
                }
            }
        } else {
            if self.tickets.contains_key(&r) {
                return false;
            }
            let (began, tries) = self.supplied.remove(&r).unwrap_or((self.now, 0));
            self.tickets.insert(
                r,
                Ticket {
                    need,
                    limit,
                    joined: self.now,
                    began,
                    tries,
                    promoted: false,
                    used_loss: false,
                    keep: None,
                    no: need == Need::AfterNo,
                    second_in_look: false,
                    second_in_try: false,
                    second_for: None,
                    waited: false,
                },
            );
        }
        self.enter(r);
        true
    }

    fn take(&mut self, r: Request, s: &mut Step) -> bool {
        let Some(m) = self.mail.remove(&r) else {
            return false;
        };
        let t = self.tickets[&r];

        // 0133.3: that no token came and none will goes before the limit,
        // if no good token is held: `Mail::NoToken` looks for that below.
        let over = t.over(self.now);
        let goes_first = matches!(m, Mail::Panic(_, true) | Mail::NoToken(_));
        if over && !goes_first {
            self.emit(r, Answer::TimeIsUp, s);
        } else {
            match m {
                Mail::Final(a) => self.emit(r, a, s),
                // 0144.1: "the token counts that Spruit holds as the request
                // goes on, and not the one that it held as the fetch ended. If
                // that token is good, the request uses it." And: "a request
                // whose limit is over ends with "time is up"". With no good
                // one, "the older rules say what the request hears".
                Mail::NoToken(why) => match self.held_good() {
                    Some(_) if over => self.emit(r, Answer::TimeIsUp, s),
                    Some(id) => self.emit(r, Answer::Takes(id), s),
                    None => self.emit(r, Answer::NoToken(why), s),
                },
                // 0144.1, third item: "Spruit looks at the token that it holds
                // just before that request would end, whether the fetch goes
                // on for others or not. If that token is good, the request
                // uses it. If not, the request ends with "time is up"." The
                // limit is not over here: "If its limit itself is over by
                // then, it ends with "time is up" also beside a good token."
                Mail::TooLong => match self.held_good() {
                    Some(id) => self.emit(r, Answer::Takes(id), s),
                    None => self.emit(r, Answer::TimeIsUp, s),
                },
                // 0144.1: after a fetch "that was still an early one when it
                // ended without a new token, the request looks for a token
                // anew, like every other", if the old one is no longer good.
                Mail::Look => {
                    if let Some(id) = self.held_good() {
                        self.emit(r, Answer::Takes(id), s);
                    } else {
                        self.enter(r);
                    }
                }
                Mail::Again => self.enter(r),
                Mail::Keep(id) | Mail::New(id) => self.takes(r, At::Takes(id), s),
                Mail::Kept => self.takes(r, At::TakesKept, s),
                // 0144.1, for both: the token that is held as the request goes
                // on. With no good one, 0132.3 holds after a loss, and 0132.6
                // within 0133.3 after a mistake.
                Mail::Lost => {
                    if let Some(id) = self.held_good() {
                        self.emit(r, Answer::Takes(id), s);
                    } else if t.used_loss {
                        self.emit(r, Answer::NoToken(WhyNone::FetchWasLost), s);
                    } else {
                        // 0132.3: "each of them fetches anew, once each time
                        // that it waits for a token: it joins a new fetch, or
                        // begins one". So no look decides here whether it
                        // fetches.
                        self.tickets.get_mut(&r).unwrap().used_loss = true;
                        if self.arrives(r) {
                            self.joins(r);
                        }
                    }
                }
                Mail::Fault(n) => {
                    if let Some(id) = self.held_good() {
                        self.emit(r, Answer::Takes(id), s);
                    } else {
                        self.unclaimed.remove(&NoticeKey::Fault(n));
                        self.emit(r, Answer::SpruitIsAtFault, s);
                    }
                }
                Mail::Panic(n, _) => {
                    let a = if self.unclaimed.remove(&NoticeKey::Panic(n)) {
                        Answer::StrategyPanicked
                    } else {
                        Answer::NoToken(WhyNone::Failed)
                    };
                    self.emit(r, a, s);
                }
            }
        }

        if let Some(key) = m.notice() {
            self.finish_notice(key);
        }
        true
    }

    /// The request's try goes out (0146, points 1 to 3).
    ///
    /// It goes out with the last token that Spruit has stored, whatever the request's last
    /// look was about: "As the try goes out, it takes the last token that it has stored, even
    /// if that one is marked as refused." Nothing is fetched here: "After the last such look,
    /// Spruit fetches nothing more for this try."
    ///
    /// The one look as the try goes out notes this:
    /// - whether the token is good at this moment, that is, whether it has not run out by
    ///   the machine's clock and storage has not refused it. `Step::sent` gives that. It is
    ///   the look that 0133, point 8, means, and what a 401 then does to the request is left
    ///   to another test;
    /// - if the token is good, that Spruit has found it good (0146, point 2; 0142, point 1);
    /// - if it has run out and is the old token of an early fetch, that a look has found it
    ///   so, and the fetch is an ordinary one from now on (0144, point 2). `good` notes this
    ///   and the line before;
    /// - that this token has gone out, so that storage can refuse it.
    ///
    /// The request stays as it was after `Takes`: it can ask again, and with `Need::Fresh`
    /// that begins a new try, for which nothing of the old one counts.
    fn goes_out(&mut self, r: Request, s: &mut Step) -> bool {
        if !self.ready.contains(&r) {
            return false;
        }
        let Some(id) = self.stored else {
            return false;
        };
        let good = self.good(id);
        self.handed_out.insert(id);
        s.sent.push((r, id, good));
        true
    }

    fn drop_request(&mut self, r: Request, s: &mut Step) -> bool {
        if self.dropped.contains(&r) || !self.tickets.contains_key(&r) {
            return false;
        }

        self.dropped.insert(r);
        self.ready.remove(&r);
        self.waiting.remove(&r);
        if let Some(m) = self.mail.remove(&r) {
            if let Some(key) = m.notice() {
                self.finish_notice(key);
            }
        }
        self.empty(s);
        true
    }

    fn limit(&mut self, r: Request, s: &mut Step) -> bool {
        if !self.tickets.get(&r).is_some_and(|t| t.over(self.now)) {
            return false;
        }

        if self.waiting.remove(&r) {
            self.emit(r, Answer::TimeIsUp, s);
            self.empty(s);
            true
        } else if self.mail.contains_key(&r) {
            self.take(r, s)
        } else {
            false
        }
    }

    fn expire_places(&mut self) {
        let expired: Vec<_> = self
            .waiting
            .iter()
            .copied()
            .filter(|r| self.tickets[r].over(self.now))
            .collect();
        for r in expired {
            self.send_one(r, Mail::Final(Answer::TimeIsUp));
        }
    }

    fn live(&self) -> bool {
        self.waiting.iter().any(|r| !self.tickets[r].over(self.now))
    }

    fn forget_fetch(&mut self) {
        self.phase = Phase::Idle;
        self.old = None;
        self.seen_bad = false;
        self.no_cut = false;
        self.result = None;
    }

    fn owe_tail(&mut self, o: Outcome) {
        let c = self.last_question;
        self.tails.insert(self.number, Tail::Owed(o, c));
        self.forget_fetch();
    }

    fn settled(&mut self, m: Mail, o: Outcome) {
        self.send_all(m);
        self.owe_tail(o);
    }

    fn unsettled(&mut self, o: Outcome, after: After) {
        self.phase = Phase::Owed(o, after);
    }

    fn run_tail(&mut self, n: Fetch, s: &mut Step) -> bool {
        let Some(Tail::Owed(o, c)) = self.tails.get(&n).copied() else {
            return false;
        };
        self.report(o, c, s);
        self.tails.insert(n, Tail::Ending);
        true
    }

    // What was known before a loss or a mistake interrupted the run.
    // An answer that came after the 30 seconds counts if the attempt
    // goes on as an ordinary one, and is dropped if the attempt is cut
    // off (0152.3). The model asks that of the clock as it is at the
    // loss, as the fetch's own step would have: `would_be_cut_off`.
    fn known(&self, mark: u128) -> Outcome {
        let Some(a) = self.result else {
            return Outcome::Abandoned;
        };
        if u128::from(a.at()) > mark && self.would_be_cut_off() {
            if self.waiting.iter().any(|r| self.tickets[r].entitled(mark)) {
                Outcome::Failed
            } else {
                Outcome::Abandoned
            }
        } else {
            a.outcome()
        }
    }

    fn detach(&mut self, lost: bool, empty: bool, s: &mut Step) {
        let n = self.number;
        let c = self.last_question;
        let tail = match self.phase {
            Phase::Idle | Phase::Start | Phase::Holding(_) | Phase::Returned(_, _) => None,
            Phase::Before => Some(Tail::Before(c)),
            Phase::Granted(_) | Phase::Send => Some(Tail::Owed(Outcome::Abandoned, c)),
            Phase::May => Some(Tail::May(c)),
            Phase::Trying(mark) => {
                let outcome = if empty {
                    // S2 won before the result was acted on.
                    Outcome::Abandoned
                } else {
                    self.known(mark)
                };
                if self.result.is_none() && !lost {
                    self.stop(s);
                }
                if empty && matches!(self.result, Some(ResultAt::Fault(_))) {
                    self.notices.unreported_spruit_faults += 1;
                }
                Some(Tail::Owed(outcome, c))
            }
            Phase::Owed(o, _) => Some(Tail::Owed(o, c)),
            Phase::Ending(_) => Some(Tail::Ending),
        };

        if let Some(tail) = tail {
            self.tails.insert(n, tail);
        }
        self.forget_fetch();
    }

    fn empty(&mut self, s: &mut Step) {
        if self.waiting.is_empty() && self.fetch_is_there() {
            self.detach(false, true, s);
        }
    }

    fn lost_or_fault(&mut self, lost: bool, s: &mut Step) {
        let n = self.number;
        // 0132.3, 0132.4 and 0132.6 ask whether a good token is
        // available. 0144.1: each request asks that of the token that
        // is held as it goes on, so nothing is carried from here.
        self.pause_from(self.now);

        // 0133.3: the last try that was allowed has failed, and that is
        // known already. It goes before a mistake of Spruit's own: "those
        // who wait hear how the try failed".
        //
        // It does not go before the end of the runtime. 0132.3 holds as
        // it stands there: each request in another runtime uses a good
        // token that is held, and otherwise fetches anew, once each time
        // that it waits. The strategy still hears the outcome of the try,
        // since that was known (0132.4): `detach` sees to that.
        let has_failed = matches!(self.phase, Phase::Trying(_))
            && matches!(self.result, Some(ResultAt::None(_)));
        if has_failed && !self.ever && !lost {
            self.notices.unreported_spruit_faults += 1;
            self.detach(false, false, s);
            self.send_all(Mail::NoToken(WhyNone::Failed));
            return;
        }

        // Establish the answer and its cause for the affected fetch.
        // A later success cannot remove an already settled fault.
        if lost {
            self.detach(true, false, s);
            self.send_all(Mail::Lost);
        } else {
            let key = NoticeKey::Fault(n);
            self.unclaimed.insert(key);
            self.detach(false, false, s);
            self.send_all(Mail::Fault(n));
            self.finish_notice(key);
        }
    }

    fn panic_answers(&mut self) {
        let n = self.number;
        let key = NoticeKey::Panic(n);
        self.unclaimed.insert(key);
        let all_over = !self.live();
        let rs: Vec<_> = self.waiting.iter().copied().collect();

        for r in rs {
            let t = self.tickets[&r];
            let during = t
                .limit
                .is_some_and(|end| self.called < end && end <= self.now);
            let m = if !t.over(self.now) {
                Mail::Panic(n, false)
            } else if all_over && during {
                // The permitted delayed-call history of 0129.1.
                Mail::Panic(n, true)
            } else {
                Mail::Final(Answer::TimeIsUp)
            };
            self.send_one(r, m);
        }
        self.finish_notice(key);
    }

    fn granted(&mut self, delay: u64) {
        let end = u128::from(self.now) + u128::from(delay);
        if self.early() && delay > 0 {
            self.settled(Mail::Look, Outcome::Abandoned);
            return;
        }

        let rs: Vec<_> = self
            .waiting
            .iter()
            .copied()
            .filter(|r| !self.tickets[r].fits(end))
            .collect();
        // 0144.1, third item: the fetch is an ordinary one here, or the
        // wait is zero and these limits are over. The token that is held
        // at the grant doesn't count: each of them looks as it goes on.
        // One that was good at the grant and has gone bad by then gives
        // "time is up", and the request doesn't look for a token anew.
        for r in rs {
            self.send_one(r, Mail::TooLong);
        }

        if self.waiting.is_empty() {
            self.owe_tail(Outcome::Abandoned);
        } else {
            self.phase = Phase::Granted(end);
        }
    }

    fn refusal(&mut self) {
        // 0144.1: the token that is held as each request goes on counts,
        // "and not the one that it held as the fetch ended". After a
        // fetch that is still an early one, the request then looks for a
        // token anew if the old one is no longer good. After any other,
        // it ends with "no token" if no good one is held.
        //
        // So this step is no look for a request any more (0142.1): it
        // decides for none of them by the held token. `early` asks only
        // whether an old token that was good as the fetch began still
        // is. Without such a one, nothing is looked at here.
        let m = if self.early() {
            Mail::Look
        } else {
            let why = if self.failures == 0 {
                WhyNone::Refused
            } else {
                WhyNone::GaveUp
            };
            Mail::NoToken(why)
        };
        self.send_all(m);
        self.forget_fetch();
    }

    fn may_result(&mut self, yes: bool) {
        if yes {
            self.phase = Phase::Send;
        } else if self.early() {
            self.settled(Mail::Look, Outcome::Abandoned);
        } else if !self.live() {
            self.settled(Mail::Final(Answer::TimeIsUp), Outcome::Abandoned);
        } else {
            self.unsettled(Outcome::Abandoned, After::Hold);
        }
    }

    fn register(&mut self, id: TokenId, end: u64) -> Option<Gift> {
        if self.tokens.contains_key(&id) {
            return None;
        }
        self.tokens.insert(
            id,
            Token {
                end,
                was_good: false,
                refused: false,
            },
        );
        Some(Gift {
            id,
            given: self.now,
        })
    }

    fn result_counts(&mut self, a: ResultAt, s: &mut Step) {
        match a {
            ResultAt::Token(g) => {
                // 0133.5: whatever it brought. The pause is visible now,
                // even while Ended is running.
                self.pause_from(g.given);
                self.unsettled(Outcome::Answered, After::Store(g));
            }
            ResultAt::None(answered) => {
                // From the try's own end, and not from the look (0107.4).
                self.pause_from(answered);
                if self.early() {
                    self.settled(Mail::Look, Outcome::Failed);
                } else if !self.ever {
                    // 0144.1: a failure for good. Each request looks at the
                    // held token as it goes on.
                    self.settled(Mail::NoToken(WhyNone::Failed), Outcome::Failed);
                } else if !self.live() {
                    self.settled(Mail::Final(Answer::TimeIsUp), Outcome::Failed);
                } else {
                    self.unsettled(Outcome::Failed, After::Retry);
                }
            }
            ResultAt::Lost(_) => self.lost_or_fault(true, s),
            ResultAt::Fault(_) => self.lost_or_fault(false, s),
        }
    }

    fn look(&mut self, mark: u128, s: &mut Step) -> bool {
        // A published answer at the mark counts.
        if let Some(a) = self.result {
            if u128::from(a.at()) <= mark {
                self.result_counts(a, s);
                return true;
            }
        }

        // 0152.3: Spruit notices that the 30 seconds of an early attempt
        // are over, and looks whether the old token has run out or was
        // refused, before it cuts the attempt off. If it is still good,
        // the attempt is cut off. If nobody waits any more, it is over
        // too. In both cases 0126.7 and 0133.5 say as before what the
        // strategy hears, and whether a pause follows. Otherwise the
        // attempt goes on as an ordinary one, whenever the token ran out.
        let notices = u128::from(self.now) >= mark && !self.no_cut;
        if notices && (self.early() || !self.live()) {
            let entitled = self.waiting.iter().any(|r| self.tickets[r].entitled(mark));

            // A late internal failure still has to be noticed.
            if matches!(self.result, Some(ResultAt::Fault(_))) {
                self.notices.unreported_spruit_faults += 1;
            }

            if self.result.is_none() {
                self.stop(s);
            } else {
                // The attempt was cut off. The task has already
                // handed over its late answer.
                s.calls.push(Call::StopCredential);
            }

            if entitled {
                self.pause_from(self.now);
                self.settled(Mail::Look, Outcome::Failed);
            } else {
                let rs: Vec<_> = self.waiting.iter().copied().collect();
                for r in rs {
                    let m = if u128::from(self.tickets[&r].joined) < mark {
                        Mail::Final(Answer::TimeIsUp)
                    } else {
                        Mail::Again
                    };
                    self.send_one(r, m);
                }
                self.owe_tail(Outcome::Abandoned);
            }
            return true;
        }

        if notices {
            self.no_cut = true;
        }

        // 0152.3: "If the attempt goes on, a token that came after them
        // counts too."
        if let Some(a) = self.result {
            self.result_counts(a, s);
            return true;
        }

        if !self.live() {
            self.stop(s);
            self.settled(Mail::Final(Answer::TimeIsUp), Outcome::Abandoned);
            return true;
        }

        // A real observation counts for this fetch only.
        self.held_seen();
        false
    }

    fn store(&mut self, g: Gift) {
        // 0126.2 uses the present clock even for a needed fetch.
        // 0133.9: a good one stays unless the new one ends later.
        let end = self.tokens[&g.id].end;
        // The fetch's own look at the held one: it isn't found good by it.
        let held = self.held_seen();
        if held.is_some_and(|held| end <= self.tokens[&held].end) {
            // 0144.3: the fetch was a fetch of each request that waited
            // all the same, also its second one. So each of them takes
            // this end as a first look since it waited, and doesn't look
            // anew.
            self.send_all(Mail::Kept);
        } else {
            if held.is_some() {
                // 0142.1: found good "when it stored the token in place
                // of a good one", if it is good at this moment (0126.2).
                // A token that isn't stored is not found good.
                self.good(g.id);
            }
            // An expired delivery is still held. A recipient decides
            // whether it needs the other fetch of 0124.4.
            self.held_id = Some(g.id);
            self.stored = Some(g.id);
            self.send_all(Mail::New(g.id));
        }
        self.forget_fetch();
    }

    fn run(&mut self, s: &mut Step) -> bool {
        match self.phase {
            Phase::Idle | Phase::Before | Phase::May | Phase::Ending(_) => false,
            Phase::Start => {
                self.expire_places();
                if self.waiting.is_empty() {
                    self.forget_fetch();
                } else {
                    self.phase = Phase::Before;
                    self.question(Call::WaitBefore, s);
                }
                true
            }
            Phase::Granted(end) => {
                self.expire_places();
                if self.waiting.is_empty() {
                    self.owe_tail(Outcome::Abandoned);
                    return true;
                }
                if u128::from(self.now) < end {
                    return false;
                }
                self.phase = Phase::May;
                self.question(Call::MaySend, s);
                true
            }
            Phase::Send => {
                // The last look after MaySend and before sending.
                self.expire_places();
                if self.waiting.is_empty() {
                    self.owe_tail(Outcome::Abandoned);
                } else {
                    self.held_seen();
                    self.result = None;
                    // Only an attempt of a fetch that is still an early
                    // one has 30 seconds.
                    self.no_cut = self.old.is_none() || self.seen_bad;
                    self.phase = Phase::Trying(u128::from(self.now) + u128::from(THIRTY));
                    s.calls.push(Call::Credential);
                }
                true
            }
            Phase::Trying(mark) => self.look(mark, s),
            Phase::Owed(outcome, after) => {
                self.called = self.now;
                self.report(outcome, self.last_question, s);
                self.phase = Phase::Ending(after);
                true
            }
            Phase::Returned(after, returned) => {
                match after {
                    After::Store(g) => self.store(g),
                    After::Retry => {
                        self.failures += 1;
                        self.phase = Phase::Start;
                    }
                    After::Hold => {
                        self.phase = Phase::Holding(u128::from(returned) + u128::from(HOLD));
                    }
                }
                true
            }
            Phase::Holding(end) => {
                self.expire_places();
                if self.waiting.is_empty() {
                    self.forget_fetch();
                    return true;
                }
                if u128::from(self.now) < end {
                    return false;
                }
                self.phase = Phase::Start;
                true
            }
        }
    }

    fn old_return(&mut self, n: Fetch, e: Event, s: &mut Step) -> bool {
        if e == Event::Run {
            return self.run_tail(n, s);
        }

        if self.stopped.contains(&n) {
            match e {
                Event::TokenComes { id, runs_out_at } => {
                    if self.register(id, runs_out_at).is_none() {
                        return false;
                    }
                    self.stopped.remove(&n);
                    return true;
                }
                Event::NoTokenComes | Event::CredentialPanics | Event::CredentialIsLost => {
                    self.stopped.remove(&n);
                    return true;
                }
                Event::CredentialTaskFails => {
                    self.stopped.remove(&n);
                    self.notices.unreported_spruit_faults += 1;
                    return true;
                }
                _ => {}
            }
        }

        let Some(tail) = self.tails.get(&n).copied() else {
            return false;
        };

        match (tail, e) {
            (Tail::Before(c), Event::WaitIsGranted(_)) => {
                self.tails.insert(n, Tail::Owed(Outcome::Abandoned, c));
            }
            (Tail::Before(_), Event::RefusesOrGivesUp) => {
                self.tails.remove(&n);
            }
            (Tail::Before(_), Event::WaitBeforePanics) => {
                self.tails.remove(&n);
                self.notices.unreported_strategy_failures += 1;
            }
            (Tail::May(c), Event::MaySend(_) | Event::MaySendPanics) => {
                if e == Event::MaySendPanics {
                    self.notices.unreported_strategy_failures += 1;
                }
                self.tails.insert(n, Tail::Owed(Outcome::Abandoned, c));
            }
            (Tail::Ending, Event::EndedReturns | Event::EndedPanics) => {
                self.tails.remove(&n);
                if e == Event::EndedPanics {
                    self.notices.unreported_strategy_failures += 1;
                }
            }
            // An already settled answer cannot be replaced by a loss
            // during cleanup. A still-owed call remains owed.
            (Tail::Owed(_, _), Event::FetchIsLost | Event::SpruitFails) => {
                if e == Event::SpruitFails {
                    self.notices.unreported_spruit_faults += 1;
                }
                self.run_tail(n, s);
            }
            _ => return false,
        }
        true
    }

    fn active_accepts(&self, e: Event) -> bool {
        match e {
            Event::WaitIsGranted(_) | Event::RefusesOrGivesUp | Event::WaitBeforePanics => {
                matches!(self.phase, Phase::Before)
            }
            Event::MaySend(_) | Event::MaySendPanics => {
                matches!(self.phase, Phase::May)
            }
            Event::EndedReturns | Event::EndedPanics => {
                matches!(self.phase, Phase::Ending(_))
            }
            Event::TokenComes { .. }
            | Event::NoTokenComes
            | Event::CredentialPanics
            | Event::CredentialIsLost
            | Event::CredentialTaskFails => {
                matches!(self.phase, Phase::Trying(_)) && self.result.is_none()
            }
            Event::FetchIsLost | Event::SpruitFails => self.fetch_is_there(),
            Event::Run => self.fetch_is_there(),
            _ => false,
        }
    }

    fn active_event(&mut self, e: Event, s: &mut Step) -> bool {
        if !self.active_accepts(e) {
            return false;
        }

        match e {
            Event::Run => {
                // A look can find that nothing is ready yet.
                if matches!(
                    self.phase,
                    Phase::Trying(_) | Phase::Granted(_) | Phase::Holding(_)
                ) {
                    self.run(s);
                    return true;
                }
                return self.run(s);
            }
            Event::WaitIsGranted(delay) => self.granted(delay),
            Event::RefusesOrGivesUp => self.refusal(),
            Event::WaitBeforePanics => {
                self.panic_answers();
                self.forget_fetch();
            }
            Event::MaySend(yes) => self.may_result(yes),
            Event::MaySendPanics => {
                self.panic_answers();
                self.owe_tail(Outcome::Abandoned);
            }
            Event::TokenComes { id, runs_out_at } => {
                let Some(g) = self.register(id, runs_out_at) else {
                    return false;
                };
                // 0133.6: from the receipt on, since somebody waits: a
                // fetch for nobody isn't there any more.
                self.ever = true;
                self.result = Some(ResultAt::Token(g));
            }
            Event::NoTokenComes | Event::CredentialPanics => {
                self.result = Some(ResultAt::None(self.now));
            }
            Event::CredentialIsLost => {
                self.result = Some(ResultAt::Lost(self.now));
            }
            Event::CredentialTaskFails => {
                self.result = Some(ResultAt::Fault(self.now));
            }
            Event::EndedReturns => {
                let Phase::Ending(after) = self.phase else {
                    return false;
                };
                self.phase = Phase::Returned(after, self.now);
            }
            Event::EndedPanics => {
                self.panic_answers();
                self.forget_fetch();
            }
            Event::FetchIsLost | Event::SpruitFails => {
                // This event means an actual termination of the run.
                // A request to shut down a runtime while synchronous
                // user code is still executing is not such an event.
                self.lost_or_fault(e == Event::FetchIsLost, s);
            }
            _ => return false,
        }
        true
    }

    fn dispatch(&mut self, target: Option<Fetch>, e: Event, s: &mut Step) -> bool {
        if let Some(n) = target {
            if self.fetch_is_there() && n == self.number {
                return self.active_event(e, s);
            }
            return self.old_return(n, e, s);
        }

        if self.active_accepts(e) {
            return self.active_event(e, s);
        }

        // A bare return is convenient only when its owner is unique.
        let candidates: BTreeSet<_> = self
            .tails
            .keys()
            .copied()
            .chain(self.stopped.iter().copied())
            .collect();
        let mut owner = None;
        for n in candidates {
            let mut copy = self.clone();
            if copy.old_return(n, e, &mut Step::default()) {
                if owner.is_some() {
                    return false;
                }
                owner = Some(n);
            }
        }
        owner.is_some_and(|n| self.old_return(n, e, s))
    }

    fn eager(&mut self, s: &mut Step) {
        loop {
            // A decided answer is available before cleanup.
            // In this eager schedule the cleanup calls are recorded
            // before another fetch's strategy is asked.
            let tails: Vec<_> = self
                .tails
                .iter()
                .filter_map(|(&n, t)| matches!(t, Tail::Owed(_, _)).then_some(n))
                .collect();
            for n in tails {
                self.run_tail(n, s);
            }

            if let Some(r) = self.mail.keys().next().copied() {
                self.take(r, s);
                continue;
            }

            // In a try the late-look rule precedes the automatic
            // handling of limits at this supplied observation.
            if self.run(s) {
                continue;
            }

            let expired = self
                .waiting
                .iter()
                .copied()
                .find(|r| self.tickets[r].over(self.now));
            if let Some(r) = expired {
                self.limit(r, s);
                continue;
            }

            if !self.mail.is_empty() {
                continue;
            }
            break;
        }
    }

    fn apply(&mut self, at: u64, target: Option<Fetch>, e: Event) -> Option<Step> {
        if at < self.now {
            return None;
        }
        self.now = at;
        self.contexts.clear();
        self.errors.clear();
        if self.pause.is_some_and(|end| end <= u128::from(at)) {
            self.pause = None;
        }
        let mut s = Step::default();

        let ok = match e {
            Event::Asks {
                request,
                need,
                limit,
            } if target.is_none() => self.ask(request, need, limit),
            Event::RequestInfo {
                request,
                began,
                tries,
            } if target.is_none() && began <= at => {
                if self.finished.contains(&request) || self.dropped.contains(&request) {
                    false
                } else {
                    if let Some(t) = self.tickets.get_mut(&request) {
                        t.began = began;
                        t.tries = tries;
                    } else {
                        self.supplied.insert(request, (began, tries));
                    }
                    true
                }
            }
            Event::BecomesNeeded { request, limit } if target.is_none() => {
                let t = self.tickets.get_mut(&request)?;
                if t.promoted
                    || t.over(at)
                    || self.finished.contains(&request)
                    || self.dropped.contains(&request)
                    || limit.is_some_and(|end| end <= at)
                    || t.limit.is_none()
                    || limit.is_some_and(|end| end < t.limit.unwrap())
                {
                    false
                } else {
                    t.promoted = true;
                    t.limit = limit;
                    true
                }
            }
            Event::IsDropped(r) if target.is_none() => self.drop_request(r, &mut s),
            Event::GoesOut(r) if target.is_none() => self.goes_out(r, &mut s),
            Event::IsRefused(id) if target.is_none() => {
                if !self.handed_out.contains(&id) {
                    false
                } else {
                    self.tokens.get_mut(&id)?.refused = true;
                    if self.held_id == Some(id) {
                        self.good(id);
                        self.held_id = None;
                    }
                    true
                }
            }
            Event::MachineClock(value) if target.is_none() => {
                self.clock = Some((at, value));
                true
            }
            Event::ObserveHeld if target.is_none() => {
                self.held_good();
                true
            }
            Event::TimeGoesOn if target.is_none() => true,
            Event::Limit(r) if target.is_none() => self.limit(r, &mut s),
            Event::Take(r) if target.is_none() => self.take(r, &mut s),
            Event::AcceptPanic(r) if target.is_none() => {
                let t = *self.tickets.get(&r)?;
                match self.mail.get(&r).copied() {
                    Some(Mail::Panic(n, keep)) if keep || !t.over(at) => {
                        self.mail.insert(r, Mail::Panic(n, true));
                        true
                    }
                    _ => false,
                }
            }
            _ => self.dispatch(target, e, &mut s),
        };
        if !ok {
            return None;
        }

        if !self.manual {
            self.eager(&mut s);
        }
        Some(s)
    }
}
