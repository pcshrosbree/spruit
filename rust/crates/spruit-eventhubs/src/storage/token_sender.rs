//! What a token for a request is wanted for: storage, or a hub that is asked over HTTPS.

use super::token::Token;
use crate::credential_call::{self, Wanted};

pub(super) type AskedCredential = credential_call::AskedCredential<Token>;

/// It is for storage, in every account.
pub(super) const FOR_STORAGE: &Wanted<Token> = &Wanted {
    scope: "https://storage.azure.com/.default",
    of: Token::of,
};

/// It is for Event Hubs, in every namespace.
pub(super) const FOR_A_HUB: &Wanted<Token> = &Wanted {
    scope: "https://eventhubs.azure.net/.default",
    of: Token::of,
};
