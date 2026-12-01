// ---------------------------------------------------------------------------
// The exhaustive arm: breadth-first, unranked, exact dedup.  `--bfs`.
//
// **Why an unranked search belongs in a portfolio of ranked ones.**  Every
// other searcher here orders its frontier by a heuristic and throws away what
// ranks badly.  On a level whose winning line *never looks like progress*
// that is fatal, and no amount of width or budget fixes it -- the beam keeps
// the wrong 19,200 boards at every depth.  `Challenge-IV` 445 "Ignition
// Timing" is the worked case: `--profile` over its 48-key solution says
// WorkDistance stays at or above its starting value for **43 of 48 keys** (13
// at the start, up to 18, and down to 10 only on the 44th key), because the
// whole line is threading tunnels to park a mirror on a conveyor so that a
// later ride *stops*.  To every ranking in this tree the start position is
// the best board on the line for 43 keys.
//
// But that level's whole reachable graph grows ~1.17x per depth: 13.1M
// distinct states to depth 48, which an unranked search covers in 81M nodes
// and 175 s on one core -- at the record exactly, 19 moves and 9 shots,
// because a BFS is shortest-first.  There is a population of those: small
// graphs, a ranking with no gradient, short records.
//
// **Memory is the binding resource, not nodes, so the layout is built for
// it.**  A state is a parent index, the key that reached it, its first child
// and child count -- ~10 bytes in flat arrays -- plus a slot in an
// open-addressing set of StateHash values (8 bytes at <= 50% load).  No
// snapshot is kept per state: each depth is expanded by a depth-first walk of
// the tree from the root, replaying the one key per edge into a per-depth
// snapshot stack, and pruning subtrees with no node on the current frontier.
// That re-walk costs roughly a third more ApplyKey calls than storing a
// snapshot per state would (445: 55M expansion + 26M walk), and it is what
// makes 13.1M states peak at 686 MB (measured) rather than ~17 GB.  Every
// ApplyKey -- walk or expansion -- is counted in `_nodes`, so the budget is
// the same currency as every other arm's.
//
// **The state cap is process-wide**, because the thing it guards is the
// machine: batch mode runs `--jobs` solvers at once and the driver runs a
// rung per lane, and a per-search cap of 16M is 16 x 800 MB on a 16-core
// box.  Every live BFS state in the process counts against one
// `--bfs-states`, so N concurrent searches share it rather than multiply it.
//
// **The walk is iterative.**  Its depth is the BFS depth, bounded only by
// MaxKeys -- up to 8,000 under --max-keys-record -- and a StackOverflow is
// not catchable: it would take every lane and job in the process with it.
//
// **Stops.**  `budget` as everywhere; `bfs-states` when the cap is hit;
// `depth` at MaxKeys; and `bfs-exhausted` when a depth adds no new state --
// which, unlike any other stop in this tree, is very nearly a *proof*: no
// keystream up to that length wins from this root (the level start, or the
// --push-seed prefix), modulo ApplyKey's tick cap and modulo a 64-bit
// StateHash collision pruning a distinct state.
//
// Dedup is close-on-generate over the whole run, which for a BFS is exact
// rather than a policy: every state is first generated at its shallowest
// depth, so a later copy is never cheaper.
// ---------------------------------------------------------------------------
using System;
using System.Threading;
using LaserTank.Core;

namespace LaserTank.Solver
{
    public sealed partial class Solver
    {
        /// Arrays are int-indexed and the set doubles past the state count,
        /// so a cap above this would overflow rather than stop cleanly.
        private const long BfsStatesLimit = 1L << 29;

        /// Live BFS states across every Solver in the process.
        private static long s_bfsLive;

        // ---- the tree: struct-of-arrays, grown by doubling ----------------
        private int[] _bParent, _bFirst;
        private byte[] _bKey, _bKids;
        private bool[] _bLive;          // has a descendant on the newest depth
        private int _bCount;

        // ---- the closed set: open addressing over StateHash ---------------
        // 0 is the empty marker; a real hash of 0 is stored as 1, which can
        // at worst merge two states that both hash to 0 or 1 -- the same
        // collision risk every closed set in this tree already accepts.
        private ulong[] _bSet;
        private int _bSetCount;

        // ---- the walk's explicit stack, one frame per depth ----------------
        private EngineSnapshot[] _bStack;
        private int[] _bNode, _bNext;   // the frame's node, and its next child
        private bool[] _bRestore;       // the engine has left the frame's state

        private int _bDepth;            // the depth being expanded
        private bool _bWon, _bCapped, _bBudget;
        private SolveResult _bResult;

        private SolveResult Bfs(EngineSnapshot root)
        {
            SolveResult r = new SolveResult();
            long cap = Math.Clamp(_opt.BfsMaxStates, 1024, BfsStatesLimit);
            int frames = Math.Max(_opt.MaxKeys + 1, 2);

            _bParent = new int[1 << 16]; _bFirst = new int[1 << 16];
            _bKey = new byte[1 << 16]; _bKids = new byte[1 << 16];
            _bLive = new bool[1 << 16];
            _bCount = 0;
            _bSet = new ulong[1 << 17];
            _bSetCount = 0;
            _bStack = new EngineSnapshot[frames];
            _bNode = new int[frames]; _bNext = new int[frames];
            _bRestore = new bool[frames];
            _bWon = _bCapped = _bBudget = false;
            _bResult = r;

            try
            {
                _e.Restore(root);
                if (!BfsAdd(-1, 0, cap)) { r.Stop = "bfs-states"; return r; }
                BfsSeen(_e.StateHash());
                int rootKeys = (int)_e.Game.RecP;   // non-zero under --push-seed

                for (_bDepth = 0; rootKeys + _bDepth < _opt.MaxKeys; _bDepth++)
                {
                    int before = _bCount;
                    _e.Restore(root);
                    BfsWalk(cap);
                    if (_bWon) return r;
                    if (_bBudget) { r.Stop = "budget"; return r; }
                    if (_bCapped) { r.Stop = "bfs-states"; return r; }
                    if (_bCount == before) { r.Stop = "bfs-exhausted"; return r; }

                    // Live = has a descendant on the depth just generated, so
                    // the next walk only descends where there is something to
                    // expand.  O(states) per depth, against O(5 x frontier)
                    // ApplyKeys, so it is never what costs.
                    Array.Clear(_bLive, 0, before);
                    for (int i = before; i < _bCount; i++)
                    {
                        _bLive[i] = true;
                        for (int j = _bParent[i]; j >= 0 && !_bLive[j]; j = _bParent[j])
                            _bLive[j] = true;
                    }
                }
                r.Stop = "depth";
                return r;
            }
            finally
            {
                if (!r.Solved) r.Depth = _bDepth;
                Interlocked.Add(ref s_bfsLive, -_bCount);
                // Release the tree before the next stage or the next level:
                // at the cap it is hundreds of MB.
                _bParent = _bFirst = null; _bKey = _bKids = null; _bLive = null;
                _bSet = null; _bStack = null; _bResult = null;
                _bNode = _bNext = null; _bRestore = null;
            }
        }

        /// One depth: a depth-first walk from the root (the engine is in the
        /// root's state on entry) down every live branch to `_bDepth`, where
        /// each node is expanded.  Frame d holds the node at depth d, the next
        /// child to visit, and the engine snapshot to come back to.
        private void BfsWalk(long cap)
        {
            int d = 0;
            _bNode[0] = 0;
            _bNext[0] = -1;                 // -1: frame not entered yet

            while (d >= 0)
            {
                int node = _bNode[d];

                if (d == _bDepth)
                {
                    BfsExpand(node, d, cap);
                    if (_bWon || _bBudget || _bCapped) return;
                    d--;                    // the parent restores before its next child
                    continue;
                }

                if (_bNext[d] < 0)
                {
                    if (_bFirst[node] < 0) { d--; continue; }
                    _bStack[d] = _e.Snapshot(_bStack[d]);
                    _bNext[d] = _bFirst[node];
                    _bRestore[d] = false;
                }

                int end = _bFirst[node] + _bKids[node];
                int c = _bNext[d];
                while (c < end && !_bLive[c]) c++;
                if (c >= end) { d--; continue; }

                _bNext[d] = c + 1;
                if (_bRestore[d]) _e.Restore(_bStack[d]);
                _bRestore[d] = true;
                _nodes++;
                _e.ApplyKey(Engine.ActionKeys[_bKey[c]], _opt.TickCap);

                d++;
                _bNode[d] = c;
                _bNext[d] = -1;
            }
        }

        /// The engine is in `node`'s state, `d` keys below the root.
        private void BfsExpand(int node, int d, long cap)
        {
            if (OutOfBudget) { _bBudget = true; return; }
            EngineSnapshot here = _bStack[d] = _e.Snapshot(_bStack[d]);
            for (int k = 0; k < Engine.ActionKeys.Length; k++)
            {
                if (k > 0) _e.Restore(here);
                _nodes++;
                StepResult step = _e.ApplyKey(Engine.ActionKeys[k], _opt.TickCap);
                if (step == StepResult.Win) { Won(_bResult); _bWon = true; return; }
                if (step != StepResult.Ok) continue;      // dead or spinning
                if (!BfsSeen(_e.StateHash())) continue;
                if (!BfsAdd(node, (byte)k, cap)) { _bCapped = true; return; }
            }
        }

        /// Children of one parent are appended in one expansion, so they are
        /// contiguous and `first` + `kids` names them all.  False when the
        /// process-wide cap refuses the state.
        private bool BfsAdd(int parent, byte key, long cap)
        {
            if (Interlocked.Increment(ref s_bfsLive) > cap)
            {
                Interlocked.Decrement(ref s_bfsLive);
                return false;
            }
            if (_bCount == _bParent.Length)
            {
                int n = (int)Math.Min((long)_bParent.Length * 2, BfsStatesLimit);
                Array.Resize(ref _bParent, n); Array.Resize(ref _bFirst, n);
                Array.Resize(ref _bKey, n); Array.Resize(ref _bKids, n);
                Array.Resize(ref _bLive, n);
            }
            int i = _bCount++;
            _bParent[i] = parent; _bKey[i] = key; _bFirst[i] = -1; _bKids[i] = 0;
            _bLive[i] = true;
            if (parent >= 0)
            {
                if (_bFirst[parent] < 0) _bFirst[parent] = i;
                _bKids[parent]++;
            }
            return true;
        }

        /// Insert; true when the hash was not already present.
        private bool BfsSeen(ulong h)
        {
            if (h == 0) h = 1;
            if (((long)_bSetCount + 1) * 2 > _bSet.Length) BfsGrow();
            int mask = _bSet.Length - 1;
            int i = (int)(h ^ (h >> 29)) & mask;
            while (true)
            {
                ulong v = _bSet[i];
                if (v == 0) { _bSet[i] = h; _bSetCount++; return true; }
                if (v == h) return false;
                i = (i + 1) & mask;
            }
        }

        private void BfsGrow()
        {
            ulong[] old = _bSet;
            _bSet = new ulong[(long)old.Length * 2];
            int mask = _bSet.Length - 1;
            foreach (ulong h in old)
            {
                if (h == 0) continue;
                int i = (int)(h ^ (h >> 29)) & mask;
                while (_bSet[i] != 0) i = (i + 1) & mask;
                _bSet[i] = h;
            }
        }
    }
}
