//! The wait of a look at a lost place, for its listing or for bytes of a file.

use std::time::Duration;

use tokio::time::Instant;

use super::super::at_the_end::LaterFiles;
use super::{LookForItsPlace, Stage};
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::retry::clock::passes;

impl<P: HubPartition + HubQuestion> LookForItsPlace<P>
where
    P::Receiver: 'static,
{
    /// Whether something that it has asked for is there. Otherwise nothing has come for the answer time, not even bytes of a part, and the look gives up (decision 0186, point
    /// 8). If the future is dropped, that time runs on.
    pub(in crate::partition::joined_read) async fn goes_on(
        &mut self,
        later: &mut LaterFiles,
        answer_time: Duration,
    ) -> bool {
        let since = *self.since.get_or_insert_with(Instant::now);
        let comes = async {
            match &mut self.stage {
                Stage::Lists(listing) => listing.is_there().await,
                Stage::Searches(search) | Stage::IsBehindIt(search) => {
                    search.files.are_there().await;
                }
            }
        };
        let has_come = tokio::select! {
            // What is there counts, however late the program looks.
            biased;
            () = comes => true,
            () = nothing_comes(later, since, answer_time) => false,
        };
        if has_come {
            self.since = Some(Instant::now());
        }
        has_come
    }
}

/// Comes back once nothing has come from storage for this time. `since` is when the look last went on: what it asks for now has its time from there, however long before
/// that the last bytes came.
async fn nothing_comes(later: &mut LaterFiles, since: Instant, answer_time: Duration) {
    let mut last = since;
    loop {
        passes(last, answer_time).await;
        // Bytes of a part wake nobody.
        match later.source().last_progress() {
            Some(progress) if progress > last => last = progress,
            _ => return,
        }
    }
}
