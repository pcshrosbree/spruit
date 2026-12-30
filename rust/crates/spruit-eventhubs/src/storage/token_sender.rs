//! Asks the program's credential for a token for storage.

use azure_core::credentials::TokenCredential;
use tokio::runtime::Handle;

use super::token::Token;
use super::token_desk::Came;
use crate::credential_call::{self, Wanted};
use crate::retry::programs_own::Shared;

pub(super) type AskedCredential = credential_call::AskedCredential<Token>;

/// It is for storage, in every account.
const WANTED: Wanted<Token> = Wanted {
    scope: "https://storage.azure.com/.default",
    of: Token::of,
};

impl credential_call::AskedCredential<Token> {
    /// Asks in this runtime. `is_received` hears of the credential's answer at once, before anybody can take it.
    pub(super) fn asking(
        runtime: &Handle,
        credential: Shared<dyn TokenCredential>,
        is_received: impl FnMut(&Came) + Send + Unpin + 'static,
    ) -> Self {
        Self::asking_for(&WANTED, runtime, credential, is_received)
    }
}
