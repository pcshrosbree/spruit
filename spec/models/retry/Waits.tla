-------------------------------- MODULE Waits --------------------------------
(* How long Spruit's own strategy waits before it tries again.              *)
(* "85.10" means decision record 0085, point 10. The clock counts tenths of *)
(* a second: 250 is 25 seconds. A timer can wake a little early or late.    *)
EXTENDS Integers

CONSTANTS
  Rule,       \* "new": 0093 point 6; "first": an earlier draft of it, which has faults
  Limit,      \* the limit of the request
  HasLimit,   \* FALSE: the program has set no limit (85.3)
  Longer,     \* how much longer another request can wait that shares the fetch of
              \* a token with this one; 0 if there is none (93.1)
  TryTimes,   \* how long a try can take
  Asks,       \* the waits that storage can ask for; 0 is none
  Errors,     \* by how much a timer can be wrong; -1 is a tenth too early
  Watch,      \* the promises that the observer looks at in this case
  Counting,   \* TRUE: count the tries that begin in the last 15 seconds
  Break       \* "none", or the part of the rule that this copy breaks

VARIABLES
  now, fails,
  st,         \* "try", "decide", "failed" or "over"
  ask,        \* the wait that storage asked for
  \* What an observer sees.
  cutLast,    \* the last wait was shortened
  tries,      \* tries that began in the last 15 seconds, if Counting
  bad,        \* the promises that were broken
  last        \* the choice that broke one: time left, drawn, asked, wait
vars == <<now, fails, st, ask, cutLast, tries, bad, last>>

Ten   == 100                         \* the time that a last try is to have
Least == 5                           \* nothing is shortened below half a second
Min(a, b) == IF a < b THEN a ELSE b
Max(a, b) == IF a > b THEN a ELSE b
Flag(cond, name) == IF cond THEN {name} ELSE {}
Ceiling(n) == IF n >= 6 THEN 300 ELSE 10 * 2 ^ (n - 1)         \* 1, 2, 4 .. 30 s
Drawn(n) == (Ceiling(n) \div 2) .. Ceiling(n)                  \* 85.10
\* Both rules only look at a draw below storage's wait to see that it is below.
\* So the least one stands for all of those. That makes the example far quicker.
Draws(n, a) == {d \in Drawn(n) : d >= a \/ d = Ceiling(n) \div 2}

Left == IF HasLimit THEN Limit - now ELSE 1000000
Told == Left + Longer                \* 93.1: the longest time that anyone has left

Init == /\ now = 0 /\ fails = 0 /\ st = "try" /\ ask = 0 /\ cutLast = FALSE
        /\ tries = (IF Counting /\ Limit <= 150 THEN 1 ELSE 0) /\ bad = {} /\ last = <<>>

Fail == \* a try fails after d, and storage may ask for a wait
  /\ st = "try"
  /\ \E d \in TryTimes, a \in Asks :
       IF HasLimit /\ now + d >= Limit      \* no time is left: nobody is asked
       THEN now' = Limit /\ st' = "over" /\ ask' = 0 /\ UNCHANGED fails
       ELSE /\ now' = (IF HasLimit THEN now + d ELSE now)
            /\ st' = "decide" /\ ask' = a
            /\ fails' = Min(fails + 1, 6)    \* from 6 on the ceiling stays 30
  /\ UNCHANGED <<cutLast, tries, bad, last>>

(* Each rule gives the wait, or -1 if the request fails. l is the time left, *)
(* d the wait drawn, a the one that storage asks for, x the random extra.   *)
No == [w |-> -1, cut |-> FALSE]
Take(w) == [w |-> w, cut |-> FALSE]
Cut(w)  == [w |-> w, cut |-> TRUE]

FirstRule(l, d, a, x) ==
  LET room == l - Ten
      w == IF a > d THEN Max(a, Min(a + x, room)) ELSE d
  IN IF w < l THEN Take(w)
     ELSE IF l <= Ten THEN No
     ELSE IF room >= a THEN Cut(room)
     ELSE IF a < l THEN Take(a) ELSE No

NewRule(l, d, a, x) ==
  LET room  == l - Ten
      extra == IF Break = "extraFree" THEN x
               ELSE Max(0, Min(IF Break = "extraTwice" THEN 2 * x ELSE x, room - a))
      w1    == IF a > d /\ Break # "ignoreAsk" THEN a + extra ELSE d
      short == /\ room >= (IF Break = "noLeast" THEN 1 ELSE Least) /\ w1 > room
               /\ Break # "neverCut"
               /\ (Break = "onlyIfTooLong" => w1 >= l)
      w2    == IF ~short THEN w1
               ELSE IF Break = "cutBelowAsk" THEN room
               ELSE IF Break = "cutTooFar" THEN Max(room - 1, a) ELSE Max(room, a)
  IN IF Break = "noneAtTheEnd" /\ room < Least THEN No
     ELSE IF w2 < l \/ (Break = "mayEndAtLimit" /\ w2 = l)
     THEN [w |-> w2, cut |-> w2 < w1] ELSE No

Choose(l, d, a, x) == IF Rule = "first" THEN FirstRule(l, d, a, x)
                                        ELSE NewRule(l, d, a, x)

Broken(l, d, a, w) == \* what an observer finds wrong with one choice
  LET room == l - Ten
       \* what the first step of the rule gives at least, and at most
       least == IF a > d THEN a ELSE d
       most  == IF a > d THEN a + a \div 5 ELSE d IN
       Flag(w >= 0 /\ w < a, "less")
  \cup Flag(w >= l, "late")
  \cup Flag(w >= 0 /\ w < Least, "short")
  \cup Flag(w > a /\ room >= Least /\ l - w < Ten, "little")
  \cup Flag(w >= 0 /\ w < least
              /\ (room < Least \/ w # Max(room, a)), "cut")
  \cup Flag((a > d /\ w > a /\ l - w < Ten) \/ w > most, "extra")
  \cup Flag(w < 0 /\ (IF room >= Least THEN a ELSE least) < l, "early")

Decide == \* choose a wait, and wait
  /\ st = "decide"
  /\ \E d \in Draws(fails, ask) : \E x \in 0 .. (IF ask > d THEN ask \div 5 ELSE 0) :
       LET c    == Choose(Told, d, ask, x)
           \* 93.1: the fetch goes on for the other, this request fails
           w    == IF Longer > 0 /\ c.w >= Left THEN -1 ELSE c.w
           \* The strategy is judged by the time that it was told, and what
           \* follows for this request by its own.
           new  == Watch \cap (Broken(Told, d, ask, c.w)
                     \cup Flag(w >= Left, "late")
                     \cup Flag(w < 0 /\ c.w >= 0, "shared")
                     \cup Flag(c.cut /\ cutLast, "twice")
                     \cup Flag(w < 0 /\ Left > 300, "price"))
       IN
       /\ bad' = bad \cup new
       /\ last' = IF last = <<>> /\ new # {} THEN <<Left, d, ask, w>> ELSE last
       /\ IF w < 0 THEN st' = "failed" /\ UNCHANGED <<now, cutLast, tries>>
          ELSE \E e \in Errors :
               LET t == Max(now, now + w + e) IN
               /\ now' = IF HasLimit THEN Min(t, Limit) ELSE now
               /\ st' = IF HasLimit /\ t >= Limit THEN "over" ELSE "try"
               /\ cutLast' = c.cut
               /\ tries' = IF Counting /\ Limit - 150 <= t /\ t < Limit
                           THEN Min(tries + 1, 20) ELSE tries
  /\ ask' = 0 /\ UNCHANGED fails

Next == Fail \/ Decide
Spec == Init /\ [][Next]_vars /\ WF_vars(Next)

(* The parts of promise 10. One that the observer doesn't look at is broken. *)
P10less   == "less" \in Watch \ bad     \* no wait is shorter than storage asks for
P10late   == "late" \in Watch \ bad     \* each wait ends before the limit (93.5)
P10short  == "short" \in Watch \ bad    \* no wait is below half a second
P10little == "little" \in Watch \ bad   \* the last try has its ten seconds, if storage's
                                   \* wait allows it and half a second is there
P10cut    == "cut" \in Watch \ bad       \* a wait is shortened no more than it has to be
P10shared == "shared" \in Watch \ bad    \* the price of 93.1: a request that shares a
                                   \* fetch fails over a wait that fits another
P10extra  == "extra" \in Watch \ bad    \* the random extra never takes from the ten, and
                                   \* is never more than a fifth
P10early  == "early" \in Watch \ bad    \* a request fails only if storage's wait does not
                                   \* fit, or, below 10.5 seconds, the one drawn
P10twice  == "twice" \in Watch \ bad    \* no two shortened waits in a row
P10price  == "price" \in Watch \ bad    \* shared fetch: it fails at most 30 s too early
P11 == <>(st \in {"over", "failed"})
T(n) == tries <= n
T1 == T(1)  T2 == T(2)  T3 == T(3)  T4 == T(4)  T5 == T(5)
T6 == T(6)  T7 == T(7)  T8 == T(8)

(* The examples of the rule: left, drawn, asked, and the wait or -1.        *)
Example(l, d, a, w) == Choose(l, d, a, 0).w = w
P10examples == now >= 0 =>     \* TLC wants a variable in each promise
  /\ Example(250, 249, 0, 150) /\ Example(250, 280, 0, 150) /\ Example(200, 120, 0, 100)
  /\ Example(250, 280, 120, 150) /\ Example(250, 280, 180, 180) /\ Example(250, 280, 250, -1)
  /\ Example(105, 280, 0, 5) /\ Example(104, 280, 0, -1) /\ Example(104, 7, 0, 7)
  /\ Example(80, 280, 50, -1) /\ Example(320, 280, 0, 220)

(* Reached at all? Each has to be reported as broken.                       *)
W1 == ~cutLast
W2 == ~(st = "failed" /\ Limit - now > Ten)
W3 == ~(st = "try" /\ now = Limit - 1)
=============================================================================
