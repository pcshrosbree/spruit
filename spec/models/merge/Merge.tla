-------------------------------- MODULE Merge --------------------------------
(* How a partition group merges its sources: spec/merge.md. "M11" is        *)
(* MERGE-11, "33.3" is decision record 0033, point 3. A source is a number, *)
(* and the numbers are in the order of the ids. A time is a whole number.   *)
EXTENDS Naturals, Integers, Sequences, FiniteSets

CONSTANTS
  Src,       \* the sources, 1 .. n
  Inputs,    \* the possible inputs: a set of functions from Src to sequences
  Seed,      \* the merge time with which a source starts, or -1 (M3)
  Policy,    \* "wait" or "carry"
  Budget,    \* how many events, mode changes and gap items can be held
  Quiet,     \* sources that may stop giving items for ever
  CanCancel, \* TRUE: the consumer can cancel
  Break      \* "none", or the rule that this copy breaks

(* The items of an input: Ev(q) an event enqueued at q; It a mode change or *)
(* gap item; Wm(t) a watermark; End a normal end; Err an error.             *)
Ev(q) == [k |-> "ev", t |-> q]
It    == [k |-> "it", t |-> 0]
Wm(q) == [k |-> "wm", t |-> q]
End   == [k |-> "end", t |-> 0]
Err   == [k |-> "err", t |-> 0]

VARIABLES
  in,      \* the input of this run; it never changes
  pos,     \* how many items the merge has taken from each source
  buf,     \* taken and not yet yielded: events, mode changes and gap items
  wm,      \* the last watermark item of each source, or -1
  mt,      \* the running maximum of each source (M2), or -1
  rt,      \* the release time of the last event received from each source
  passed,  \* the sources that are passed over (M20)
  floor,
  ended,   \* sources whose stream has ended normally
  report,  \* gap items that a stall still has to yield, in the order of ids
  go,      \* a stall has begun, and its event is still to come out
  late,    \* the sources of the items received meanwhile, in the order of receipt
  fin,     \* how far the ending has got
  failed,  \* the source whose error or broken watermark ends the stream
  last,    \* key of the last event released
  asking,  \* the consumer waits for an item
  \* What an observer sees. No rule of the model looks at these.
  nxt,     \* place of the last item yielded of each source
  cnt,     \* events released
  told,    \* sources whose stall was reported since the last event
  was,     \* sources that were passed over at some time in this run
  opass,   \* the sources that are passed over, by the rules alone
  okey,    \* of each source, the release time of each item taken, by the rules alone
  ofloor,  \* the floors, by the rules alone
  stalled, \* the sources that this stall has to report
  olast,   \* key of the last event that came out
  owed,    \* the event for which this stall passes them over
  twice,   \* a source was passed over for the second time
  bad      \* the promises that were broken

merge == <<in, pos, buf, wm, mt, rt, passed, floor, ended, report, go, late, fin,
           failed, last, asking>>
obs   == <<was, opass, okey, ofloor, olast, stalled, owed, twice>>
seen  == <<nxt, cnt, told, obs, bad>>
vars  == <<merge, seen>>

Max(a, b) == IF a > b THEN a ELSE b
Flag(cond, name) == IF cond THEN {name} ELSE {}
KeyLess(a, b) == \/ a.t < b.t
                 \/ a.t = b.t /\ IF Break = "idsReversed" THEN a.s > b.s ELSE a.s < b.s
                 \/ a.t = b.t /\ a.s = b.s /\ a.i < b.i
\* The same order once more, for the promises alone (M11).
Sooner(a, b) == IF a.t # b.t THEN a.t < b.t ELSE IF a.s # b.s THEN a.s < b.s ELSE a.i < b.i
Least(set) == CHOOSE x \in set : \A y \in set \ {x} : KeyLess(x, y)
IsEv(x) == x.k = "ev"
Only(seq, kind) == SelectSeq(seq, LAMBDA x : x.k = kind)

RECURSIVE Sum(_)
Sum(set) == IF set = {} THEN 0
            ELSE LET s == CHOOSE s \in set : TRUE
                 IN Len(buf[s]) + Sum(set \ {s})
Total == Sum(Src)

Holds(s) == \E i \in 1 .. Len(buf[s]) : IsEv(buf[s][i])
Held == {s \in Src : Holds(s)}
FirstEv(s) == buf[s][CHOOSE i \in 1 .. Len(buf[s]) :
                       IsEv(buf[s][i]) /\ \A j \in 1 .. i - 1 : ~IsEv(buf[s][j])]
First == Least({[t |-> FirstEv(s).rt, s |-> s, i |-> FirstEv(s).i] : s \in Held})

Counts(r) == /\ r \notin passed                                       \* M11, M20
             /\ ~(r \in ended /\ ~Holds(r)) \/ Break = "endedStillBlocks"
             /\ ~(Break = "failedLetsGo" /\ r = failed /\ ~Holds(r))   \* M17
\* M10, M20. The release time of the last event received is never before its
\* merge time. A source that has given nothing in this run has none, also on a
\* resume (M13): its checkpoint's merge time is no watermark.
Mark(r) == IF Break = "failedLosesMark" /\ r = failed THEN rt[r] ELSE Max(wm[r], rt[r])
Lets(r, e) == \/ Mark(r) > e.t                                             \* M11
              \/ /\ Mark(r) = e.t
                 /\ r > e.s \/ Break = "tieIgnored"
Blockers == IF Held = {} THEN {}
            ELSE {r \in Src : Counts(r) /\ ~Holds(r) /\ ~Lets(r, First)}
Leading == {s \in Src : buf[s] # <<>> /\ ~IsEv(buf[s][1])}
Free2Release == Held # {} /\ Blockers = {}

Init ==
  /\ in \in Inputs
  /\ pos = [s \in Src |-> 0]     /\ buf = [s \in Src |-> <<>>]
  /\ wm = [s \in Src |-> -1]     /\ mt = Seed
  /\ rt = IF Break = "seedIsMark" THEN Seed ELSE [s \in Src |-> -1]
  /\ passed = {}                 /\ floor = [s \in Src |-> -1]
  /\ ended = {}                  /\ report = <<>>   /\ go = FALSE   /\ late = <<>>
  /\ fin = "no"                  /\ failed = 0
  /\ last = [t |-> -1, s |-> 0, i |-> 0]
  /\ asking = FALSE
  /\ nxt = [s \in Src |-> 0]     /\ cnt = 0
  /\ told = {}  /\ was = {}  /\ bad = {}
  /\ opass = {}  /\ okey = [s \in Src |-> <<>>]  /\ ofloor = [s \in Src |-> -1]
  /\ stalled = {}  /\ owed = <<0, 0>>  /\ twice = FALSE  /\ olast = [t |-> -1, s |-> 0, i |-> 0]

-----------------------------------------------------------------------------
(* The truth, worked out from the inputs alone.                             *)
RECURSIVE TrueTime(_, _)
TrueTime(s, i) ==                                                      \* M2, M3
  LET before == IF i = 1 THEN Seed[s] ELSE TrueTime(s, i - 1)
  IN IF IsEv(in[s][i]) THEN Max(before, in[s][i].t) ELSE before
Breaks(s, i) ==                                                        \* M10
  \E j \in 1 .. i - 1 : /\ in[s][j].k = "wm"
                        /\ \/ IsEv(in[s][i]) /\ TrueTime(s, i) < in[s][j].t
                           \/ in[s][i].k = "wm" /\ in[s][i].t < in[s][j].t
\* An event that keeps every watermark, with nothing before it that broke one.
Good(s, i) == IsEv(in[s][i]) /\ \A j \in 1 .. i : ~Breaks(s, j)
\* The watermark that the first n items of a source give (M10).
TrueMark(r, n) ==
  LET vals == {in[r][j].t : j \in {j \in 1 .. n : in[r][j].k = "wm"}}
              \cup {TrueTime(r, j) : j \in {j \in 1 .. n : IsEv(in[r][j])}}
  IN IF vals = {} THEN -1 ELSE CHOOSE v \in vals : \A w \in vals : v >= w
\* What is held, due, ended and passed over, from the input and the output.
TrueHeld(r) == {j \in nxt[r] + 1 .. pos[r] : Good(r, j)}
TrueKey(r, j) == [t |-> IF Policy = "wait" THEN TrueTime(r, j) ELSE okey[r][j], s |-> r, i |-> j]
TrueFirst(r) == TrueKey(r, CHOOSE j \in TrueHeld(r) : \A k \in TrueHeld(r) : j <= k)
TrueEnd(r) == \E j \in 1 .. pos[r] : in[r][j].k = "end"
TrueDue == {r \in Src : \E j \in nxt[r] + 1 .. pos[r] :
              in[r][j].k = "it" /\ \A k \in TrueHeld(r) : k > j}
TrueRt(r) == IF okey[r] = <<>> THEN -1
             ELSE CHOOSE v \in {-1} \cup {okey[r][j] : j \in 1 .. Len(okey[r])} :
                    \A j \in 1 .. Len(okey[r]) : v >= okey[r][j]
TrueLow(s) == IF s \in opass THEN olast.t + (IF s < olast.s THEN 1 ELSE 0) ELSE ofloor[s]     \* 33.3
\* The sources that keep the event e back (M11, M20), without the merge's own
\* view of who counts, what it holds and what a watermark is.
TrueBlockers(e) ==
  {r \in Src \ {e.s} :
     IF TrueHeld(r) # {} THEN Sooner(TrueFirst(r), e)
     ELSE LET w == Max(TrueMark(r, pos[r]), IF Policy = "carry" THEN TrueRt(r) ELSE -1)
          IN r \notin opass /\ ~TrueEnd(r) /\ ~(w > e.t \/ (w = e.t /\ r > e.s))}
TrueTotal == Cardinality(UNION {{<<r, j>> : j \in {j \in nxt[r] + 1 .. pos[r] : in[r][j].k \in {"ev", "it"}}} : r \in Src})
AllHeld == {r \in Src : TrueHeld(r) # {}}
Earliest == LET keys == {TrueFirst(r) : r \in AllHeld}
            IN CHOOSE x \in keys : \A y \in keys \ {x} : Sooner(x, y)
TrueFree == AllHeld # {} /\ TrueBlockers(Earliest) = {}
\* How many events of all sources come before this one in the one order.
Rank(s, i) == Cardinality(
  {p \in UNION {{<<r, j>> : j \in 1 .. Len(in[r])} : r \in Src} :
     /\ Good(p[1], p[2])
     /\ Sooner([t |-> TrueTime(p[1], p[2]), s |-> p[1], i |-> p[2]],
               [t |-> TrueTime(s, i), s |-> s, i |-> i])})

-----------------------------------------------------------------------------
(* The merge takes an item. It keeps one place free for each source that    *)
(* has given nothing which is still held (M11).                             *)
Arrived(s) == Cardinality({n \in 1 .. Len(late) : late[n] = s})
Place(n) == Cardinality({m \in 1 .. n : late[m] = late[n]})
Waiting == Cardinality({n \in 1 .. Len(late) : in[late[n]][pos[late[n]] + Place(n)].k \in {"ev", "it"}})
Room(s) ==
  LET Came(r) == \E n \in 1 .. Len(late) : late[n] = r /\ in[r][pos[r] + Place(n)].k \in {"ev", "it", "end"}
      others == {r \in Src \ {s} : r \notin ended /\ buf[r] = <<>> /\ ~Came(r)}
      waiting == IF Break = "queueUncounted" THEN 0 ELSE Waiting
  IN Total + waiting + 1 + (IF Break = "noReserve" THEN 0 ELSE Cardinality(others)) <= Budget
More(s) == s \notin ended /\ pos[s] + Arrived(s) < Len(in[s])
\* An end, an error and a watermark need no room.
HasRoom(s) == Room(s) \/ in[s][pos[s] + Arrived(s) + 1].k \notin {"ev", "it"}
\* "mayLeave" is no fault: behind a full memory, the merge may leave a source of
\* which it holds an event unasked, for ever or for a time (95.1).
MustAsk(s) == Break = "mayLeave" => Room(s) \/ ~Holds(s)
\* Between the gap items of a stall and their event, the merge only receives, and
\* acts on it once the event is out, in the order of receipt (M20, 95.3).
CanTake(s) == IF late # <<>> THEN /\ ~go \/ Break = "actsInStall"
                                  /\ s = Head(late) /\ fin \in {"no", "drop"}
              ELSE ~go /\ fin = "no" /\ More(s) /\ HasRoom(s)
\* A watermark of a source that is passed over is left out, if it breaks nothing
\* (open with ITEM-8). So it must not wait in the queue either.
LeftOut(s) == LET x == in[s][pos[s] + Arrived(s) + 1] IN
  /\ s \in passed /\ x.k = "wm" /\ x.t >= wm[s]
  /\ ~\E n \in 1 .. Len(late) : late[n] = s /\ in[s][pos[s] + Place(n)].k = "ev"
Receive(s) ==
  /\ go /\ fin = "no" /\ More(s) /\ HasRoom(s) /\ ~LeftOut(s)
  \* An error or an end is the last that a source gives, and after an error the
  \* merge takes nothing more from any source.
  /\ \A n \in 1 .. Len(late) : in[late[n]][pos[late[n]] + Place(n)].k # "err"
  /\ late' = Append(late, s)
  /\ UNCHANGED <<in, pos, buf, wm, mt, rt, passed, floor, ended, report, go,
                 fin, failed, last, asking, seen>>

Take(s) ==
  LET i == pos[s] + 1
      x == in[s][i]
      m == Max(mt[s], x.t)
      back == s \in passed
      low == IF ~back \/ Break = "notMoved" THEN floor[s]                  \* 33.3
             ELSE last.t + (IF s < last.s /\ Break # "noMillisecond" THEN 1 ELSE 0)
                         + (IF Break = "movedTooFar" THEN 1 ELSE 0)
      r == IF Policy = "wait" THEN m ELSE Max(Max(m, low), rt[s])
      broken == \/ x.k = "ev" /\ (IF Break = "raisedMark" THEN r ELSE m) < wm[s]
                \/ x.k = "wm" /\ x.t < wm[s]
                \/ Break = "equalBreaks" /\ x.k = "wm" /\ x.t = wm[s]
                \/ Break = "markAgainstEvent" /\ x.k = "wm" /\ x.t < mt[s]
  IN
  /\ CanTake(s)
  /\ ~(fin = "no" /\ x.k = "wm" /\ back /\ ~broken)   \* open with ITEM-8, so it is left out
  /\ pos' = [pos EXCEPT ![s] = i]
  /\ late' = IF late = <<>> THEN late ELSE Tail(late)
  \* The observer's own view, from the rules and the output (33.3, M20).
  /\ LET lo == TrueLow(s) IN
     IF Good(s, i) /\ fin # "drop"
                THEN /\ opass' = opass \ {s} /\ ofloor' = [ofloor EXCEPT ![s] = lo]
                     /\ okey' = [okey EXCEPT ![s] = Append(@, Max(Max(TrueTime(s, i), lo), TrueRt(s)))]
     ELSE UNCHANGED <<opass, ofloor>> /\ okey' = [okey EXCEPT ![s] = Append(@, -1)]
  /\ IF fin = "drop"       \* received before the break was found: only what is due counts
     THEN /\ buf' = IF x.k # "it" THEN buf
                    ELSE [buf EXCEPT ![s] = Append(@, [k |-> "it", i |-> i, m |-> 0, rt |-> 0])]
          /\ failed' = IF Break = "laterFailure" /\ x.k = "err" THEN s ELSE failed
          /\ UNCHANGED <<wm, mt, rt, passed, floor, ended, fin, bad>>
     ELSE IF broken /\ Break # "brokenUnseen"
     THEN /\ fin' = "drop" /\ failed' = s
          /\ bad' = bad \cup Flag(go, "P14")
          /\ UNCHANGED <<buf, wm, mt, rt, passed, floor, ended>>
     ELSE CASE x.k = "ev" ->
               /\ buf' = IF \/ Break = "eventLost" /\ Holds(s)
                            \/ Break = "backIsLost" /\ back THEN buf
                         ELSE [buf EXCEPT ![s] = Append(@, [k |-> "ev", i |-> i, m |-> m,
                                       rt |-> IF Break = "movedAgain" /\ back THEN r + 1 ELSE r])]
               /\ mt' = [mt EXCEPT ![s] = m] /\ rt' = [rt EXCEPT ![s] = r]
               /\ passed' = passed \ {s} /\ floor' = [floor EXCEPT ![s] = low]
               \* 33.1: moved no further than it has to be
               /\ bad' = bad \cup Flag(\/ r < m
                                       \/ s \notin was /\ r # m
                                       \/ /\ r > m /\ r - 1 >= rt[s]
                                          /\ Sooner(olast, [t |-> r - 1, s |-> s, i |-> i])
                                       \/ Policy = "carry" /\ r # Max(Max(TrueTime(s, i), TrueLow(s)), TrueRt(s)), "P13")
               /\ UNCHANGED <<wm, ended, fin, failed>>
            [] x.k = "it" ->
               /\ buf' = [buf EXCEPT ![s] = Append(@, [k |-> "it", i |-> i, m |-> 0, rt |-> 0])]
               \* M20: a mode change or gap item does not make a source active
               /\ passed' = IF Break = "itemMakesActive" THEN passed \ {s} ELSE passed
               /\ UNCHANGED <<wm, mt, rt, floor, ended, fin, failed, bad>>
            [] x.k = "wm" ->
               /\ wm' = [wm EXCEPT ![s] = IF Break = "firstMark" /\ @ # -1 THEN @ ELSE x.t]
               /\ UNCHANGED <<buf, mt, rt, passed, floor, ended, fin, failed, bad>>
            [] x.k = "end" ->
               /\ ended' = ended \cup {s}
               /\ UNCHANGED <<buf, wm, mt, rt, passed, floor, fin, failed, bad>>
            [] x.k = "err" ->
               /\ fin' = IF Break = "errorSkipsStep1" THEN "drop" ELSE "release"
               /\ failed' = s
               /\ UNCHANGED <<buf, wm, mt, rt, passed, floor, ended, bad>>
  /\ UNCHANGED <<in, report, go, last, asking, nxt, cnt, told, was, olast, stalled, owed, twice>>

-----------------------------------------------------------------------------
(* The merge yields an item, one for each request.                          *)

Ask == /\ ~asking /\ fin \notin {"over", "cancelled"}
       /\ asking' = TRUE
       /\ UNCHANGED <<in, pos, buf, wm, mt, rt, passed, floor, ended, report,
                      go, late, fin, failed, last, seen>>

NoMore == Flag(fin \in {"over", "cancelled"}, "P4")
\* Places of a source between two places, of one kind.
Skipped(s, a, b, kind) == \E j \in a + 1 .. b - 1 : in[s][j].k = kind

YieldItem(s) == \* M16: a mode change or gap item in its place
  LET x == buf[s][1] IN
  /\ ~go /\ late = <<>> /\ s \in Leading
  /\ \/ asking /\ fin \in {"no", "release", "items"}
     \/ Break = "cancelIgnored" /\ fin = "cancelled"
  /\ asking' = FALSE
  /\ buf' = [buf EXCEPT ![s] = Tail(@)]
  /\ nxt' = [nxt EXCEPT ![s] = x.i]
  /\ bad' = bad \cup NoMore
       \cup Flag(x.i <= nxt[s] \/ Skipped(s, nxt[s], x.i, "it"), "P2")
       \cup Flag(fin # "items" /\ Skipped(s, nxt[s], x.i, "ev"), "P2")
       \cup Flag(told # {}, "P14")
  /\ UNCHANGED <<in, pos, wm, mt, rt, passed, floor, ended, report, go, late, fin,
                 failed, last, cnt, told, obs>>

JumpAhead(s) == \* a broken copy: a waiting item goes before its event
  /\ Break = "itemJumps" /\ asking /\ ~go /\ fin = "no" /\ Len(buf[s]) >= 2
  /\ IsEv(buf[s][1]) /\ ~IsEv(buf[s][2])
  /\ buf' = [buf EXCEPT ![s] = <<@[2], @[1]>> \o SubSeq(@, 3, Len(@))]
  /\ UNCHANGED <<in, pos, wm, mt, rt, passed, floor, ended, report, go, late, fin,
                 failed, last, asking, seen>>

ReleaseFirst == \* M11, M20
  LET e == First
      x == FirstEv(e.s)
      s == e.s
  IN
  /\ asking /\ Held # {} /\ report = <<>> /\ (go \/ late = <<>>)
  /\ fin \in {"no", "release"}
  /\ Leading = {} \/ Break = "releaseBeforeItems"
  /\ Blockers = {}
  /\ asking' = FALSE /\ go' = FALSE
  /\ buf' = [buf EXCEPT ![s] = SelectSeq(@, LAMBDA y : y.i # x.i)]
  /\ last' = (IF Break = "lastNotKept" /\ last.s # 0 THEN last ELSE e) /\ olast' = e
  /\ nxt' = [nxt EXCEPT ![s] = x.i] /\ cnt' = cnt + 1 /\ told' = {}
  /\ bad' = bad \cup NoMore
       \cup Flag(x.i <= nxt[s] \/ Skipped(s, nxt[s], x.i, "ev"), "P1")
       \cup Flag(Skipped(s, nxt[s], x.i, "it"), "P2")
       \cup Flag(~go /\ TrueDue # {}, "P2") \cup Flag(~go /\ TrueDue \ {s} # {}, "P2others")
       \cup Flag(~Good(s, x.i), "P3")
       \cup Flag(\E r \in Src : \E j \in 1 .. pos[r] : Breaks(r, j), "P3")
       \cup Flag(x.m # TrueTime(s, x.i), "P10")
       \* No other source could still give an event that belongs before this one.
       \cup Flag(TrueBlockers(TrueKey(s, x.i)) # {}, "P23")
       \* 95.3: after an error, what is due comes before any event
       \cup Flag(fin = "release" /\ ~go /\ TrueDue # {}, "P22")
       \cup Flag(Policy = "wait" /\ Rank(s, x.i) # cnt, "P10")
       \cup Flag(Policy = "carry" /\ ~Sooner(olast, e), "P12")
       \cup Flag(e.t # TrueKey(s, x.i).t, IF Policy = "wait" THEN "P10" ELSE "P13")
       \* one report for each source that this stall has passed over, and no other
       \cup Flag(told # stalled, "P14")
       \cup (IF stalled # {} /\ owed # <<s, x.i>> THEN {"P14", "P14event"} ELSE {})
  /\ stalled' = {} /\ owed' = <<0, 0>>
  /\ UNCHANGED <<in, pos, wm, mt, rt, passed, floor, ended, report, late, fin, failed,
                 was, opass, okey, ofloor, twice>>

RECURSIVE InOrder(_)
InOrder(set) == IF set = {} THEN <<>>
                ELSE LET s == CHOOSE s \in set : \A r \in set : s <= r
                     IN <<s>> \o InOrder(set \ {s})

Stall == \* the set time has run out while the consumer asks (M20, 33.4)
  /\ Policy = "carry" /\ asking /\ ~go /\ late = <<>> /\ fin = "no" /\ Break # "neverPasses"
  /\ Held # {} /\ Leading = {} /\ Blockers # {}
  /\ LET over == IF Break = "passAllEmpty"
                 THEN {r \in Src : Counts(r) /\ ~Holds(r)} ELSE Blockers IN
     /\ passed' = passed \cup over
     /\ report' = IF Break = "silentPass" THEN <<>>
                   ELSE IF Break = "reportReversed" /\ Cardinality(over) = 2
                   THEN <<InOrder(over)[2], InOrder(over)[1]>> ELSE InOrder(over)
     /\ go' = TRUE
     \* 33.4: every source that keeps the earliest event back, and no other
     /\ owed' = <<Earliest.s, Earliest.i>>
     /\ stalled' = TrueBlockers(Earliest) /\ opass' = opass \cup stalled'
     /\ bad' = bad \cup Flag(over # stalled', "P14")
     /\ was' = was \cup stalled' /\ twice' = (twice \/ stalled' \cap was # {})
  /\ UNCHANGED <<in, pos, buf, wm, mt, rt, floor, ended, late, fin, failed, last,
                 asking, nxt, cnt, told, okey, ofloor, olast>>

YieldStalled == \* 33.5: one gap item for each, right before the event
  /\ asking /\ go /\ report # <<>>
  /\ LET s == Head(report) IN
     /\ report' = Tail(report) /\ asking' = FALSE
     /\ told' = told \cup {s}
     /\ bad' = bad \cup NoMore \cup Flag(s \in told \/ s \notin stalled, "P14")
                   \cup Flag(\E r \in stalled \ told : r < s, "P14")       \* in the order of ids
  /\ UNCHANGED <<in, pos, buf, wm, mt, rt, passed, floor, ended, go, late, fin,
                 failed, last, nxt, cnt, obs>>

GiveUpEvents == \* M17: steps 1 and 2, or a broken watermark without step 1
  /\ late = <<>>
  /\ \/ fin = "drop"
     \/ fin = "release" /\ Leading = {} /\ ~Free2Release /\ (Break = "errorWaits" => Held = {})
  /\ fin' = "items" /\ go' = FALSE /\ report' = <<>>
  \* M17, step 1: after a source's error, what may still be released comes out.
  /\ bad' = bad \cup Flag(/\ in[failed][pos[failed]].k = "err"
                          /\ \A j \in 1 .. pos[failed] : ~Breaks(failed, j)
                          /\ TrueFree \/ TrueDue # {}, "P22")
                \cup Flag(go \/ stalled # {}, "P14")
  /\ buf' = [s \in Src |-> IF Break = "itemsLost" THEN <<>> ELSE Only(buf[s], "it")]
  /\ UNCHANGED <<in, pos, wm, mt, rt, passed, floor, ended,
                 late, failed, last, asking, nxt, cnt, told, obs>>

AnyBreak == \E s \in Src : \E j \in 1 .. pos[s] : Breaks(s, j)
ItemsOf(s, upto) == {j \in 1 .. upto : in[s][j].k = "it"}
YieldEnd == \* M17: step 4, or the normal end
  /\ asking /\ ~go /\ late = <<>> /\ Total = 0
  /\ \/ fin = "items"
     \/ fin = "no" /\ ended = Src
     \/ fin = "no" /\ Break = "endsEarly" /\ ended # {}
  /\ fin' = "over" /\ asking' = FALSE
  /\ bad' = bad \cup NoMore
       \* 5: every mode change and gap item received has come out
       \cup Flag(fin = "items" /\ \E s \in Src :
                   \E j \in ItemsOf(s, pos[s]) : j > nxt[s], "P5")
       \* and no error without a cause
       \* (more can have arrived behind the item that broke the watermark)
       \cup Flag(fin = "items" /\ ~\E j \in 1 .. pos[failed] :
                   in[failed][j].k = "err" \/ Breaks(failed, j), "P3")
       \* 6: a normal end leaves nothing inside, and nothing to come
       \cup Flag(fin = "no" /\ \E s \in Src : \/ ~TrueEnd(s)
                   \/ \E j \in nxt[s] + 1 .. Len(in[s]) : in[s][j].k \in {"ev", "it"}, "P6")
       \* a break that was taken in is never passed over in silence
       \cup Flag(fin = "no" /\ \E s \in Src : \E j \in 1 .. pos[s] : Breaks(s, j), "P3")
  /\ UNCHANGED <<in, pos, buf, wm, mt, rt, passed, floor, ended, report, go, late,
                 failed, last, nxt, cnt, told, obs>>

Cancel == \* 32.4: at once, also between a stall's gap item and its event
  /\ CanCancel /\ fin \notin {"over", "cancelled"}
  /\ fin' = "cancelled"
  /\ asking' = FALSE
  /\ UNCHANGED <<in, pos, buf, wm, mt, rt, passed, floor, ended, report, go, late,
                 failed, last, seen>>

-----------------------------------------------------------------------------
Yield == \/ \E s \in Src : YieldItem(s)
         \/ ReleaseFirst \/ YieldStalled \/ GiveUpEvents \/ YieldEnd
Next == \/ \E s \in Src : Take(s) \/ Receive(s) \/ JumpAhead(s)
        \/ Ask \/ Yield \/ Stall \/ Cancel

Fairness == /\ WF_vars(Ask) /\ WF_vars(Yield) /\ WF_vars(Stall)
            /\ \A s \in Src \ Quiet : WF_vars(MustAsk(s) /\ Take(s))
            /\ \A s \in Src : WF_vars(late # <<>> /\ Take(s))     \* it is received already
Spec == Init /\ [][Next]_vars /\ Fairness

-----------------------------------------------------------------------------
P1  == "P1" \notin bad
P2  == "P2" \notin bad
P2others == "P2others" \notin bad
P3  == "P3" \notin bad
P3found == fin = "no" => ~AnyBreak          \* found as soon as it is taken in
P4  == "P4" \notin bad
P5  == "P5" \notin bad
P6  == "P6" \notin bad
P7  == Total + Waiting <= Budget
P8  == (asking /\ fin = "no" /\ ~go /\ late = <<>> /\ TrueDue = {})
         => TrueTotal + Cardinality({s \in Src : TrueHeld(s) = {} /\ ~TrueEnd(s)}) <= Budget
P10 == "P10" \notin bad
P12 == "P12" \notin bad
P13 == "P13" \notin bad
P14 == "P14" \notin bad
P14event == "P14event" \notin bad
P22 == "P22" \notin bad
P23 == "P23" \notin bad
P25 == (fin \in {"no", "release"} /\ late = <<>> /\ TrueFree) => Free2Release
\* While an event is held and none is released, no source begins to block.
P15 == [][ (Held # {} /\ fin = "no" /\ fin' = "no" /\ cnt' = cnt)
             => Blockers' \subseteq Blockers ]_vars

Done == fin \in {"over", "cancelled"}
ErrorIn == \E s \in Src : \E j \in 1 .. pos[s] + Arrived(s) : in[s][j].k = "err"
P9  == (ErrorIn \/ fin \in {"release", "drop", "items"}) ~> Done
Heard == <>Done                    \* the program hears of a source's error
P11 == <>Done                      \* no quiet source, and all inputs end
EventIn == AllHeld # {} \/ \E n \in 1 .. Len(late) : IsEv(in[late[n]][pos[late[n]] + Place(n)])
\* The most events of one input, and the longest one of a source.
MostEvents == LET N(f) == Cardinality(UNION {{<<s, i>> : i \in {i \in 1 .. Len(f[s]) : IsEv(f[s][i])}} : s \in Src})
              IN CHOOSE n \in 0 .. 20 : (\E f \in Inputs : N(f) = n) /\ \A f \in Inputs : N(f) <= n
Longest == CHOOSE n \in 0 .. 20 : (\E f \in Inputs, s \in Src : Len(f[s]) = n) /\ \A f \in Inputs, s \in Src : Len(f[s]) <= n
P16 == \A n \in 0 .. MostEvents : (EventIn /\ cnt = n) ~> (cnt > n \/ Done)
\* Every event that the merge has taken comes out, also from a source that was
\* passed over and came back.
P16back == \A s \in Src : \A i \in 1 .. Longest :
             (i <= Len(in[s]) /\ pos[s] + Arrived(s) >= i /\ IsEv(in[s][i])) ~> (nxt[s] >= i \/ Done)

\* If failures of more than one source arrive during one stall, the first ends the stream.
FailsAt(n) == LET i == pos[late[n]] + Place(n) IN in[late[n]][i].k = "err" \/ Breaks(late[n], i)
FirstToFail(s) == \E n \in 1 .. Len(late) : late[n] = s /\ FailsAt(n) /\ \A m \in 1 .. n - 1 : ~FailsAt(m)
P26 == \A s \in Src : (fin = "no" /\ FirstToFail(s)) ~> (fin = "over" /\ failed = s)
R12 == ~(\E n, m \in 1 .. Len(late) : n < m /\ late[n] # late[m] /\ FailsAt(n) /\ FailsAt(m))   \* two such failures

(* Reached at all? Each of these has to be reported as broken.              *)
R1 == ~(\E s \in Src : \E i \in 1 .. Len(buf[s]) : buf[s][i].k = "ev" /\ buf[s][i].rt > buf[s][i].m)
R2 == ~(Len(report) >= 2)                    \* two passed over at once
R3 == ~twice                                 \* passed over, back, again
R4 == ~(fin = "release" /\ Free2Release)     \* an error while an event may go out
R5 == ~(fin = "items" /\ Total > 0)          \* items that wait at the end
R6 == ~(fin = "cancelled" /\ go /\ told # {}) \* cancelled inside a stall's step
R7 == ~(fin = "release" /\ failed \in passed) \* a passed source fails
R8 == ~(Total = Budget)                      \* the memory is full
\* What arrives after a stall's first gap item and before its event: an error, and
\* a second item. They look at the step itself.
ArrivesAs(kind) == /\ told # {} /\ Len(late') > Len(late)
                   /\ LET s == late'[Len(late')] IN in[s][pos[s] + Arrived(s) + 1].k \in kind
R10 == [][~ArrivesAs({"err"})]_vars
R11 == [][~(ArrivesAs({"ev", "it", "wm", "end", "err"}) /\ late # <<>>)]_vars
R9 == ~(passed # {} /\ ended = Src)          \* a passed source ends normally
=============================================================================
