# 0121. Four odd kinds of page in storage's list of files

> *Record 0120 says when a page of storage's list of files is whole. For four odd kinds of page, the code in one language or in both does not do what it says. This record settles them. A length has a greatest value, and white space written as CDATA is refused. The other two kinds are left to each library, which may take such a page or refuse it. No file is missed either way, since a refused page ends the read.*

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** Peter Shrosbree
- **Supersedes in part:** [0120](0120-how-spruit-reads-storages-answers.md) (points 1, 3 and 7)
- **Issue:** none

## Context

**Spruit gives a page to Microsoft's storage library for reading, after a look of its own.** Record 0120 says what makes a page whole, what is passed over, and which three things each of our two libraries may treat in its own way. When both libraries were tried with 19 odd pages, four kinds came out in another way than the record says. Azure writes none of them, as far as we know. No page lost a file without an error.

## Decision

1. **The greatest length of a file is 9,223,372,036,854,775,807.** A page with a greater one is unreadable. This adds to 0120, point 1. The number is the greatest one that fits into a signed 64-bit integer.
2. **CDATA between the elements makes a page unreadable, also if it holds only white space,** such as `<![CDATA[ ]]>`. This narrows 0120, point 1, which allows white space there. Inside a text, such as a name, and inside an unknown element, CDATA stays allowed.

Points 3 and 4 join the list in 0120, point 7. Each library may take such a page or refuse it:

3. **A page with more than 65,536 bytes from one `<` to the next, or to the end,** such as a long text in an unknown element, or many spaces behind the last tag. A library may refuse it for that, or limit only the tags themselves. All other limits on a page stay as they are.
4. **A field that Spruit does not need, if Microsoft's library knows it and cannot read its value,** such as a time of the last change that is no time. By 0120, point 3, it would be passed over. A field that Microsoft's library does not know is still passed over.

## Consequences

- **Rust gets one more check,** for the length. No other code changes.
- **One library can end a read that the other goes on with,** if a page is of kind 3 or 4. The error says that the page can't be read.
- **If storage began to write new values into a field that Spruit does not need,** each page with such a value could end the read, until Microsoft's library knows them. Each of Spruit's requests names the version of storage's interface that it asks for. But we found no promise that an older version never returns a new kind of value.
- **The specification follows** (ITEM-24), with shared cases for the greatest length, for the next one, and for CDATA.

## Alternatives considered

- **The same limit from tag to tag in both libraries.** They would treat these pages alike. But Rust would need a second look through the bytes of every page, beside its own check of the tags.
- **To take out the fields that Spruit does not need** before Microsoft's library sees the page. A strange value there would then end no read. But Spruit would rewrite a page that comes from outside, in both languages.
- **To take white space in CDATA, or to leave it to each library.** It is allowed in XML. But both libraries refuse it already, by a check of Spruit's own, and nobody writes it.
