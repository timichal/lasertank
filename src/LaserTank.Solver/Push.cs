// Layer 5: push macros -- a beam whose depth is the number of *board changes*.
//
// **Why, in one measurement.**  Michal's hand recording of `LaserTank.lvl`
// level 1 (data/demos/LaserTank/00001.lpb) is 264 keypresses, and `--profile`
// plus tools/basin.py say the winning line spends **68 consecutive keypresses
// at or above its own best WorkDistance** -- against a p90 of 21 over the 402
// recordings the solver itself has produced.  A greedy beam follows a descent
// for free and an ascent only while the whole cross-section of the ascent fits
// in the width, and no width a machine holds covers the states reachable in 68
// keypresses.  That is why four rounds of the interactive driver do not touch
// the level and a fifth would not either: it is not a budget problem.
//
// The same trajectory has only **50 board-changing keypresses**, and measured in
// *those* units the ascent is **16 events deep**, against a solved-population
// p90 of 8.  So the level is 5.3x shorter and 4.3x less uphill in a search whose
// step is "change the board once" -- from 3.2x beyond anything ever solved to
// 2x the p90, which is the range width and restarts already reach.  That is the
// whole argument for this layer, and it is an argument about *this level*; the
// instrument now exists to check it on others (docs/solver/layers.md, "Why the search
// fails on long levels").
//
// **What the action set is.**  From a state, everything the tank can do without
// changing the playfield is one movement closure -- and unlike layer 1's Goto,
// that closure now *excludes* board-changing moves, which is the whole
// difference between the two layers:
//
//   * Layer 1's closure mixes movement and pushes, so it enumerates block
//     configurations rather than tank poses and blows its 1,500-node cap on
//     permutations.  What comes out of it is shot successors plus MoveOnlyK
//     pure-Goto states picked by *manhattan distance to the flag* -- which is
//     exactly the wrong selector during a ferry, where the tank spends fifty
//     keypresses walking away from the flag to fetch a block.
//   * Here the closure is PF-preserving, so it is the set of poses the tank can
//     stand in -- at most 16x16x4 of those, times whatever slide state -- and it
//     terminates on its own well inside the cap.  Every board change reachable
//     from any pose in it is then emitted as a first-class successor, ranked on
//     its merits rather than filtered by how far the tank walked.
//
// So the successors of a state are: **fire** from any pose (layer 1's rule, kept
// whole, including its lossless "a shot that changed nothing is not a move"
// prune), and **push** -- drive into something and keep driving while the board
// keeps changing, emitting one successor per changed cell.  A k-cell ferry is k
// successors, which is deliberate: it makes search depth equal the board-change
// count that was measured, so the numbers above are the numbers this searches.
//
// **Pushes are not modelled, they are executed.**  Nothing here knows that a
// block sinks in water or that bricks stop a laser.  A successor exists because
// `Engine.ApplyKey` was called and `Game.PF` came back different -- the same
// contract layer 1 states at the top of Macro.cs, and the reason a bug in this
// file can cost solutions but cannot produce a wrong one.
//
// **PF only, not PF2.**  "The board changed" is the playfield and not the
// objects underneath it, because PF2 moves when the tank merely steps onto a
// conveyor: counting that would mark almost every keypress as a board change
// and the compression this layer exists for would vanish.  Profile.cs uses the
// same definition, so the 50 events measured there are the 50 steps searched
// here.  A PF2-only change is therefore absorbed into the closure rather than
// emitted -- which costs a successor, never correctness, since every state in
// the closure is one the engine actually produced.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using LaserTank.Core;

namespace LaserTank.Solver
{
    public sealed partial class Solver
    {
        // Two 256-byte boards, so a run of pushes can ask "did *this* key change
        // anything" rather than only "is this different from where we started".
        private readonly byte[] _boardNow = new byte[256];
        private readonly byte[] _boardPrev = new byte[256];
        private readonly List<EngineSnapshot> _pushClosure = new List<EngineSnapshot>();
        private readonly HashSet<ulong> _pushLocal = new HashSet<ulong>();

        /// WorkDistance memoised by tank cell, valid for one expansion.
        ///
        /// Only the move-only escape hatch needs it, and only when a closure
        /// truncated -- but when it does need it, it needs a *usable* ordering
        /// over up to a few thousand closure states, and layer 1's manhattan is
        /// the selector this layer exists to stop using.  Inside one closure the
        /// board is fixed by construction, so WorkDistance depends on the tank
        /// cell alone: at most 256 Dijkstras instead of one per state.
        private readonly int[] _workAt = new int[256];
        private int _workEpoch;
        private readonly int[] _workStamp = new int[256];

        // --push-time only: where the rung's *seconds* go.  Item 10 asked for
        // a profiler first and dotnet-trace was the wrong one: its sampled
        // stacks are taken where a suspended thread can be walked, so on this
        // loop it put 64% of the run in the budget check -- and a build with
        // the clock read deleted ran no faster, which prices that check at
        // 0.4%.  These are the run's own timestamps instead.  A timestamp is
        // ~22 ns here against ~5 us an expansion; the print reports the number
        // of them it took so the overhead can be subtracted rather than
        // trusted.  Off by default, like every other instrument in this file.
        private long _ptExpand, _ptApply, _ptPushH, _ptRead, _ptFire, _ptCut;
        private long _ptExpandN, _ptApplyN, _ptPushHN, _ptReadN, _ptCutN;

        // --push-time only: what a memo would save.  PushH is paid per
        // emitted successor, and everything it derives except the reach
        // flood is a function of the playfield alone -- so the successors
        // of one expansion that share a board are re-deriving the same
        // answer.  `_ptSucc` counts them, `_ptBoards` the distinct boards
        // among them and `_ptPoses` the distinct (board, tank cell) pairs,
        // which is the key the reach flood needs.  The ratio of the first
        // to each of the others is the ceiling on the memo, per expansion.
        private long _ptSucc, _ptBoards, _ptPoses;
        private long _ptWork, _ptRank;
        private readonly HashSet<ulong> _ptSeenB = new HashSet<ulong>();
        private readonly HashSet<ulong> _ptSeenP = new HashSet<ulong>();

        /// The census above, over the successors one expansion emitted.
        private void TimeCensus(List<Node> next, int first)
        {
            if (!_opt.PushTime) return;
            _ptSeenB.Clear(); _ptSeenP.Clear();
            for (int i = first; i < next.Count; i++)
            {
                ulong b = BoardKey(next[i].S.PF);
                _ptSeenB.Add(b);
                _ptSeenP.Add(b * 257UL + (ulong)(next[i].S.Tank.X * 16 + next[i].S.Tank.Y));
            }
            _ptSucc += next.Count - first;
            _ptBoards += _ptSeenB.Count;
            _ptPoses += _ptSeenP.Count;
        }

        // ---- item 10: the memo the census asked for ------------------------
        //
        // --push-time measured the cost and named the key: PushH is paid once
        // per *emitted successor*, and one expansion emits the same board
        // hundreds of times over -- 51 boards wearing 1,400 hats on the arm the
        // fourth pass runs.  Everything PushH reads is (playfield, tank cell):
        // the priced Dijkstra, the fire map, the frozen-block test, the ferry
        // matching and Feat.Extract read Game.PF and Game.Tank.X/Y and nothing
        // else, so two successors that agree on both have the same answer by
        // construction and the second one need not be computed.
        //
        // **The one exception, and it is the reason PF2 is in the key.**
        // --push-stop's StopPrice reads Game.PF2 (Heuristic.cs) to ask what is
        // underneath a block parked on the cell the tank has to stop on.  PF2
        // is hashed only when that flag is on, which is the layer7 arm; every
        // other configuration keys on the playfield alone and pays half the
        // hash.
        //
        // **Why the key is the pose and not the board**, which is not what the
        // item predicted.  The census prices a board-keyed memo of the
        // board-only terms at 27.3x and a pose-keyed memo of *everything* at
        // 6.5x, and the second is the larger saving: 90% of PushH at 27.3x
        // saves 96% of 90%, and 100% of it at 6.5x saves 85% of 100%.  It is
        // also the cheaper build by a wide margin -- the board-keyed version
        // has to run the Dijkstra to completion (it exits the moment it settles
        // the tank's cell) and to restore the six Route* side effects
        // WorkDistance publishes, and this one does neither, because it never
        // splits WorkDistance open at all.  What is left on the table is the
        // remaining 27.3 / 6.5 = 4.2x on the board terms of the calls that
        // still miss; --push-time's two ratios are what would price it.
        //
        // Direct-mapped, 4,096 slots, keyed by a 128-bit content hash of the
        // board and the tank cell.  No verification against a stored copy: two
        // independent FNV-1a chains over the same bytes are 128 bits, and a
        // 200,000-pose level collides at about 1e-28.  A stale slot is not a
        // hazard either -- the key is the content, so a board that is not the
        // one stored simply misses.
        // 4,096 slots is 229 KB a worker and was picked by measurement rather
        // than by taste: on `LaserTank.lvl` 10 at width 128, 1,024 slots hit
        // 83.7% and 16,384 hit 86.6% against this table's 84.8%, and neither
        // moved the expansion outside the noise band.  Sixteen workers share a
        // cache, so the 918 KB the big table costs is not free and the 1.8
        // points it buys do not pay for it.
        private const int MemoSlots = 4096;

        private struct MemoCell
        {
            public ulong K1, K2;                // 0,0 is "empty"
            public int H;
            public int Obs, Ferry, Stop, Fire, Dead, Holes, Shield;
            public bool Frozen;                 // Solver._lastDead
            public bool Found;                  // Heuristic.RouteFound
        }

        private MemoCell[] _memo;
        private readonly byte[] _memoBuf = new byte[512];
        private long _memoHit, _memoMiss;

        /// Cleared once per level, not once per expansion.
        ///
        /// The census counts distinct boards *within* one expansion, so it is a
        /// floor on the reuse rather than the whole of it: the beam revisits
        /// the same playfield at the next depth and across a restart, and a
        /// table that survives the expansion collects those too.  Clearing per
        /// level is what keeps --goal-board honest -- PushH reads the goal
        /// metric, which is a different function on the next level -- and it is
        /// the only thing in this file a level boundary has to reset.
        private void MemoReset()
        {
            if (!_opt.PushMemo) return;
            if (_memo == null) _memo = new MemoCell[MemoSlots];
            else Array.Clear(_memo, 0, MemoSlots);
        }

        /// The slot this engine state hashes to, with the key it hashed to.
        private int MemoProbe(out ulong k1, out ulong k2)
        {
            Buffer.BlockCopy(_e.Game.PF, 0, _memoBuf, 0, 256);
            int n = 256;
            // --push-hall reads PF2 too: a tunnel mouth or an ice cell under a
            // parked block is in PF2 only, and it changes the answer.
            if (_opt.PushStop > 0 || _opt.PushHall)
            {
                Buffer.BlockCopy(_e.Game.PF2, 0, _memoBuf, 256, 256);
                n = 512;
            }
            ulong a = 0xcbf29ce484222325UL, b = 0x84222325cbf29ce4UL;
            byte[] buf = _memoBuf;
            for (int i = 0; i < n; i++)
            {
                ulong v = buf[i];
                a = (a ^ v) * 0x100000001b3UL;
                b = (b ^ v) * 0xc2b2ae3d27d4eb4fUL;
            }
            ulong t = (ulong)(_e.Game.Tank.X * 16 + _e.Game.Tank.Y);
            k1 = (a ^ t) * 0x100000001b3UL;
            k2 = (b ^ t) * 0xc2b2ae3d27d4eb4fUL;
            return (int)((k1 ^ (k1 >> 32)) & (MemoSlots - 1));
        }

        /// PushH, memoised.  Restores every field PushH publishes and not only
        /// the number it returns: _lastDead is read by the Node initializer one
        /// line later, and Profile.cs reads RouteFerry and RouteHoles off the
        /// heuristic after scoring the human's board.  A hit that restored the
        /// score alone would be right in the beam and wrong everywhere else.
        private int MemoH()
        {
            // Allocated here as well as in MemoReset: --profile scores a board
            // through this path without ever entering PushSearch.
            if (_memo == null) _memo = new MemoCell[MemoSlots];
            int slot = MemoProbe(out ulong k1, out ulong k2);
            MemoCell c = _memo[slot];
            if (c.K1 == k1 && c.K2 == k2)
            {
                _memoHit++;
                _h.RouteObstacles = c.Obs;
                _h.RouteFerry = c.Ferry;
                _h.RouteStop = c.Stop;
                _h.RouteFire = c.Fire;
                _h.RouteDead = c.Dead;
                _h.RouteHoles = c.Holes;
                _h.RouteShield = c.Shield;
                _lastDead = c.Frozen;
                _h.RouteFound = c.Found;
                return c.H;
            }
            _memoMiss++;
            int h = PushH();
            _memo[slot] = new MemoCell
            {
                K1 = k1, K2 = k2, H = h,
                Obs = _h.RouteObstacles, Ferry = _h.RouteFerry,
                Stop = _h.RouteStop, Fire = _h.RouteFire,
                Dead = _h.RouteDead, Holes = _h.RouteHoles,
                Shield = _h.RouteShield, Frozen = _lastDead, Found = _h.RouteFound,
            };
            return h;
        }

        private static long Tick() => Stopwatch.GetTimestamp();

        /// ApplyKey, charged.  One node is one call, so this is the engine's
        /// whole share of the expansion -- Tick, the laser, the anti-tanks and
        /// the undo record TGAMEREC.Clone builds for each of them.
        private StepResult TimedApply(byte key)
        {
            if (!_opt.PushTime) return _e.ApplyKey(key, _opt.TickCap);
            long t = Tick();
            StepResult r = _e.ApplyKey(key, _opt.TickCap);
            _ptApply += Tick() - t; _ptApplyN++;
            return r;
        }

        /// PushCut, charged.  The width trim: a sort of the layer, and the
        /// per-board cap over it.
        private void TimedCut(List<Node> next, int width)
        {
            if (!_opt.PushTime) { PushCut(next, width); return; }
            long t = Tick();
            PushCut(next, width);
            _ptCut += Tick() - t; _ptCutN++;
        }

        /// What --push-time prints, once per level, to stderr.
        ///
        /// The buckets are nested the way the code is: `expand` is the whole of
        /// ExpandPush and `apply`, `pushH`, `read` and `fire` are shares of it,
        /// so what is left over is the expansion's own book-keeping -- Restore,
        /// StateHash, Snapshot, the board compare and the two hash sets.  `cut`
        /// is outside it.  `stamps` is the number of timestamps taken and
        /// `stamp` what one of them costs, measured here rather than assumed,
        /// so the reader can price this instrument's own share and subtract it.
        private void TimeReport()
        {
            if (!_opt.PushTime) return;
            double f = Stopwatch.Frequency;
            long stamps = 2 * (_ptExpandN + _ptApplyN + _ptPushHN + _ptCutN) + 4 * _ptReadN;
            long c0 = Tick();
            long acc = 0;
            for (int i = 0; i < 200000; i++) acc += Tick();
            double stampNs = (Tick() - c0) * 1e9 / f / 200000;
            double ex = _ptExpand / f;
            double rest = ex - (_ptApply + _ptPushH + _ptRead + _ptFire) / f;
            Console.Error.WriteLine(
                "  push-time  expand {0,7:F2}s  = apply {1,6:F2}s ({2,4:P0})"
                + "  pushH {3,6:F2}s ({4,4:P0})  read {5,6:F2}s ({6,4:P0})"
                + "  fire {7,6:F2}s ({8,4:P0})  rest {9,6:F2}s ({10,4:P0})"
                + " | cut {11,5:F2}s | calls: expand {12} apply {13} pushH {14}"
                + " | stamps {15} at {16:F1} ns = {17:F2}s{18}"
                + "\n  push-time  successors {19}, over {20} distinct boards"
                + " ({21:F1}x) and {22} distinct (board, tank cell) ({23:F1}x)"
                + " -- the ceiling on a memo of the board terms, and of the"
                + " reach flood",
                ex, _ptApply / f, _ptApply / f / ex, _ptPushH / f, _ptPushH / f / ex,
                _ptRead / f, _ptRead / f / ex, _ptFire / f, _ptFire / f / ex,
                rest, rest / ex, _ptCut / f, _ptExpandN, _ptApplyN, _ptPushHN,
                stamps, stampNs, stamps * stampNs / 1e9, acc == 0 ? "" : "",
                _ptSucc, _ptBoards, _ptBoards > 0 ? _ptSucc / (double)_ptBoards : 0,
                _ptPoses, _ptPoses > 0 ? _ptSucc / (double)_ptPoses : 0);

            // What the memo actually collected, against that ceiling.  It can
            // beat the pose ratio and usually does: the census counts distinct
            // poses *within* one expansion and the table lives for the level,
            // so the next depth's revisits and a restart's whole re-run are
            // hits the ceiling does not count.
            if (_opt.PushMemo)
            {
                long calls = _memoHit + _memoMiss;
                Console.Error.WriteLine(
                    "  push-time  memo {0} of {1} pushH calls hit ({2:P1}),"
                    + " {3} computed -- {4:F1}x",
                    _memoHit, calls, calls > 0 ? _memoHit / (double)calls : 0,
                    _memoMiss, _memoMiss > 0 ? calls / (double)_memoMiss : 0);
            }

            // Inside pushH, sorted by the key each part would memoise under.
            // `reach` is the only one that starts from the tank; fire, alive
            // and route are the playfield's alone, and `route` includes the
            // priced Dijkstra whose table is board-only even though its
            // stopping cell is not.  Everything left of `rank` is
            // WorkDistance; `rank` is Feat.Extract and the learned score.
            double ph = _ptPushH / f;
            double work = _ptWork / f;
            double sub = (_h.TFire + _h.TReach + _h.TAlive + _h.TRoute) / f;
            Console.Error.WriteLine(
                "  push-time  pushH {0,6:F2}s = work {1,6:F2}s (fire {2,5:F2}s"
                + " reach {3,5:F2}s alive {4,5:F2}s route {5,5:F2}s, else"
                + " {6,5:F2}s)  rank {7,5:F2}s  else {8,5:F2}s"
                + " | board-only {9,5:F2}s ({10:P0} of pushH), from the tank"
                + " {11,5:F2}s ({12:P0})",
                ph, work, _h.TFire / f, _h.TReach / f, _h.TAlive / f, _h.TRoute / f,
                work - sub, _ptRank / f, ph - work - _ptRank / f,
                (_h.TFire + _h.TAlive + _h.TRoute) / f,
                ph > 0 ? (_h.TFire + _h.TAlive + _h.TRoute) / f / ph : 0,
                _h.TReach / f, ph > 0 ? _h.TReach / f / ph : 0);
        }

        /// PushH, charged.  One call per *emitted successor*, which is the
        /// quantity item 10 is about: the read, the floods and Feat.Extract
        /// re-derived for every hat the same four boards wear.
        private int TimedH()
        {
            if (!_opt.PushTime) return _opt.PushMemo ? MemoH() : PushH();
            long t = Tick();
            int h = _opt.PushMemo ? MemoH() : PushH();
            _ptPushH += Tick() - t; _ptPushHN++;
            return h;
        }

        // --push-trace only: what one depth cost and what it bought.  Closure
        // size is the number to watch -- this layer's whole bet is that a
        // PF-preserving closure is bounded by the pose count and so does not
        // truncate, and `trunc` is that bet being checked rather than assumed.
        private long _pxClosure, _pxCount, _pxTrunc;

        // --push-trace only: expansions that emitted no fresh successor at all.
        // A whole closure driven and shot from, every board change it reached
        // already in `seen` or already in this layer -- so the ~4,500 ApplyKey
        // calls bought nothing.  This is the instrument *Next actions* item 11
        // asks for before the dominance prune is written: the prune is only
        // worth a line if this is tens of percent.
        private long _pxSterile;

        // --push-trace with --push-read: how the read tiered a depth's
        // successors.  The number to watch is _pxAdv against _pxSucc -- a tier
        // that promotes almost everything is a no-op that costs a Dijkstra, and
        // one that promotes almost nothing is a filter the beam cannot use.
        private long _pxSucc, _pxAdv, _pxEnab, _pxBarrier, _pxNoBarrier, _pxRare;

        // --push-trace with --push-fire-tier: successors promoted to TierFire.
        // Counted here rather than in ReadCount because FireTier runs after it
        // -- which is also why a TierFire node never inflates _pxAdv, and the
        // read's line goes on measuring the read.
        private long _pxFire, _pxFireSeen;

        /// `Game.PF` flattened, in the same layout `EngineSnapshot.PF` uses.
        private void CopyBoard(byte[] into) => Buffer.BlockCopy(_e.Game.PF, 0, into, 0, 256);

        private bool BoardIs(byte[] board)
        {
            CopyBoard(_boardNow);
            return _boardNow.AsSpan().SequenceEqual(board);
        }

        /// This layer's closing policy, kept separate from layer 0's.
        ///
        /// Layer 0 measured close-on-generate a clear win (33 against 27 of 60)
        /// and layer 1 inherited it.  Both spend a handful of ApplyKey calls per
        /// successor; this one spends a whole PF-preserving closure, so a state
        /// binned by the width trim and then closed forever is a far more
        /// expensive thing to have thrown away -- and level 1 says so out loud,
        /// ending at `push-dead-end` with 21M nodes at width 300 and 78M at
        /// width 1200, the frontier having emptied because everything reachable
        /// had been marked and binned.  So the policy is a knob here with its
        /// own default rather than layer 0's shared one.
        private bool PushFresh(ulong h, HashSet<ulong> seen, HashSet<ulong> layer)
        {
            bool fresh = Fresh(h, seen, layer, !_opt.PushCloseOnExpand);
            if (_lineHash != null) LineSaw(h, fresh);      // --push-line, Line.cs
            return fresh;
        }

        /// The banked goal board for the level being solved, or null.
        ///
        /// Handed in by the harness rather than loaded here: the bank is one
        /// file for a whole collection and a Solver is one level, so parsing it
        /// per level would parse it per level.  Null on every level the bank
        /// does not cover, which is what turns the term off -- see
        /// SolveOptions.GoalWeight.
        private GoalMetric _goal;

        /// The banked record behind _goal, kept for what it says rather than
        /// for what it measures: which flag's screenshot this is, and the
        /// blogger's own move and shot counts.  --analyze prints them.
        private GoalBoard _goalOf;

        /// --goal-board.  See Goal.cs for what is banked and why a level solved
        /// against it is hint-assisted.
        public void SetGoal(GoalBoard g)
        {
            _goalOf = g;
            _goal = g == null ? null : new GoalMetric(g.PF, _opt.GoalMiss);
        }

        public bool HasGoal => _goal != null;

        /// Cells of the current board that still differ from the goal board.
        /// The number to report; GoalMetric.Distance is the number to rank by.
        public int GoalDiffering() => _goal == null ? -1 : _goal.Differing(_e);

        /// Whether the board PushH last scored has a hole on its route that
        /// no live block can fill (--push-dead), or must-cross water the blocks
        /// cannot be matched to (--push-hall).  Set by PushH and read by the Node it is
        /// scoring, which is the only caller and reads it immediately: an
        /// object initializer assigns in source order, so `H = PushH()` runs
        /// before `Tier = _lastDead ? ...`.  See TierLost.
        private bool _lastDead;

        /// Which of the heuristic's optional derivations this run pays for,
        /// off the push flags.  Extracted from PushH verbatim -- same
        /// assignments in the same order, still immediately before the
        /// WorkDistance that reads them -- because --profile has to rank the
        /// human's line by the *same* key the beam ranks its successors by, and
        /// before this it silently read the defaults: layer 5's ferry column in
        /// build/prof.tsv was the per-hole estimate whatever --push-ferry-match
        /// said on the command line.
        private void WantsFromOptions()
        {
            _h.WantStop = _opt.PushStop > 0;
            _h.WantReach = _opt.PushReach;
            // The flood is a fire scan away, so asking for it asks for that.
            _h.WantShield = _opt.PushShield > 0;
            _h.WantFire = _opt.PushFire > 0 || _opt.PushReach || _opt.PushShield > 0;
            _h.FirePrice = _opt.PushFire;
            _h.WantDead = _opt.PushDead > 0;
            _h.WantMaze = _opt.PushFerryMaze;
            _h.WantStage = _opt.PushFerryStage;
            _h.WantMatch = _opt.PushFerryMatch || _opt.PushFerryStage;
            _h.Time = _opt.PushTime;
        }

        /// The ranking key.
        ///
        /// WorkDistance, plus PushFerry times Heuristic.RouteFerry -- the term
        /// that makes carrying a block towards water score better than not
        /// carrying it, without which this layer ranks an entire ferry as a
        /// plateau and searches it breadth-first.  Read straight after
        /// WorkDistance, which is what publishes it; the same coupling
        /// Subgoal.cs's Rank() has, for the same reason.
        private int PushH()
        {
            WantsFromOptions();
            long tw = _opt.PushTime ? Tick() : 0;
            int work = _h.WorkDistance(_e);
            if (_opt.PushTime) _ptWork += Tick() - tw;
            int ferry = _opt.PushFerry > 0 && _h.RouteFerry > 0
                      ? _opt.PushFerry * _h.RouteFerry : 0;
            int stop = _opt.PushStop > 0 && _h.RouteStop > 0
                     ? _opt.PushStop * _h.RouteStop : 0;
            // The fire price is already inside `work` -- it is a price and not
            // a term, so that the route goes *round* the fire rather than
            // reporting how much of it the cheapest blind route crosses.
            int dead = _opt.PushDead > 0 ? _opt.PushDead * _h.RouteDead : 0;
            int shield = _opt.PushShield > 0 ? _opt.PushShield * _h.RouteShield : 0;
            // Published for the tier, because a weight is not enough on its own:
            // see TierLost.  Valid until the next call, like everything else the
            // heuristic publishes.
            _lastDead = dead > 0;
            // --push-hall: the same tier, from a test that can see a level lost
            // while blocks are still plentiful.  Reads PF, PF2 and the tank cell,
            // and MemoProbe hashes PF2 when the flag is on for that reason.
            if (_opt.PushHall && !_lastDead) _lastDead = _h.HallDeficit(_e) > 0;
            if (_opt.PushEval == RankKey.None) return 0;
            // Everything here is in Eval.Scale fixed point: Rank() publishes the
            // learned score without the divide that used to round it away, and
            // the hand-built addends are lifted to the same scale so that they
            // keep the exact relation to each other and to WorkDistance they
            // have always had.  PushHandScale is the one new degree of freedom
            // -- the ratio of learned score to hand terms, which was never
            // tuned because the learned term was inert.  Under `work` it is
            // Rank() that carries the scale and the ratio cancels.
            int hand = _opt.PushEval == RankKey.Learned ? HandScale : Eval.Scale;
            // The scraped goal board, when the level has one.  The only term in
            // here that is not derived from the level, and the reason a run
            // with it set is hint-assisted and outside the headline rate: see
            // Goal.cs.  Computed below the RankKey.None return rather than
            // beside the other addends, because it is a board scan and an
            // assignment and a key that is about to discard it should not pay
            // for it.
            int goal = _goal != null && _opt.GoalWeight > 0
                     ? _opt.GoalWeight * _goal.Distance(_e) : 0;
            if (!_opt.PushTime) return Rank(work, _opt.PushEval)
                                     + hand * (ferry + stop + dead + shield + goal);
            long tk = Tick();
            int rank = Rank(work, _opt.PushEval);
            _ptRank += Tick() - tk;
            return rank + hand * (ferry + stop + dead + shield + goal);
        }

        /// The fire map of the board the engine is standing on *right now*,
        /// as a count, for the successor about to be emitted.
        ///
        /// Read straight after PushH in the same object initializer, which is
        /// the same coupling `_lastDead` has and works for the same reason: an
        /// object initializer assigns in source order.  The engine still holds
        /// the successor at that point, so this costs one board scan and no
        /// Restore -- and nothing at all when the tier is off, which is what
        /// keeps every measurement taken before this flag reproducible.
        private int SweptNow() => _opt.PushFireTier ? _h.FireCells(_e) : 0;

        // ---- restarts ------------------------------------------------------

        /// SolveOptions.PushHandScale, resolved: 0 means the fitted `work`
        /// weight, and a vector whose `work` weight is 0 or negative falls back
        /// to Eval.Scale rather than collapsing the hand terms.
        private int HandScale
        {
            get
            {
                if (_opt.PushHandScale > 0) return _opt.PushHandScale;
                int w = _eval == null ? 0 : _eval.W[1];      // Feat "work"
                return w > 0 ? w : Eval.Scale;
            }
        }

        /// The width for the attempt in progress.  A field rather than the
        /// option because a restart widens it and one SolveOptions is shared by
        /// every level a worker solves.
        private int _pushWidth;

        /// The per-board cap for the attempt in progress.  A field rather than
        /// the option for the same reason _pushWidth is one, and unlike the
        /// width a restart deliberately leaves it alone.
        private int _pushPerBoard;

        /// Run the beam, and re-run it wider while it keeps dying of an empty
        /// frontier with budget still in hand.
        ///
        /// Layer 3's control law, for a failure with the same shape and the same
        /// argument for it being free: attempt 0 is the plain beam exactly, and
        /// a restart only ever spends budget the dead-end had already forfeit.
        /// Level 1 is what asked for it -- ranked by the learned evaluation with
        /// the ferry term it reaches board-change depth 66 and a WorkDistance of
        /// 15, one ferry from the end, and then dies with **556M of its 600M
        /// nodes unspent**.  Restarting is not a way to spend more; it is the
        /// only way to spend what is already there.
        ///
        /// Only `push-dead-end` restarts.  A `budget` stop has nothing left and
        /// a `push-depth` stop still had a frontier, so in both cases the result
        /// stands.  OutOfBudget is the *stage's* budget, so this cannot overrun
        /// the share the portfolio gave the searcher.
        private SolveResult PushSearch(EngineSnapshot root)
        {
            MemoReset();
            _pushWidth = RecordWidth(root, out int sized);
            _pushPerBoard = _opt.PushPerBoard;
            // Once per level, not once per expansion: the census is of the
            // authored board, which is a static property of the level.  256
            // comparisons, and a restart re-uses the same table.
            if (_opt.PushRare) RareCensus(_rareMult);
            SolveResult r = PushBeam(root);
            int attempts = 0;

            while (!r.Solved && attempts < _opt.PushRestarts
                   && r.Stop == "push-dead-end" && !OutOfBudget)
            {
                attempts++;
                // The frontier emptied, so keep more of it next time.  Capped,
                // because an unbounded doubling turns the last restart into a
                // search that cannot finish one depth: a layer-5 depth costs
                // width x ~4,500 ApplyKey calls.
                _pushWidth = Math.Min(_pushWidth * 2, 9600);
                // The per-board cap is deliberately *not* doubled with it.
                // Doubling both was the first version and --push-trace caught
                // it: by the fourth restart level 1 was running at width 128
                // over **8 distinct boards**, the pose duplicates the cap
                // exists to stop having quietly come back.  A restart buys
                // width; letting it buy poses spends that width on nothing.
                r = PushBeam(root);
            }

            r.Restarts = attempts;
            r.Width = sized;
            TimeReport();
            FessReport();
            return r;
        }

        /// Item 14: the width this level's own record affords, raise-only.
        ///
        /// The driver ladders width *globally* -- 8, 48, 128, 512, 2,048 -- so
        /// a level whose record says 12 board changes and one that says 168 are
        /// searched at the same width in the same round.  Layer 8's framing
        /// arithmetic prices a beam at `closure x width x board changes`, and
        /// both of the factors that are not the width can be had per level for
        /// nothing: the record's shot count *is* this layer's depth (p50 1.00
        /// over the 20 hand recordings, exact on level 6's 168), and the root
        /// pose closure is the closure.  So the width the budget affords is
        ///
        ///     remaining budget / (poses x record shots x F)
        ///
        /// where F is what the estimate is wrong by -- see PushWidthRecord for
        /// the calibration, which spreads over two and a half orders of
        /// magnitude and is why F is a flag.
        ///
        /// **Raise-only**, so nothing that terminates today stops terminating:
        /// the floor is whatever --push-beam asked for, and a level with no
        /// record, or one whose estimate lands under that floor, runs exactly
        /// as it does with the flag off.  In the driver that makes the estimate
        /// a floor under every round rather than a new round-1 the ladder
        /// doubles from -- the ladder takes back over at whichever round first
        /// exceeds it.
        ///
        /// The closure costs what one expansion of this layer costs (~4,500
        /// ApplyKey calls, and they are charged to the budget like any other),
        /// once per level, against a pass measured at 40M.
        ///
        /// Under --push-phases this runs once per *phase* rather than once per
        /// level, because Phase.cs re-enters PushSearch at each committed
        /// milestone -- so a later phase, with less budget left and a different
        /// board under it, is sized narrower.  That is the right answer for the
        /// same reason the budget is the remaining one and not the level's, but
        /// no run has measured the two flags together; both are off by default.
        private int RecordWidth(EngineSnapshot root, out int sized)
        {
            sized = 0;
            int floor = _opt.PushBeamWidth;
            if (_opt.PushWidthRecord <= 0 || _opt.RecordShots <= 0) return floor;

            byte[] board = new byte[256];
            _e.Restore(root);
            CopyBoard(board);
            bool[] region = new bool[256];
            List<EngineSnapshot> poses = PoseClosure(root, board, region, out _);
            int n = poses.Count;
            Drain(poses);
            if (n <= 0) return floor;

            long left = Math.Max(0, _stageNodes - _nodes);
            double est = left / (n * (double)_opt.RecordShots * _opt.PushWidthRecord);
            // The same cap a restart's doubling stops at: a layer-5 depth costs
            // width x ~4,500 ApplyKey calls, so a wider one cannot finish a
            // depth at any budget this project runs at.
            int w = (int)Math.Min(9600, Math.Max(floor, est));
            if (w > floor) sized = w;
            return w;
        }

        // ---- the beam over board changes -----------------------------------

        private SolveResult PushBeam(EngineSnapshot root)
        {
            SolveResult r = new SolveResult();
            HashSet<ulong> seen = new HashSet<ulong>();

            _e.Restore(root);
            seen.Add(_e.StateHash());
            FindFlag(out int fx, out int fy);

            List<Node> frontier = new List<Node>
            {
                // The engine stands on the root here, so the root's own cell
                // costs no Restore either -- and depth 0's `moved=` is
                // meaningless without it.
                new Node { S = CopyOf(root), G = 0, H = TimedH(), Cell = FessNow() },
            };
            List<Node> next = new List<Node>();
            HashSet<ulong> layer = new HashSet<ulong>();

            for (int depth = 0; depth < _opt.PushDepth && frontier.Count > 0; depth++)
            {
                layer.Clear();
                LineBegin(depth);
                foreach (Node parent in frontier)
                {
                    if (OutOfBudget) { r.Stop = "budget"; Recycle(frontier, next); return r; }
                    long tx = _opt.PushTime ? Tick() : 0;
                    int fxFirst = next.Count;
                    bool won = ExpandPush(parent.S, seen, layer, next);
                    if (_opt.PushTime) { _ptExpand += Tick() - tx; _ptExpandN++; }
                    if (won)
                    {
                        Recycle(frontier, next);
                        return Won(r);
                    }
                    // Item 23, and before the intra-depth cut below on purpose:
                    // `offered` is what this expansion put on the table, not
                    // what survived being on it beside somebody else's.
                    if (_opt.PushFessTrace) FessExpanded(parent, next, fxFirst);
                    // One expansion offers a successor per (pose x direction),
                    // so a full layer would be width x closure snapshots live at
                    // once.  Trim as we go, exactly as layer 1 does: later
                    // parents still compete against the survivors and the live
                    // set stays O(width).
                    if (next.Count > 4 * _pushWidth) TimedCut(next, _pushWidth);
                }

                LineBefore(depth, next, _pushWidth);
                TimedCut(next, _pushWidth);
                LineAfter(depth, next);
                if (_opt.PushFessTrace) FessDepth(depth, next);
                if (_opt.PushTrace)
                {
                    Console.Error.WriteLine(
                        "  push d={0,3} front={1,5} boards={2,5} best={3,5} closure~{4,5} "
                        + "trunc={5,4} sterile={7,4}/{8,4} nodes={6}",
                        depth, next.Count, DistinctBoards(next),
                        // In work units: H is Eval.Scale fixed point since the
                        // divide came out of Eval.Score, and every reading of
                        // this column in docs/solver/ is a work distance.
                        next.Count > 0 ? next[0].H / Eval.Scale : -1,
                        _pxCount > 0 ? _pxClosure / _pxCount : 0, _pxTrunc, _nodes,
                        _pxSterile, _pxCount);
                    if (_opt.PushTraceBoard && next.Count > 0) TraceBoard(next[0]);
                    if (_opt.PushRead)
                        Console.Error.WriteLine(
                            "        read: {0}/{1} successors advanced ({2}%), "
                            + "of them enables-only {5}, rare {6} ({7}%), "
                            + "expansions with a barrier {3}, without {4}",
                            _pxAdv, _pxSucc, _pxSucc > 0 ? 100 * _pxAdv / _pxSucc : 0,
                            _pxBarrier, _pxNoBarrier, _pxEnab, _pxRare,
                            _pxSucc > 0 ? 100 * _pxRare / _pxSucc : 0);
                    // The selectivity of the fire tier, which is the number
                    // that decides whether it is a filter at all: promote
                    // almost everything and it is a no-op, almost nothing and
                    // the beam cannot use it.  _pxSucc is the read's
                    // denominator and is only counted when the read is on, so
                    // this prints its own.
                    if (_opt.PushFireTier)
                        Console.Error.WriteLine(
                            "        fire: {0}/{1} successors sweep fewer cells ({2}%), "
                            + "frontier sweeps {3} at best, {4} at least",
                            _pxFire, _pxFireSeen,
                            _pxFireSeen > 0 ? 100 * _pxFire / _pxFireSeen : 0,
                            next.Count > 0 ? next[0].Swept : -1, LeastSwept(next));
                    _pxClosure = _pxCount = _pxTrunc = _pxSterile = 0;
                    _pxSucc = _pxAdv = _pxEnab = _pxBarrier = _pxNoBarrier = _pxRare = 0;
                    _pxFire = _pxFireSeen = 0;
                }

                // Item 5: this depth consumed something, so the phase is over
                // and PushPhases commits to the board it found.  Placed after
                // the trace so a --push-trace run still prints the depth that
                // ended the phase, and before the frontier swap because that
                // frontier is about to be thrown away by the commit anyway.
                if (_opt.PushPhases && PhaseDone)
                {
                    r.Stop = "push-phase";
                    Recycle(frontier, next);
                    return r;
                }

                foreach (Node n in frontier) Give(n.S);
                frontier.Clear();
                (frontier, next) = (next, frontier);
                Close(frontier, seen);
            }

            r.Stop = frontier.Count == 0 ? "push-dead-end" : "push-depth";
            Recycle(frontier, next);
            return r;
        }

        // ---- one expansion --------------------------------------------------

        /// The PF-preserving closure from `at`, and every board change reachable
        /// from any pose in it.  True when the engine is left standing on the
        /// flag, in which case its RecBuffer prefix is the solution and the
        /// caller must not touch the engine before reading it.
        private bool ExpandPush(EngineSnapshot at, HashSet<ulong> seen,
                                HashSet<ulong> layer, List<Node> next)
        {
            List<EngineSnapshot> closure = _pushClosure;
            HashSet<ulong> local = _pushLocal;
            closure.Clear();
            local.Clear();
            _workEpoch++;

            byte[] board = at.PF;                  // the parent's playfield
            _e.Restore(at);
            local.Add(_e.StateHash());
            closure.Add(CopyOf(at));
            int startKeys = at.KeyLen;
            bool truncated = false;
            // Where this expansion's successors start in `next`, so the read can
            // tier them afterwards.  It has to be afterwards: the successors are
            // emitted while the closure is still being walked, and the read
            // needs the *finished* closure -- that set is what tells layer 2's
            // FrontierObstacles where the tank demonstrably got to.
            int first = next.Count;

            // Pass one and pass two are the same loop.  A movement key from a
            // closure pose either leaves PF alone -- in which case the result is
            // another pose, i.e. closure -- or does not, in which case it is a
            // board change and the head of a push run.  Doing both here rather
            // than re-driving every pose afterwards is what keeps this layer's
            // cost per expansion close to layer 1's despite the larger closure:
            // no ApplyKey is spent twice.
            for (int head = 0; head < closure.Count; head++)
            {
                if (closure.Count >= _opt.PushClosureNodes) { truncated = true; break; }
                EngineSnapshot s = closure[head];
                if (s.KeyLen - startKeys >= _opt.PushClosureDepth) { truncated = true; continue; }

                foreach (byte key in MoveKeys)
                {
                    if (OutOfBudget) { Drain(closure); return false; }
                    _e.Restore(s);
                    _nodes++;
                    StepResult step = TimedApply(key);
                    if (step == StepResult.Win) { Drain(closure); return true; }
                    if (step != StepResult.Ok) continue;       // dead or spinning
                    if (_e.Game.RecP >= (uint)_opt.MaxKeys) continue;

                    if (BoardIs(board))
                    {
                        // Movement only.  A pose, and a place to push from.
                        if (!local.Add(_e.StateHash())) continue;
                        closure.Add(_e.Snapshot(Take()));
                        continue;
                    }

                    // The board moved: this key is a board change, and the same
                    // key pressed again may well be the next cell of the same
                    // ferry.  Emit each changed cell as its own successor.
                    if (PushRun(key, seen, layer, next)) { Drain(closure); return true; }
                }
            }

            // A shot from every pose, with layer 1's prune: if the state hash is
            // unchanged after the space bar then nothing happened at all -- not
            // even an anti-tank turn, since AntiTank() runs inside the same
            // key-consuming tick -- so the successor is the pose we fired from,
            // which is already in this closure.
            foreach (EngineSnapshot c in closure)
            {
                if (OutOfBudget) break;
                _e.Restore(c);
                ulong before = _e.StateHash();
                _nodes++;
                StepResult step = TimedApply(Fire);
                if (step == StepResult.Win) { Drain(closure); return true; }
                if (step != StepResult.Ok) continue;
                if (_e.Game.RecP >= (uint)_opt.MaxKeys) continue;

                ulong after = _e.StateHash();
                if (after == before) continue;

                // The board moved, so the *same* shot fired again from this
                // same pose may well push the same block one cell further --
                // the drive push's run, for the laser.  See ShotRun.
                if (_opt.PushShotRun > 1 && !BoardIs(board))
                {
                    if (ShotRun(seen, layer, next)) { Drain(closure); return true; }
                    continue;
                }

                if (!PushFresh(after, seen, layer)) continue;
                next.Add(new Node
                {
                    S = _e.Snapshot(Take()), G = (int)_e.Game.RecP, H = TimedH(), Hash = after,
                    Tier = _lastDead ? TierLost : EmitTier, Swept = SweptNow(),
                    Cell = FessNow(),
                });
            }

            if (truncated) KeepBestPoses(closure, seen, layer, next);
            long tr = _opt.PushTime ? Tick() : 0;
            if (_opt.PushRead) ReadTier(at, closure, next, first);
            if (_opt.PushTime) { _ptRead += Tick() - tr; _ptReadN++; tr = Tick(); }
            if (_opt.PushFireTier) FireTier(at, next, first);
            if (_opt.PushTime) _ptFire += Tick() - tr;
            TimeCensus(next, first);
            // Item 5, and last on purpose: a milestone is recorded with the
            // Tier every derivation above has finished assigning, so the
            // chain's choice between two milestones is the beam's own order
            // rather than a second opinion about it.
            if (_opt.PushPhases) PhaseMark(next, first);
            if (_opt.PushTrace)
            {
                _pxClosure += closure.Count;
                _pxCount++;
                if (truncated) _pxTrunc++;
                // Counted after every derivation has run, for the reason
                // ReadCount's comment gives: an instrument that measures the
                // wrong moment says the layer does nothing.  KeepBestPoses and
                // ReadTier are both above, so `first` to next.Count is the
                // whole of what this expansion contributed.
                if (next.Count == first) _pxSterile++;
            }
            Drain(closure);
            return false;
        }

        /// The width trim, over *boards* rather than over states.
        ///
        /// The trim every other layer uses keeps the best `width` successors.
        /// Here a successor is (board change, the pose it was fired from) and
        /// one board change is reachable from every pose in the closure, so
        /// that trim keeps ~40 copies of the same playfield: on LaserTank.lvl
        /// level 1 a width of 48 held between **1 and 9 distinct boards**, and
        /// at three depths exactly one.  Every copy then costs its own closure
        /// -- ~4,500 ApplyKey calls -- to expand into the successors its twin
        /// has already produced, so the duplicates are not merely useless, they
        /// are where the layer's whole budget goes.
        ///
        /// So: sort as before, then keep a successor only while its playfield
        /// has fewer than `PushPerBoard` representatives.  Two consequences,
        /// both deliberate:
        ///
        ///   * the frontier may come out *narrower* than the width, and that is
        ///     the point -- a depth that offers six distinct boards should cost
        ///     six closures, not forty-eight;
        ///   * poses are not interchangeable in general (a board change can cut
        ///     the map in two, and the tank is on one side of it), which is why
        ///     the cap is a number rather than a dedupe.  A restart still does
        ///     not raise it: see PushSearch for what --push-trace said about
        ///     letting it.
        ///
        /// PushPerBoard = 0 restores the plain trim exactly.
        private void PushCut(List<Node> next, int width)
        {
            int per = _pushPerBoard;
            if (per <= 0) { Cut(next, width); return; }
            if (next.Count == 0) return;

            next.Sort(static (a, b) => a.Tier != b.Tier ? a.Tier - b.Tier
                                     : a.H != b.H ? a.H - b.H : a.G - b.G);

            Dictionary<ulong, int> held = new Dictionary<ulong, int>();
            int keep = 0;
            for (int i = 0; i < next.Count && keep < width; i++)
            {
                Node n = next[i];
                if (n.Board == 0) n.Board = BoardKey(n.S.PF);
                held.TryGetValue(n.Board, out int have);
                if (have >= per) continue;
                held[n.Board] = have + 1;
                // Everything between `keep` and `i` was passed over, so the
                // node being displaced is one this pass has already refused.
                (next[keep], next[i]) = (next[i], next[keep]);
                keep++;
            }

            for (int i = keep; i < next.Count; i++) Give(next[i].S);
            next.RemoveRange(keep, next.Count - keep);
        }

        /// The best node's playfield, printed the way tools/dump_level.py prints
        /// one.  --push-trace says a depth's best score; on a level whose
        /// ranking key has gone flat that is exactly the number that does not
        /// tell you what the beam is looking at.
        private static void TraceBoard(Node n) => TraceBoard(n.S, n.H / Eval.Scale);

        /// Item 5 prints the board it is about to *commit* to, which is a
        /// snapshot and not a Node -- and that board is the one thing about a
        /// phase chain that has to be readable, because a chain that commits to
        /// a dead board looks exactly like a chain whose next phase is hard.
        private static void TraceBoard(EngineSnapshot s, int h)
        {
            const string Name = ".TF~#Bb^>v<mnopURDLCqwerIi";
            System.Text.StringBuilder b = new System.Text.StringBuilder();
            for (int y = 0; y < 16; y++)
            {
                b.Append("        ");
                for (int x = 0; x < 16; x++)
                {
                    byte c = s.PF[x * 16 + y];
                    b.Append(c < Name.Length ? Name[c] : '?');
                }
                if (y == 0) b.Append("   tank ").Append(s.Tank.X).Append(',').Append(s.Tank.Y);
                if (y == 1) b.Append("   h=").Append(h);
                b.Append(Environment.NewLine);
            }
            Console.Error.Write(b.ToString());
        }

        /// How many *distinct playfields* a frontier holds.
        ///
        /// The number this layer turned out to live or die by.  A successor is
        /// (board change, pose fired from), and one board change is reachable
        /// from every pose in the closure -- so a width of 48 can be 48 poses of
        /// two boards.  The read counts the same quantity from the other side
        /// ("4 distinct board changes reachable right now"); this counts what
        /// survives the trim.
        private static int DistinctBoards(List<Node> next)
        {
            HashSet<ulong> seen = new HashSet<ulong>();
            foreach (Node n in next) seen.Add(BoardKey(n.S.PF));
            return seen.Count;
        }

        /// FNV-1a over the playfield alone -- the same definition of "the board
        /// changed" that Push.cs searches by and Profile.cs measures in.
        private static ulong BoardKey(byte[] pf)
        {
            ulong h = 0xcbf29ce484222325UL;
            for (int i = 0; i < 256; i++) h = (h ^ pf[i]) * 0x100000001b3UL;
            return h;
        }

        /// The engine has just made a board change with `key`.  Emit it, then
        /// keep pressing the same key while the board keeps changing.
        ///
        /// The run is what makes a multi-cell ferry cheap: pushing a block three
        /// squares is three successors from *one* closure, not three expansions
        /// each paying for its own.  It stops the moment a key changes nothing,
        /// because at that point the tank is pushing against something that will
        /// not move and every continuation is some other pose's business.
        private bool PushRun(byte key, HashSet<ulong> seen, HashSet<ulong> layer,
                             List<Node> next)
        {
            CopyBoard(_boardPrev);
            for (int k = 1; ; k++)
            {
                ulong h = _e.StateHash();
                if (PushFresh(h, seen, layer))
                    next.Add(new Node
                    {
                        S = _e.Snapshot(Take()), G = (int)_e.Game.RecP, H = TimedH(), Hash = h,
                        Tier = _lastDead ? TierLost : EmitTier, Swept = SweptNow(),
                        Cell = FessNow(),
                    });

                if (k >= _opt.PushRun) return false;
                if (OutOfBudget) return false;

                _nodes++;
                StepResult step = TimedApply(key);
                if (step == StepResult.Win) return true;
                if (step != StepResult.Ok) return false;
                if (_e.Game.RecP >= (uint)_opt.MaxKeys) return false;
                if (BoardIs(_boardPrev)) return false;          // the push ended
                Buffer.BlockCopy(_boardNow, 0, _boardPrev, 0, 256);
            }
        }

        /// The engine has just made a board change by *firing*.  Emit it, then
        /// keep firing from the same pose while the board keeps changing.
        ///
        /// PushRun for the laser, and the asymmetry between the two is what
        /// `LaserTank.lvl` level 2 "Easy Level Conveyor" is made of.  A drive
        /// push carries the tank along with the block, so pressing the same key
        /// again continues it and PushRun collapses a k-cell ferry into k
        /// successors of *one* expansion.  A shot leaves the tank where it is,
        /// so pushing a block k cells by laser was k separate depths of the
        /// beam, each paying for its own closure and each ranked by a key that
        /// does not move while a block is in transit.  Level 2's human line
        /// pushes four blocks 4, 2, 8+8 and 6+4 cells: **32 board changes, of
        /// which 26 are a repeat of the shot before them**, on a WorkDistance
        /// that goes 13 -> 11 over the whole level.  At depth-per-cell that is a
        /// 32-deep breadth-first search on a flat ranking key; run-compressed it
        /// is six.
        ///
        /// The stopping rule is PushRun's, for PushRun's reason: the run ends
        /// the moment a shot changes nothing, because the block has hit
        /// something that will not move and every continuation is some other
        /// pose's business.  A roto-mirror cycles rather than stopping, so the
        /// PushRun cap bounds this as it bounds that.
        private bool ShotRun(HashSet<ulong> seen, HashSet<ulong> layer, List<Node> next)
        {
            // BoardIs() has just left the post-shot board in _boardNow.
            Buffer.BlockCopy(_boardNow, 0, _boardPrev, 0, 256);
            for (int k = 1; ; k++)
            {
                ulong h = _e.StateHash();
                if (PushFresh(h, seen, layer))
                    next.Add(new Node
                    {
                        S = _e.Snapshot(Take()), G = (int)_e.Game.RecP, H = TimedH(), Hash = h,
                        Tier = _lastDead ? TierLost : EmitTier, Swept = SweptNow(),
                        Cell = FessNow(),
                    });

                if (k >= _opt.PushShotRun) return false;
                if (OutOfBudget) return false;

                _nodes++;
                StepResult step = TimedApply(Fire);
                if (step == StepResult.Win) return true;
                if (step != StepResult.Ok) return false;
                if (_e.Game.RecP >= (uint)_opt.MaxKeys) return false;
                if (BoardIs(_boardPrev)) return false;          // the push ended
                Buffer.BlockCopy(_boardNow, 0, _boardPrev, 0, 256);
            }
        }

        /// The escape hatch, and it fires *only when the closure truncated*.
        ///
        /// An untruncated closure is the complete set of poses reachable without
        /// touching the board, so every way forward from it is a board change
        /// and every one of those has already been emitted -- a pure-movement
        /// successor would be a state the next expansion re-derives for free.
        /// Layer 1 keeps its MoveOnlyK unconditionally because its closure is
        /// depth-bounded and almost always short; this one is bounded by the
        /// pose count and usually is not, so the hatch is the exception rather
        /// than the rule and says so by being conditional.
        ///
        /// Tier 1, so Cut() lets these fill only the width that real board
        /// changes left empty -- the same contract layer 2's slack has.
        private void KeepBestPoses(List<EngineSnapshot> closure, HashSet<ulong> seen,
                                   HashSet<ulong> layer, List<Node> next)
        {
            int k = _opt.PushMoveOnlyK;
            if (k <= 0 || closure.Count <= 1) return;

            // Best-k by WorkDistance, memoised by tank cell: inside one closure
            // the board does not change, so the value depends on the cell alone.
            Span<int> bestAt = stackalloc int[16];
            Span<int> bestD = stackalloc int[16];
            if (k > 16) k = 16;
            int have = 0;

            for (int i = 1; i < closure.Count; i++)          // 0 is the parent itself
            {
                EngineSnapshot s = closure[i];
                int cell = s.Tank.X * 16 + s.Tank.Y;
                if (_workStamp[cell] != _workEpoch)
                {
                    _e.Restore(s);
                    _workAt[cell] = _h.WorkDistance(_e);
                    _workStamp[cell] = _workEpoch;
                }
                int d = _workAt[cell];

                if (have < k) { bestAt[have] = i; bestD[have] = d; have++; }
                else
                {
                    int worst = 0;
                    for (int j = 1; j < have; j++) if (bestD[j] > bestD[worst]) worst = j;
                    if (d < bestD[worst]) { bestD[worst] = d; bestAt[worst] = i; }
                }
            }

            for (int i = 0; i < have; i++)
            {
                EngineSnapshot s = closure[bestAt[i]];
                _e.Restore(s);
                ulong h = _e.StateHash();
                if (!PushFresh(h, seen, layer)) continue;
                next.Add(new Node
                {
                    S = _e.Snapshot(Take()), G = s.KeyLen, H = TimedH(), Hash = h,
                    Tier = TierPose,
                    // The hatch is projected like any other successor: a
                    // pure-movement escape is exactly the successor that
                    // changes `region` without changing `blocks`, and leaving
                    // it out would bias the one column that has to move.
                    Cell = FessNow(),
                });
            }
        }

        // ---- layer 6: the read, as this beam's first sort key ---------------

        /// The four tiers, and the numbering is the contract with Cut().
        ///
        /// TierPose stays above every board change whether the read is on or
        /// off, so turning the read off leaves the ordering layer 5 shipped
        /// with: every board change at TierAdvance, poses behind them.  That
        /// equivalence is checked rather than asserted -- `--push-read off`
        /// reproduces layer 5's bench keystream for keystream.
        ///
        /// TierEnables sits *between* the read's three derivations and the rest
        /// rather than joining TierAdvance, and that placement is the whole
        /// design.  Measured over the twenty hand recordings the fourth
        /// derivation names 97% of board changes but also 79% of the successors
        /// offered, so as a promotion into TierAdvance it would be no filter at
        /// all -- it would only dilute one that works.  As a tier of its own it
        /// can reorder nothing except the group the other three were already
        /// silent about, which is exactly the group the roto rotations of
        /// LaserTank.lvl 1 sit in.
        ///
        /// `opens` moves out of TierAdvance and behind TierEnables when -- and
        /// only when -- the fourth derivation is on, which is what keeps the
        /// numbering a contract rather than a preference.  With --push-enables 0
        /// the tiering is layer 6's exactly, opens included; with it on, the
        /// order is the one LaserTank.lvl 1 measures.  On its first ten board
        /// changes the two free derivations name *nothing* (the flag sits in a
        /// water pocket, so no effect ever lands on the barrier), `opens` names
        /// four of seven successors and misses the human's move at seven of
        /// them, and `enables` names three of seven and hits nine of ten.  A
        /// derivation that is more selective *and* more accurate belongs in
        /// front of one that is neither.
        ///
        /// TierRare is item 17's and it goes in front of all of them, on the
        /// same rule that placed TierEnables and by the widest margin the read
        /// has measured: over the twenty hand recordings' 800 board changes
        /// `rare` names 5.1% of the successors offered and is what the human
        /// did 16.0% of the time -- 3.15x, against 1.43x for `advance`, 1.40x
        /// for `opens` and 1.34x for `enables`.  Most selective *and* most
        /// accurate, which is the condition, and the cheapest of the four to
        /// compute besides: no pose closure and no second enumeration, one
        /// scan of the delta against a census taken once per level.
        ///
        /// Inserting a tier at 0 shifts every constant below it by one and
        /// **that changes the number --push-line prints in its tier column** --
        /// the same caveat session 31 recorded when TierFire was inserted at 3.
        /// Nothing else reads a tier as a value: Cut(), PushCut and the three
        /// other beams all sort on it.
        private const int TierRare = 0;      // the author placed few of these, so it is there for a reason
        private const int TierAdvance = 1;   // the read says this exists for a reason
        private const int TierEnables = 2;   // ...or at least it makes something new possible
        private const int TierOpens = 3;     // ...or it puts the tank somewhere new to stand
        private const int TierFire = 4;      // ...or it takes cells away from the anti-tanks
        private const int TierOther = 5;     // a board change nothing above has spoken for
        private const int TierPose = 6;      // the truncation escape hatch
        private const int TierLost = 7;      // ...and a board that cannot win

        // TierFire is item 5's, and it sits *below* all three of the read's
        // derivations rather than among them, for the reason TierEnables sits
        // where it does: it can then reorder nothing except the group the read
        // was already silent about.  On the population it is for that group is
        // everything -- a GAUNTLET's barrier set is empty by construction, so
        // `on the barrier` names 0 of 63,454 expansions on `LaserTank.lvl` 10
        // and the read's other two are conditional on the route it never
        // settles -- and on a ferry level, where the read does speak, the tier
        // is behind it and cannot dilute it.  See FireTier.

        /// The tier a board change is emitted at, before any pass has spoken.
        ///
        /// TierAdvance normally, which is what every configuration measured
        /// before the fire tier used, and what makes `--push-read off`
        /// reproduce layer 5's ordering.  But with the read off there is no
        /// pass to assign tiers at all, so there would be nothing above
        /// TierAdvance for a fire tier to promote *into*; that one combination
        /// emits at TierOther instead, which moves every board change by the
        /// same constant and so leaves the ordering among them alone.
        private int EmitTier => _opt.PushFireTier && !_opt.PushRead
                              ? TierOther : TierAdvance;

        // TierLost is set at emission rather than by the read, because it is
        // the one thing here that is not an opinion about which successor is
        // most promising: a hole on the route with no live block left to fill
        // it is a board no continuation wins from.  A weight on RouteDead alone
        // was not enough on `LaserTank.lvl` 6, and the trace says exactly why --
        // the beam's best score *rose*, 155 -> 300 over sixty depths, because
        // once the eight boards it was holding had each frozen a block every
        // successor of every one of them had frozen one too, and a penalty they
        // all pay is not a penalty.  A tier below the escape hatch means a live
        // board is preferred to a lost one at any score at all, and it is still
        // only an ordering: when everything on offer is lost they are all still
        // there, which is what keeps a conservative test from being able to
        // refuse a level.  Off unless --push-dead or --push-hall is; the second
        // is Heuristic.HallDeficit, a sound test rather than a count.

        /// Item 17's test, asked of one successor.
        ///
        /// `RareOfDelta` is the function --read-dump scores the *human's* move
        /// with, called on the same pair of boards, so the tier and the 3.15x
        /// that earned it cannot drift apart.  The census behind it is
        /// `Level.PF` -- the board as authored, not the one being searched --
        /// which is why it is taken once in PushSearch and not per expansion.
        ///
        /// One scan of 256 cells against ReadAdvances' own scan of the same
        /// delta at the same point, so the cost is a second pass over a board
        /// inside an expansion of ~4,500 ApplyKey calls.
        private bool RarePush(byte[] before, byte[] after)
        {
            int r = RareOfDelta(_rareMult, before, after);
            return r > 0 && r <= _opt.ReadRareMax;
        }

        /// Tier this expansion's successors by the read.
        ///
        /// Three derivations, in the order they cost.  `on the barrier` and the
        /// ferry are one Dijkstra for the whole expansion plus a board compare
        /// per successor, so they are effectively free against an expansion of
        /// ~4,500 ApplyKey calls.  `opens` is a second pose closure *each*, so
        /// only the best `--push-read-opens` still-untiered successors are asked
        /// -- best by H, which is the ordering that would otherwise have decided
        /// them anyway.  Past that cap the question is not asked and the
        /// successor stays at TierOther: a missing promotion, never a wrong one.
        ///
        /// The cap is the whole risk of this layer and it is why it is a number
        /// on the command line.  Layer 5's problem was never that it ranked
        /// badly, it was that one expansion costs two orders of magnitude more
        /// than a raw-beam successor; a read that doubles the expansion has to
        /// buy more than it spends, and that is a measurement, not an argument.
        private void ReadTier(EngineSnapshot at, List<EngineSnapshot> closure,
                              List<Node> next, int first)
        {
            if (next.Count <= first) return;
            ReadDerive(at, closure);
            if (_opt.PushTrace)
            {
                if (_readBarrier.Count > 0) _pxBarrier++; else _pxNoBarrier++;
            }

            byte[] before = at.PF;
            int untiered = 0;
            for (int i = first; i < next.Count; i++)
            {
                Node n = next[i];
                if (n.Tier == TierPose || n.Tier == TierLost) continue;
                if (_opt.PushRare && RarePush(before, n.S.PF)) { n.Tier = TierRare; continue; }
                n.Tier = ReadAdvances(before, n.S.PF) ? TierAdvance : TierOther;
                if (n.Tier == TierOther) untiered++;
            }

            EnablesPass(before, next, first);
            int k = _opt.PushReadOpens;
            if (k != 0 && untiered > 0) Opens(at, next, first, k);
            ReadCount(next, first);
        }

        /// The read's third derivation over this expansion's successors.
        ///
        /// Split out of ReadTier when the fourth derivation arrived: it used to
        /// be two early returns, and an early return is exactly the wrong shape
        /// for a pass that has to be followed by another one -- --push-enables
        /// measured as inert for a whole round of benching because it sat after
        /// them and only the k>0 path ever reached it.
        private void Opens(EngineSnapshot at, List<Node> next, int first, int k)
        {
            // k < 0: the cheap derivation, on every untiered successor, because
            // at a BFS apiece there is no reason to ration it.
            int tier = _opt.PushEnables > 0 ? TierOpens : TierAdvance;
            if (k < 0)
            {
                _e.Restore(at);
                int was = _h.TankRegion(_e);
                for (int i = first; i < next.Count; i++)
                    if (next[i].Tier == TierOther && ReadOpensCheap(next[i].S, was))
                        next[i].Tier = tier;
                return;
            }

            // k > 0: the executed derivation, rationed. Ask the best `k` of
            // them in H order -- the ordering that would otherwise have decided
            // them anyway, so the ration costs nothing when it guesses right.
            List<int> ask = new List<int>();
            for (int i = first; i < next.Count; i++)
                if (next[i].Tier == TierOther) ask.Add(i);
            ask.Sort((a, b) => next[a].H - next[b].H);
            if (ask.Count > k) ask.RemoveRange(k, ask.Count - k);

            foreach (int i in ask)
            {
                if (OutOfBudget) break;
                if (ReadOpens(next[i].S)) next[i].Tier = tier;
            }
        }

        /// The fourth derivation, in the search: **after this change, can the
        /// tank make a board change it could not make before?**
        ///
        /// The three derivations above are all about the *route* -- something
        /// landed on the barrier, a block moved nearer the water, the tank can
        /// stand somewhere new.  A move that aims a laser is none of those and
        /// is invisible to every ranking key this project has: `LaserTank.lvl`
        /// 1 turns three roto-mirrors five times before its first fill, and
        /// across all five the heuristic is flat at 55 and the read says
        /// nothing.  What those five moves *do* is put shots on the board that
        /// did not exist a moment ago, which is a question the engine can be
        /// asked without knowing what a mirror is.
        ///
        /// The parent's own answer is nearly free: `next` is, by construction,
        /// every board change the tank can make from here, so the set to
        /// compare against is the expansion's own output.  *Nearly*, and the
        /// gap is worth naming -- a successor whose exact state sat on an
        /// earlier frontier was refused by the closed set and never reached
        /// `next`, so `had` can be a subset of what the parent could really do
        /// and the derivation then over-promotes.  One delta usually arrives
        /// from many poses and only some of them are closed, so the subset is
        /// close; it errs toward promoting, which dilutes the tier rather than
        /// mis-ranking against it.  The child's answer costs a pose
        /// closure and an enumeration on top of it, so it is asked per
        /// *playfield* rather than per successor (every pose of one board
        /// answers identically) and capped by --push-enables.  Past the cap the
        /// question is not asked and the successor stays at TierOther: a
        /// missing promotion, never a wrong one, exactly as `opens` is rationed.
        private void EnablesPass(byte[] before, List<Node> next, int first)
        {
            int cap = _opt.PushEnables;
            if (cap <= 0) return;

            // The ration that makes the price survivable, and it is session
            // 18's finding re-used: a tier can only matter at a width the tiers
            // above it do not already fill.  Count what this depth has already
            // promoted -- across every parent expanded so far, because they all
            // compete in one trim -- and if that alone covers the width, the
            // enables tier would reorder nothing and the pass is pure cost.
            //
            // This is what separates the two populations the measurements
            // disagree about.  On a ferry level the read fills the shipped
            // width of 8 inside the first parent or two, so the pass is mostly
            // skipped and the bench comes back to 19/50 from the 12/50 the
            // ungated version scored, against 20/50 with the derivation off; on
            // LaserTank.lvl 1, where the two free derivations name *nothing*
            // for the whole first half of the level, it is asked every time.
            int promoted = 0;
            for (int i = 0; i < next.Count; i++)
                if (next[i].Tier < TierOther) promoted++;
            if (promoted >= _pushWidth) return;

            List<int> cand = new List<int>();
            for (int i = first; i < next.Count; i++)
            {
                if (next[i].Tier != TierOther) continue;
                if (next[i].Board == 0) next[i].Board = BoardKey(next[i].S.PF);
                cand.Add(i);
            }
            if (cand.Count == 0) return;

            HashSet<string> had = new HashSet<string>();
            for (int i = first; i < next.Count; i++)
                if (next[i].Tier != TierPose)
                    had.Add(Effect.DeltaOf(before, next[i].S.PF));

            cand.Sort((a, b) => next[a].H - next[b].H);
            Dictionary<ulong, bool> verdict = new Dictionary<ulong, bool>();
            foreach (int i in cand)
            {
                if (verdict.Count >= cap) break;
                if (OutOfBudget) break;
                if (verdict.ContainsKey(next[i].Board)) continue;
                verdict[next[i].Board] = EnablesNew(next[i].S, had);
            }

            foreach (int i in cand)
                if (verdict.TryGetValue(next[i].Board, out bool v) && v)
                    next[i].Tier = TierEnables;
        }

        /// Does this state offer a board change whose delta is not in `had`?
        ///
        /// The same enumeration Analyze.cs's read runs, stopped at the first
        /// answer: a pose closure, then every key from every pose, and the
        /// first delta the parent could not produce wins.  Compared on the
        /// delta alone (Effect.DeltaOf) -- whether the same change arrives by
        /// driving or by shooting is not part of "could the tank do this a
        /// moment ago".
        private bool EnablesNew(EngineSnapshot after, HashSet<string> had)
        {
            byte[] board = new byte[256];
            _e.Restore(after);
            CopyBoard(board);
            bool[] then = new bool[256];
            List<EngineSnapshot> poses =
                PoseClosure(after, board, then, out bool won, _opt.PushEnablesPoses);
            if (won) { Drain(poses); return true; }

            byte[] now = new byte[256];
            bool found = false;
            foreach (EngineSnapshot p in poses)
            {
                if (found || OutOfBudget) break;
                if (p.KeyLen >= _opt.MaxKeys) continue;
                for (int k = 0; k <= MoveKeys.Length; k++)
                {
                    byte key = k == MoveKeys.Length ? Fire : MoveKeys[k];
                    _e.Restore(p);
                    _nodes++;
                    if (_e.ApplyKey(key, _opt.TickCap) != StepResult.Ok) continue;
                    CopyBoard(now);
                    if (now.AsSpan().SequenceEqual(board)) continue;
                    if (!had.Contains(Effect.DeltaOf(board, now))) { found = true; break; }
                }
            }
            Drain(poses);
            return found;
        }

        /// --push-trace only: the least exposed board the frontier holds.
        ///
        /// The column the fire tier has to be read by, and `best=` is not it:
        /// that one is a work distance, so a tier that trades distance for
        /// exposure makes it *worse* by construction and the instrument would
        /// report the layer doing harm while it did exactly what it says.  This
        /// file has paid for that mistake twice already.
        private static int LeastSwept(List<Node> next)
        {
            int least = -1;
            foreach (Node n in next)
                if (least < 0 || n.Swept < least) least = n.Swept;
            return least;
        }

        // ---- item 5: the fire map as a tier ---------------------------------

        /// **Does this change take cells away from the anti-tanks?**
        ///
        /// Session 29 traced `LaserTank.lvl` 10 for 27 minutes and the finding
        /// was one column: the read named a barrier on **0 of 63,454
        /// expansions**, because a GAUNTLET has no terrain to clear and its
        /// barrier set is empty *by construction*.  Layers 6, 7 and 8 are
        /// therefore all inert on it, the beam is left ranking 1,024 distinct
        /// playfields by work distance alone, and `best=` bottoms out at 22 by
        /// depth 18 and then *regresses* to 28 and holds it for the last 28
        /// depths.  Depth was not the constraint -- the run reached d=63, past
        /// the 53 board changes of the hand line, with `trunc=0` throughout.
        ///
        /// On such a board the quantity that has to fall is not distance to the
        /// flag, it is **exposure**.  `--push-fire` already prices exposure,
        /// and this file's sixth rule says why that is not enough: it is an
        /// addend inside PushH, and on a board covered by ten anti-tanks every
        /// successor of every held board pays it, so it raises the best score
        /// and steers nothing.  The rule's own prescription is a tier, which is
        /// what this is -- layer 7's shape (`--push-stop` promotes on a
        /// relation to a cell, not on a distance) applied to a map layer 8
        /// already computes.
        ///
        /// The test is strict and it is a count, not a model: a successor whose
        /// board leaves the anti-tanks sweeping *fewer* enterable cells than
        /// the parent's did is promoted.  Level 10's own mechanic is exactly
        /// that and `--analyze` prints it -- shooting the anti-tank at (1,13)
        /// pushes it up into row 12, which the anti-tank at (15,12) already
        /// covers, so row 13 comes free and the read calls it "+33 cells to
        /// stand in".  A shot that merely rearranges the same coverage does not
        /// qualify, and neither does one that trades a row for a row.
        ///
        /// Three things keep it cheap enough to ask of every successor, which
        /// is the whole reason it is worth having beside `opens` -- `opens` is
        /// the better question and costs a pose closure apiece, so it is
        /// rationed by `--push-read-opens` and on level 10 promoted 2 of
        /// 526,164:
        ///
        ///   * the count rides along with the successor (Node.Swept, filled in
        ///     at emission from the fire map PushH has just built), so this
        ///     pass adds one board scan per *expansion* and none per successor;
        ///   * a board no anti-tank covers returns immediately, so the pass is
        ///     free on the half of the corpus that is a ferry;
        ///   * it is an ordering that cannot refuse a state, so when nothing
        ///     reduces exposure the frontier is exactly what it was.
        private void FireTier(EngineSnapshot at, List<Node> next, int first)
        {
            if (next.Count <= first) return;
            _e.Restore(at);
            int was = _h.FireCells(_e);
            if (was == 0) return;        // no anti-tank covers this board

            for (int i = first; i < next.Count; i++)
            {
                Node n = next[i];
                if (n.Tier != TierOther) continue;
                if (_opt.PushTrace) _pxFireSeen++;
                if (n.Swept >= was) continue;
                n.Tier = TierFire;
                if (_opt.PushTrace) _pxFire++;
            }
        }

        /// --push-trace only: the tiering as it finally stands, counted after
        /// every derivation has run.  Counting it before the `opens` pass was
        /// the first version and it reported 0% where the truth was 40% -- an
        /// instrument that measures the wrong moment says the layer does
        /// nothing, which is exactly the conclusion it nearly bought.
        private void ReadCount(List<Node> next, int first)
        {
            if (!_opt.PushTrace) return;
            for (int i = first; i < next.Count; i++)
            {
                if (next[i].Tier == TierPose) continue;
                _pxSucc++;
                if (next[i].Tier < TierOther) _pxAdv++;
                if (next[i].Tier == TierEnables) _pxEnab++;
                if (next[i].Tier == TierRare) _pxRare++;
            }
        }
    }
}
