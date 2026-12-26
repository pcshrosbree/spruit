------------------------------- MODULE MCMerge -------------------------------
(* The example inputs for Merge.tla. Each source gets one of the shapes, and *)
(* a run begins with every combination.                                      *)
EXTENDS Merge

A1 == <<Ev(0), Ev(2), End>>                 \* plain
A2 == <<Ev(1), It, Ev(1), End>>             \* a gap item between equal times
A3 == <<Ev(2), Ev(0), It, End>>             \* the time goes back (M2)
A4 == <<It, Ev(1), End>>                    \* an item before the first event
A5 == <<End>>                               \* an unused partition that ends
A6 == <<Wm(1), Ev(1), It, Ev(3), End>>      \* a watermark of its own
A7 == <<>>                                  \* quiet from the start
A8 == <<Ev(1), It>>                         \* quiet after an item
A9 == <<Ev(2), Wm(1), Ev(3), End>>         \* a watermark behind its own event (M10)
B1 == <<Ev(1), Err>>                        \* an error
B2 == <<Err>>
B3 == <<Wm(2), Ev(1), End>>                 \* breaks its watermark (M10)
B4 == <<Wm(2), Wm(1), End>>                 \* a watermark that goes back
C1 == <<Ev(2), Wm(1), Ev(0), End>>          \* an event after it whose own time is earlier
C2 == <<Ev(1), It, It, Err>>                \* two items behind an event, then an error
C3 == <<It, Ev(2), Err>>                    \* an item before the first event, then an error
C4 == <<Ev(3), Wm(2), Wm(1), End>>          \* breaks a watermark behind its own event

Ends  == {A1, A2, A3, A4, A5, A6, A9}
All3  == Ends \cup {A7, A8}
Fails == {B1, B2, B3, B4}

Every     == [Src -> All3]
AllEnd    == [Src -> Ends]
OneFails  == {f \in [Src -> {A1, A3, A6, A8} \cup Fails] :
                Cardinality({s \in Src : f[s] \in Fails}) = 1}
Two       == [Src -> {A1, A2, A3, A6, A8}]

Three     == [Src -> {A1, A3, A8}]
ThreeItem == [Src -> {A2, A4, A7}]
\* Full memory: source 1 fails behind its events, and source 2 gives nothing.
ErrorNext   == {<< <<Ev(0), Ev(1), Err>>, <<>> >>}
ErrorBehind == {<< <<Ev(0), Ev(1), Ev(2), Err>>, <<>> >>}
FailOrEnd   == [Src -> {A1, A3, A5, A7, B1, B2, <<Ev(0), Ev(1), Ev(2), Err>>}]
NoMarks   == [Src -> {A1, A2, A3, A4, A5, A7, A8}]
Behind    == [Src -> {A1, A2, A9}]
Behind2   == [Src -> {A1, A2, A9, C1}]
MoreFail  == {f \in [Src -> {A1, A3, A8, B4, C2, C3, C4}] :
                Cardinality({s \in Src : f[s] \in {B4, C2, C3, C4}}) = 1}
ThreeFail == {f \in [Src -> {<<Ev(0), End>>, A7, B4, C2, C3}] :
                Cardinality({s \in Src : f[s] \in {B4, C2, C3}}) = 1}
\* Watermark items that go forward or repeat, and an item behind one (M16).
D1 == <<Wm(1), Wm(2), Ev(1), End>>          \* the event breaks the second one
D2 == <<Wm(1), Wm(1), Ev(1), It, End>>
D3 == <<Ev(0), Wm(2), It, End>>
D4 == <<Wm(1), Wm(2), Ev(2), End>>
D5 == <<Wm(1), Wm(2), Wm(1), End>>          \* the third one goes back behind the second
D6 == <<Ev(0), Wm(1), Ev(0), End>>          \* breaks it, also if its release time is later
D7 == <<Wm(2), Err>>                        \* an error behind a watermark
Marks     == [Src -> {A1, D2, D3, D4}]
MarksFail == {f \in [Src -> {A1, A5, <<Ev(1), End>>, D3, D1, D5, D6, D7}] :
                Cardinality({s \in Src : f[s] \in {D1, D5, D6, D7}}) = 1}
\* More than one source can fail, by an error or by a broken watermark.
TwoFail   == [Src -> {A1, B1, B2, B3, B4, C4, D7}]
\* A source that gives an event and a watermark, and then fails.
E1 == <<Ev(0), Wm(2), Err>>
E2 == <<Ev(2), Wm(1), Err>>
MarkedFail == {f \in [Src -> {A1, A2, A5, <<Ev(1), End>>, E1, E2}] :
                 Cardinality({s \in Src : f[s] \in {E1, E2}}) = 1}
\* All end, and none has a watermark item (one of a source that is passed over is left out).
PlainEnd == [Src -> {A1, A2, A3, A4, A5}]
\* Something stands behind a broken watermark, or before it.
G1 == <<Wm(2), Wm(1), Err>>
G2 == <<Wm(2), Ev(1), Err>>
G3 == <<Wm(2), Ev(1), It, End>>
G4 == <<Ev(2), It, Wm(3), Ev(1), End>>
BehindBreak == {f \in [Src -> {G1, G2, G3, G4, A2, A7, A8, <<Ev(2), End>>, <<Ev(2), Ev(3), End>>}] :
                  Cardinality({s \in Src : f[s] \in {G1, G2, G3, G4}}) = 1}
\* Items without events, an item behind a watermark, two items with an event between
\* them; and both sources can fail.
ItemsFail == [Src -> {<<It, End>>, <<It, Err>>, <<Ev(1), It, Err>>, G3, <<Wm(2), It, Ev(2), End>>,
                      <<Ev(0), It, Ev(2), It, End>>, <<Ev(1), Err>>, <<Ev(0), Ev(1), End>>}]
\* Source 1's event is moved past its own later watermark, and source 2 has one more event.
Moved     == {<< <<Ev(0), Wm(2), End>>, <<Ev(2), Ev(2), End>> >>, << <<Ev(0), Wm(2), It, Ev(2), End>>, <<Ev(2), Ev(2), End>> >>}
SilentEnd == {<< <<Wm(2), Wm(1), End>>, <<End>> >>}
\* Full memory: a broken watermark behind an event, and source 2 gives nothing.
MarkNext  == {<< <<Ev(0), Wm(2), Wm(1), End>>, <<>> >>}
\* On a resume, the saved merge time can lift an event over a watermark (M3).
Resumed   == [Src -> {A1, A7, B1, B3, D3, <<Ev(1), End>>, <<Ev(2), End>>, <<Wm(1), Ev(0), End>>}]
ResumedEnd == [Src -> {A1, A5, B3, <<Ev(1), It, End>>}]
\* Three sources: ties of a watermark and an event, unused partitions, and more than one failure.
ThreeTie  == [Src -> {<<Ev(2), End>>, <<Wm(2), End>>, A5, A7}]
ThreeMore == [Src -> {B1, B4, A5, <<Ev(0), It, End>>}]
ThreeLive == [Src -> {<<Ev(1), End>>, <<Ev(0)>>, <<Ev(1), Ev(2)>>, A7}]
ThreeEnd  == [Src -> {A5, <<Ev(0), End>>, <<It, Ev(1), End>>}]
SeedSecond == [s \in Src |-> IF s = 2 THEN 2 ELSE -1]
SeedAll == [s \in Src |-> 2]
\* Source 1 breaks its watermark, and another source fails, both in one stall.
TwoInStall   == {<< <<Wm(2), Wm(1), End>>, <<Ev(2), Err>> >>, << <<Wm(2), Ev(1), It, End>>, <<Ev(2), Ev(3), Err>> >>}
ThreeInStall == {<< <<Wm(2), Wm(1), End>>, <<Wm(2), Err>>, <<Ev(3), End>> >>}
Seeded == [s \in Src |-> IF s = 1 THEN 2 ELSE -1]
NoSeed == [s \in Src |-> -1]
=============================================================================
