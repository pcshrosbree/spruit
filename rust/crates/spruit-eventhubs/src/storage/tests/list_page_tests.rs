//! What Spruit asks for, and what it takes from a page.

use super::asking::{Tries, ask, page_with_one_file, request, sender, why_not};
use super::server::{Server, Step, answer, entry, one_file, page};
use crate::retry::TryResult;
use crate::storage::Unusable;
use crate::storage::list_page::{Entry, WhichPage};
use crate::storage::marker::Marker;

/// The entries of a page with these ones.
async fn entries(entries: &str) -> Vec<Entry> {
    let server = Server::always(answer("200 OK", &page(entries, ""))).await;
    ask(server.container()).await.unwrap().unwrap().entries
}

#[tokio::test]
async fn it_asks_for_a_page_and_reads_it() {
    let server = Server::always(answer("200 OK", &one_file())).await;
    let which = WhichPage {
        prefix: "a/b c".to_owned(),
        start_name: Some("a/b c/1".to_owned()),
        marker: Marker::of("2!8&x=y".to_owned()),
    };
    let strategy = Tries::at_most(1);
    let outcome = request(sender(server.container(), which), &strategy)
        .outcome()
        .await;
    assert_eq!(outcome.unwrap(), Ok(page_with_one_file()));

    let requests = server.requests();
    assert_eq!(requests.len(), 1);
    let (line, headers) = requests[0].split_once("\r\n").unwrap();
    let query = line
        .strip_prefix("GET /files?")
        .and_then(|rest| rest.strip_suffix(" HTTP/1.1"))
        .unwrap();
    let mut asked: Vec<_> = query.split('&').collect();
    asked.sort_unstable();
    assert_eq!(
        asked,
        [
            "comp=list",
            "marker=2%218%26x%3Dy",
            "maxresults=1000",
            "prefix=a%2Fb+c",
            "restype=container",
            "startFrom=a%2Fb+c%2F1",
        ]
    );
    // The program's own trace does not go to storage, and nobody asks for a packed answer.
    let names: Vec<_> = headers
        .lines()
        .filter_map(|line| line.split_once(':'))
        .map(|(name, _)| name.to_lowercase())
        .collect();
    assert!(names.contains(&"host".to_owned()), "{names:?}");
    for name in [
        "traceparent",
        "tracestate",
        "request-id",
        "accept-encoding",
        "cookie",
    ] {
        assert!(!names.contains(&name.to_owned()), "{names:?}");
    }
}

#[tokio::test]
async fn a_page_says_where_the_next_one_begins() {
    let server = Server::with(|number| {
        let next = if number == 0 { "second" } else { "" };
        vec![Step::Send(answer("200 OK", &page("", next)))]
    })
    .await;
    let mut asking = sender(server.container(), WhichPage::default());
    let container = asking.container.clone();
    let first = request(asking, &Tries::at_most(1)).outcome().await;
    let next = first.unwrap().unwrap().next;
    assert_eq!(next.as_ref().map(Marker::text), Some("second"));
    // The next one comes only if it is asked for.
    assert_eq!(server.requests().len(), 1);

    asking = sender(server.container(), WhichPage::default());
    asking.container = container;
    asking.which.marker = next;
    let second = request(asking, &Tries::at_most(1)).outcome().await;
    assert_eq!(second.unwrap().unwrap().next, None);
    let requests = server.requests();
    assert!(!requests[0].contains("marker="));
    assert!(requests[1].contains("marker=second"));
    // The first answer has set a cookie.
    assert!(!requests[1].to_lowercase().contains("cookie"));
}

#[tokio::test]
async fn a_name_keeps_its_spaces() {
    for name in [" a", "a ", " a b ", "a\u{a0}", "\u{3000}a"] {
        assert_eq!(entries(&entry(name, "")).await[0].name, name, "{name:?}");
    }
}

/// No file is missed by it. This one lacks its ETag, and so it cannot be read later.
#[tokio::test]
async fn what_stands_in_a_wrong_place_is_not_used() {
    let written = "<Blob><Etag>1</Etag><Name>a</Name><AccessTier>Archive</AccessTier><Properties><Name>b</Name></Properties></Blob>";
    let of_page = entries(written).await;
    assert_eq!(of_page.len(), 1);
    assert_eq!(of_page[0].name, "a");
    assert_eq!(
        (of_page[0].etag.as_deref(), of_page[0].is_archived),
        (None, false)
    );
}

#[tokio::test]
async fn an_etag_counts_only_with_its_quotes_in_the_right_places() {
    for (written, read) in [
        ("0x8D", Some("0x8D")),
        ("\"0x8D\"", Some("0x8D")),
        ("\"0x8D", None),
        ("0x8D\"", None),
        ("0x\"8D", None),
        ("W/\"0x8D\"", None),
        ("\"\"", None),
        ("\"", None),
    ] {
        let of_page = entries(&entry("a", &format!("<Etag>{written}</Etag>"))).await;
        assert_eq!(of_page[0].etag.as_deref(), read, "{written}");
    }
}

#[tokio::test]
async fn an_entry_can_lack_its_etag_and_its_length() {
    let of_page = entries(&entry("a", "")).await;
    assert_eq!(
        of_page,
        [Entry {
            name: "a".to_owned(),
            length: None,
            etag: None,
            is_archived: false,
        }]
    );
}

#[tokio::test]
async fn only_the_archive_tier_counts_as_archived() {
    for (tier, is_archived) in [("Archive", true), ("Cool", false), ("Later", false)] {
        let of_page = entries(&entry("a", &format!("<AccessTier>{tier}</AccessTier>"))).await;
        assert_eq!(of_page[0].is_archived, is_archived, "{tier}");
    }
}

#[tokio::test]
async fn a_name_is_read_as_storage_means_it() {
    let written = "<Blob><Name>a&amp;b&#x41;%20</Name><Properties/></Blob>\
                   <Blob><Name Encoded=\"true\">a%EF%BF%BE%2541</Name><Properties/></Blob>";
    let names: Vec<_> = entries(written)
        .await
        .into_iter()
        .map(|entry| entry.name)
        .collect();
    assert_eq!(names, ["a&bA%20", "a\u{fffe}%41"]);
}

#[tokio::test]
async fn what_is_no_listing_ends_the_request_at_once() {
    for body in [
        b"sound asleep".to_vec(),
        Vec::new(),
        page("<Blob><Properties/></Blob>", ""),
        page(&entry("", ""), ""),
        page(&entry("<![CDATA[]]>", ""), ""),
        page(&entry("a", "<Content-Length>1.5</Content-Length>"), ""),
        page(&entry("a", "<Content-Length>a</Content-Length>"), ""),
        page(&entry("a", "<Content-Length>-1</Content-Length>"), ""),
        page(
            &entry("a", "<Content-Length>9223372036854775808</Content-Length>"),
            "",
        ),
    ] {
        let server = Server::always(answer("200 OK", &body)).await;
        let strategy = Tries::at_most(5);
        let sender = sender(server.container(), WhichPage::default());
        let outcome = request(sender, &strategy).outcome().await;
        assert_eq!(why_not(outcome), Unusable::Unexpected);
        assert_eq!(server.requests().len(), 1);
        assert_eq!(strategy.heard(), [TryResult::Answered]);
    }
}
