//! The way in for the project's own trial runs against a real hub, until there is a public reader.
//!
//! Beside the crate's own tests, only a build with `--cfg spruit_first_read` has this. It can change or go at any time.
//!
//! At a jump in the hub's numbers, it asks the hub over HTTPS what that means, with a token of its own.

use std::fmt;
use std::io;
use std::num::NonZeroUsize;
use std::pin::{Pin, pin};
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::task::{Context, Poll};
use std::time::Duration;

use azure_core::credentials::TokenCredential;
use tokio::io::{AsyncRead, AsyncWrite, ReadBuf};

use super::connect::Connector;
use super::hub::{Ending, HubPartition, Place, Room};
use super::hub_names::HubNames;
use super::hub_question::{HubQuestion, NoRange};
use super::hub_receiver::{Dial, RealPartition, RealReceiver, TlsDial};
use super::hub_tokens::HubTokens;
use super::hub_tries::{HubAccess, USUAL_LIMIT};
use super::live_read::{LiveRead, LiveReadError, Trouble};
use super::progress::Progress;
use super::question_over_https::{QuestionClient, QuestionOverHttps, Way};
use super::reader::LiveError;
use super::silence::SilenceTime;
use super::steps::LiveStart;
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::date_clock::since_1970;
use crate::event::EventHubsEvent;
use crate::event::position::EventPosition;
use crate::event::time;
use crate::names::format::DEFAULT;
use crate::partition::Item;
use crate::partition::behind_the_files::WaitTimes;
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError, JoinedTimes, Origin};
use crate::partition::memory_read::MemoryRead;
use crate::partition::resume::{Reference, Side};
use crate::question::PartitionRange;
use crate::retry::backoff::Backoff;
use crate::retry::programs_own::Shared;
use crate::storage::first_read::{FirstReadError, FirstReadSource, files_of, kind_of, storage_of};
use crate::storage::partition_files::{FilesInStorage, TheseFiles};
use crate::storage::token_keeper::TokenKeeper;

/// So many messages and bytes wait at most. They are this trial's own.
const ROOM: Room = Room {
    messages: NonZeroUsize::new(300).expect("it is more than 0"),
    bytes: 64 * 1024 * 1024,
};
/// So long the hub has to give the first event in a read that joins it to files, and to give the last event again after a break.
const ANSWER_TIME: Duration = Duration::from_secs(10);

/// The specification leaves the value open.
const CHECK_INTERVAL: Duration = Duration::from_millis(11_500);

/// So is this one. Each listing goes over the whole container.
const LISTING_INTERVAL: Duration = Duration::from_secs(10);

/// And this one. It leaves room for the longest window that Capture can have, a quarter of an hour, and for the file behind it (decision 0067).
const SILENCE_OF_THE_FILES: Duration = Duration::from_secs(1_200);

/// Which partition of which hub to read.
#[derive(Clone, Copy)]
pub struct FirstHubSource<'s> {
    /// The namespace's host name.
    pub host: &'s str,
    /// The name of the hub.
    pub hub: &'s str,
    /// The name of the consumer group.
    pub consumer_group: &'s str,
    /// The id of the partition.
    pub partition: &'s str,
}

/// Without the settings: one can hold a secret by mistake, and none is checked yet.
impl fmt::Debug for FirstHubSource<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("FirstHubSource").finish_non_exhaustive()
    }
}

/// Where a read of the hub alone begins.
#[derive(Clone, Copy)]
pub enum FirstHubStart<'s> {
    /// With the oldest event that the hub holds.
    Earliest,
    /// Behind this event. The hub is asked for the event itself, and what it gives has to be this one.
    Behind {
        /// Its number.
        sequence_number: i64,
        /// Its time, in whole milliseconds since 1970.
        enqueued_time: i64,
        /// Its offset.
        offset: &'s str,
    },
}

/// Without the offset, which can be any text.
impl fmt::Debug for FirstHubStart<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Earliest => f.write_str("Earliest"),
            Self::Behind {
                sequence_number, ..
            } => write!(f, "Behind({sequence_number})"),
        }
    }
}

impl TryFrom<FirstHubStart<'_>> for LiveStart {
    type Error = FirstHubEnd;

    fn try_from(start: FirstHubStart<'_>) -> Result<Self, FirstHubEnd> {
        match start {
            FirstHubStart::Earliest => Ok(Self::Earliest),
            FirstHubStart::Behind {
                sequence_number,
                enqueued_time,
                offset,
            } => {
                if !time::in_range(enqueued_time) {
                    return Err(FirstHubEnd::of("start: no time"));
                }
                Ok(Self::Event {
                    event: Reference {
                        position: EventPosition {
                            sequence_number,
                            enqueued_time: Timestamp::new(enqueued_time),
                        },
                        offset: offset.to_owned(),
                    },
                    side: Side::After {
                        merge_time: Some(enqueued_time),
                    },
                })
            }
        }
    }
}

/// What the read gives, in its order.
pub enum FirstHubItem<'i> {
    /// An event.
    Event {
        /// The event with its body and properties.
        event: EventHubsEvent<'i>,
        /// Its offset, which the event doesn't show.
        offset: &'i str,
        /// Whether it came from the hub, and not from a file.
        is_live: bool,
    },
    /// Events may be missing here.
    Gap {
        /// The word that the specification has for the reason.
        reason: &'static str,
        /// The number of the last event before the break, if one is known.
        last_known: Option<i64>,
        /// The number of the first event after it, if one is known.
        next_found: Option<i64>,
    },
    /// The read goes on from the files to the hub. There is no other change of that kind yet.
    ModeChange {
        /// The word that the specification has for the reason.
        reason: &'static str,
        /// The number of the event by which the two were joined.
        reference: i64,
    },
}

/// Without the offset, which is the event's contents (see the event's own).
impl fmt::Debug for FirstHubItem<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Event { event, is_live, .. } => f
                .debug_struct("Event")
                .field("event", event)
                .field("is_live", is_live)
                .finish_non_exhaustive(),
            Self::Gap { reason, .. } => f.debug_tuple("Gap").field(reason).finish(),
            Self::ModeChange { reason, reference } => f
                .debug_tuple("ModeChange")
                .field(reason)
                .field(reference)
                .finish(),
        }
    }
}

/// What the read has met.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct FirstHubOutcome {
    /// Events that came out of files.
    pub events_of_files: u64,
    /// Events that came out of the hub.
    pub events_of_the_hub: u64,
    /// Gap items that came out.
    pub gaps: u64,
    /// Files of the partition in the list.
    pub files: usize,
    /// Connections to the hub that opened. Each has one receiver at most.
    pub connections: u64,
    /// The number of the last event that came out.
    pub last_sequence_number: Option<i64>,
    /// Why the read ended. `None` if the program has stopped it before it heard of an ending.
    pub end: Option<FirstHubEnd>,
}

/// Why the read ended by itself. It has no text of a server's or of a library's, and no name.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FirstHubEnd {
    /// What kind of ending it is, in Spruit's own words.
    pub kind: String,
    /// How far the way to the hub had got, if the ending is one of a receiver.
    pub step: Option<String>,
    /// The condition that the hub named, if it named one: in the hub's words if Spruit knows it, or else that it doesn't.
    pub condition: Option<String>,
    /// How often Spruit tried to open the hub, and for how long, if it ended because there was no other try.
    pub tries: Option<(u64, Duration)>,
}

impl FirstHubEnd {
    fn of(kind: impl Into<String>) -> Self {
        Self {
            kind: kind.into(),
            step: None,
            condition: None,
            tries: None,
        }
    }

    /// With what has failed last.
    fn of_the_tries(word: &str, trouble: Option<Trouble>) -> Self {
        match trouble {
            Some(Trouble::Ended(ending)) => Self::of_a_receiver(word, ending),
            Some(Trouble::NothingCame | Trouble::NotOpenYet) | None => Self::of(word),
        }
    }

    fn of_a_receiver(word: &str, ending: Ending) -> Self {
        Self {
            kind: format!("{word}: {:?}", ending.kind),
            step: Some(format!("{:?}", ending.step)),
            condition: ending.condition.map(|condition| condition.to_string()),
            tries: None,
        }
    }
}

impl From<FirstReadError> for FirstHubEnd {
    fn from(error: FirstReadError) -> Self {
        let status = error.status.map(|status| format!(", status {status}"));
        let code = error.code.map(|code| format!(", code {code}"));
        let [status, code] = [status, code].map(Option::unwrap_or_default);
        Self::of(format!("files: {}{status}{code}", error.kind))
    }
}

impl From<&JoinedReadError> for FirstHubEnd {
    fn from(error: &JoinedReadError) -> Self {
        match error {
            JoinedReadError::Files(error) => Self::of(format!("files: {}", kind_of(error))),
            JoinedReadError::Storage(_) => Self::of("files: not listed or fetched"),
            JoinedReadError::Hub(error) => Self::from(error),
            JoinedReadError::NoAnswer { trouble, .. } => Self::of_the_tries("no-answer", *trouble),
            JoinedReadError::TwoEvents { .. }
            | JoinedReadError::TwoEventsOneWithoutOffset { .. } => Self::of("two-events"),
            JoinedReadError::TwoHistories { .. } => Self::of("two-histories"),
            JoinedReadError::HubBehindTheFiles { .. } => Self::of("hub-behind-the-files"),
            JoinedReadError::WouldMiss { .. } => Self::of("would-miss"),
            JoinedReadError::PastUnreadable => Self::of("past-unreadable"),
            JoinedReadError::OffsetNotFound { .. } => Self::of("offset-not-found"),
        }
    }
}

impl From<&LiveReadError> for FirstHubEnd {
    fn from(error: &LiveReadError) -> Self {
        match error {
            LiveReadError::GaveUp { end, trouble, .. } => Self {
                tries: Some((end.tries, end.elapsed)),
                ..Self::of_the_tries(&format!("gave-up: {:?}", end.reason), *trouble)
            },
            LiveReadError::StrategyPanicked(_) => Self::of("strategy-panicked"),
            LiveReadError::PlaceRefused { ending, .. } => {
                Self::of_a_receiver("place-refused", *ending)
            }
            LiveReadError::NotTheSame { .. } => Self::of("not-the-same"),
            LiveReadError::NotOpened { ending, .. } => Self::of_a_receiver("not-opened", *ending),
            LiveReadError::Ended { ending, .. } => Self::of_a_receiver("ended", *ending),
            LiveReadError::NotAsked { why, .. } => Self::of(format!("not-asked: {why:?}")),
            LiveReadError::Message(LiveError::Event { fault, .. }) => {
                Self::of(format!("message: {fault:?}"))
            }
            LiveReadError::Message(LiveError::Memory(_)) => Self::of("out-of-memory"),
            LiveReadError::NotStarted { why, .. } => Self::of(format!("not-started: {why:?}")),
            LiveReadError::PositionMismatch(_) => Self::of("position-mismatch"),
            LiveReadError::HasGoneBack(_) => Self::of("has-gone-back"),
            LiveReadError::OffsetNotFound(word) => Self::of(format!("offset-not-found: {word:?}")),
            LiveReadError::NotReached { trouble, .. } => {
                Self::of_the_tries("not-reached", Some(*trouble))
            }
        }
    }
}

/// Gets a copy of what the hub sends: the number of the connection, counted from 1, and bytes as they came off TLS. What Spruit sends never comes here, so
/// no token does. The bytes have events in them, and names of the hub's.
///
/// It is called on the connection's own task, so it must not wait, and it bounds what it keeps.
pub type HeardFromTheHub = Arc<dyn Fn(u64, &[u8]) + Send + Sync>;

/// Reads one partition of a hub, until something ends the read or `stop` is over.
///
/// `each` gets the items, and `heard` what the hub sends. A stop counts between two items of the stream: the events of one block in a file all come.
/// What would have come behind it, an ending too, isn't looked at. After a stop, the receiver says goodbye to the hub while the runtime goes on.
pub async fn first_hub_read(
    source: FirstHubSource<'_>,
    start: FirstHubStart<'_>,
    credential: Arc<dyn TokenCredential>,
    heard: HeardFromTheHub,
    each: impl FnMut(FirstHubItem<'_>),
    stop: impl Future<Output = ()>,
) -> FirstHubOutcome {
    let start = match LiveStart::try_from(start) {
        Ok(start) => start,
        Err(end) => return ended_at_once(end),
    };
    match hub_of(source, credential, heard) {
        Ok(hub) => reads(hub, None, start, each, stop).await,
        Err(end) => ended_at_once(end),
    }
}

/// Reads the files of one partition from the earliest event on, and then its hub, as one stream. If the hub begins with an earlier event than the
/// files, all events come from the hub. Beyond that, it is [`first_hub_read`].
///
/// Both sources have to name the same partition. The namespace of the files is the first part of the hub's host name.
///
/// The files are fetched as a whole before the first event comes out. `stop` counts only after that.
pub async fn first_joined_read(
    files: FirstReadSource<'_>,
    source: FirstHubSource<'_>,
    credential: Arc<dyn TokenCredential>,
    heard: HeardFromTheHub,
    each: impl FnMut(FirstHubItem<'_>),
    stop: impl Future<Output = ()>,
) -> FirstHubOutcome {
    let hub = match hub_of(source, Arc::clone(&credential), heard) {
        Ok(hub) => hub,
        Err(end) => return ended_at_once(end),
    };
    // With another one, the read could go on in events that have nothing to do with the files.
    let of_the_host = source.host.split('.').next().unwrap_or_default();
    if !(files.namespace.eq_ignore_ascii_case(of_the_host)
        && files.hub.eq_ignore_ascii_case(source.hub)
        && files.partition == source.partition)
    {
        return ended_at_once(FirstHubEnd::of("two-partitions"));
    }
    let storage = match storage_of(files.container, credential) {
        Ok(storage) => Arc::new(storage),
        Err(error) => return ended_at_once(error.into()),
    };
    let fetched = match files_of(&storage, files).await {
        Ok(fetched) => fetched,
        Err(error) => return ended_at_once(error.into()),
    };
    let which = TheseFiles {
        format: DEFAULT.to_owned(),
        namespace: files.namespace.to_owned(),
        hub: files.hub.to_owned(),
        partition: files.partition.to_owned(),
    };
    let limits = Limits::default();
    let source = Box::new(FilesInStorage::new(storage, which));
    let later = LaterFiles::new(source, &fetched.list, limits);
    let listed = fetched.listed();
    let files = MemoryRead::from_the_earliest(&listed, limits);
    let start = LiveStart::Earliest;
    reads(hub, Some((files, later)), start, each, stop).await
}

fn ended_at_once(end: FirstHubEnd) -> FirstHubOutcome {
    FirstHubOutcome {
        end: Some(end),
        ..FirstHubOutcome::default()
    }
}

fn hub_of(
    source: FirstHubSource<'_>,
    credential: Arc<dyn TokenCredential>,
    heard: HeardFromTheHub,
) -> Result<TrialPartition<TlsDial, QuestionOverHttps>, FirstHubEnd> {
    let names = HubNames::of(
        source.host,
        None,
        source.hub,
        source.consumer_group,
        source.partition,
    )
    // Which of them is wrong, and never what it is (decision 0059, point 5).
    .map_err(|fault| FirstHubEnd::of(format!("setting of the hub: {fault:?}")))?;
    let dial = TlsDial::new(Connector::new(), &names);
    let client = QuestionClient::of(&names);
    let way = Way::to(client, names.clone());
    let of_the_questions = TokenKeeper::for_a_hub(
        Arc::clone(&credential),
        Arc::<Backoff>::default(),
        Arc::default(),
        since_1970,
    );
    let question = QuestionOverHttps::new(Arc::new(way), Arc::new(of_the_questions));
    let tokens = HubTokens::new(credential, since_1970);
    Ok(TrialPartition::new(dial, names, tokens, question, heard))
}

/// A partition whose bytes over AMQP are copied. What goes over HTTPS isn't.
#[derive(Clone)]
pub(super) struct TrialPartition<D, Q> {
    partition: RealPartition<Copying<D>>,
    question: Q,
    connections: Arc<AtomicU64>,
}

impl<D: Dial, Q: HubQuestion> TrialPartition<D, Q> {
    pub(super) fn new(
        dial: D,
        names: HubNames,
        tokens: HubTokens,
        question: Q,
        heard: HeardFromTheHub,
    ) -> Self {
        let connections = Arc::<AtomicU64>::default();
        let dial = Copying {
            dial,
            heard,
            connections: Arc::clone(&connections),
        };
        Self {
            partition: RealPartition::new(dial, names, tokens, ROOM),
            question,
            connections,
        }
    }
}

impl<D: Dial, Q> HubPartition for TrialPartition<D, Q> {
    type Receiver = RealReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<RealReceiver, Ending>> + Send + 'static {
        self.partition.open(place)
    }
}

impl<D: Dial, Q: HubQuestion> HubQuestion for TrialPartition<D, Q> {
    fn asks(&self) -> impl Future<Output = Result<PartitionRange, NoRange>> + Send + 'static {
        self.question.asks()
    }
}

/// Copies what comes in over each connection, and changes nothing.
#[derive(Clone)]
struct Copying<D> {
    dial: D,
    heard: HeardFromTheHub,
    connections: Arc<AtomicU64>,
}

impl<D: Dial> Dial for Copying<D> {
    type Bytes = Copied<D::Bytes>;

    async fn dial(&self, progress: &Progress) -> Result<Self::Bytes, Ending> {
        let bytes = self.dial.dial(progress).await?;
        let before = self.connections.fetch_add(1, Ordering::Relaxed);
        Ok(Copied {
            bytes,
            connection: before.saturating_add(1),
            heard: Arc::clone(&self.heard),
        })
    }
}

pub(super) struct Copied<B> {
    pub(super) bytes: B,
    pub(super) connection: u64,
    pub(super) heard: HeardFromTheHub,
}

impl<B: AsyncRead + Unpin> AsyncRead for Copied<B> {
    fn poll_read(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        into: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        let before = into.filled().len();
        let polled = Pin::new(&mut self.bytes).poll_read(context, into);
        if let Some(new) = into.filled().get(before..).filter(|new| !new.is_empty()) {
            (self.heard)(self.connection, new);
        }
        polled
    }
}

impl<B: AsyncWrite + Unpin> AsyncWrite for Copied<B> {
    fn poll_write(
        mut self: Pin<&mut Self>,
        context: &mut Context<'_>,
        bytes: &[u8],
    ) -> Poll<io::Result<usize>> {
        Pin::new(&mut self.bytes).poll_write(context, bytes)
    }

    fn poll_flush(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_flush(context)
    }

    fn poll_shutdown(mut self: Pin<&mut Self>, context: &mut Context<'_>) -> Poll<io::Result<()>> {
        Pin::new(&mut self.bytes).poll_shutdown(context)
    }
}

/// One of the two reads.
enum Read<'f, P: HubPartition> {
    OfTheHub(Box<LiveRead<P>>),
    OfBoth(Box<JoinedRead<'f, P>>),
}

impl<P: HubPartition + HubQuestion + Clone> Read<'_, P>
where
    P::Receiver: 'static,
{
    async fn next(&mut self) -> Option<Result<JoinedItem, JoinedReadError>> {
        match self {
            Self::OfTheHub(read) => Some(match read.next().await? {
                Ok(Item::Events(events)) => Ok(JoinedItem::Events {
                    origin: Origin::Live,
                    events,
                }),
                Ok(Item::Gap(gap)) => Ok(JoinedItem::Gap(gap)),
                Err(error) => Err(error.into()),
            }),
            Self::OfBoth(read) => read.next().await,
        }
    }
}

/// The same for a hub in a test. Without `files`, it is a read of the hub alone, and `start` says where that begins.
pub(super) async fn reads<D: Dial, Q: HubQuestion + Clone>(
    hub: TrialPartition<D, Q>,
    files: Option<(MemoryRead<'_>, LaterFiles)>,
    start: LiveStart,
    mut each: impl FnMut(FirstHubItem<'_>),
    stop: impl Future<Output = ()>,
) -> FirstHubOutcome {
    let connections = Arc::clone(&hub.connections);
    let max_map_entries = Limits::default().max_map_entries;
    let mut outcome = FirstHubOutcome {
        files: files.as_ref().map_or(0, |(files, _)| files.file_count()),
        ..FirstHubOutcome::default()
    };
    // What a program gets that sets nothing.
    let access = HubAccess {
        strategy: Shared::of(Arc::<Backoff>::default()),
        limit: Some(USUAL_LIMIT),
        memory: Arc::default(),
        silence: SilenceTime::default(),
    };
    let mut read = match files {
        None => Read::OfTheHub(Box::new(LiveRead::new(
            hub,
            start,
            max_map_entries,
            ANSWER_TIME,
            access,
        ))),
        Some((files, later)) => Read::OfBoth(Box::new(JoinedRead::new(
            files,
            later,
            hub,
            max_map_entries,
            JoinedTimes {
                answer: ANSWER_TIME,
                waits: WaitTimes {
                    listing_interval: LISTING_INTERVAL,
                    check_interval: CHECK_INTERVAL,
                    silence: SILENCE_OF_THE_FILES,
                },
            },
            access,
        ))),
    };
    let mut stop = pin!(stop);
    loop {
        let next = tokio::select! {
            // Otherwise a hub that always has another event could keep the read from being stopped.
            biased;
            () = stop.as_mut() => break,
            next = read.next() => next,
        };
        match next {
            Some(Ok(item)) => outcome.takes(&item, &mut each),
            Some(Err(error)) => outcome.end = Some(FirstHubEnd::from(&error)),
            None => break,
        }
    }
    outcome.connections = connections.load(Ordering::Relaxed);
    outcome
}

impl FirstHubOutcome {
    fn takes(&mut self, item: &JoinedItem, each: &mut impl FnMut(FirstHubItem<'_>)) {
        match item {
            JoinedItem::Events { origin, events } => {
                let is_live = *origin == Origin::Live;
                for event in events.events() {
                    let count = if is_live {
                        &mut self.events_of_the_hub
                    } else {
                        &mut self.events_of_files
                    };
                    *count = count.saturating_add(1);
                    self.last_sequence_number = Some(event.sequence_number());
                    let offset = event.offset();
                    each(FirstHubItem::Event {
                        event,
                        offset,
                        is_live,
                    });
                }
            }
            JoinedItem::Gap(gap) => {
                self.gaps = self.gaps.saturating_add(1);
                each(FirstHubItem::Gap {
                    reason: gap.reason.word(),
                    last_known: gap.last_known.map(|event| event.sequence_number),
                    next_found: gap.next_found.map(|event| event.sequence_number),
                });
            }
            JoinedItem::ModeChange(change) => each(FirstHubItem::ModeChange {
                reason: change.reason.word(),
                reference: change.reference,
            }),
        }
    }
}
