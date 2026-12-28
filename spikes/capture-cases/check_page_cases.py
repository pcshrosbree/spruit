"""Check the pages in testdata/answers/pages.json against ITEM-24: which pages of a listing Spruit can read, and what they say.

Usage: python3 spikes/capture-cases/check_page_cases.py

It needs no storage. The expected values were written by hand; this works them out again with Python's own XML reader. It
is for the cases alone, and no model for a library.
"""

import json
import pathlib
import re
import sys
import urllib.parse
from xml.parsers import expat

PAGES = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "answers" / "pages.json"
ONLY_STATUS = 200
MOST_LEVELS = 16
GREATEST_LENGTH = 2**63 - 1
LIST = ("EnumerationResults", "Blobs")
FILE = (*LIST, "Blob")
MARKER = ("EnumerationResults", "NextMarker")
# These hold text and no element.
TEXTS = {MARKER, (*FILE, "Name"), *((*FILE, "Properties", name) for name in ("Etag", "Content-Length", "AccessTier"))}
PLACES = {LIST[:1], LIST, FILE, (*FILE, "Properties"), *TEXTS}
# What could be a file, or the way to the next page. It may stand in its own place alone.
USED = {"Blobs", "Blob", "NextMarker"}
FORBIDDEN = re.compile("[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]")


class UnreadableError(Exception):
    """The page cannot be read. The text says why."""


class Page:
    """Reads one page. Python's reader finds what is not XML at all, and this the rest."""

    def __init__(self, text):
        self.path = []
        # The places that may be filled once. Those of a file begin anew with each file.
        self.seen = set()
        self.files = []
        self.next = None
        self.text = ""
        self.is_encoded = False
        self.check_characters(text)
        reader = expat.ParserCreate()
        reader.StartElementHandler = self.start
        reader.EndElementHandler = self.end
        reader.CharacterDataHandler = self.characters
        reader.StartCdataSectionHandler = self.cdata
        reader.StartDoctypeDeclHandler = self.doctype
        reader.XmlDeclHandler = self.declaration
        try:
            reader.Parse(text.encode(), True)
        except expat.ExpatError as error:
            raise UnreadableError(str(error)) from error
        if LIST not in self.seen:
            raise UnreadableError("no list")

    @staticmethod
    def check_characters(text):
        # Python's reader refuses one that is written as a number, but takes U+FFFE and U+FFFF as they are.
        if FORBIDDEN.search(text):
            raise UnreadableError("a character that XML does not allow")

    def start(self, name, attributes):
        if ":" in name or any(key == "xmlns" or ":" in key for key in attributes):
            raise UnreadableError("a namespace")
        if tuple(self.path) in TEXTS:
            raise UnreadableError("an element in a text")
        self.path.append(name)
        here = tuple(self.path)
        if len(here) > MOST_LEVELS:
            raise UnreadableError("too many levels")
        if len(here) == 1 and here not in PLACES:
            raise UnreadableError("another document")
        if (name in USED and here not in PLACES) or (here[:-1] == LIST and here != FILE):
            raise UnreadableError("an element in a wrong place")
        if here == FILE:
            self.files.append({})
            self.seen = {place for place in self.seen if place[: len(FILE)] != FILE}
        elif here in PLACES and here in self.seen:
            raise UnreadableError("something twice")
        if here in PLACES:
            self.seen.add(here)
        self.text = ""
        self.is_encoded = attributes.get("Encoded") == "true"

    def end(self, name):
        here = tuple(self.path)
        if here == MARKER:
            self.next = self.text or None
        elif here in TEXTS:
            decodes = name == "Name" and self.is_encoded
            self.files[-1][name] = urllib.parse.unquote(self.text) if decodes else self.text
        elif here == FILE and not (self.files[-1].get("Name") and (*FILE, "Properties") in self.seen):
            raise UnreadableError("a file without a name or without properties")
        self.path.pop()

    def characters(self, text):
        here = tuple(self.path)
        if here in TEXTS:
            self.text += text
        elif here in PLACES and text.strip(" \t\r\n"):
            raise UnreadableError("a text between the elements")

    def cdata(self):
        if tuple(self.path) in PLACES - TEXTS:
            raise UnreadableError("CDATA between the elements")

    @staticmethod
    def doctype(*_):
        raise UnreadableError("a document type")

    @staticmethod
    def declaration(version, encoding, _alone):
        if version != "1.0":
            raise UnreadableError("another version of XML")
        if encoding and encoding.lower() != "utf-8":
            raise UnreadableError("another encoding")


def without_quotes(etag):
    """An ETag without its pair of quotes. None if it is empty or has a quote in another place."""
    if etag is None:
        return None
    bare = etag[1:-1] if len(etag) > 1 and etag[0] == etag[-1] == '"' else etag
    return bare if bare and '"' not in bare else None


def written(file):
    """A file as the cases write it."""
    length = file.get("Content-Length")
    if length is not None:
        number = re.fullmatch(r"[ \t\r\n]*\+?0*([0-9]+)[ \t\r\n]*", length)
        # Python does not read a number of thousands of digits.
        if not number or len(number[1]) > len(str(GREATEST_LENGTH)) or int(number[1]) > GREATEST_LENGTH:
            raise UnreadableError("a length that is none")
        length = int(number[1])
    return {
        "name": file["Name"],
        "length": length,
        "etag": without_quotes(file.get("Etag")),
        "archived": file.get("AccessTier") == "Archive",
    }


def check(case):
    """What is wrong with a case, or None."""
    if set(case) - {"status"} != {"name", "description", "page", "files", "next"}:
        return "its keys are not the ones that the README names"
    try:
        if case.get("status", ONLY_STATUS) != ONLY_STATUS:
            raise UnreadableError("another status")
        page = Page(case["page"])
        right = ([written(file) for file in page.files], page.next)
        why = ""
    except UnreadableError as error:
        right = (None, None)
        why = f" ({error})"
    return None if (case["files"], case["next"]) == right else f"files and next should be {right}{why}"


def main():
    cases = json.loads(PAGES.read_text(encoding="utf-8"))
    wrong = 0
    if not cases or len({case["name"] for case in cases}) != len(cases):
        wrong += 1
        print("pages.json: no case, or two with the same name")
    for case in cases:
        if fault := check(case):
            wrong += 1
            print(f"pages.json: {case['name']}: {fault}")
    print(f"pages.json: {len(cases)} cases")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
