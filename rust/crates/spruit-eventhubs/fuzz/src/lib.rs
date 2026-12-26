//! What several fuzz targets share: a maker of deflate streams. Random bytes hardly ever make a block with codes of its own,
//! and those are what a decompressor's tables are built for.

/// Random numbers from a seed (xorshift).
struct Random(u64);

impl Random {
    fn below(&mut self, limit: usize) -> usize {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        (self.0 >> 16) as usize % limit
    }
}

/// Writes bits, the lowest first.
#[derive(Default)]
struct Bits {
    bytes: Vec<u8>,
    used: usize,
}

impl Bits {
    fn put(&mut self, value: usize, count: usize) {
        for at in 0..count {
            if self.used % 8 == 0 {
                self.bytes.push(0);
            }
            *self.bytes.last_mut().unwrap() |= ((value >> at & 1) as u8) << (self.used % 8);
            self.used += 1;
        }
    }

    /// A code goes from its highest bit on.
    fn put_code(&mut self, (code, length): (usize, usize)) {
        for at in (0..length).rev() {
            self.put(code >> at & 1, 1);
        }
    }
}

/// The lengths of a complete code for some of `symbols` symbols, up to 15 bits, with `needed` among them. One in eight is
/// for a single symbol, of one bit, which is allowed although it is not complete.
fn lengths(random: &mut Random, symbols: usize, needed: Option<usize>) -> Vec<usize> {
    if random.below(8) == 0 {
        let mut all = vec![0; symbols];
        all[needed.unwrap_or(random.below(symbols))] = 1;
        return all;
    }
    let used = 2 + random.below(symbols - 1);
    let deep = random.below(3) == 0;
    let mut leaves = vec![1, 1];
    while leaves.len() < used {
        // Splits a leaf in two: the newest, for long codes, or any.
        let mut at = if deep && leaves.len() < 16 {
            leaves.len() - 1
        } else {
            random.below(leaves.len())
        };
        while leaves[at] == 15 {
            at = (at + 1) % leaves.len();
        }
        leaves[at] += 1;
        leaves.push(leaves[at]);
    }
    let mut order: Vec<usize> = (0..symbols).collect();
    for at in 0..used {
        let other = at + random.below(symbols - at);
        order.swap(at, other);
    }
    if let Some(needed) = needed {
        let at = order.iter().position(|&symbol| symbol == needed).unwrap();
        if at >= used {
            order.swap(0, at);
        }
    }
    let mut all = vec![0; symbols];
    for (symbol, leaf) in order.into_iter().zip(leaves) {
        all[symbol] = leaf;
    }
    all
}

/// The codes of these lengths (RFC 1951, section 3.2.2).
fn codes(lengths: &[usize]) -> Vec<(usize, usize)> {
    let mut codes = vec![(0, 0); lengths.len()];
    let mut code = 0;
    for length in 1..=15 {
        code <<= 1;
        for (symbol, _) in lengths.iter().enumerate().filter(|(_, l)| **l == length) {
            codes[symbol] = (code, length);
            code += 1;
        }
    }
    codes
}

/// The least length that a symbol stands for, and how many extra bits follow it (RFC 1951, section 3.2.5).
fn length_of(symbol: usize) -> (usize, usize) {
    match symbol {
        257..=264 => (symbol - 254, 0),
        265..=284 => {
            let extra = (symbol - 261) / 4;
            (3 + ((4 + (symbol - 265) % 4) << extra), extra)
        }
        _ => (258, 0),
    }
}

/// The same for a distance.
fn distance_of(symbol: usize) -> (usize, usize) {
    if symbol < 4 {
        (symbol + 1, 0)
    } else {
        let extra = symbol / 2 - 1;
        (1 + ((2 + symbol % 2) << extra), extra)
    }
}

/// Writes the lengths of a block's codes, with the codes for repeats here and there (RFC 1951, section 3.2.7).
fn put_lengths(random: &mut Random, bits: &mut Bits, all: &[usize]) {
    // A complete code for the 19 symbols: 13 of four bits and 6 of five, in any order.
    let mut own = [4; 19];
    own[13..].fill(5);
    for at in 0..19 {
        let other = at + random.below(19 - at);
        own.swap(at, other);
    }
    bits.put(19 - 4, 4);
    for symbol in [
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
    ] {
        bits.put(own[symbol], 3);
    }
    let own = codes(&own);
    let mut at = 0;
    while at < all.len() {
        let same = all[at..]
            .iter()
            .take_while(|&&length| length == all[at])
            .count();
        let zeros = all[at] == 0;
        // The symbol, the least and most that it repeats, and its extra bits.
        let repeat = if zeros && same >= 11 {
            Some((18, 11, 138, 7))
        } else if zeros && same >= 3 {
            Some((17, 3, 10, 3))
        } else if at > 0 && all[at - 1] == all[at] && same >= 3 {
            Some((16, 3, 6, 2))
        } else {
            None
        };
        match repeat {
            Some((symbol, least, most, extra)) if random.below(4) > 0 => {
                let times = least + random.below(same.min(most) - least + 1);
                bits.put_code(own[symbol]);
                bits.put(times - least, extra);
                at += times;
            }
            _ => {
                bits.put_code(own[all[at]]);
                at += 1;
            }
        }
    }
}

/// Writes a literal and then copies of it, `size` bytes in all, with the fixed codes.
fn put_run(bits: &mut Bits, literal: &[(usize, usize)], distance: &[(usize, usize)], size: usize) {
    bits.put_code(literal[usize::from(b'x')]);
    let mut rest = size - 1;
    while rest > 0 {
        // The shortest copy is of three bytes, so a rest of one or two must not come up.
        let length = if rest <= 258 { rest } else { 258.min(rest - 3) };
        let symbol = (257..=285)
            .rev()
            .find(|&symbol| length_of(symbol).0 <= length)
            .unwrap();
        bits.put_code(literal[symbol]);
        bits.put(length - length_of(symbol).0, length_of(symbol).1);
        bits.put_code(distance[0]);
        rest -= length;
    }
}

/// A stream of one to four blocks, each with the fixed codes or with random ones of its own, and always the same one for the
/// same `seed` and `most`. Now and then a distance reaches too far, or the first block gives about `most` bytes.
pub fn deflate_stream(seed: &[u8], most: usize) -> Vec<u8> {
    let seed = seed.iter().fold(1_u64, |seed, &byte| {
        (seed ^ u64::from(byte)).wrapping_mul(0x100_0000_01b3)
    });
    let random = &mut Random(seed | 1);
    let mut bits = Bits::default();
    let mut made = 0;
    let blocks = 1 + random.below(4);
    for block in 1..=blocks {
        bits.put(usize::from(block == blocks), 1);
        let own = random.below(3) > 0;
        let (literals, distances) = if own {
            let distances = if random.below(16) == 0 {
                vec![0; 30]
            } else {
                lengths(random, 30, None)
            };
            (lengths(random, 286, Some(256)), distances)
        } else {
            let mut literals = vec![8; 288];
            literals[144..256].fill(9);
            literals[256..280].fill(7);
            (literals, vec![5; 32])
        };
        bits.put(if own { 2 } else { 1 }, 2);
        if own {
            bits.put(286 - 257, 5);
            bits.put(30 - 1, 5);
            put_lengths(random, &mut bits, &[&literals[..], &distances].concat());
        }
        let (literal, distance) = (codes(&literals), codes(&distances));
        if block == 1 && !own && random.below(8) == 0 {
            made = most - 1 + random.below(3);
            put_run(&mut bits, &literal, &distance, made);
            if random.below(2) == 0 {
                bits.put_code(literal[256]);
                continue;
            }
        }
        let choose = |random: &mut Random, codes: &[(usize, usize)], most: usize| loop {
            let symbol = random.below(most);
            if codes[symbol].1 > 0 {
                return symbol;
            }
        };
        for _ in 0..random.below(200) {
            let symbol = choose(random, &literal, 286);
            if symbol == 256 {
                continue;
            }
            if symbol < 256 {
                bits.put_code(literal[symbol]);
                made += 1;
                continue;
            }
            // A block can have no code for a distance at all.
            if distance.iter().all(|code| code.1 == 0) {
                continue;
            }
            let (length, extra) = length_of(symbol);
            let more = random.below(1 << extra);
            let far = choose(random, &distance, 30);
            let (back, far_extra) = distance_of(far);
            let far_more = random.below(1 << far_extra);
            if back + far_more > made && random.below(64) > 0 {
                continue;
            }
            bits.put_code(literal[symbol]);
            bits.put(more, extra);
            bits.put_code(distance[far]);
            bits.put(far_more, far_extra);
            made += length + more;
        }
        bits.put_code(literal[256]);
    }
    bits.bytes
}
