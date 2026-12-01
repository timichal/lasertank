// The portfolio.  Three searchers now, run in order, because they fail in
// different directions.  Layer 1's macro beam is the third and lives in
// Macro.cs; the two here are layer 0's and are still the workhorses:
//
//   Beam    keeps the best `width` states at each depth and never backtracks.
//           Unbounded depth, bounded memory, no optimality claim -- which is
//           exactly the trade PROGRESS's Phase 4 note asks for ("the point is
//           not to find the absolute fastest solution but a viable one").  It
//           is the workhorse: it can produce a 200-keypress solution.
//   IDA*    complete within its bound and finds short solutions the beam's
//           greediness walks past, but its cost is exponential in depth, so it
//           only ever finishes on the shallow end.
//   Macro   (Macro.cs) searches Goto + Shoot instead of keypresses, so its
//           depth is the number of shots.  It wins on shallow, branchy levels
//           and loses on deep ones -- the measurement, and why, is in
//           docs/solver/layers.md's layer 1 section.  --macro-share splits the budget.
//
// All three drive Engine.ApplyKey, i.e. the real tick through the real
// RecBuffer.  There is no separate "model of the game" anywhere in the solver
// to drift from the engine -- that was the point of building the search
// surface into the engine instead.
//
// Trimming (the ">10x the record, trim it" rule) lives in Trim.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using LaserTank.Core;

namespace LaserTank.Solver
{
    /// A one-bit channel from a driver into a running search, and a node
    /// counter back out of it.
    ///
    /// The batch harness has no use for either -- it governs a level with a
    /// budget and reads the counter off the SolveResult afterwards -- but the
    /// interactive driver (Auto.cs) runs a search with *no* deadline the user
    /// has agreed to, so it needs to be able to end one on a keypress and to
    /// show that it is making progress meanwhile.  Both are handled where the
    /// budget already is, once per expanded node, so nothing new is on the hot
    /// path but a predictable branch.
    ///
    /// Shared by reference across a SolveOptions clone rather than copied, or
    /// setting Stop would only ever stop the copy the driver holds.
    public sealed class CancelFlag
    {
        public volatile bool Stop;   // driver -> search: give up now
        public long Nodes;           // search -> driver: ApplyKey calls so far
    }

    /// Which key a beam sorts by.  Both --sg-eval and --push-eval take one.
    ///
    /// `Coarse` is `Learned` rounded back to work units, which is what
    /// Eval.Score's old `s /= Scale` produced -- and, because Rank() used to
    /// read `_eval != null` instead of its caller's flag, what *every* subgoal
    /// and push run has actually been sorting by since 4765ae9.  It is kept as
    /// a key of its own rather than deleted, because it is not a degenerate
    /// one: over layer 0's 3,787 failures it solves 73 where WorkDistance
    /// solves 44.  A learned score rounded to work units is a learned score
    /// with fewest-keypresses-first as its tie-break, which is a real ranking.
    ///
    /// `None` is H = 0, so Cut() orders by Tier and then by G alone -- the
    /// control the learned key had never been benched against.
    public enum RankKey { Work, Learned, Coarse, None }

    public sealed class SolveOptions
    {
        public int MaxKeys = 1200;         // keystream cap; also the depth cap
        public int BeamWidth = 600;
        // ApplyKey calls -- the unit that actually costs, and the one a
        // *campaign* should be governed by, because seconds are not
        // reproducible on a machine that is doing anything else
        // (tools/campaign.sh passes an explicit --nodes and a large
        // --budget-ms for exactly that reason).
        //
        // The default is large so that a one-off interactive solve is governed
        // by the wall clock instead, which is the useful behaviour there.  It
        // is 5x layer 0's 400,000 because that figure was being spent in 1.2 s
        // of a 4 s budget: levels reported "budget" with two thirds of their
        // time unused.
        public long NodeBudget = 2000000;
        public int TimeBudgetMs = 4000;
        public int TickCap = 100000;       // per macro-step backstop; see ApplyKey
        public int ReadOpensCap = 64;      // layer 6: most effects a read will
                                           // re-close to test what they open up
        public bool PushRead;              // layer 6 inside layer 5: tier the push
                                           // beam by the read.  OFF by default --
                                           // layer 5 itself does not ship either
        public int PushEnables;            // the read's fourth derivation inside the
                                           // push beam: distinct playfields per
                                           // expansion that may be asked whether
                                           // they make a new board change possible.
                                           // 0 = off; costs a pose closure and an
                                           // enumeration on each one asked
        public int PushEnablesPoses = 32;  // poses of the child closure the fourth
                                           // derivation may look from.  Truncating
                                           // costs promotions and cannot invent
                                           // them, which is what makes 32 a safe
                                           // default: every level solved by this
                                           // derivation so far was solved at it
        public int PushReadOpens = -1;     // the read's third derivation: -1 = the
                                           // cheap flag-component proxy on every
                                           // successor, N>0 = the executed pose
                                           // closure on the best N, 0 = off
        public bool ReadAntiTankWall;      // the read counts an anti-tank standing
                                           // *on* the route as a barrier, not
                                           // only as a threat.  Off is what every
                                           // rung below layer 8 was tuned against;
                                           // see ReadDerive
        public int ReadRareMax = 2;        // item 16's first derivation: how many
                                           // cells of its own kind an element may
                                           // have on the authored board and still
                                           // count as one the level has few of.
                                           // Instrument only -- nothing tiers on
                                           // it until --read-dump says the human
                                           // prefers rare elements at all
        public bool ReadEnables;           // layer 6's fourth derivation, instrument
                                           // only: after this change, is there a
                                           // board change the tank could not make
                                           // before?  Costs an effect enumeration
                                           // per effect on top of the Opens closure
        public int IdaMaxDepth = 24;
        public bool RunIda = true;
        public bool RunBeam = true;

        /// The exhaustive arm (Bfs.cs): unranked breadth-first with exact
        /// dedup.  Off by default; its own ladder rung turns it on.
        public bool RunBfs = false;
        /// Its memory guard, in live states across the whole process -- every
        /// concurrent BFS shares one cap (Bfs.cs).  Measured: `Challenge-IV`
        /// 445 needs 13.1M and the process peaked at 686 MB, so ~50 bytes a
        /// state with the resize transients -- the default 16M is ~800 MB.
        public long BfsMaxStates = 16_000_000;

        /// Null in batch mode; Auto.cs sets it.  See CancelFlag.
        public CancelFlag Cancel;

        // ---- layer 1: macro-actions (Macro.cs) ----------------------------
        //
        // **Off by default, and that is a measured decision rather than a
        // retreat.**  The macro beam wins decisively on levels the raw beam
        // cannot solve -- 18 -> 28, 23 -> 31, 33 -> 38 of 60, at 150k / 400k /
        // 1M nodes -- and loses over the corpus as a whole, three ways:
        //
        //     run first, a tenth of the budget    395 -> 381   (+21, -35)
        //     run last, beam capped at 0.6        395 -> 354   (+23, -64)
        //     off                                 395
        //
        // on 4,185 levels at 150k nodes each.  The reason is the same in both
        // directions: most solvable levels are ones the raw beam gets easily,
        // and every node the macro beam spends is a node taken from it.  A
        // portfolio has to make that bet on every level in advance and there is
        // no ordering or share that wins it.
        //
        // So layer 1 ships as a **second pass** instead (tools/second_pass.sh):
        // the first pass identifies the levels the beam failed, the second
        // attacks only those, and neither pays for the other.  --macro-first
        // is how that pass turns it on.
        public bool RunMacro = false;
        public int MacroBeamWidth = 24;    // macro-nodes kept per shot-depth
        public int MacroDepth = 128;       // shots in a solution, not keypresses
        public int ClosureNodes = 1500;    // states in one Goto closure
        public int ClosureDepth = 40;      // movement keys in one Goto
        public int MoveOnlyK = 6;          // pure-Goto successors kept per node

        // ---- layer 2: subgoal decomposition (Subgoal.cs) ------------------
        //
        // Same shape of decision as layer 1's: off by default, and the campaign
        // measures it as a second pass as well as a portfolio member.  What is
        // different is where the leverage comes from -- not a bigger action set
        // but a *derived* one: the priced route's obstacles are the subgoals,
        // and a successor is kept because it made one of them cheaper.
        public bool RunSubgoal = false;
        public int SgWidth = 4;            // subgoal-steps kept per depth
        // Subgoal steps.  Called a backstop until item 25 measured it and found
        // a bound: on closed item 7's 50M rung it cut 156 of 233 misses at a
        // median 2.78M nodes, and lifting it to 100,000 solved four more, a
        // strict superset, at 3.66x the nodes.  Left at 400 because that bill
        // falls on a node-capped pass which gained nothing from paying it; the
        // interactive driver, which has budget to burn and wastes a core on a
        // depth stop, lifts it in Auto.Uncap.
        public int SgDepth = 400;
        public int SgClosureNodes = 400;   // states in one movement closure
        public int SgClosureDepth = 32;    // movement keys in one closure
        public int SgCandidates = 64;      // frontier obstacles treated as targets
        public int SgFallbackK = 2;        // pure-Goto states kept when a
                                           // truncated closure advanced nothing
        public int SgSlack = 4;            // board-changing successors kept per
                                           // expansion when nothing advanced
        public bool SgStrict = false;      // accept only on a cleared target

        // Off, and measured that way.  The idea is a superset -- cast the
        // tank's facing ray and fire only when it meets a target, a mirror or
        // an anti-tank -- but on 50 deep levels it takes the subgoal beam from
        // 6 solved to 2.  It is not in fact a superset of the *useful* shots:
        // firing at a brick or block that is not itself a target rearranges the
        // board in ways the next step needs, and a shot that only makes an
        // anti-tank turn is sometimes the whole trick.  Kept as a flag with the
        // number attached so it is not re-invented.
        public bool SgAim = false;         // fire only from plausibly-aiming poses

        /// Close a subgoal-beam state only when it is expanded, rather than
        /// when it is generated.  The opposite of layer 0's measured default,
        /// and measured separately here because the two searches are not alike:
        /// layer 0's beam is 600 wide and over-pruning buys it depth, while the
        /// subgoal beam is 4 wide and dies of an empty frontier.
        public bool SgCloseOnExpand = true;
        public bool SgTrace = false;       // per-expansion diagnostics to stderr

        // ---- layer 3: restarts (Restart.cs) -------------------------------
        //
        // **A restart is spending budget that was already forfeit, which is why
        // this one is on by default and layers 1 and 2 are not.**  Layer 2's
        // failures split 80.8% `budget` / 19.1% `subgoal-dead-end`, and the
        // dead-ends died with a median of 84% of their nodes unspent -- 90
        // million ApplyKey calls across one pass.  SubgoalSearch re-runs the
        // beam only on that stop reason and only while budget remains, so
        // attempt 0 is layer 2 exactly and nothing a level would have solved
        // can be taken away.  Restart.cs has the measurement that shaped it.
        // **What actually recovers a dead-end is width, not randomness, and the
        // two directions of that are the measurement worth keeping.**  A wider
        // subgoal beam from the start is a *loss* -- on the 50 deep levels,
        // width 4 solves 10, width 8 solves 8 and width 16 solves 6 -- because
        // narrow-and-deep is what buys the depth this layer exists for.  The
        // same width bought only after narrow has provably failed is a *win*:
        // 10, and 24 -> 27 on the 60 bench-1 levels.  So SgGrow doubles width
        // and slack per restart (4 -> 8 -> 16 ... capped at 64/32) and the
        // start stays narrow.
        public int SgRestarts = 6;         // extra attempts after a dead-end
        public int SgNoise = 3;            // ranking jitter on a restart; the
                                           // frontier of a dead-ending run is
                                           // almost all slack, so this is the
                                           // diversifier that acts (bench only:
                                           // 26 -> 28 on bench-1, untested on
                                           // the corpus)
        public bool SgGrow = true;         // double width and slack per restart

        // **Restarting from the nodes the width trim discarded loses to
        // restarting from the root, which inverts the design prior and is why
        // the flag survives with its numbers.**  Re-seeding from the reserve is
        // strictly cheaper -- it skips re-deriving the shallow part -- but it
        // also inherits every commitment the beam had already made, and a
        // grown beam wants to re-take those decisions wider.  Over layer 0's
        // 3,790 failures: root 44, reserve 43; on bench-1, 28 against 27.  Off,
        // so nothing is harvested and no snapshots are held.
        // ---- layer 4: a learned evaluation (Learn.cs) ---------------------
        //
        // A ranking change and nothing else.  Acceptance stays layer 2's board
        // test; Rank() is consulted only after Offer() has settled whether a
        // successor advanced, so a model can reorder the frontier and can never
        // admit a state the shipped search refused.  Off is layer 3 exactly --
        // and so is *on* with the seed weight vector, which is WorkDistance
        // written in these features: verified, identical keystreams, node
        // counts and stop reasons on all 50 deep-bench levels.
        //
        // Why it is worth the arithmetic: measured against 646 winning
        // trajectories, the successor the winner used is in the expansion's
        // group 97.6% of the time and WorkDistance ranks it 100th of a median
        // 395.  The constraint was never coverage.  See Learn.cs.
        public RankKey SgEval = RankKey.Work;   // --sg-eval; see RankKey
        public Eval Eval;                  // null -> Weights.Default

        // ---- layer 5: push macros (Push.cs) -------------------------------
        //
        // Off by default and for the same reason layers 1 and 2 are: a
        // specialist that wins on levels the raw beam cannot solve is a tax on
        // the ones it can, so it belongs in a second pass (tools/second_pass.sh)
        // or in a thread of its own (Auto.cs), not in a shared budget.
        //
        // The defaults are shaped by what this layer searches rather than
        // copied from layer 1.  Depth counts *board changes*, so 400 is a
        // backstop several times the longest thing in the corpus rather than a
        // real bound.  The closure is PF-preserving and therefore bounded by
        // the pose count -- at most 16x16x4 times whatever slide state -- so
        // PushClosureNodes is set above that rather than as a budget: when it
        // binds, the escape hatch has to run and the expansion has stopped
        // being complete.
        public bool RunPush = false;
        /// Distinct playfields kept per depth -- see PushPerBoard, which is
        /// what makes this a count of *boards* rather than of tank poses.
        ///
        /// 8, and narrow-and-deep for the third time in this project (layer 2's
        /// subgoal width, layer 3's grow-on-restart, now this).  One expansion
        /// is a whole closure, so width is the most expensive thing this layer
        /// buys; measured at 4M nodes with the read and the learned evaluation,
        /// ferry bench / deep bench: 4 -> 17/20, **8 -> 19/21**, 16 -> 18/20,
        /// 48 -> 15/19, 128 -> 13/17, 300 -> 8/12.
        public int PushBeamWidth = 8;

        /// How many *poses* of one playfield the width trim may keep, 0 to
        /// trim over states as every other beam here does.
        ///
        /// A successor of this layer is (board change, the pose it was made
        /// from), and one board change is reachable from every pose in the
        /// closure -- so the trim was ranking ~40 copies of the same board
        /// against each other and a width of 48 was holding, measured on
        /// LaserTank.lvl level 1, between **1 and 9 distinct playfields**.
        /// Every duplicate then costs a whole closure (~4,500 ApplyKey calls)
        /// to expand into the successors its twin already produced.
        public int PushPerBoard = 1;
        // Board changes in a solution.  Set to MaxKeys because at 400 it was
        // binding at the narrow widths that turned out to be the good ones (7
        // of the ferry bench's 50 stopped at push-depth at width 4), and a cap
        // that stops a search which is still descending is a cap in the wrong
        // place.  A board change costs at least one keypress, so MaxKeys cannot
        // be exceeded.
        //
        // **It was called a backstop here too, and 1,200 is a bound as well.**
        // Item 20 re-attacked the 177 rows that ended on it with the cap at
        // 100,000: none of them reached the new one, the node budget had not
        // been binding behind the old one (median stop 30.1M of 40M) and three
        // levels fell, for 1.41x the nodes.  Left at 1,200 for the reason
        // SgDepth is left at 400 -- the bill lands on a node-capped pass that
        // gained nothing -- and lifted for the driver in Auto.Uncap.
        public int PushDepth = 1200;
        public int PushClosureNodes = 4000;// poses in one PF-preserving closure
        public int PushClosureDepth = 64;  // movement keys to reach one
        public int PushRun = 8;            // cells one ferry may push in a row
        public int PushShotRun = 1;        // cells one *shot* may push in a row; 1 is off
        public int PushStop = 0;           // weight on Heuristic.RouteStop; 0 is off
        public int PushFire = 0;           // price of a swept cell in the route
                                           // Dijkstra; 0 is off
        public bool PushFireTier = false;  // the same fire map as a *tier*: a
                                           // successor that sweeps fewer cells
                                           // than its parent ranks above one
                                           // that only shortens the walk
        /// Item 5: search for one *phase* at a time and commit to the board it
        /// found.  A phase ends at a milestone -- a successor whose board holds
        /// strictly fewer consumable objects than the phase's own root -- and
        /// the chain then re-enters the beam from that board with a fresh
        /// closed set.  See Phase.cs; a level with no milestone runs as one
        /// phase, i.e. exactly as it does with this off.
        public bool PushPhases = false;

        /// Nodes one phase may spend before the chain takes the best milestone
        /// it holds, 0 to commit only where the search would otherwise give up.
        ///
        /// Off by default, and PhaseDone carries the two commit laws that were
        /// measured and refused before this one -- including the one that cost
        /// `LaserTank.lvl` 20, a level the plain beam solves.
        public long PushPhaseNodes = 0;

        public bool PushRare = false;      // item 16's first derivation as the
                                           // read's *top* tier: a change that
                                           // touches an element the author
                                           // placed --read-rare N or fewer of.
                                           // Needs --push-read; the promotion
                                           // is inside ReadTier.  See TierRare
        public int PushDead = 0;           // weight on Heuristic.RouteDead; 0 is off
        public bool PushHall = false;      // Heuristic.HallDeficit > 0 -> TierLost
        public bool PushFerryStage = false;// one carry at a time; implies match
        public bool PushFerryMatch = false;// spend each block once: the ferry
                                           // term as an assignment
        public int PushShield = 0;         // weight on Heuristic.RouteShield;
                                           // 0 is off.  Implies the fire scan
        public bool PushReach = false;     // price the route to where the tank
                                           // can safely get, not to its cell
        public bool PushFerryMaze = false; // ferry distance through the maze,
                                           // not as the crow flies
        public bool PushTraceBoard;        // --push-trace: also print the best board
        public int PushMoveOnlyK = 4;      // pure-movement successors, and only
                                           // when the closure truncated
        /// Rank by layer 4's learned evaluation rather than WorkDistance.
        ///
        /// On by default here and off for the subgoal beam, which is not an
        /// inconsistency but the measurement: over the human recording of
        /// LaserTank.lvl 1 the longest stretch the winning line spends at or
        /// above its own best value is 16 board changes ranked by work, 12 with
        /// the ferry term, and **6** ranked by the learned evaluation -- inside
        /// the solved population's p90 of 8 for the first time.  The benches
        /// agree: ferry 14 -> 15, deep 17 -> 19 at width 48.
        /// `none` is the control the learned key has never been benched
        /// against: H = 0, so Cut() orders by Tier and then by G -- fewest
        /// keypresses first among the same tier.  It exists because at the
        /// shipped weights the divide in Eval.Score tied the key almost
        /// everywhere, so `learned` on the push rungs was mostly *being* that
        /// control, and a fix to the key has to beat it rather than beat `work`.
        public RankKey PushEval = RankKey.Coarse;

        /// The one scalar the fixed-point fix introduces: what a work unit of
        /// the hand-built addends (ferry, stop, dead, shield) is worth against
        /// the learned score.  Only `learned` reads it -- under `work`,
        /// `coarse` and `none` the key is already in work units x Eval.Scale
        /// and the ratio cancels.
        ///
        /// 0 means *the key's own price for a work unit*, i.e. the fitted
        /// `work` weight (157 at the shipped vector), which is the value that
        /// makes the hand terms cost what the model charges for the same thing.
        /// Eval.Scale is WorkDistance's price and is 6.5x heavier -- the same
        /// units error as the divide, one level out.  Measured: ferry 15 -> 18
        /// and deep 28 -> 27 moving from 1024 to 157, the first configuration
        /// that is not worse than `coarse` on either list.  Derived rather than
        /// written down so that a refit moves it.
        public int PushHandScale = 0;

        public int PushFerry = 1;          // weight on Heuristic.RouteFerry; 0 is off

        // ---- the scraped goal board (Goal.cs) ------------------------------
        //
        // Off unless --goal-board named a bank AND the level being solved is in
        // it, which is why there is no boolean here: the weight is the switch
        // and the Solver's _goal is null on every level the bank does not
        // cover.  Untuned -- 1 is RouteFerry's weight and nothing has been
        // measured against any other value, because this is opt-in and every
        // solution it produces is hint-assisted and outside the headline rate.
        public int GoalWeight = 1;
        public int GoalMiss = 16;          // price of an object that has to be
                                           // created or destroyed rather than
                                           // moved; see GoalMetric

        public int PushRestarts = 6;       // extra attempts after a dead-end, each
                                           // doubling the width; 0 is off

        /// Item 14: size the beam from the level's own record instead of from
        /// a global ladder, as the calibration factor F in
        /// `width = budget / (poses x record shots x F)`.
        ///
        /// Layer 8's framing arithmetic is `closure x width x board changes`
        /// against the node budget.  The record supplies the board changes --
        /// over the 20 hand recordings, changes / .ghs shots is p50 **1.00** --
        /// and the root pose closure supplies the first factor, so the width
        /// the budget affords is the third.  F is what the estimate is *wrong*
        /// by: over `l8fire`'s 66 solved levels at a known width of 128,
        /// `nodes / (poses x width x ghs_shots)` reads p10 1.9 / p25 4.6 /
        /// **p50 14.2** / p75 59.9 / p90 446.  Two and a half orders of
        /// magnitude, so this sizes an order of magnitude and not a width, and
        /// F is a flag rather than a constant for exactly that reason.
        ///
        /// **Raise-only, like `--max-keys-record`**: the floor is whatever
        /// PushBeamWidth already asked for, so a run carrying this can reach
        /// every board the same run without it could, and a level with no
        /// record keeps the global width.  0 is off.
        public double PushWidthRecord = 0;

        /// The level's `.ghs` shot count, standing in for its board changes.
        /// Set per job by Program.SolveOne when PushWidthRecord is on, 0 when
        /// the level has no record; nothing else reads it.
        public int RecordShots = 0;
        public bool PushCloseOnExpand = true;  // see PushFresh in Push.cs
        public bool PushTrace = false;     // per-depth diagnostics to stderr
        public bool PushTime = false;      // --push-time: item 10's seconds

        /// --push-fess-trace: item 23's feature space, projected per node
        /// rather than per level.  An instrument -- it orders nothing and
        /// closes nothing, so a run carrying it searches what the same run
        /// without it searches, one TankRegion flood per emitted successor
        /// dearer.  See Fess.cs for the four numbers and what each refuses.
        public bool PushFessTrace = false;

        /// --push-fess-bin: the binning the `cells=` columns use, as a fixed
        /// width; 0 means log2, which is what tools/fess_project.py's V 0.375
        /// was measured in.  The `raw=` columns are unbinned whatever this is,
        /// so one run always carries both ends of the range.  It exists for the
        /// same reason the tool's own --bin does: the per-level and the
        /// per-node halves of item 23 have to be askable in *one* space, or a
        /// scissors between them is an inference rather than a measurement.
        public int PushFessBin = 0;
        // --push-memo: item 10's fix.  PushH is a pure function of the
        // playfield, the tank's cell and -- only when --push-stop is on, which
        // is the one term that reads PF2 -- what is underneath, so the hats one
        // board wears re-derive an answer already computed.  Memoised on that
        // key the run is byte-identical and the expansion is shorter; the
        // instrument that priced it is --push-time, whose census puts the
        // ceiling at the distinct (board, tank cell) ratio it prints.
        // On by default since session 51: the gate (tools/push_memo.sh) is
        // IDENTICAL on all three rungs, reports field for field and every
        // .lpb byte for byte, so --no-push-memo only ever costs seconds.
        public bool PushMemo = true;
        public double PushShare = 1.0;

        public bool SgReuse = false;       // restart from discarded nodes
        public int SgReserve = 64;         // discarded nodes held for a restart
        public int SgReservePerDepth = 2;  // ...and how many one depth may add
        public double SubgoalShare = 0.9;
        public bool SubgoalLast = true;

        // Where each stage must stop, as a *cumulative* fraction of the
        // level's budget -- IDA* until 0.2 of it, the macro beam until 0.3, the
        // raw beam to the end.  Without them one stage eats the level: IDA* on
        // a level it cannot finish spends the whole budget and the macro beam
        // never runs.
        //
        // 0.3 for the macro beam is measured, not guessed, and the shape of the
        // measurement is the point: the macro beam is worth most as a *cheap
        // first probe*, not as the main search.  On 60 Beginner-I levels layer 0
        // failed, letting it run to 0.9 of the budget solves 36; to 0.5, 36; to
        // 0.3 -- i.e. giving it a tenth of the budget after IDA*'s fifth --
        // solves **38**, against layer 0's 33.  On 50 deep levels (.ghs total
        // 40-150) a 0.9 share *costs* a level (12 against 13) while 0.5 and 0.3
        // cost nothing.  Cheap and early wins twice.
        public double IdaShare = 0.2;
        public double MacroShare = 0.3;
        public double BeamShare = 0.6;    // when the macro beam runs last

        /// When a beam closes a state: at generation, or only when the state
        /// survives the width trim and is actually expanded.  See Close().
        public bool CloseOnGenerate = true;

        /// Run the macro beam last, as a fallback for what the raw beam could
        /// not solve, rather than first as a cheap probe.  See Solve().
        public bool MacroLast = true;
    }

    public sealed class SolveResult
    {
        public bool Solved;
        public byte[] Keys = Array.Empty<byte>();
        public int Moves, Shots;
        public string Method = "-";
        public string Stop = "-";          // why it gave up, when it did
        public int Restarts;               // layer 3: extra attempts spent
        public int Width;                  // item 14: the width the record
                                           // sized, 0 unless --push-width-record
                                           // raised it above the global
        public int Phases;                 // item 5: phases committed to before
                                           // this result, 0 without --push-phases
        public long Nodes;
        public double Ms;
        public int Depth;                  // keypresses in the winning path
    }

    public sealed partial class Solver
    {
        private readonly string _lvlPath;
        private readonly SolveOptions _opt;
        private readonly Engine _e = new Engine();
        private readonly Stack<EngineSnapshot> _pool = new Stack<EngineSnapshot>();
        private readonly Heuristic _h = new Heuristic();
        private long _nodes;
        private Stopwatch _clock;
        private long _stageMs, _stageNodes;
        private readonly CancelFlag _cancel;

        public Solver(string lvlPath, SolveOptions opt)
        {
            _lvlPath = lvlPath;
            _opt = opt;
            _cancel = opt.Cancel;
            if (Needs(opt.SgEval) || Needs(opt.PushEval)) _eval = opt.Eval ?? Eval.Default();
        }

        public TLEVEL Level => _e.CurRecData;

        private EngineSnapshot Take() => _pool.Count > 0 ? _pool.Pop() : new EngineSnapshot();
        private void Give(EngineSnapshot s) { if (_pool.Count < 4096) _pool.Push(s); }

        /// Budget is asked about once per expanded node, so it is two integer
        /// compares against the *stage's* share rather than the run's total --
        /// plus, when a driver is watching, publishing the counter and reading
        /// its stop bit (CancelFlag).
        private bool OutOfBudget
        {
            get
            {
                if (_cancel != null)
                {
                    _cancel.Nodes = _nodes;
                    if (_cancel.Stop) return true;
                }
                return _nodes >= _stageNodes || _clock.ElapsedMilliseconds >= _stageMs;
            }
        }

        /// Give the next stage everything up to `share` of the level's budget.
        /// Cumulative, not per-stage: a cheap IDA* that gave up after 50 ms
        /// hands the rest on rather than capping the macro beam at 90% of what
        /// is left.
        private void Stage(double share)
        {
            _stageMs = (long)(_opt.TimeBudgetMs * share);
            _stageNodes = (long)(_opt.NodeBudget * share);
        }

        /// --push-seed's root: a recording's prefix, replayed into a throwaway
        /// engine and handed here (Line.cs Seed, Program.LoadSeed).  Null for
        /// an ordinary run, which is every run in every number these files
        /// quote -- a seeded win is hint-assisted and says so in its report row.
        ///
        /// It carries its own keystream: EngineSnapshot.Keys is the path to the
        /// state, Restore copies it back into RecBuffer, and every successor
        /// extends it -- so the .lpb a seeded run writes replays from the level
        /// start like any other and goes through the same two-engine gate.  That
        /// is the whole reason the prefix travels as a snapshot rather than as a
        /// board.
        private EngineSnapshot _seed;

        public void SetSeed(EngineSnapshot seed) { _seed = seed; }

        /// Fresh engine at the level's start position, configured exactly as the
        /// replay driver configures it.
        private EngineSnapshot Root(int level)
        {
            _e.ConfigureForReplay();
            if (!_e.LoadLevel(_lvlPath, level))
                throw new ArgumentException("no level " + level + " in " + _lvlPath);
            _e.BeginSearch(_opt.MaxKeys);
            if (_seed != null)
            {
                // BeginSearch has just sized RecBuffer to MaxKeys, and Restore
                // copies the prefix into it: a cap below the prefix is not a
                // short search, it is an out-of-range copy.  --max-keys 5000
                // is in the recipe for this reason.
                if (_seed.KeyLen >= _opt.MaxKeys)
                    throw new ArgumentException(
                        "--push-seed prefix is " + _seed.KeyLen + " keys and --max-keys is "
                        + _opt.MaxKeys + ": raise --max-keys above the prefix");
                _e.Restore(_seed);
                return _e.Snapshot();
            }
            // The tick's FindTank/PutLevel pass has not run yet; ApplyKey's
            // first Tick does it, exactly as the driver's first tick does.
            return _e.Snapshot();
        }

        public SolveResult Solve(int level)
        {
            _clock = Stopwatch.StartNew();
            _nodes = 0;
            if (_opt.IdaMaxDepth >= _opt.MaxKeys) _opt.IdaMaxDepth = _opt.MaxKeys - 1;
            EngineSnapshot root = Root(level);
            SolveResult r = new SolveResult();

            if (_opt.RunIda)
            {
                Stage(_opt.IdaShare);
                r = Ida(root);
                if (r.Solved) return Finish(r, "ida");
            }
            // Order matters more than the shares do, and it took the campaign
            // to see why.  The tuning bench ran the macro beam *first*, as a
            // cheap probe, and measured a win -- but it was benched on levels
            // layer 0 had already failed.  Over the whole corpus most solvable
            // levels are ones the raw beam gets easily, and there a probe that
            // spends a tenth of the budget before the beam starts is a pure
            // tax: the first campaign lost 35 levels to gain 21.
            //
            // Run last, the macro beam only ever sees levels the raw beam
            // could not solve -- which is exactly the population it was
            // benched on -- and it costs the beam nothing.  MacroLast=false
            // restores the probe order.
            if (_opt.RunMacro && !_opt.MacroLast)
            {
                Stage(_opt.MacroShare);
                if (!OutOfBudget)
                {
                    SolveResult m = MacroBeam(root);
                    if (m.Solved) return Finish(m, "macro");
                    r = m;
                }
            }
            if (_opt.RunSubgoal && !_opt.SubgoalLast)
            {
                Stage(_opt.SubgoalShare);
                if (!OutOfBudget)
                {
                    SolveResult g = SubgoalSearch(root);
                    if (g.Solved) return Finish(g, "subgoal");
                    r = g;
                }
            }
            // Layer 5 runs before the raw beam because it is never in a
            // portfolio with it: RunPush is off unless a second pass or a
            // ladder rung turned it on, and those turn the beam off.  Placing
            // it here rather than after leaves the beam's own share arithmetic
            // below untouched.
            if (_opt.RunPush)
            {
                Stage(_opt.PushShare);
                if (!OutOfBudget)
                {
                    SolveResult p = _opt.PushPhases ? PushPhases(root) : PushSearch(root);
                    if (p.Solved) return Finish(p, "push");
                    r = p;
                }
            }
            if (_opt.RunBeam)
            {
                Stage((_opt.RunMacro && _opt.MacroLast) || (_opt.RunSubgoal && _opt.SubgoalLast)
                      ? _opt.BeamShare : 1.0);
                if (!OutOfBudget)
                {
                    SolveResult b = Beam(root);
                    if (b.Solved) return Finish(b, "beam");
                    r = b;
                }
            }
            if (_opt.RunMacro && _opt.MacroLast)
            {
                Stage(_opt.RunSubgoal && _opt.SubgoalLast ? _opt.SubgoalShare : 1.0);
                if (!OutOfBudget)
                {
                    SolveResult m = MacroBeam(root);
                    if (m.Solved) return Finish(m, "macro");
                    r = m;
                }
            }
            if (_opt.RunSubgoal && _opt.SubgoalLast)
            {
                Stage(1.0);
                if (!OutOfBudget)
                {
                    SolveResult g = SubgoalSearch(root);
                    if (g.Solved) return Finish(g, "subgoal");
                    r = g;
                }
            }
            // The exhaustive arm goes last so that it can never starve another:
            // stages are cumulative, and a BFS spends whatever it is given, so
            // anywhere earlier it would leave every later arm out of budget.
            // Here it gets what the others left -- all of it when it runs
            // alone (--no-ida --no-beam), which is how it is meant to run.
            if (_opt.RunBfs)
            {
                Stage(1.0);
                if (!OutOfBudget)
                {
                    SolveResult x = Bfs(root);
                    if (x.Solved) return Finish(x, "bfs");
                    r = x;
                }
            }
            r.Nodes = _nodes;
            r.Ms = _clock.Elapsed.TotalMilliseconds;
            if (r.Stop == "-") r.Stop = OutOfBudget ? "budget" : "exhausted";
            // A cancelled run stopped for a reason no budget explains, and
            // reporting it as "budget" would make a keypress look like a
            // measurement.
            if (_cancel != null && _cancel.Stop) r.Stop = "cancelled";
            return r;
        }

        private SolveResult Finish(SolveResult r, string method)
        {
            r.Method = method;
            r.Nodes = _nodes;
            r.Ms = _clock.Elapsed.TotalMilliseconds;
            return r;
        }

        // ---- beam ----------------------------------------------------------

        private sealed class Node
        {
            public EngineSnapshot S;
            public int G;                  // keypresses spent
            public int H;
            public ulong Hash;             // StateHash(S), for the closed set

            /// The playfield alone, hashed -- layer 5's trim ranks over this
            /// rather than over Hash, so it is filled in lazily by PushCut and
            /// left at 0 by every other layer.
            public ulong Board;

            /// 0 for a successor that advanced, 1 for one that is only there so
            /// the search has somewhere to go (layer 2's slack -- see
            /// Subgoal.cs).  Cut() sorts on it first, so slack never displaces
            /// progress; it only fills the width that progress left empty.
            /// Layer 0's beam and layer 1's macro beam leave it at 0 and are
            /// unaffected.
            public int Tier;

            /// Heuristic.FireSwept for this successor's playfield -- how many
            /// enterable cells an anti-tank sweeps on it.  Filled in at
            /// emission by layer 5 when --push-fire-tier is on, so that the
            /// tier can compare it against the parent's without a second scan;
            /// left at 0 by every other layer and by every other flag.
            public int Swept;

            /// Item 23's feature cell -- `blocks x region`, binned log2 and
            /// packed -- for this successor's state.  Filled in at emission by
            /// layer 5 when --push-fess-trace is on and 0 otherwise, which is
            /// a value no real state has; see Fess.cs.  Read by the report and
            /// by nothing that orders anything.
            public int Cell;
        }

        /// When a beam closes a state -- and it is a policy, not a bug, which
        /// is worth saying because it looks like one.
        ///
        /// `CloseOnGenerate` (the default) marks every successor the moment it
        /// is generated, so a state the width trim throws away is closed
        /// forever and no later depth can regenerate it.  That prunes far more
        /// than the width alone suggests, and it looks wrong: layer 1's macro
        /// beam ends 33 of 60 bench levels at `macro-dead-end`, the frontier
        /// having emptied because everything reachable was marked and binned.
        ///
        /// The other policy is to close a state only when it survives the trim
        /// and is actually expanded, which is what `layer` is for -- it
        /// deduplicates within one depth (where a duplicate really is the same
        /// state and the first copy is the cheaper one) while leaving a
        /// discarded state free to come back later.
        ///
        /// **Measured, both ways, at an equal node budget** on 60 Beginner-I
        /// levels layer 0 could not solve: closing on generate solves 33,
        /// closing on expand solves 27.  Over-pruning wins, because the budget
        /// is nodes and the cheaper policy spends them on depth instead of on
        /// re-deriving positions it has already rejected.  So the flag exists,
        /// the default is the measured winner, and the `macro-dead-end` count
        /// is a *symptom of the policy*, not evidence of a leak.
        private bool Fresh(ulong h, HashSet<ulong> seen, HashSet<ulong> layer) =>
            Fresh(h, seen, layer, _opt.CloseOnGenerate);

        private static bool Fresh(ulong h, HashSet<ulong> seen, HashSet<ulong> layer,
                                  bool closeOnGenerate) =>
            closeOnGenerate ? seen.Add(h) : !seen.Contains(h) && layer.Add(h);

        private static void Close(List<Node> frontier, HashSet<ulong> seen)
        {
            foreach (Node n in frontier) seen.Add(n.Hash);
        }

        private SolveResult Beam(EngineSnapshot root)
        {
            SolveResult r = new SolveResult();
            HashSet<ulong> seen = new HashSet<ulong>();

            _e.Restore(root);
            seen.Add(_e.StateHash());
            List<Node> frontier = new List<Node>
            {
                new Node { S = CopyOf(root), G = 0, H = _h.FlagDistance(_e) },
            };
            List<Node> next = new List<Node>();
            HashSet<ulong> layer = new HashSet<ulong>();

            for (int depth = 0; depth < _opt.MaxKeys && frontier.Count > 0; depth++)
            {
                layer.Clear();
                foreach (Node parent in frontier)
                {
                    if (OutOfBudget) { r.Stop = "budget"; Recycle(frontier, next); return r; }

                    foreach (byte key in Engine.ActionKeys)
                    {
                        _e.Restore(parent.S);
                        _nodes++;
                        StepResult step = _e.ApplyKey(key, _opt.TickCap);
                        if (step == StepResult.Win)
                        {
                            Recycle(frontier, next);
                            return Won(r);
                        }
                        if (step != StepResult.Ok) continue;      // dead or spinning
                        if (_e.Game.RecP >= (uint)_opt.MaxKeys) continue;
                        ulong h = _e.StateHash();
                        if (!Fresh(h, seen, layer)) continue;

                        next.Add(new Node
                        {
                            S = _e.Snapshot(Take()),
                            G = (int)_e.Game.RecP,
                            H = _h.FlagDistance(_e),
                            Hash = h,
                        });
                    }
                }

                // Rank by heuristic first, then by how cheaply we got here.  No
                // optimality claim -- this is the "any valid solution" contract.
                next.Sort(static (a, b) => a.H != b.H ? a.H - b.H : a.G - b.G);
                if (next.Count > _opt.BeamWidth)
                {
                    for (int i = _opt.BeamWidth; i < next.Count; i++) Give(next[i].S);
                    next.RemoveRange(_opt.BeamWidth, next.Count - _opt.BeamWidth);
                }

                foreach (Node n in frontier) Give(n.S);
                frontier.Clear();
                (frontier, next) = (next, frontier);
                Close(frontier, seen);
            }

            r.Stop = frontier.Count == 0 ? "beam-dead-end" : "depth";
            Recycle(frontier, next);
            return r;
        }

        private void Recycle(List<Node> a, List<Node> b)
        {
            foreach (Node n in a) Give(n.S);
            foreach (Node n in b) Give(n.S);
            a.Clear();
            b.Clear();
        }

        private EngineSnapshot CopyOf(EngineSnapshot s)
        {
            _e.Restore(s);
            return _e.Snapshot(Take());
        }

        // ---- IDA* ----------------------------------------------------------

        private SolveResult Ida(EngineSnapshot root)
        {
            SolveResult r = new SolveResult();
            _e.Restore(root);
            int bound = _h.FlagDistance(_e);
            if (bound >= Heuristic.Unreachable) { r.Stop = "ida-no-route"; return r; }

            EngineSnapshot[] stack = new EngineSnapshot[_opt.IdaMaxDepth + 1];
            for (int i = 0; i < stack.Length; i++) stack[i] = new EngineSnapshot();

            while (bound <= _opt.IdaMaxDepth)
            {
                if (OutOfBudget) { r.Stop = "budget"; return r; }
                Dictionary<ulong, int> seen = new Dictionary<ulong, int>();
                _e.Restore(root);
                int nextBound = int.MaxValue;
                if (Dfs(root, 0, bound, stack, seen, ref nextBound)) return Won(r);
                if (nextBound == int.MaxValue) { r.Stop = "ida-exhausted"; return r; }
                bound = nextBound;
            }
            r.Stop = "ida-depth";
            return r;
        }

        private bool Dfs(EngineSnapshot at, int g, int bound, EngineSnapshot[] stack,
                         Dictionary<ulong, int> seen, ref int nextBound)
        {
            if (OutOfBudget) return false;

            foreach (byte key in Engine.ActionKeys)
            {
                _e.Restore(at);
                _nodes++;
                StepResult step = _e.ApplyKey(key, _opt.TickCap);
                if (step == StepResult.Win) return true;
                if (step != StepResult.Ok) continue;

                int ng = (int)_e.Game.RecP;
                int h = _h.FlagDistance(_e);
                int f = ng + h;
                if (f > bound) { if (f < nextBound) nextBound = f; continue; }
                if (ng >= stack.Length) continue;

                ulong hash = _e.StateHash();
                if (seen.TryGetValue(hash, out int best) && best <= ng) continue;
                seen[hash] = ng;

                _e.Snapshot(stack[ng]);
                if (Dfs(stack[ng], ng, bound, stack, seen, ref nextBound)) return true;
                if (OutOfBudget) return false;
            }
            return false;
        }

        /// The engine is standing on the flag: its RecBuffer prefix is the
        /// solution, and its own counters are the score.
        private SolveResult Won(SolveResult r)
        {
            r.Solved = true;
            r.Keys = _e.PathKeys();
            r.Moves = _e.Game.ScoreMove;
            r.Shots = _e.Game.ScoreShot;
            r.Depth = r.Keys.Length;
            r.Stop = "win";
            return r;
        }
    }
}
