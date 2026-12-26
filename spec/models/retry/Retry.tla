------------------------------- MODULE Retry -------------------------------
(* How Spruit asks a retry strategy, and how each request to storage ends.  *)
(* "90.5" means decision record 0090, point 5. There is no clock here:      *)
(* "the time is up" can come at any moment. The waits are in Waits.tla.     *)
EXTENDS Naturals, FiniteSets, Sequences

CONSTANTS
  Req,          \* requests to storage, a set of numbers from 1 to 9
  MaxFail,      \* at most this many failed tries of one request; the try after
                \* them comes to an end only when the service works again
  MaxExpire,    \* how often a token can run out, all together
  MaxDown,      \* how often a service that works can fail again
  Rooms,        \* how many requests have room in memory at the same time
  Hog,          \* TRUE: something else holds one room, perhaps for ever
  Limited,      \* the requests that have a limit; the others have none (85.3)
  LimitInRoom,  \* TRUE: the limit runs while a request waits for room (93.11)
  PreToken,     \* FALSE: no token is needed before a try; storage can demand one
                \* in the middle of it (93.2)
  TokenMode,    \* one shared token request (93.1); if its beginner stops:
                \*   "lives" goes on for the others, "restart" another begins
                \*   a new one, "failall" the others fail, "left" nothing
  Willing,      \* TRUE: a strategy that is asked again and again says yes in
                \* the end, each time (promise 13)
  Strategy,     \* "any", "never" (always says no), or "breaker" (0090)
  WorkedBefore, \* TRUE: the hub has had a token and found the account
  Recovers,     \* TRUE: storage and the token service work again some time
  Trickle,      \* the requests whose try need not come to an end: a server
                \* that sends single bytes, or a token fetch (10) that hangs
  CanCancel,    \* the requests that the program can cancel
  TrackOrder,   \* TRUE: remember the order of answer, limit, cancellation
  Break         \* "none", or the rule that this copy breaks

VARIABLES
  pc,       \* where each request is
  gen,      \* with the slot, the number of a request (90.1)
  fails,    \* count of failed tries (86.6)
  res,      \* the result that the next Ended gives
  out,      \* how the request ended, or "none"
  room,     \* requests that have been given room
  hog,      \* the something else still holds its room
  valid,    \* the token is there and has not run out
  starter,  \* the request that began the token request
  tokFail,  \* requests that have heard that they get no token
  up, canc, \* the time is up; the program has cancelled
  down,     \* storage or the token service does not work
  everTok, everName, \* 85.11, 87.6
  budget,   \* how often a token can still run out, and a service fail again
  brk,      \* the state of the breaker
  \* What an observer sees. No rule of the model looks at these.
  mon,      \* the last call for this request, as the strategy sees it
  key,      \* number and count with which the wait was granted
  truth,    \* the outcome of the try that is under way, once known
  again,    \* the last failure allows another try
  probe,    \* let through by a breaker that is testing, and not Ended yet
  legit,    \* requests that have a reason of their own to fail: their wait for
            \* the token was too long, or the fetch that they needed failed
  ends,     \* how often the request ended
  ord,      \* order of the events, if TrackOrder
  bad       \* the promises that were broken

spruit == <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
            up, canc, down, everTok, everName, budget, brk>>
seen   == <<mon, key, truth, again, probe, legit, ends, ord, bad>>
vars   == <<spruit, seen>>

Tok(r)  == 10
Toks    == {Tok(r) : r \in Req}
All     == Req \cup Toks
IsTok(i) == i >= 10
Service(i) == IF IsTok(i) THEN "token" ELSE "storage"
Key(i)  == IF Break = "noNumber" THEN <<0, 0, fails[i]>>
           ELSE IF Break = "freshNumber" THEN <<i, 10 * gen[i] + fails[i], fails[i]>>
                                 ELSE <<i, gen[i], fails[i]>>
Flag(cond, name) == IF cond THEN {name} ELSE {}

Live(r)  == pc[r] \notin {"idle", "done"}
Free     == Rooms - (IF hog THEN 1 ELSE 0)
                  - Cardinality({r \in room : pc[r] # "done"})
Lacks(r) == /\ PreToken /\ ~valid[Tok(r)] /\ r \notin tokFail
            /\ (r \in room \/ Break = "roomLate")       \* room before the token
            /\ pc[r] \in {"prep", "renew"}
                 \cup (IF Break = "tokenLate" THEN {"cleared"} ELSE {})
                 \cup (IF Break = "joinInTry" THEN {"signin"} ELSE {})
StopReq(r) == canc[r] \/ up[r]
Stop(i) == IF ~IsTok(i) THEN StopReq(i)
           ELSE IF TokenMode = "lives"
                THEN \A r \in Req : ~(Lacks(r) /\ ~StopReq(r))
                ELSE StopReq(starter[i])

Needers(t) == {r \in Req : Tok(r) = t /\ Lacks(r)}

Init ==
  /\ pc = [i \in All |-> "idle"]     /\ gen = [i \in All |-> 0]
  /\ fails = [i \in All |-> 0]       /\ res = [i \in All |-> "none"]
  /\ out = [i \in All |-> "none"]    /\ room = {}   /\ hog = Hog
  /\ valid = [t \in Toks |-> FALSE]  /\ starter = [t \in Toks |-> 1]
  /\ tokFail = {}
  /\ up = [r \in Req |-> FALSE]      /\ canc = [r \in Req |-> FALSE]
  /\ down \in [{"storage", "token"} -> BOOLEAN]
  /\ everTok = WorkedBefore          /\ everName = WorkedBefore
  /\ budget = [exp |-> MaxExpire, down |-> MaxDown]
  /\ brk = [st |-> "closed", rested |-> FALSE, key |-> <<0, 0, 0>>]
  /\ mon = [i \in All |-> "none"]    /\ key = [i \in All |-> <<0, 0, 0>>]
  /\ truth = [i \in All |-> "none"]  /\ again = [i \in All |-> TRUE]
  /\ probe = {}  /\ legit = {}       /\ ends = [i \in All |-> 0]
  /\ ord = [r \in Req |-> <<>>]      /\ bad = {}

Note(i, what) == ord' = IF TrackOrder /\ i \in Req
                        THEN [ord EXCEPT ![i] = Append(@, what)] ELSE ord

(* A request ends. If a wait was granted, its Ended still has to come.      *)
Owed(i) == pc[i] \in {"may", "waiting", "renew", "cleared", "sent", "signin", "trickle", "arrived", "tell"}
EndAs(i, how, result) ==
  /\ out' = [out EXCEPT ![i] = how]
  /\ ends' = [ends EXCEPT ![i] = IF @ < 2 THEN @ + 1 ELSE @]
  /\ pc' = [pc EXCEPT ![i] = IF Owed(i) THEN "tell"
                             ELSE IF IsTok(i) THEN "done" ELSE "ended"]
  /\ res' = [res EXCEPT ![i] = IF Owed(i) THEN result ELSE @]

-----------------------------------------------------------------------------
(* What Spruit does.                                                        *)

Begin(r) == \* the program asks for an item that needs this request (85.4)
  /\ pc[r] = "idle"
  /\ pc' = [pc EXCEPT ![r] = "prep"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

TakeRoom(r) == \* 90.5, and 0072 point 10: room before the strategy is asked
  /\ pc[r] = (IF Break = "roomLate" THEN "cleared" ELSE "prep")
  /\ r \notin room /\ Free > 0 /\ ~Stop(r) /\ r \notin tokFail
  /\ room' = room \cup {r}
  /\ UNCHANGED <<pc, gen, fails, res, out, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

BeginToken(r) == \* 90.5: the token request asks the strategy by itself
  LET t == Tok(r) IN
  /\ Lacks(r) /\ ~Stop(r) /\ pc[t] = "idle"
  /\ pc' = [pc EXCEPT ![t] = "prep"]
  /\ starter' = [starter EXCEPT ![t] = r]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

NoToken(r) == \* 90.5: it cannot get a token, so it fails without MaySend, also if
  \* the token then comes for others. A cancellation goes first (85.13).
  /\ r \in tokFail /\ out[r] = "none" /\ ~canc[r]
  /\ pc[r] \in {"prep", "renew", "cleared", "signin"}
  /\ EndAs(r, "notoken", "Abandoned")
  /\ bad' = bad \cup Flag(r \notin legit, "P18")
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, tokFail, up, canc,
                 down, everTok, everName, budget, brk,
                 mon, key, truth, again, probe, legit, ord>>

Ready(i) == IF IsTok(i) THEN TRUE
            ELSE /\ (valid[Tok(i)] \/ ~PreToken \/ Break = "tokenLate")
                 /\ (i \in room \/ Break = "roomLate")

CallWaitBefore(i) == \* 86.4: before every try, the first one too
  /\ pc[i] = "prep" /\ Ready(i) /\ ~Stop(i) /\ i \notin tokFail
  /\ pc' = [pc EXCEPT ![i] = "asking"]
  /\ mon' = [mon EXCEPT ![i] = "asked"]
  /\ bad' = bad
       \cup Flag(mon[i] \in {"granted", "may", "yes", "no", "sent"}, "P2")
       \cup Flag(mon[i] \in {"granted", "may", "yes", "no", "sent"}, "P3")
       \cup Flag(\E j \in All \ {i} : /\ pc[j] \notin {"idle", "ended", "done"}
                                      /\ SubSeq(Key(j), 1, 2) = SubSeq(Key(i), 1, 2),
                 "P3")                    \* 90.1: the number, whatever the count
       \* nor the number of the request that had this slot before
       \cup Flag(mon[i] = "none" /\ SubSeq(key[i], 1, 2) = SubSeq(Key(i), 1, 2), "P3")
       \cup Flag(mon[i] = "over" \/ out[i] # "none", "P5")
       \cup Flag(~again[i], "P7")
       \cup Flag(/\ mon[i] = "told" /\ res[i] = "Abandoned"
                 /\ key[i] # Key(i), "P3")                    \* 90.3
       \cup Flag(/\ mon[i] = "told" /\ res[i] = "Failed"        \* 86.6
                 /\ Key(i) # <<key[i][1], key[i][2], key[i][3] + 1>>, "P3")
       \cup Flag(~IsTok(i) /\ ~((valid[Tok(i)] \/ ~PreToken) /\ i \in room), "P9")
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk,
                 key, truth, again, probe, legit, ends, ord>>

GiveUp(i) == \* the strategy answers null: the request fails at once (86.4)
  /\ pc[i] = "asking" /\ Strategy \in {"any", "never"}
  /\ mon' = [mon EXCEPT ![i] = "over"]
  /\ IF Break = "askAfterGiveUp"
     THEN /\ pc' = [pc EXCEPT ![i] = "prep"] /\ UNCHANGED <<out, res, ends>>
     ELSE EndAs(i, "gaveup", "none")
  /\ tokFail' = tokFail \cup (IF IsTok(i) THEN Needers(i) ELSE {})
  /\ legit' = legit \cup (IF IsTok(i) THEN Needers(i) ELSE {})
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, up, canc,
                 down, everTok, everName, budget, brk,
                 key, truth, again, probe, ord, bad>>

Grant(i) == \* a wait that fits, also one of zero, also if a stop came meanwhile
  /\ pc[i] = "asking"
  /\ pc' = [pc EXCEPT ![i] = "waiting"]
  /\ mon' = [mon EXCEPT ![i] = "granted"]
  /\ key' = [key EXCEPT ![i] = Key(i)]
  /\ truth' = [truth EXCEPT ![i] = "none"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk,
                 again, probe, legit, ends, ord, bad>>

GrantBeyond(i) == \* the wait does not end before the limit: fails at once (86.7,
                  \* 93.5), and the granted wait still gets its Ended (86.5)
  /\ pc[i] = "asking"
  /\ IF IsTok(i) THEN TokenMode # "lives" /\ Needers(i) \cap Limited # {}
                 ELSE i \in Limited
  /\ out' = [out EXCEPT ![i] = "beyond"]
  /\ ends' = [ends EXCEPT ![i] = @ + 1]
  /\ res' = [res EXCEPT ![i] = "Abandoned"]
  /\ pc' = [pc EXCEPT ![i] = IF Break # "beyondUntold" THEN "tell"
                             ELSE IF IsTok(i) THEN "done" ELSE "ended"]
  /\ mon' = [mon EXCEPT ![i] = "granted"]
  /\ key' = [key EXCEPT ![i] = Key(i)]
  /\ truth' = [truth EXCEPT ![i] = "none"]
  /\ tokFail' = tokFail \cup (IF IsTok(i) THEN Needers(i) ELSE {})
  /\ legit' = legit \cup (IF IsTok(i) THEN Needers(i) \cap Limited ELSE {i})
  /\ bad' = bad \cup Flag(IsTok(i) /\ \E r \in Needers(i) \ Limited : ~StopReq(r), "P18")
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, up, canc, down,
                 everTok, everName, budget, brk, again, probe, ord>>

\* Some requests end over a wait for the shared token, in one step (93.1).
EndedBy(S, p) == IF Break = "lateStillSends" THEN p
                 ELSE [i \in All |-> IF i \notin S THEN p[i]
                                    ELSE IF Owed(i) THEN "tell" ELSE "ended"]
OutBy(S, o) == IF Break = "lateStillSends" THEN o
               ELSE [i \in All |-> IF i \in S THEN "beyond" ELSE o[i]]
EndsBy(S, e) == IF Break = "lateStillSends" THEN e
                ELSE [i \in All |-> IF i \in S THEN e[i] + 1 ELSE e[i]]
ResBy(S, x) == [i \in All |-> IF i \in S /\ Owed(i) THEN "Abandoned" ELSE x[i]]

GrantBeyondShared(t) == \* a wait for the shared token that is too long for some
  \* of the requests that need it, S: each limit counts only for its own (93.1)
  /\ pc[t] = "asking" /\ IsTok(t) /\ TokenMode = "lives"
  /\ \E S \in SUBSET {r \in Needers(t) \cap Limited : ~StopReq(r)} :
       LET others == {r \in Needers(t) \ S : ~StopReq(r)}
           all == others = {} \/ Break = "beyondForAll" IN
       /\ S # {}
       /\ pc' = EndedBy(S, [pc EXCEPT ![t] = IF all THEN "tell" ELSE "waiting"])
       /\ out' = OutBy(S, [out EXCEPT ![t] = IF all THEN "beyond" ELSE @])
       /\ ends' = EndsBy(S, [ends EXCEPT ![t] = IF all THEN @ + 1 ELSE @])
       /\ res' = ResBy(S, [res EXCEPT ![t] = IF all THEN "Abandoned" ELSE @])
       /\ tokFail' = tokFail \cup (IF Break = "beyondForAll" THEN others ELSE {})
       /\ legit' = legit \cup S
       /\ bad' = bad \cup Flag(all /\ others # {}, "P18")
  /\ mon' = [mon EXCEPT ![t] = "granted"]
  /\ key' = [key EXCEPT ![t] = Key(t)]
  /\ truth' = [truth EXCEPT ![t] = "none"]
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, up, canc, down,
                 everTok, everName, budget, brk, again, probe, ord>>

JoinsTooLate(r) == \* 93.1: a request that joins during a wait for the token, and
  \* the rest of that wait is too long for it, fails by itself. The model lets
  \* this happen to any request that waits then: more cases, never fewer.
  /\ r \in Limited /\ TokenMode = "lives" /\ pc[Tok(r)] = "waiting"
  /\ Lacks(r) /\ ~StopReq(r) /\ out[r] = "none" /\ r \notin legit
  /\ pc' = EndedBy({r}, pc) /\ out' = OutBy({r}, out)
  /\ ends' = EndsBy({r}, ends) /\ res' = ResBy({r}, res)
  /\ legit' = legit \cup {r}
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, tokFail, up, canc,
                 down, everTok, everName, budget, brk,
                 mon, key, truth, again, probe, ord, bad>>

NeedsNew(i) == ~IsTok(i) /\ PreToken /\ ~valid[Tok(i)] /\ Break # "tokenLate"

RenewToken(i) == \* the token ran out during the wait (90.5)
  /\ pc[i] = "waiting" /\ NeedsNew(i) /\ ~Stop(i)
  /\ Break # "staleToken"
  /\ pc' = [pc EXCEPT ![i] = "renew"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

CallMaySend(i) == \* 90.2: right after the wait, unless the request has ended
  /\ pc[i] \in {"waiting", "renew"}
  /\ ~Stop(i) /\ i \notin tokFail
  /\ ~NeedsNew(i) \/ Break = "staleToken"
  /\ IF Break = "skipMaySend"
     THEN pc' = [pc EXCEPT ![i] = "cleared"] /\ UNCHANGED <<mon, bad>>
     ELSE /\ pc' = [pc EXCEPT ![i] = "may"]
          /\ mon' = [mon EXCEPT ![i] = "may"]
          /\ bad' = bad \cup Flag(mon[i] # "granted", "P3")
               \cup Flag(mon[i] # "granted", "P4")
               \cup Flag(out[i] # "none", "P5")
               \cup Flag(~IsTok(i) /\ PreToken /\ ~valid[Tok(i)], "P9")
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk,
                 key, truth, again, probe, legit, ends, ord>>

(* The breaker of 0090, "Consequences": it chooses the one request in       *)
(* MaySend, remembers its number and count, and looks only at that Ended.   *)
Picks == Strategy = "breaker" /\ brk.st = "open" /\ brk.rested
CanYes == \/ Strategy = "any"
          \/ Strategy = "breaker" /\ (brk.st = "closed" \/ Picks)
          \/ Strategy = "breaker" /\ Break = "yesWhileTesting" /\ brk.st = "testing"
          \/ Strategy = "breaker" /\ Break = "yesBeforeRest" /\ brk.st = "open"
CanNo  == \/ Strategy \in {"any", "never"}
          \/ Strategy = "breaker" /\ ~(brk.st = "closed" \/ Picks)

SayYes(i) ==
  /\ pc[i] = "may" /\ CanYes
  /\ pc' = [pc EXCEPT ![i] = "cleared"]
  /\ mon' = [mon EXCEPT ![i] = "yes"]
  /\ brk' = IF Picks \/ (Break = "yesBeforeRest" /\ brk.st = "open") THEN [st |-> "testing", rested |-> FALSE, key |-> Key(i)]
                     ELSE brk
  \* Whoever is let through by a breaker that is not closed is being tested.
  /\ probe' = IF Strategy = "breaker" /\ brk.st # "closed" THEN probe \cup {i} ELSE probe
  /\ bad' = bad \cup Flag(probe # {}, "P15")
                \cup Flag(Strategy = "breaker" /\ brk.st = "open" /\ ~brk.rested, "P15")
                \cup Flag(mon[i] # "may", "P4")
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget,
                 key, truth, again, legit, ends, ord>>

SayNo(i) == \* 90.3: nothing goes out, and the wait ended as Abandoned
  /\ pc[i] = "may" /\ CanNo
  /\ pc' = [pc EXCEPT ![i] = IF Break = "sendAfterNo" THEN "cleared" ELSE "tell"]
  /\ res' = [res EXCEPT ![i] = "Abandoned"]
  /\ mon' = [mon EXCEPT ![i] = "no"]
  /\ UNCHANGED <<gen, fails, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk,
                 key, truth, again, probe, legit, ends, ord, bad>>

Send(i) == \* 86.7: Spruit looks at the limit and a cancellation before it sends
  /\ pc[i] = "cleared"
  /\ ~Stop(i) \/ Break = "lookOnlyBefore"
  /\ IF IsTok(i) THEN TRUE
     ELSE i \in room /\ (Break = "tokenLate" => valid[Tok(i)])
  /\ pc' = [pc EXCEPT ![i] = "sent"]
  /\ mon' = [mon EXCEPT ![i] = "sent"]
  /\ bad' = bad \cup Flag(mon[i] # "yes", "P4")
                \cup Flag(Stop(i), "P6")
                \cup Flag(i \in legit, "P21")
                \cup Flag(~again[i], "P7")
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk,
                 key, truth, again, probe, legit, ends, ord>>

StopNow(i) == \* the time is up, or the program cancelled: ends at once (85.13)
  /\ Stop(i)
  /\ pc[i] \in {"prep", "waiting", "renew", "cleared", "sent", "signin", "trickle", "pause"}
       \cup (IF Break = "endTwice" THEN {"tell"} ELSE {})
       \cup (IF Break = "endedInside" THEN {"may"} ELSE {})
       \cup (IF Break = "stopBeatsAnswer" THEN {"arrived"} ELSE {})
  /\ out[i] = "none" \/ Break = "endTwice"
  \* 93.9: a cancellation goes before the end of the limit
  /\ EndAs(i, IF IsTok(i) THEN "stopped"
              ELSE IF canc[i] /\ ~(Break = "limitFirst" /\ up[i]) THEN "cancelled"
              ELSE "timeup", "Abandoned")
  /\ tokFail' = tokFail \cup (IF IsTok(i) /\ TokenMode = "failall"
                            THEN Needers(i) ELSE {})
  /\ bad' = bad
       \cup Flag(IsTok(i) /\ \E r \in Needers(i) : ~StopReq(r), "P18")
       \cup Flag(pc[i] = "arrived", "P20")        \* 93.8; a 503 is an answer too
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, up, canc,
                 down, everTok, everName, budget, brk,
                 mon, key, truth, again, probe, legit, ord>>

CallEnded(i) == \* 90.7, 90.8
  LET lost == Break = "loseEnded" /\ res[i] = "Abandoned"
              /\ out[i] \in {"stopped", "cancelled", "timeup"}
      told == IF Break = "cancelHidesAnswer" /\ Stop(i) THEN "Abandoned"
              ELSE res[i]
      over == out[i] # "none" /\ ~IsTok(i)   \* clear what nobody reads any more
      ours == brk.key = Key(i) \/ Break = "breakerIgnoresKey"
      EndKey == IF Break = "endedCountsUp" /\ res[i] = "Failed"
                THEN <<Key(i)[1], Key(i)[2], fails[i] + 1>> ELSE Key(i)
      twice == Break = "tellTwice" /\ mon[i] # "told"
  IN
  /\ pc[i] = "tell"
  /\ ~(Break = "strandEnded" /\ out[i] \in {"cancelled", "timeup"})
  /\ pc' = [pc EXCEPT ![i] = IF twice THEN "tell" ELSE IF over THEN "ended"
                             ELSE IF out[i] # "none" THEN "done"
                             ELSE IF res[i] = "Failed" THEN "prep" ELSE "pause"]
  /\ fails' = [fails EXCEPT ![i] =
       IF twice \/ (Break = "noCountUp" /\ res[i] = "Failed") THEN @
       ELSE IF over THEN 0
       ELSE IF out[i] = "none" /\ (res[i] = "Failed" \/ Break = "countAfterNo")
       THEN @ + 1 ELSE @]
  /\ IF lost THEN UNCHANGED <<mon, bad, probe, legit, brk>>
     ELSE /\ mon' = [mon EXCEPT ![i] = "told"]
          /\ probe' = probe \ {i}
          /\ bad' = bad
               \cup Flag(mon[i] \in {"none", "told", "asked", "over"}, "P2")
               \cup Flag(mon[i] = "may" \/ key[i] # EndKey, "P3")
               \cup Flag(truth[i] # "none" /\ told = "Abandoned", "P20")
               \cup Flag(truth[i] = "Answered" /\ out[i] \notin {"ok", "final"}, "P20")
               \cup Flag(told # (IF truth[i] = "none" THEN "Abandoned"
                                 ELSE truth[i]), "P8")
          /\ brk' =
               IF brk.st = "closed" /\ told = "Failed"
               THEN [brk EXCEPT !.st = "open", !.rested = FALSE]
               ELSE IF brk.st = "testing" /\ ours
               THEN [brk EXCEPT !.st = IF told = "Answered" THEN "closed" ELSE "open",
                                !.rested = FALSE]
               ELSE brk
  /\ res' = [res EXCEPT ![i] = IF over /\ ~twice THEN "none" ELSE @]
  /\ key' = [key EXCEPT ![i] = IF over /\ ~twice THEN <<0, 0, 0>> ELSE @]
  /\ truth' = [truth EXCEPT ![i] = IF over /\ ~twice THEN "none" ELSE @]
  /\ again' = [again EXCEPT ![i] = IF over /\ ~twice THEN TRUE ELSE @]
  /\ UNCHANGED <<gen, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, legit, ends, ord>>

ComesOut(r) == \* the program gets the error, or takes the events; until then they
  \* hold their memory, and a cancellation goes before the limit (93.9, 93.11)
  /\ pc[r] = "ended"
  /\ pc' = [pc EXCEPT ![r] = "done"]
  /\ out' = [out EXCEPT ![r] = IF /\ @ \in {"timeup", "beyond"} /\ canc[r]
                                  /\ Break # "limitFirst"
                               THEN "cancelled" ELSE @]
  /\ UNCHANGED <<gen, fails, res, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

ShortWait(i) == \* 90.4: Spruit's own short wait after a "no"
  /\ pc[i] = "pause" /\ ~Stop(i)
  /\ pc' = [pc EXCEPT ![i] = "prep"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

TokenDone(t) == \* the token request is over; a token that came is there now
  /\ pc[t] = "done"
  /\ ~(TokenMode = "left" /\ out[t] = "stopped")
  /\ valid' = [valid EXCEPT ![t] = out[t] = "ok"]
  /\ bad' = bad \cup Flag(mon[t] \notin {"none", "told", "over"}, "P2")
  /\ pc' = [pc EXCEPT ![t] = "idle"]     /\ gen' = [gen EXCEPT ![t] = IF Break = "sameNumber" THEN @ ELSE @ + 1]
  /\ fails' = [fails EXCEPT ![t] = 0]    /\ out' = [out EXCEPT ![t] = "none"]
  /\ res' = [res EXCEPT ![t] = "none"]   \* an Ended that is owed stays owed
  /\ mon' = [mon EXCEPT ![t] = IF @ \in {"none", "told", "over"} THEN "none" ELSE @]
  /\ truth' = [truth EXCEPT ![t] = "none"] /\ again' = [again EXCEPT ![t] = TRUE]
  /\ ends' = [ends EXCEPT ![t] = 0]
  /\ UNCHANGED <<room, hog, starter, tokFail, up, canc, down, everTok,
                 everName, budget, brk, key, probe, legit, ord>>

-----------------------------------------------------------------------------
(* What the world does.                                                     *)

(* What comes back from a try. "ok" and "final" (such as "not found") are   *)
(* answers. "fail" may be tried again, and so may "dns", a name server that *)
(* says nothing. "never" may be tried again only once the token or the      *)
(* account's name has worked in this hub (85.11, 90.13).                    *)
(* "notoken" is a sign-in in the middle of a try that gave no token (93.2). *)
Failures == {"fail", "dns", "never", "notoken"}
Arrive(i, kind) ==
  LET failed == kind \in Failures IN
  /\ pc[i] = "sent"
  /\ IF failed THEN fails[i] < MaxFail ELSE ~down[Service(i)]
  /\ kind = "notoken" => ~IsTok(i) /\ ~PreToken       \* 93.2: in the middle of a try. With PreToken,
                                                \* a token has come before, and it is a "fail".
  /\ kind = "notoken" => res[i] # "signed"
  /\ kind \in {"dns", "never"} => res[i] \notin {"found", "signed"}
  \* Every failure to get a token is "no token" (85.9, 85.11), also a refusal,
  \* since Spruit cannot tell it from an outage (87, "Consequences").
  /\ IsTok(i) => kind \in {"ok", "never"}
  /\ pc' = [pc EXCEPT ![i] = "arrived"]
  /\ res' = [res EXCEPT ![i] = kind]
  /\ truth' = [truth EXCEPT ![i] = IF kind \in {"ok", "final"} THEN "Answered" ELSE "Failed"]
  \* The name has been found once the name server gave an address, also if
  \* connecting then failed (93.4).
  /\ everName' = (everName \/ (~IsTok(i) /\ kind \notin {"never", "dns"}))
  /\ IF failed THEN UNCHANGED ord ELSE Note(i, "answer")
  /\ UNCHANGED <<gen, fails, out, room, hog, valid, starter, tokFail, up, canc,
                 down, everTok, budget, brk,
                 mon, key, again, probe, legit, ends, bad>>

Gets(i, what) == \* in the middle of a try, the name server gives an address, or a
  \* token comes (93.2, 93.4). Each is looked at only while it is news.
  /\ pc[i] = "sent" /\ ~IsTok(i) /\ res[i] # what /\ res[i] # "signed"
  /\ IF what = "found" THEN ~everName
     ELSE what = "signed" /\ ~PreToken /\ ~everTok /\ ~down["token"]
  /\ res' = [res EXCEPT ![i] = what]
  /\ everName' = TRUE /\ everTok' = (everTok \/ what = "signed")
  /\ UNCHANGED <<pc, gen, fails, out, room, hog, valid, starter, tokFail,
                 up, canc, down, budget, brk, seen>>

Handle(i) == \* 85.9, 85.11, 87.6, 90.7. An answer that is there counts (93.8)
  LET kind == res[i]
      worked == IF IsTok(i) \/ (kind = "notoken" /\ Break # "countsByName")
                THEN everTok ELSE everName
      rightly == IF IsTok(i) \/ kind = "notoken" THEN everTok ELSE everName   \* 85.11
      once == kind \in {"never", "notoken"}
      right == kind \in {"fail", "dns"} \/ (once /\ rightly)
      retry == kind \in {"fail", "dns"} \/ (once /\ worked)
      spruitRetries == \/ retry /\ ~(once /\ Break = "forgetsWorked")
                       \/ kind = "never" /\ Break = "retryNeverWorked"
                       \/ kind = "final" /\ Break = "retryFinal"
      failed == kind \in Failures \ (IF Break = "noTokenAnswers" THEN {"notoken"} ELSE {})
      lost == IF IsTok(i) /\ failed /\ ~spruitRetries THEN Needers(i) ELSE {}
  IN
  /\ pc[i] = "arrived"
  /\ pc' = [pc EXCEPT ![i] = "tell"]
  /\ again' = [again EXCEPT ![i] = right]
  /\ res' = [res EXCEPT ![i] =
       IF failed \/ (kind = "final" /\ Break \in {"finalIsFailed", "retryFinal"})
       THEN "Failed" ELSE "Answered"]
  /\ IF spruitRetries THEN UNCHANGED <<out, ends>>
     ELSE /\ out' = [out EXCEPT ![i] = IF failed THEN "failed"
                          ELSE IF Break = "answerIsLate" /\ Stop(i) THEN "timeup" ELSE kind]
          /\ ends' = [ends EXCEPT ![i] = @ + 1]
  /\ tokFail' = tokFail \cup (IF IsTok(i) /\ Break = "onlyStarterHears" THEN lost \cap {starter[i]} ELSE lost)
  /\ legit' = legit \cup (IF IsTok(i) /\ kind = "never" /\ ~rightly THEN Needers(i) ELSE {})
  /\ everTok' = (everTok \/ (IsTok(i) /\ kind = "ok"))
  /\ bad' = bad \cup Flag(once /\ rightly /\ ~spruitRetries, "P17")
  /\ UNCHANGED <<gen, fails, room, hog, valid, starter, up, canc,
                 down, everName, budget, brk, mon, key, truth, probe, ord>>

Challenged(i) == \* 90.6: a token that a try needs in its middle belongs to the
  \* try, which is why the good model has no step for it. This copy joins the
  \* shared fetch instead.
  /\ Break = "joinInTry" /\ pc[i] = "sent" /\ ~IsTok(i) /\ budget.exp > 0
  /\ pc' = [pc EXCEPT ![i] = "signin"]
  /\ valid' = [valid EXCEPT ![Tok(i)] = FALSE] /\ budget' = [budget EXCEPT !.exp = @ - 1]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, starter, tokFail,
                 up, canc, down, everTok, everName, brk, seen>>

SignedIn(i) ==
  /\ pc[i] = "signin" /\ valid[Tok(i)] /\ pc' = [pc EXCEPT ![i] = "sent"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

Trickles(i) == \* this try never ends by itself
  /\ i \in Trickle /\ pc[i] = "sent"
  /\ pc' = [pc EXCEPT ![i] = "trickle"]
  /\ UNCHANGED <<gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

TimeUp(r) ==
  /\ r \in Limited \/ Break = "limitAnyway"
  /\ Live(r) /\ pc[r] # "ended" /\ ~up[r]
  /\ LimitInRoom \/ ~(pc[r] = "prep" /\ r \notin room)
  /\ up' = [up EXCEPT ![r] = TRUE] /\ Note(r, "limit")
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
                 canc, down, everTok, everName, budget, brk,
                 mon, key, truth, again, probe, legit, ends, bad>>

Cancel(r) ==
  /\ r \in CanCancel /\ Live(r) /\ ~canc[r]
  /\ canc' = [canc EXCEPT ![r] = TRUE] /\ Note(r, "cancel")
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, down, everTok, everName, budget, brk,
                 mon, key, truth, again, probe, legit, ends, bad>>

Expire(t) ==
  /\ valid[t] /\ budget.exp > 0
  /\ valid' = [valid EXCEPT ![t] = FALSE] /\ budget' = [budget EXCEPT !.exp = @ - 1]
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, starter, tokFail,
                 up, canc, down, everTok, everName, brk, seen>>

Recover(s) ==
  /\ down[s] /\ down' = [down EXCEPT ![s] = FALSE]
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, everTok, everName, budget, brk, seen>>

GoesDown(s) ==
  /\ ~down[s] /\ budget.down > 0
  /\ down' = [down EXCEPT ![s] = TRUE] /\ budget' = [budget EXCEPT !.down = @ - 1]
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, everTok, everName, brk, seen>>

Rested == \* the pause of the breaker is over
  /\ brk.st = "open" /\ ~brk.rested /\ brk' = [brk EXCEPT !.rested = TRUE]
  /\ UNCHANGED <<pc, gen, fails, res, out, room, hog, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, seen>>

HogLeaves ==
  /\ hog /\ hog' = FALSE
  /\ UNCHANGED <<pc, gen, fails, res, out, room, valid, starter, tokFail,
                 up, canc, down, everTok, everName, budget, brk, seen>>

-----------------------------------------------------------------------------
Kinds == {"ok", "final"} \cup Failures
Answers(i) == \E k \in Kinds : Arrive(i, k)
Step(i) == \/ CallWaitBefore(i) \/ RenewToken(i) \/ CallMaySend(i)
           \/ Send(i) \/ StopNow(i) \/ CallEnded(i) \/ ShortWait(i)
           \/ SignedIn(i) \/ Handle(i)
Returns(i) == GiveUp(i) \/ Grant(i) \/ GrantBeyond(i) \/ GrantBeyondShared(i)
              \/ SayYes(i) \/ SayNo(i)
Prepare(r) == TakeRoom(r) \/ BeginToken(r) \/ NoToken(r) \/ ComesOut(r)

Next ==
  \/ \E r \in Req : Begin(r) \/ Prepare(r) \/ JoinsTooLate(r) \/ TimeUp(r) \/ Cancel(r)
  \/ \E i \in All : Step(i) \/ Returns(i) \/ Answers(i) \/ Trickles(i) \/ Challenged(i)
                      \/ Gets(i, "found") \/ Gets(i, "signed")
  \/ \E t \in Toks : TokenDone(t) \/ Expire(t)
  \/ \E s \in {"storage", "token"} : Recover(s) \/ GoesDown(s)
  \/ Rested \/ HogLeaves

(* Fair: Spruit goes on when it can; a call of the strategy returns; a try   *)
(* comes to an end (93.3), unless it is in Trickle; the program takes what   *)
(* comes out. Only with Willing does a strategy say yes in the end.          *)
Fairness ==
  /\ \A i \in All : /\ WF_vars(Step(i)) /\ WF_vars(Returns(i))
                    /\ WF_vars(Answers(i))
                    /\ (Willing => SF_vars(SayYes(i)))
  /\ \A r \in Req : /\ SF_vars(TakeRoom(r)) /\ WF_vars(BeginToken(r))
                    /\ WF_vars(NoToken(r)) /\ WF_vars(ComesOut(r))
                    /\ WF_vars(TimeUp(r))
  /\ \A t \in Toks : WF_vars(TokenDone(t))
  /\ Recovers => \A s \in {"storage", "token"} : WF_vars(Recover(s))
  /\ WF_vars(Rested)

Spec == Init /\ [][Next]_vars /\ Fairness

-----------------------------------------------------------------------------
(* The promises.                                                            *)
P1  == \A i \in All : ends[i] <= 1 /\ (pc[i] = "done" => ends[i] = 1)
P2  == /\ "P2" \notin bad
       /\ \A r \in Req : pc[r] = "done" => mon[r] \in {"none", "told", "over"}
P3  == "P3" \notin bad
P4  == "P4" \notin bad
P5  == "P5" \notin bad
P6  == "P6" \notin bad
P7  == "P7" \notin bad
P8  == "P8" \notin bad
P9  == "P9" \notin bad
P2end == \A i \in All : (mon[i] \in {"granted", "may", "yes", "no", "sent"})
                          ~> (mon[i] \in {"none", "told"})     \* each wait, in the end
P15 == "P15" \notin bad
P16 == \A r \in Req \ Limited : out[r] \notin {"timeup", "beyond"}     \* 85.3
P17 == "P17" \notin bad                                          \* 87.6

P18 == "P18" \notin bad                    \* a limit or a cancellation counts only
                                         \* for the request that it belongs to
P19 == \A r \in Req : (pc[r] = "done" /\ canc[r])              \* 93.9
                           => out[r] \notin {"timeup", "beyond"}
P20 == "P20" \notin bad                  \* an answer that is there counts (93.8)
P21 == "P21" \notin bad        \* no try goes out after a wait that was too long, or
                             \* after the fetch that the request needed has failed
P11 == \A r \in Limited : Live(r) ~> pc[r] = "done"
NoNeed(t) == \A r \in Req : ~(Lacks(r) /\ ~StopReq(r))
P11tok == \A t \in Toks : (pc[t] # "idle" /\ NoNeed(t))       \* 93.3
                            ~> (pc[t] = "idle" \/ ~NoNeed(t))
Got(r) == pc[r] = "done" /\ out[r] \in {"ok", "final"}
P12 == \A r \in Req : canc[r] ~> pc[r] = "done"
P13 == \A r \in Req : Live(r) ~> pc[r] = "done"   \* Willing, Recovers, no Trickle
P14 == \A r \in Req : Live(r) ~> (Got(r) \/ canc[r])
Second == Live(2) ~> (Got(2) \/ canc[2])

(* Reached at all? Each of these has to be reported as broken.              *)
NoOrder(a, b, c) == ord[1] # <<a, b, c>>
R1 == NoOrder("answer", "limit", "cancel")
R2 == NoOrder("answer", "cancel", "limit")
R3 == NoOrder("limit", "answer", "cancel")
R4 == NoOrder("limit", "cancel", "answer")
R5 == NoOrder("cancel", "answer", "limit")
R6 == NoOrder("cancel", "limit", "answer")
R7 == ~(pc[1] = "asking" /\ canc[1])        \* a cancellation inside WaitBefore
R8 == ~(pc[1] = "may" /\ canc[1])           \* a cancellation inside MaySend
R9 == ~(pc[1] = "renew" /\ 1 \in tokFail)   \* no new token during a wait
R10 == ~(brk.st = "testing" /\ \E i \in All : pc[i] = "tell" /\ i \notin probe
                                       /\ res[i] # "Abandoned")
R11 == ~(\E i \in Req : fails[i] = MaxFail /\ out[i] = "ok")
R12 == ~(out[1] = "beyond" /\ pc[1] = "tell")
\* A fetch fails after an earlier one has worked in this run.
R13 == ~(\E t \in Toks : pc[t] = "arrived" /\ res[t] = "never" /\ gen[t] > 0 /\ everTok)
\* The token comes for others when a request has already failed over its wait.
\* It was never asked about, so the wait was the one for the token.
R14 == ~(\E r \in Req \cap legit : mon[r] = "none" /\ out[r] = "beyond" /\ valid[Tok(r)])
\* A cancellation after the time was up, before the error is out.
R16 == ~(pc[1] = "arrived" /\ res[1] = "notoken" /\ everTok)
R17 == ~(pc[1] = "sent" /\ fails[1] = 0 /\ everName /\ ~PreToken)
R15 == ~(pc[1] = "ended" /\ out[1] = "timeup" /\ canc[1])
=============================================================================
