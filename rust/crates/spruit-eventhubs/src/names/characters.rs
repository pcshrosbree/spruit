//! What a name can have at one place.

/// One byte, or a kind of character. All kinds are ASCII; a byte of a format's own text can be any.
#[derive(Clone, Copy)]
pub(super) enum Characters {
    One(u8),
    /// 0 to 9.
    Digit,
    /// 1 to 9.
    DigitFrom1,
    /// What a hub's name can begin and end with: a letter or a digit.
    HubEnd,
    /// What a hub's name can have in the middle: also a period, a hyphen or an underscore.
    Hub,
}

impl Characters {
    pub(super) fn contains(self, byte: u8) -> bool {
        match self {
            Self::One(one) => byte == one,
            Self::Digit => byte.is_ascii_digit(),
            Self::DigitFrom1 => matches!(byte, b'1'..=b'9'),
            Self::HubEnd => byte.is_ascii_alphanumeric(),
            Self::Hub => byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'),
        }
    }

    /// Whether a byte is among both.
    pub(super) fn meets(self, other: Self) -> bool {
        match (self, other) {
            (Self::One(one), all) | (all, Self::One(one)) => all.contains(one),
            // Each kind has the digits from 1 on.
            _ => true,
        }
    }
}
