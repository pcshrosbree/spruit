//! Streams with codes of every length, up to the 15 bits that deflate allows. The decompressor looks up codes of up to 10 bits in one table, and
//! follows a tree for longer ones. The streams of `inflate.rs` have none that is so long.
//!
//! The streams are written here by RFC 1951 alone, bit by bit, and what they mean is worked out one byte after another.

use proptest::collection::vec;
use proptest::prelude::*;

use super::deflate;
use crate::capture::inflate::{InflateError, Inflater};

/// More than any stream here holds.
const LIMIT: usize = 250_000;
const LONGEST_CODE: u8 = 15;
/// The symbol for the end of a block.
const END: usize = 256;
/// How many symbols deflate uses: literals, the end and lengths, and then distances.
const LITERALS_AND_LENGTHS: usize = 286;
const DISTANCES: usize = 30;

/// A stream, filled from the lowest bit of each byte on.
#[derive(Default)]
struct Bits {
    bytes: Vec<u8>,
    /// How many bits of the last byte are taken. 0 if it is full.
    taken: u32,
}

impl Bits {
    /// The lowest `count` bits, from the lowest on (section 3.1.1).
    fn put(&mut self, value: usize, count: u32) {
        for at in 0..count {
            if self.taken == 0 {
                self.bytes.push(0);
            }
            *self.bytes.last_mut().unwrap() |= u8::from(value >> at & 1 == 1) << self.taken;
            self.taken = (self.taken + 1) % 8;
        }
    }

    /// A code goes in from its highest bit on.
    fn put_code(&mut self, (code, length): (usize, u8)) {
        assert!(length > 0, "the symbol has no code");
        for at in (0..length).rev() {
            self.put(code >> at, 1);
        }
    }
}

/// The code of each symbol, from the lengths alone (section 3.2.2): codes of one length count up, in the order of the symbols, from where the
/// shorter ones end.
fn codes(lengths: &[u8]) -> Vec<(usize, u8)> {
    let mut codes = vec![(0, 0); lengths.len()];
    let mut next = 0;
    for length in 1..=LONGEST_CODE {
        next <<= 1;
        for (symbol, _) in lengths
            .iter()
            .enumerate()
            .filter(|(_, own)| **own == length)
        {
            codes[symbol] = (next, length);
            next += 1;
        }
    }
    codes
}

#[derive(Debug, Clone, Copy)]
enum Token {
    Literal(u8),
    /// So many bytes again, from so far back.
    Copy {
        length: usize,
        distance: usize,
    },
}

/// The symbol for a length, with its further bits (section 3.2.5).
fn of_length(length: usize) -> (usize, usize, u32) {
    if length == 258 {
        return (285, 0, 0);
    }
    let mut first = 3;
    for symbol in 257..285 {
        let extra = if symbol < 265 { 0 } else { (symbol - 261) / 4 };
        if length < first + (1 << extra) {
            return (symbol, length - first, u32::try_from(extra).unwrap());
        }
        first += 1 << extra;
    }
    panic!("no copy is so long: {length}");
}

/// The same for a distance.
fn of_distance(distance: usize) -> (usize, usize, u32) {
    let mut first = 1;
    for symbol in 0..DISTANCES {
        let extra = if symbol < 4 { 0 } else { symbol / 2 - 1 };
        if distance < first + (1 << extra) {
            return (symbol, distance - first, u32::try_from(extra).unwrap());
        }
        first += 1 << extra;
    }
    panic!("no copy reaches so far back: {distance}");
}

#[derive(Debug, Clone)]
enum Block {
    /// With the lengths of its codes: those for literals and lengths, and those for distances.
    Own {
        literals: Vec<u8>,
        distances: Vec<u8>,
        tokens: Vec<Token>,
    },
    Fixed(Vec<Token>),
    Stored(Vec<u8>),
}

fn put_block(bits: &mut Bits, block: &Block, is_last: bool) {
    bits.put(usize::from(is_last), 1);
    match block {
        Block::Stored(data) => {
            bits.put(0, 2);
            // It begins with the next whole byte. The bits before that mean nothing, whatever they are.
            if bits.taken > 0 {
                *bits.bytes.last_mut().unwrap() |= 0xff << bits.taken;
                bits.taken = 0;
            }
            let length = u16::try_from(data.len()).unwrap();
            bits.bytes.extend(length.to_le_bytes());
            bits.bytes.extend((!length).to_le_bytes());
            bits.bytes.extend(data);
        }
        Block::Fixed(tokens) => {
            bits.put(1, 2);
            // Section 3.2.6.
            let mut literals = [8; 288];
            literals[144..256].fill(9);
            literals[256..280].fill(7);
            put_tokens(bits, tokens, &literals, &[5; 32]);
        }
        Block::Own {
            literals,
            distances,
            tokens,
        } => {
            bits.put(2, 2);
            bits.put(literals.len() - 257, 5);
            bits.put(distances.len() - 1, 5);
            // Of the 19 codes for lengths, those for 0 to 15 have four bits each, and the three for repeats are left out. They come in the order of
            // section 3.2.7, with the three first.
            bits.put(19 - 4, 4);
            for at in 0..19 {
                bits.put(if at < 3 { 0 } else { 4 }, 3);
            }
            for length in literals.iter().chain(distances) {
                bits.put_code((usize::from(*length), 4));
            }
            put_tokens(bits, tokens, literals, distances);
        }
    }
}

fn put_tokens(bits: &mut Bits, tokens: &[Token], literals: &[u8], distances: &[u8]) {
    let (literals, distances) = (codes(literals), codes(distances));
    for token in tokens {
        match *token {
            Token::Literal(byte) => bits.put_code(literals[usize::from(byte)]),
            Token::Copy { length, distance } => {
                let (symbol, more, count) = of_length(length);
                bits.put_code(literals[symbol]);
                bits.put(more, count);
                let (symbol, more, count) = of_distance(distance);
                bits.put_code(distances[symbol]);
                bits.put(more, count);
            }
        }
    }
    bits.put_code(literals[END]);
}

fn stream(blocks: &[Block]) -> Vec<u8> {
    let mut bits = Bits::default();
    for (at, block) in blocks.iter().enumerate() {
        put_block(&mut bits, block, at + 1 == blocks.len());
    }
    bits.bytes
}

/// What the blocks mean, one byte after another.
fn meaning(blocks: &[Block]) -> Vec<u8> {
    let mut data = Vec::new();
    for block in blocks {
        match block {
            Block::Stored(stored) => data.extend(stored),
            Block::Own { tokens, .. } | Block::Fixed(tokens) => {
                for token in tokens {
                    match *token {
                        Token::Literal(byte) => data.push(byte),
                        Token::Copy { length, distance } => {
                            for _ in 0..length {
                                data.push(data[data.len() - distance]);
                            }
                        }
                    }
                }
            }
        }
    }
    data
}

/// With room far beyond the end, and with hardly any: the decompressor has a faster loop for the first. Each has a decompressor of its own, since
/// one keeps its buffer.
#[track_caller]
fn comes_back(blocks: &[Block]) {
    let (stream, data) = (stream(blocks), meaning(blocks));
    for limit in [data.len(), LIMIT] {
        let result = Inflater::new().inflate(&stream, limit).map(<[u8]>::to_vec);
        assert!(result.as_ref() == Ok(&data), "a limit of {limit}");
    }
}

/// Bytes without a pattern, so that a copy from a wrong place shows.
fn mixed(count: usize) -> Vec<u8> {
    let mut state = 1_u32;
    (0..count)
        .map(|_| {
            state = state.wrapping_mul(1_103_515_245).wrapping_add(12_345);
            state.to_be_bytes()[0]
        })
        .collect()
}

/// Lengths for the literals 0 to 14 and the end: one code of each length, and a second one of the longest. The end has the length `end`.
fn one_of_each_length(end: u8) -> Vec<u8> {
    let mut lengths = vec![0; 257];
    for (symbol, length) in (1..=LONGEST_CODE).enumerate() {
        lengths[symbol] = if length == end { LONGEST_CODE } else { length };
    }
    lengths[END] = end;
    lengths
}

/// The code for the end can have any length too. If nothing follows it, the decompressor has to do with the bits that are left. If a stored block
/// does, its first bytes can be among the bits that were read ahead.
#[test]
fn a_code_of_every_length_is_read() {
    for end in 1..=LONGEST_CODE {
        // Each code behind each other one.
        let pairs = (0..15 * 15).flat_map(|pair| [pair / 15, pair % 15]);
        // Some more with one bit or three, so that the last code ends at each bit of a byte.
        let short = if end == 1 { 2 } else { 0 };
        for more in 0..8 {
            let last = std::iter::repeat_n(short, more);
            let block = Block::Own {
                literals: one_of_each_length(end),
                distances: vec![1],
                tokens: pairs.clone().chain(last).map(Token::Literal).collect(),
            };
            comes_back(std::slice::from_ref(&block));
            // With the second one, enough input is left for the faster loop to read the end too.
            comes_back(&[block.clone(), Block::Stored(mixed(9))]);
            comes_back(&[block, Block::Stored(mixed(32))]);
        }
    }
}

/// Each copy has the mixed bytes right before it. If one stood behind another, it could find the same bytes at a wrong distance too.
#[test]
fn each_code_for_a_distance_is_read_at_its_nearest_and_its_furthest() {
    const LENGTH: usize = 10;
    let mut literals = vec![0; LITERALS_AND_LENGTHS];
    literals[END] = 1;
    literals[of_length(LENGTH).0] = 1;
    let distances = complete(&[u16::MAX; DISTANCES - 2], DISTANCES);
    assert!(distances.contains(&LONGEST_CODE));
    let mut first = 1;
    for symbol in 0..DISTANCES {
        let count = if symbol < 4 { 1 } else { 1 << (symbol / 2 - 1) };
        for distance in [first, first + count - 1] {
            comes_back(&[
                Block::Stored(mixed(32_768)),
                Block::Own {
                    literals: literals.clone(),
                    distances: distances.clone(),
                    tokens: vec![Token::Copy {
                        length: LENGTH,
                        distance,
                    }],
                },
            ]);
        }
        first += count;
    }
    assert_eq!(first, 32_769);
}

/// A copy that begins less far back than it is long reads what it has just written. The decompressor copies in a loop of its own as long as much
/// input is left, so there are streams with a long rest behind the copy, and without one.
#[test]
fn a_copy_can_read_what_it_writes() {
    for distance in 1..=9 {
        for length in 3..=258 {
            for rest in [1, 40] {
                let mut tokens: Vec<_> = mixed(distance).into_iter().map(Token::Literal).collect();
                tokens.push(Token::Copy { length, distance });
                tokens.extend(mixed(rest).into_iter().map(Token::Literal));
                comes_back(&[Block::Fixed(tokens)]);
            }
        }
    }
}

/// The block before it ends at each bit of a byte. The decompressor has read further than that by then, so the first stored bytes can be in its
/// buffer of bits already.
#[test]
fn a_stored_block_can_follow_wherever_a_byte_ends() {
    // In the fixed codes, a literal from 144 on has nine bits.
    for count in 0..40 {
        for stored in [0, 1, 2, 3, 7, 8, 9, 300] {
            comes_back(&[
                Block::Fixed(vec![Token::Literal(200); count]),
                Block::Stored(mixed(stored)),
                Block::Fixed(vec![Token::Literal(1)]),
            ]);
        }
    }
}

fn one_literal(literals: Vec<u8>, distances: Vec<u8>) -> Block {
    Block::Own {
        literals,
        distances,
        tokens: vec![Token::Literal(0)],
    }
}

/// Too many codes of the longest or the shortest kind, or a code that no symbol has. The same holds for the codes for distances, also if the block
/// uses none.
#[test]
fn codes_that_do_not_fit_together_are_corrupt() {
    let sound = || one_of_each_length(LONGEST_CODE);
    let with = |symbol: usize, length| {
        let mut lengths = sound();
        lengths[symbol] = length;
        lengths
    };
    // Sets with only one code of one bit are allowed, so sets of such codes have a check of their own.
    let mut three_of_one_bit = vec![0; 257];
    for symbol in [0, 1, END] {
        three_of_one_bit[symbol] = 1;
    }
    let one_too_many = with(100, LONGEST_CODE);
    let one_shorter = with(END, 14);
    let one_missing = with(14, 0);
    let mut blocks: Vec<_> = [one_too_many, one_shorter, one_missing, three_of_one_bit]
        .map(|literals| one_literal(literals, vec![1]))
        .into();
    let fitting = complete(&[u16::MAX; DISTANCES - 2], DISTANCES - 1);
    let too_many = [&fitting[..], &[LONGEST_CODE]].concat();
    let missing = fitting[1..].to_vec();
    for distances in [too_many, missing, vec![1; 3], vec![2; 3]] {
        blocks.push(one_literal(sound(), distances));
    }
    for (at, block) in blocks.into_iter().enumerate() {
        let stream = stream(&[block]);
        let result = Inflater::new().inflate(&stream, LIMIT).map(<[u8]>::to_vec);
        assert_eq!(result, Err(InflateError::Corrupt), "set {at}");
    }
}

/// A block without a copy needs no code for a distance. It says so with one of no bits (section 3.2.7), or has one that it doesn't use.
#[test]
fn a_block_without_copies_needs_no_codes_for_distances() {
    for distances in [vec![0], vec![0; DISTANCES], vec![1], vec![0, 1]] {
        comes_back(&[one_literal(one_of_each_length(LONGEST_CODE), distances)]);
    }
}

/// Lengths for `count` codes that fit together: from two codes of one bit on, one code is split in two again and again. `splits` says which.
fn complete(splits: &[u16], count: usize) -> Vec<u8> {
    let mut lengths = vec![1, 1];
    for split in &splits[..count - 2] {
        lengths.sort_unstable();
        // Only those that can become longer.
        let shorter = lengths.partition_point(|length| *length < LONGEST_CODE);
        // Mostly the longest one, or hardly any code would get long.
        let split = usize::from(*split);
        let at = if split % 4 > 0 {
            shorter - 1
        } else {
            split / 4 % shorter
        };
        lengths[at] += 1;
        lengths.push(lengths[at]);
    }
    lengths
}

/// Lengths for so many symbols, in any order.
fn lengths(count: usize) -> impl Strategy<Value = Vec<u8>> {
    vec(any::<u16>(), count)
        .prop_map(move |splits| complete(&splits, count))
        .prop_shuffle()
}

fn token() -> impl Strategy<Value = Token> {
    prop_oneof![
        3 => any::<u8>().prop_map(Token::Literal),
        1 => (3..=258_usize, prop_oneof![1..=9_usize, 1..=32_768_usize])
            .prop_map(|(length, distance)| Token::Copy { length, distance }),
    ]
}

fn a_block() -> impl Strategy<Value = Block> {
    let tokens = || vec(token(), 0..200);
    prop_oneof![
        4 => (lengths(LITERALS_AND_LENGTHS), lengths(DISTANCES), tokens())
            .prop_map(|(literals, distances, tokens)| Block::Own { literals, distances, tokens }),
        1 => tokens().prop_map(Block::Fixed),
        1 => (0..700_usize).prop_map(|count| Block::Stored(mixed(count))),
    ]
}

/// Brings each distance back to where data is. Before the first byte there is none, so a literal stands there.
fn within_the_data(mut blocks: Vec<Block>) -> Vec<Block> {
    let mut written = 0;
    for block in &mut blocks {
        match block {
            Block::Stored(data) => written += data.len(),
            Block::Own { tokens, .. } | Block::Fixed(tokens) => {
                for token in tokens {
                    if let Token::Copy { length, distance } = token
                        && written > 0
                    {
                        *distance = (*distance - 1) % written + 1;
                        written += *length;
                    } else {
                        if matches!(token, Token::Copy { .. }) {
                            *token = Token::Literal(0);
                        }
                        written += 1;
                    }
                }
            }
        }
    }
    blocks
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(300))]

    /// Any valid stream gives the data that it means, and none that is cut short counts as whole.
    ///
    /// **What this proves:** the tables and the tree are right for any set of codes, whatever stands before them in the state, and each kind of block
    /// can follow each other one. A wrong byte here would be wrong data of an event.
    ///
    /// **Why random inputs matter:** the tree is built by long codes that share their first bits, in the order of their symbols. The fixed cases have
    /// one such set each.
    ///
    /// **Parameters:** `blocks` has one to four blocks. Their codes have 1 to 15 bits, for all 286 and 30 symbols; a block has up to 199 literals and
    /// copies, of any length and distance, or up to 699 stored bytes. `cut` is any place before the end.
    #[test]
    fn any_stream_comes_back(blocks in vec(a_block(), 1..5).prop_map(within_the_data), cut in any::<prop::sample::Index>()) {
        let (stream, data) = (stream(&blocks), meaning(&blocks));
        comes_back(&blocks);
        // A state and a buffer that have been used, for another stream and then for this one.
        let mut inflater = Inflater::new();
        prop_assert!(inflater.inflate(&deflate(b"hello"), LIMIT).is_ok());
        prop_assert!(inflater.inflate(&stream, LIMIT) == Ok(&data[..]), "after another stream");
        let end = cut.index(stream.len());
        let result = inflater.inflate(&stream[..end], LIMIT).map(<[u8]>::to_vec);
        prop_assert_eq!(result, Err(InflateError::Corrupt));
    }
}

/// The random streams would show nothing of the tree if their codes were short.
#[test]
fn the_random_codes_are_long() {
    use proptest::strategy::ValueTree;
    use proptest::test_runner::TestRunner;

    let mut runner = TestRunner::deterministic();
    for count in [LITERALS_AND_LENGTHS, DISTANCES] {
        let mut longest = 0;
        for _ in 0..50 {
            let lengths = lengths(count).new_tree(&mut runner).unwrap().current();
            assert_eq!(lengths.len(), count);
            let taken = lengths.iter().map(|length| 32_768 >> length);
            assert_eq!(taken.sum::<u32>(), 32_768, "they do not fit together");
            longest += usize::from(lengths.contains(&LONGEST_CODE));
        }
        assert!(longest > 25, "{longest} of 50 sets have a code of 15 bits");
    }
}
