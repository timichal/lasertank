// The batch harness: solve a range of levels, write each solution as a .lpb,
// append one JSON line per level to a report.
//
// Design notes that are decisions rather than detail:
//
//   * Nothing here trusts itself.  A .lpb is written only after the solver's
//     own engine has replayed it from the level start and seen it win, and
//     tools/verify_solutions.py then replays every emitted file through the
//     *unmodified* C oracle as well.  The solver is not in the trust chain.
//   * Resumable by construction: a level whose .lpb already exists is skipped
//     unless --force.  20,914 levels is a run you will want to interrupt.
//   * Ordered by the .ghs target, cheapest first, not by level number -- that
//     is the curriculum, and it makes the solved-vs-budget curve readable.
//   * Per-level budgets, not a global one, so one hard level cannot eat the run.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LaserTank.Core;

namespace LaserTank.Solver
{
    public static class Program
    {
        /// --sg-eval / --push-eval.  Anything unrecognised is `work`, which is
        /// what `--push-eval work` has always meant and keeps old command lines
        /// reading the way they did.
        private static RankKey Key(string k) =>
            k == "learned" ? RankKey.Learned
          : k == "coarse"  ? RankKey.Coarse
          : k == "none"    ? RankKey.None
          :                  RankKey.Work;

        private static void Usage()
        {
            Console.Error.WriteLine(
"usage: lasertank-solve FILE.lvl [--from N] [--to N]           <- interactive\n" +
"       lasertank-solve --levels FILE.lvl [--out DIR] [--report FILE.jsonl]\n" +
"\n" +
"  interactive -- a bare FILE.lvl, no other flag required.  Solves level by\n" +
"  level in *number* order, and spends as long on each as it takes: every\n" +
"  searcher that ships runs side by side on its own thread and the node budget\n" +
"  quadruples each round, until the level falls or you press a key to give up\n" +
"  on it (q quits) -- or --max-round N rounds have gone by, which is how it is\n" +
"  run unattended.  A win does not end the round when the shot test says the\n" +
"  route is the wrong plan, which is the default (--no-best-of-round), and a\n" +
"  round that came back worse than the .lpb already on disk is refused, which\n" +
"  is also the default (--no-beat-banked).  A solution is kept once\n" +
"  has replayed it through both engines.  --out/--force/--author/--trim-ratio/\n" +
"  --jobs apply, the selection flags below all apply (level order, always), and\n" +
"  --report writes the same jsonl the batch harness does, one row per level,\n" +
"  plus rounds/wins/longest/total_nodes/total_ms -- which is what makes a\n" +
"  campaign of driver runs comparable.  --nodes sets round 0's budget, not a cap.\n" +
"  --lanes N works N levels at once and the lanes share the same --jobs\n" +
"  slots, so the core budget does not change: press a lane's number to give\n" +
"  up on the level it is holding.\n" +
"\n" +
"  selection\n" +
"    --level N            just this level        --from N / --to N   a range\n" +
"    --levels-list FILE   one level number per line -- e.g. the levels a\n" +
"                         previous campaign report says are still unsolved\n" +
"    --difficulty LIST    comma list of 1,2,4,8,16 (Kids..Deadly) or 0 (unrated)\n" +
"    --order ghs|number   solve cheapest-by-.ghs first (default) or in file order\n" +
"    --limit N            stop after N levels attempted\n" +
"    --stride N           every Nth level only -- a whole-corpus campaign at a\n" +
"                         real budget is hours, and a 1-in-N sample of every\n" +
"                         collection measures the same rates (cf. sweep.py)\n" +
"    --force              re-solve levels whose .lpb already exists\n" +
"    --polish PATH        polish existing .lpb files in place (a file or a\n" +
"                         directory) and report what came out.  Needs\n" +
"                         --levels; every deletion is replayed first\n" +
"    --no-polish          keep the turns on the spot and the shots that hit\n" +
"                         nothing.  Polishing is ON by default: both cost the\n" +
"                         search nothing to emit and are what makes a replay\n" +
"                         look machine-made.  Every deletion is replayed\n" +
"                         before it is accepted -- a wasted turn is not a\n" +
"                         no-op, it gives the anti-tanks a tick\n" +
"    --no-replan          keep the excursions that cancel out.  Replanning is\n" +
"                         ON by default, between two polishes: it walks the\n" +
"                         board changes the solution already made and\n" +
"                         re-derives the shortest route through them, free\n" +
"                         to skip the ones that undo each other.  Kept only\n" +
"                         when what comes out is shorter, so the pair is\n" +
"                         never worse than the polish alone\n" +
"    --replan-width N     states kept per board change, default 8\n" +
"    --replan-nodes N     ApplyKey backstop for the replan, default 1.5M --\n" +
"                         the sweep is bounded by the board changes it is\n" +
"                         given and usually stops well under it\n" +
"\n" +
"  budget (per level)\n" +
"    --budget-ms N        wall clock, default 4000\n" +
"    --nodes N            ApplyKey calls -- the unit that costs, and the one\n" +
"                         to govern a campaign by; wall clock is not reproducible\n" +
"    --beam N             beam width, default 600      --max-keys N\n" +
"    --max-keys-record    take the keystream cap from each level's .ghs record\n" +
"                         -- clamp(5 x (moves + shots) + 100, --max-keys, 8000)\n" +
"                         -- instead of one global for the corpus.  The cap is\n" +
"                         silent when it binds (the state is dropped and the\n" +
"                         level reports budget), and the default 1,200 cannot\n" +
"                         emit the 1,764- and 1,876-key solutions the fourth\n" +
"                         pass banked at 5,000.  Raises only, never lowers\n" +
"    --ida-depth N        IDA* bound cap, default 24   --no-ida / --no-beam\n" +
"    --bfs                the exhaustive arm: unranked breadth-first, exact\n" +
"                         dedup, shortest-first.  For levels whose winning line\n" +
"                         never looks like progress (Challenge-IV 445: 43 of 48\n" +
"                         keys at or above the start's WorkDistance).  Runs\n" +
"                         after every other arm, on what they leave; pair with\n" +
"                         --no-ida --no-beam to give it the whole budget.\n" +
"                         Stops: budget, bfs-states, depth, or bfs-exhausted\n" +
"                         (nothing within --max-keys wins, modulo the tick cap\n" +
"                         and a StateHash collision)\n" +
"    --bfs-states N       its memory guard: live states across the whole\n" +
"                         process, shared by every --jobs worker, default 16M\n" +
"                         (~50 bytes a state at the peak: ~800 MB in total)\n" +
"    --jobs N             parallel workers, default = processor count\n" +
"    --lanes N            interactive only: levels to work on at once; every\n" +
"                         lane draws on the same --jobs slots.  Default is\n" +
"                         --jobs / 5, i.e. five slots a lane: a lane is ten\n" +
"                         searchers and several finish in milliseconds, so one\n" +
"                         lane cannot keep the machine full\n" +
"    --best-of-round [R]  interactive only: the RATIO rule on its own, instead\n" +
"                         of the shot rule that now ships on.  A win does not\n" +
"                         end the round -- every\n" +
"                         rung runs out the budget the round gave it and the\n" +
"                         SHORTEST of however many win is banked.  The first\n" +
"                         rung to finish is not the one with the best route:\n" +
"                         LaserTank.lvl 9 falls to the raw beam at 94.3M nodes\n" +
"                         at 294 keys and to push-ferry-work at 162.8M at 127,\n" +
"                         and cancelling on the first win throws the second\n" +
"                         away before it exists.  Costs at most what a round\n" +
"                         nobody wins already costs.  R bounds the score ratio,\n" +
"                         (moves+shots) / the .ghs record's moves+shots -- turns\n" +
"                         are not in the record, so keys are not compared --\n" +
"                         default 1.4: a win already inside it ends the\n" +
"                         round as before, so the cost is only paid where the\n" +
"                         route looks bad.  A level with no .ghs record always\n" +
"                         keeps the round open\n" +
"    --best-of-shots [R]  interactive only: THE DEFAULT, and this spelling only\n" +
"                         changes R.  Shots are the strategy\n" +
"                         and moves the execution, so a win that spends MORE\n" +
"                         shots than the record is a worse route whatever its\n" +
"                         score ratio, and the round stays open; otherwise the\n" +
"                         ratio decides against a looser bound, R, default\n" +
"                         2.2.  The two tests disagree on 58 of 452\n" +
"                         solved rows, and item 4's campaign measured the shot\n" +
"                         rule ahead on both its populations: 95 keys against\n" +
"                         53 over the 494 the chain solves, 71 against 65 over\n" +
"                         the 90 deep ones, and never longer where it fired\n" +
"    --no-best-of-round   interactive only: turn the round rule OFF, so the\n" +
"                         first win ends the round as it did before item 4.\n" +
"                         This is what a campaign's control arm wants, and the\n" +
"                         report row says which rule ran: config carries\n" +
"                         [round-rule shots 2.2|ratio 1.4|off], from the default as\n" +
"                         well as from a flag\n" +
"    --no-beat-banked     interactive only: turn OFF the default, which is that\n" +
"                         a round whose best route is LONGER than the .lpb\n" +
"                         already banked is not accepted -- the candidate is\n" +
"                         dropped and the budget quadruples instead, and the\n" +
"                         round is held open from then on (a refusal proves a\n" +
"                         shorter route exists, since it is on disk).  So a\n" +
"                         re-solve converges on the best route ever banked for\n" +
"                         the level rather than on whatever this run reached\n" +
"                         first.  It can only bite under --force, because an\n" +
"                         already-solved level is otherwise skipped.  Use\n" +
"                         --max-round with it, or a level whose banked route\n" +
"                         the ladder cannot reach escalates until a key is\n" +
"                         pressed -- reporting \"not yet\" and keeping the\n" +
"                         banked file, which is the honest answer but not a\n" +
"                         terminating one\n" +
"    --max-round N        interactive only: give up on a level after round N.\n" +
"                         Rounds are numbered from 0 and round r gets 4^r x\n" +
"                         --nodes, so --max-round 2 is three rounds ending at\n" +
"                         6.4M and --max-round 5 ends at 409.6M.  Levels it\n" +
"                         gives up on are listed at the end, the same as the\n" +
"                         ones you skip.  The default is the iteration's (see\n" +
"                         below); -1 never stops, which is what it was before\n" +
"                         iterations.  **5 is the ceiling worth asking for:**\n" +
"                         every rung's width stops changing at r = 5 (beam is\n" +
"                         600 << r capped at 19200; the push rungs' last step\n" +
"                         is r >= 5 ? 2048), the extra restarts each round\n" +
"                         buys are gated on a *dead-end* stop and a level that\n" +
"                         stops on budget never draws on them, and from r = 5\n" +
"                         the round's one-hour clock expires long before the\n" +
"                         node budget.  Round 6 is round 5 re-derived node for\n" +
"                         node\n" +
"    --iteration N        which iteration of the autosolver this is.  Normally\n" +
"                         you do not pass it: it is a constant in Auto.cs,\n" +
"                         declared beside the settings that define it, and\n" +
"                         bumping it there is how you say *this is a new\n" +
"                         approach*.  It is stamped on every ledger row, and\n" +
"                         the ledger then skips -- on a sweep, not when you\n" +
"                         name one level -- any level whose last row says\n" +
"                         solved, and any this same iteration already failed.\n" +
"                         So an interrupted pass resumes instead of re-running\n" +
"                         the unsolved remainder, and bumping the constant\n" +
"                         re-attempts every level still unsolved.  0 turns the\n" +
"                         skip off\n" +
"    --no-report          do not write the ledger.  It is on by default at\n" +
"                         data/reports/solutions.jsonl -- one file for the\n" +
"                         whole corpus, appended, last row per level winning.\n" +
"                         One writer per file: two drivers appending to one\n" +
"                         report lose rows on Windows, so use --lanes for\n" +
"                         parallelism rather than a second process.\n" +
"                         tools/ledger.py renders it, --stops picks what to\n" +
"                         change for the next iteration\n" +
"\n" +
"  layer 1 -- macro-actions (Goto + Shoot).  OFF by default: it wins on levels\n" +
"  the raw beam cannot solve and loses over the corpus, so it belongs in a\n" +
"  second pass (tools/second_pass.sh), not in the portfolio.  --macro enables it\n" +
"    --macro-beam N       macro-nodes kept per shot-depth, default 24\n" +
"    --macro-depth N      shots in a solution, default 128\n" +
"    --closure-nodes N    states in one Goto closure, default 1500\n" +
"    --closure-depth N    movement keys in one Goto, default 40\n" +
"    --move-only N        pure-Goto successors kept per node, default 6\n" +
"    --ida-share R        budget fraction IDA* may run until, default 0.2\n" +
"    --macro-share R      ...and the macro beam, default 0.3 (cumulative, so\n" +
"                         that is a tenth of the budget after IDA*)\n" +
"    --closed generate|expand  when a beam closes a state, default generate\n" +
"    --macro-first        run the macro beam before the raw beam, not after\n" +
"    --beam-share R       budget fraction the raw beam runs until when the\n" +
"                         macro beam is last, default 0.6\n" +
"\n" +
"  layer 2 -- subgoal decomposition (Subgoal.cs).  OFF by default, same reason,\n" +
"  and it belongs in the same second pass: the movement closure runs first, the\n" +
"  obstacles between where the tank actually got to and the flag are derived\n" +
"  from it, and a successor is kept because it made one of those cheaper --\n" +
"  not because a heuristic went down.  --subgoal enables it\n" +
"    --sg-width N         subgoal-steps kept per depth, default 4 (narrow and\n" +
"                         deep is the point; 12 measured worse)\n" +
"    --sg-depth N         subgoal steps, default 400 -- and it is a *bound*,\n" +
"                         not the backstop it was called until item 25\n" +
"                         measured it: 156 of 233 misses were cut here while\n" +
"                         holding a median 2.78M of 50M nodes, and lifting it\n" +
"                         to 100,000 solved 4 more of 243 for 3.66x the nodes.\n" +
"                         The interactive driver lifts it for itself; a batch\n" +
"                         pass has to ask\n" +
"    --sg-closure N       states in one movement closure, default 400\n" +
"    --sg-closure-depth N movement keys in one closure, default 32\n" +
"    --sg-candidates N    derived obstacles treated as targets, default 64\n" +
"    --sg-slack N         board-changing successors kept per expansion when\n" +
"                         nothing advanced, default 4 -- what lets a two-move\n" +
"                         manoeuvre (turn the mirror, then shoot) be found\n" +
"    --sg-fallback N      pure-Goto states kept when nothing was derived or\n" +
"                         nothing advanced, default 2\n" +
"    --sg-closed generate|expand   default expand, the *opposite* of --closed:\n" +
"                         a 600-wide beam gains from over-pruning and a 4-wide\n" +
"                         one dies of it (both measured)\n" +
"    --sg-strict          accept only on a cleared obstacle, never on a shorter\n" +
"                         route.  Measured worse (3 against 10 on the deep bench)\n" +
"    --sg-aim             fire only from poses whose ray meets a target, mirror\n" +
"                         or anti-tank.  Measured much worse (2 against 10): it\n" +
"                         is a superset of the shots that hit a target and not\n" +
"                         of the shots worth firing\n" +
"    --sg-trace           per-expansion diagnostics to stderr -- obstacles\n" +
"                         derived, closure size, successors kept.  This is what\n" +
"                         found both of layer 2's wrong turns; keep it working\n" +
"    --subgoal-first      run it before the raw beam    --subgoal-share R (0.9)\n" +
"\n" +
"  layer 3 -- restarts (Restart.cs).  ON by default, unlike the two above,\n" +
"  because a restart only ever spends budget that was already forfeit: the\n" +
"  subgoal beam is re-run only when it died at subgoal-dead-end with nodes\n" +
"  still in hand (19.1% of layer 2's failures, with a median 84% of the\n" +
"  budget unspent).  Attempt 0 is layer 2 exactly, so nothing can be lost\n" +
"    --sg-restarts N      extra attempts after a dead-end, default 6; 0 is off\n" +
"    --sg-noise N         ranking jitter on a restart, default 3.  The frontier\n" +
"                         of a dead-ending run is almost all slack nodes, so\n" +
"                         this is the diversifier that acts; it is added after\n" +
"                         acceptance is decided and can only reorder\n" +
"    --sg-grow / --sg-no-grow  double width and slack on each restart, on by\n" +
"                         default: width bought up front is a loss (deep bench\n" +
"                         10 at width 4, 8 at 8, 6 at 16) and the same width\n" +
"                         bought after narrow has failed is a win\n" +
"    --sg-reuse root|reserve  where a restart begins, default root.  reserve\n" +
"                         re-seeds from the nodes the width trim discarded --\n" +
"                         cheaper, and measured worse (corpus 43 against 44)\n" +
"    --sg-reserve N       discarded nodes held for a restart, default 64\n" +
"    --sg-reserve-depth N ...and how many one depth may add, default 2\n" +
"\n" +
"  layer 4 -- a learned evaluation (Learn.cs).  A ranking change and nothing\n" +
"  else: acceptance stays layer 2's board test and only the order of what\n" +
"  survived is learned, so a model can never admit a state the search refused\n" +
"    --sg-eval work|learned|coarse|none   ranking key for the subgoal beam,\n" +
"                         default work (= layer 3).  bench/seed-weights.txt is\n" +
"                         WorkDistance written in the features, so `learned`\n" +
"                         with it reproduces layer 3 exactly -- the check that\n" +
"                         the ranking hook is still only a hook.  coarse is the\n" +
"                         learned score rounded back to work units, which is\n" +
"                         what every run before session 27 was really using;\n" +
"                         none is H = 0, i.e. tier then fewest keypresses\n" +
"    --eval-weights FILE  one weight per line, in place of the built-in vector\n" +
"    --rank-dump FILE     instrument, not a solve: replay winning .lpb one key\n" +
"                         at a time, run the shipped subgoal expansion from\n" +
"                         each shot boundary, and write one row per candidate\n" +
"                         with its features and whether the winner went through\n" +
"                         it.  Needs --lpb-list; --levels names the collection\n" +
"    --lpb-list FILE      one .lpb path per line, for --rank-dump/--profile\n" +
"    --profile FILE       instrument, not a solve: replay each winning .lpb\n" +
"                         and write FlagDistance/WorkDistance at every\n" +
"                         keypress.  tools/basin.py reads it and reports how\n" +
"                         far *uphill* the winning line goes -- the number\n" +
"                         that separates a budget problem from a move-set one\n" +
"\n" +
"  layer 6 -- the read (Analyze.cs).  Not a solve and not a search: what\n" +
"  separates the tank from the flag, every board change the tank can make\n" +
"  right now -- enumerated by *making* them, so mirrors, conveyors and\n" +
"  sinking blocks need no model -- and which of those advance.\n" +
"\n" +
"    --analyze            print the read for each selected level and a\n" +
"                         verdict table.  Honours --from/--to/--level/\n" +
"                         --stride/--levels-list/--jobs\n" +
"    --analyze-tsv FILE   the same, one row per level, for joining against a\n" +
"                         campaign report: which *shapes* the solver fails on\n" +
"    --read-dump FILE     the read, measured.  Replay each winning .lpb from\n" +
"                         --lpb-list, stop at every board change, and record\n" +
"                         whether the change the human made next is one the\n" +
"                         read named.  Needs --lpb-list\n" +
"    --read-antitank-wall the read counts an anti-tank standing *on* the\n" +
"                         route as a barrier, not only as a threat.  Off\n" +
"                         is what every rung below layer 8 was tuned\n" +
"                         against; the two push-ferry rungs turn it on\n" +
"    --read-enables       add the fourth derivation to --read-dump and\n" +
"                         --analyze: after this change, is there a board\n" +
"                         change the tank could not make before?  Costs a\n" +
"                         second enumeration on each --read-opens closure\n" +
"    --read-rare N        item 16's first derivation, default 2: an element\n" +
"                         the authored board has N or fewer cells of is one\n" +
"                         the level has *few* of, and a board change that\n" +
"                         touches one is what the read counts.  Read by the\n" +
"                         rare/in_rare pair of --read-dump and, when\n" +
"                         --push-rare is on, by the tier itself.  The\n" +
"                         spend/in_spend pair beside it needs --read-enables\n" +
"                         and reports -1 without it\n" +
"\n" +
"  layer 5 -- push macros (Push.cs).  OFF by default, same reason, and\n" +
"  the same second pass.  The movement closure here is PF-*preserving*, so\n" +
"  it is the set of poses the tank can stand in rather than layer 1's mix\n" +
"  of movement and pushes, and every board change reachable from any pose\n" +
"  in it is a successor -- so search depth is the board-change count.  One\n" +
"  expansion costs a whole closure (~4,500 ApplyKey calls), so budget this\n" +
"  in tens of millions of nodes, not hundreds of thousands.  --push enables\n" +
"    --push-beam N        distinct playfields kept per depth, default 8 --\n" +
"                         narrow and deep, measured: ferry/deep bench at 4M\n" +
"                         nodes is 17/20 at width 4, 19/21 at 8, 18/20 at 16,\n" +
"                         15/19 at 48, 13/17 at 128, 8/12 at 300\n" +
"    --push-width-record F\n" +
"                         size --push-beam from the level's own record\n" +
"                         instead of a global ladder: the width is\n" +
"                         budget / (poses x .ghs shots x F).  The record's\n" +
"                         shot count is this layer's depth (p50 1.00 over\n" +
"                         the 20 hand recordings) and the root pose closure\n" +
"                         is layer 8's closure factor, so F is all the\n" +
"                         arithmetic is missing -- and over 66 solved levels\n" +
"                         at a known width of 128 the true factor is p25\n" +
"                         4.6, p50 14.2, p90 446, so F sizes an order of\n" +
"                         magnitude and not a width.  Raise-only, like\n" +
"                         --max-keys-record: --push-beam is the floor, and a\n" +
"                         level with no record keeps it.  0, the default, is\n" +
"                         off; the report row carries the width it chose\n" +
"    --push-per-board N   poses of one playfield the trim may keep, default 1;\n" +
"                         0 trims over states as every other beam here does.\n" +
"                         A successor is (board change, the pose it was fired\n" +
"                         from) and one change is reachable from every pose in\n" +
"                         the closure, so without this a width of 48 holds 1-9\n" +
"                         distinct boards and spends the other 40 closures\n" +
"                         re-deriving what their twins already produced\n" +
"    --push-restarts N    extra attempts after a dead-end, default 6, each\n" +
"                         doubling the width; 0 is off.  A dead-end here\n" +
"                         forfeits its remaining budget, so this is free\n" +
"    --push-depth N       board changes in a solution, default 1200 -- and it\n" +
"                         is a *bound*, not the backstop it was called until\n" +
"                         item 20 measured it: it ended 177 of 177 searches\n" +
"                         with the node budget not binding behind it (median\n" +
"                         stop 30.1M of 40M), and lifting it to 100,000 solved\n" +
"                         3 for 1.41x the nodes.  MaxKeys bounds it whatever\n" +
"                         it says.  The interactive driver lifts it for\n" +
"                         itself; a batch pass has to ask\n" +
"    --push-closure N     poses in one closure, default 4000 -- above the\n" +
"                         pose count, so truncation means something is odd\n" +
"    --push-closure-depth N  movement keys to reach one, default 64\n" +
"    --push-run N         cells one ferry may push in a row, default 8\n" +
"    --push-shot-run N    cells one *shot* may push in a row, default 1 (off).\n" +
"                         PushRun for the laser: the tank does not travel with\n" +
"                         what it shoots, so firing again from the same pose\n" +
"                         pushes the same block one cell further.  Without it a\n" +
"                         k-cell laser ferry is k depths of the beam, each\n" +
"                         paying for its own closure and each ranked by a key\n" +
"                         that does not move while a block is in transit\n" +
"    --push-move-only N   pure-movement successors kept, and only when the\n" +
"                         closure truncated, default 4\n" +
"    --push-eval work|learned|coarse|none  the ranking key, default coarse,\n" +
"                         which is what every layer 5-8 number was measured\n" +
"                         with; work is WorkDistance plus the ferry term below.\n" +
"                         On the human recording of LaserTank 1 the winning\n" +
"                         line's longest uphill stretch is 16 board changes\n" +
"                         ranked by work, 12 with the ferry term and 6 by the\n" +
"                         learned one.  none is the control: H = 0, so the beam\n" +
"                         orders by tier and then by fewest keypresses\n" +
"    --push-hand-scale N  what one work unit of the ferry/stop/dead/shield\n" +
"                         terms is worth against the learned score.  Default 0\n" +
"                         = the fitted `work` weight itself (157), so the hand\n" +
"                         terms cost what the model charges for the same thing;\n" +
"                         1024 (= Eval.Scale) is WorkDistance's price for it and\n" +
"                         their historic relation.  Only --push-eval learned\n" +
"                         reads this; the other keys cancel it\n" +
"    --push-stop N        weight on the stop term, default 0 (off).  The\n" +
"                         question the ferry term asks, for a route that\n" +
"                         crosses a conveyor rather than water: a conveyor is\n" +
"                         priced 1 and the route walks over it, but the tank\n" +
"                         arriving there is carried off again.  To drive into\n" +
"                         the flag it has to be standing still on the cell\n" +
"                         next to it, so if that cell is a conveyor the cell\n" +
"                         it discharges into needs a block -- and then the\n" +
"                         same question again about getting there.  See\n" +
"                         Heuristic.RouteStop.  Off by default and 18/50 on\n" +
"                         both banked benches against 19 and 21, but with\n" +
"                         --push-shot-run 16 and --push-beam 128 it solves\n" +
"                         LaserTank.lvl 2, which nothing else does\n" +
"    --push-fire N        price of a cell an anti-tank would fire on, added\n" +
"                         to its terrain inside the route Dijkstra; 0 (the\n" +
"                         default) is off.  Not an estimate: Engine.AntiTank\n" +
"                         decides by walking outward from the tank with\n" +
"                         CheckLoc and asking whether the first cell it could\n" +
"                         not enter is an anti-tank pointing back, which is a\n" +
"                         statement about the board, so Heuristic.BuildFire\n" +
"                         answers it for all 256 cells in four line sweeps.\n" +
"                         What it buys is the shield: a block, a mirror or\n" +
"                         another anti-tank dropped in a lane stops the scan,\n" +
"                         so the route round the fire gets cheaper -- and\n" +
"                         nothing else here can see that at all\n" +
"    --push-fire-tier     the same fire map as a *tier* rather than a price,\n" +
"                         off by default: a successor whose board leaves the\n" +
"                         anti-tanks sweeping fewer enterable cells than its\n" +
"                         parent's did ranks above one that only shortens the\n" +
"                         walk.  --push-fire is an addend inside PushH, and on\n" +
"                         a board ten anti-tanks cover every successor of\n" +
"                         every held board pays it, so it raises the best\n" +
"                         score and steers nothing; a tier is an ordering and\n" +
"                         cannot refuse a state.  It sits below all three of\n" +
"                         the read's derivations, so it reorders only what the\n" +
"                         read was silent about -- which on a GAUNTLET is\n" +
"                         everything, the barrier set there being empty by\n" +
"                         construction.  Free on a board no anti-tank covers.\n" +
"                         See Push.FireTier and --push-trace's fire: line\n" +
"    --push-rare          item 16's first derivation as a tier, off by\n" +
"                         default and needing --push-read: a board change\n" +
"                         that touches an element the author placed\n" +
"                         --read-rare N or fewer of goes in *front* of all\n" +
"                         three of the read's own derivations.  Measured over\n" +
"                         the twenty hand recordings it is named on 5.1% of\n" +
"                         the successors offered and is what the human did\n" +
"                         16.0% of the time -- 3.15x, against 1.34-1.43x for\n" +
"                         the three that ship -- so it is the most selective\n" +
"                         and the most accurate of the four, which is the\n" +
"                         rule that places a tier.  Costs one scan of the\n" +
"                         delta and a census taken once per level.  Off by\n" +
"                         default because every rung below layer 8 was tuned\n" +
"                         against the read as it stands.  See Push.TierRare\n" +
"    --push-dead N        weight on the frozen-block term, 0 (default) is\n" +
"                         off: water cells on the route with no *live* block\n" +
"                         left to fill them, where live means the block can\n" +
"                         still be moved somewhere.  A cliff, not a gradient,\n" +
"                         because what it reports is a lost level.  See\n" +
"                         Heuristic.RouteDead\n" +
"    --push-hall          a board whose must-cross water cannot be matched to\n" +
"                         distinct blocks goes to the lost tier.  Sound: walls\n" +
"                         are permanent, only a block fills water, and the\n" +
"                         supply over-approximates.  See Heuristic.HallDeficit\n" +
"    --push-shield N      weight on the shield term, 0 (default) is off:\n" +
"                         RouteFerry for fire.  Take the first swept cell the\n" +
"                         route has to cross, ask which anti-tank covers it\n" +
"                         (AntiTank's own scan order, so it is the one that\n" +
"                         would fire) and price the nearest pushable object\n" +
"                         against the nearest cell on the ray between them --\n" +
"                         anything dropped in there stops the scan.  --push-\n" +
"                         fire says what is wrong with the board and this says\n" +
"                         how far the fix still has to travel.  Implies the\n" +
"                         fire scan.  See Heuristic.RouteShield\n" +
"    --push-reach         price the route from the flag to the nearest cell\n" +
"                         the tank can *safely walk to* rather than to the\n" +
"                         cell it stands on -- layer 2's premise as a ranking\n" +
"                         key.  Implies the fire scan.  What it buys over\n" +
"                         --push-fire alone is that a sum can be lowered by\n" +
"                         shuffling an anti-tank anywhere and a flood cannot:\n" +
"                         the number moves only when somewhere new becomes\n" +
"                         safe to stand\n" +
"    --push-phases        ITEM 5: search one *phase* at a time and commit to\n" +
"                         the board it found.  A phase ends at a milestone --\n" +
"                         a successor whose board holds strictly fewer\n" +
"                         consumable objects (water, blocks, bricks, mirrors,\n" +
"                         anti-tanks, crystals) than the phase started with --\n" +
"                         and the chain re-enters the beam from that board\n" +
"                         with a fresh closed set.  LaserTank.lvl 6's hand line\n" +
"                         is six such phases of 18-34 board changes against a\n" +
"                         measured horizon of 50 (tools/phases.py).  A level\n" +
"                         with no milestone runs as one phase, unchanged\n" +
"    --push-phase-nodes N nodes one phase may spend before the chain commits\n" +
"                         to the best milestone it holds.  0 (default) lets\n" +
"                         the beam's own stop conditions end a phase\n" +
"    --push-ferry-stage   price the ferry one carry at a time: holes left\n" +
"                         first, the cheapest remaining carry as the tie-\n" +
"                         break.  Implies --push-ferry-match.  The sum is\n" +
"                         indifferent about which carry a push belongs to and\n" +
"                         a long Sokoban needs the beam to finish one\n" +
"    --push-ferry-match   spend each block once: price the ferry as an\n" +
"                         assignment of blocks to the holes on the route,\n" +
"                         not as a nearest block per hole.  On a level with\n" +
"                         as many blocks as holes the second lets every hole\n" +
"                         name the same block, so the term reads small on a\n" +
"                         board where five of six carries have not started\n" +
"    --push-ferry-maze    measure the ferry term through the maze instead of\n" +
"                         as the crow flies.  Manhattan is what RouteFerry has\n" +
"                         always used and it is wrong about walls, not about\n" +
"                         pushing: LaserTank.lvl 6 has a block thirteen cells\n" +
"                         from its hole in a straight line and forty through\n" +
"                         the corridors\n" +
"    --push-ferry N       weight on the ferry term, default 1, 0 is off:\n" +
"                         how far the nearest block still is from the water\n" +
"                         on the route.  WorkDistance does not move while a\n" +
"                         block is being carried; this does\n" +
"    --push-enables N     the read's fourth derivation, off by default:\n" +
"                         distinct playfields per expansion asked whether\n" +
"                         they make a board change possible that was not\n" +
"                         a moment ago.  Names the laser-aiming setup no\n" +
"                         other derivation and no ranking key can see --\n" +
"                         it is what solves LaserTank.lvl 1 -- and costs a\n" +
"                         pose closure and an enumeration on each one it\n" +
"                         asks, so it is 19/50 on the ferry bench against\n" +
"                         20/50 without.  Asked only while the tiers above\n" +
"                         it have not already filled the width\n" +
"    --push-enables-poses N  poses of the child closure it may look from,\n" +
"                         default 32.  Truncating buys the cost down and\n" +
"                         costs promotions rather than inventing them.\n" +
"                         Raise it to follow a --push-line further: on\n" +
"                         LaserTank.lvl 1 the whole closure holds the\n" +
"                         human line to board change 11 against 4 at 32,\n" +
"                         and the level solves at either\n" +
"    --push-closed generate|expand  when a state is closed, default expand\n" +
"                         -- the opposite of layer 0, and measured: an\n" +
"                         expansion here is far too dear to bin forever\n" +
"    --push-trace         per-depth diagnostics to stderr.  Read `boards=`\n" +
"                         against `front=`: they are equal when the width is\n" +
"                         being spent on positions rather than on tank poses\n" +
"    --push-time          item 10's instrument: one line per level saying where\n" +
"                         the rung's *seconds* went -- ApplyKey, PushH, the\n" +
"                         read, the fire tier, and what is left over.  It also\n" +
"                         prints how many timestamps it took and what one of\n" +
"                         them costs, so its own share can be subtracted\n" +
"    --push-fess-trace    item 23's instrument: project every successor into\n" +
"                         `blocks x region` binned log2 -- the feature space\n" +
"                         tools/fess_project.py measured per *level* -- and\n" +
"                         report per depth how many cells were offered, how\n" +
"                         many the width trim kept, how many it lost outright\n" +
"                         and how many successors changed cell at all.  It\n" +
"                         orders nothing: the run searches what the same run\n" +
"                         without it searches.  `moved=0%` refuses FESS (a\n" +
"                         feature the search does not move cannot be cycled)\n" +
"                         and so does `lost=0` (the beam is already spread\n" +
"                         across the space).  See Fess.cs\n" +
"    --push-fess-bin N    ...and bin the `cells=` columns to fixed width N\n" +
"                         instead of log2, so that the per-node half and\n" +
"                         tools/fess_project.py --bin N ask in one space.\n" +
"                         Implies --push-fess-trace; `raw=` is unbinned\n" +
"                         whatever N is\n" +
"    --no-push-memo       turn item 10's memo off.  It is *on* by default:\n" +
"                         PushH is memoised on (playfield, tank cell, and\n" +
"                         PF2 under --push-stop), which is every input it\n" +
"                         has, so the memo is byte-identical by\n" +
"                         construction -- same nodes, same keys, same\n" +
"                         solutions, fewer seconds.  1.3-1.6x on the push\n" +
"                         rungs; --push-time prints the hit rate.\n" +
"                         --push-memo is accepted and is now a no-op\n" +
"    --push-trace-board   ...and print the best node's playfield each depth.\n" +
"                         `best=` says a ranking key has gone flat; it does\n" +
"                         not say what the beam is looking at, and on a flat\n" +
"                         key that is usually the whole finding\n" +
"    --push-line FILE.lpb instrument, not a solve: replay a winning recording,\n" +
"                         keep its state at every board change -- one per push\n" +
"                         depth -- then run the beam and report, per depth,\n" +
"                         whether that state was generated, how it ranked and\n" +
"                         whether the width trim kept it.  The question\n" +
"                         --read-dump cannot answer: the line is offered at\n" +
"                         every step, so which Cut is it that loses it\n" +
"    --push-seed F.lpb:K  HINT-ASSISTED: replay that recording as far as its\n" +
"                         K-th board change and search from there, the way a\n" +
"                         player builds a position in the editor before\n" +
"                         trying a trick.  The smallest K a run finishes\n" +
"                         from is the search horizon in board changes.  The\n" +
"                         .lpb carries the replayed prefix, so it replays\n" +
"                         from the start and gates like any other -- but it\n" +
"                         is NOT part of the solver's rate: the output moves\n" +
"                         to <out>-hint and every report row says\n" +
"                         hint=push-seed:K.  K=0 is the ordinary root, i.e.\n" +
"                         the control the sweep is read against\n" +
"    --push-share R       budget fraction it may run until, default 1.0\n" +
"\n" +
"  the scraped goal board (Goal.cs) -- HINT-ASSISTED, read this\n" +
"    --goal-board FILE    rank the push beam by how far the board still is\n" +
"                         from the one the blogspot solution finished on, as\n" +
"                         banked by `tools/harvest.py bank`.  Silent on a\n" +
"                         level the bank does not cover.  EVERY SOLUTION A RUN\n" +
"                         WITH THIS PRODUCES IS HINT-ASSISTED AND MUST NEVER\n" +
"                         ENTER THE SOLVER'S HEADLINE RATE, so the flag moves\n" +
"                         the default output (solutions -> solutions-hint, and\n" +
"                         data/solutions -> data/solutions-hint in the\n" +
"                         interactive driver, which is the one that writes into\n" +
"                         git), stamps hint=goal-board on every report row, and\n" +
"                         says so on stdout.  An explicit --out is honoured.\n" +
"                         What they are worth is docs/solver/history.md, closed\n" +
"                         item 6: real recordings on off-distribution long\n" +
"                         levels, which is the sample layer 4 is fit on\n" +
"    --goal-weight N      weight on the term, default 1, 0 is off.  Untuned;\n" +
"                         1 is what --push-ferry uses\n" +
"    --goal-miss N        price of an object the goal board says must be\n" +
"                         created or destroyed rather than moved -- a brick\n" +
"                         shot away, a block sunk in water -- default 16.  A\n" +
"                         cliff, not a gradient: --push-ferry is the term that\n" +
"                         carries the block and this says which hole is on the\n" +
"                         blogger's list\n" +
"\n" +
"  output\n" +
"    --trim-ratio R       trim a solution longer than R x the .ghs total (10)\n" +
"    --author NAME        .lpb author field, default \"LTSolver\"\n" +
"    --quiet              summary only         --verbose   one line per level\n");
        }

        internal sealed class Args
        {
            public string Levels, Out = "solutions", Report;
            public string Author = "LTSolver";
            /// The run's own flags, minus the paths -- see ConfigString.  Goes
            /// into every report row and into the driver's banner.
            public string Config = "";
            public int From = 1, To = int.MaxValue, Limit = int.MaxValue;
            public int Jobs = Environment.ProcessorCount;
            /// 0 means "size it from --jobs", which is what an unattended pass
            /// wants and what `Auto.Run` does: see LanesFor.  An explicit
            /// --lanes N is kept exactly.
            public int Lanes;
            /// The iteration's, and a negative `--max-round` restores the old
            /// behaviour of never stopping.
            ///
            /// **5 is the ceiling no iteration has a reason to pass, because
            /// round 6 is a replay of round 5.**  Rounds change three things
            /// and all three stop changing there.  Width: `beam` is 600 &lt;&lt; r
            /// capped at 19200, which it reaches at exactly r = 5, and every
            /// push rung's last step is `r >= 5 ? 2048` (Auto.Ladder).
            /// Restarts: `PushRestarts += 6 * r` feeds a loop gated on
            /// `r.Stop == "push-dead-end" &amp;&amp; !OutOfBudget` (Push.cs:603,
            /// Restart.cs:137), so on a level that stops on *budget* -- which
            /// is what a hard level does -- the counter rises and nothing ever
            /// draws on it.  Budget: from r = 5 the round's 1-hour clock
            /// (Auto.Round) expires long before the node budget, so the printed
            /// budget stops being what ends the round.  What is left is a
            /// deterministic search (`_rng = 1`, `_jitter = 0` on attempt 0)
            /// re-derived node for node, for an hour a rung.
            public int MaxRound = LaserTank.Solver.Auto.IterationMaxRound;
            /// Which iteration of the autosolver this run is -- `Auto.Iteration`
            /// and the settings declared beside it.  `--iteration N` overrides
            /// it for a one-off, and 0 turns the ledger's skip off entirely.
            public int Iteration = LaserTank.Solver.Auto.Iteration;
            public bool MaxKeysRecord;
            // ON by default, and the rule is the shot test -- item 4's campaign
            // measured both against a control on two populations and the shot
            // rule won each of them: on the 494 levels the chain solves it
            // fires on 28 against the ratio rule's 14 and saves 95 keys against
            // 53, for 1.15x the nodes and 1.06x the wall; on the 90 deep ones
            // it fires on 32 against 27 and saves 71 against 65, for 1.22x the
            // nodes.  Neither arm came back LONGER on a single level where the
            // rule fired -- 0 of 60 across both stages -- which is the property
            // that makes it safe as a default rather than merely profitable.
            // --no-best-of-round is the opt-out; a bare --best-of-round is the
            // ratio rule on its own, which is how the campaign's arms are told
            // apart.
            public bool BestOfRound = true;
            // ON by default: a re-solve that comes back worse than the .lpb
            // already banked has not finished the level.  It can only bite
            // under --force, because without it an already-solved level is
            // skipped before a searcher starts.
            public bool BeatBanked = true;
            // Both bounds are on the score ratio, (moves + shots) / record --
            // see Auto.KeepOpen for how they were carried over from the 2.0
            // and 3.0 that were measured on keys.
            public double BestRatio = 1.4;
            // --best-of-shots: closed item 13's rule inside --best-of-round.
            // The looser bound because the shot test has already said the
            // plan is right when this is consulted.
            public bool BestOfShots = true;
            public double ShotRatio = 2.2;
            public double TrimRatio = 10.0;
            public bool Force, Quiet, Verbose, ByNumber, NoReport;
            public bool Polish = true;
            public bool DoReplan = true;
            public int ReplanWidth = 8;
            public long ReplanNodes = 1500000;
            public bool Auto, NodesGiven, OutGiven;
            /// Whether the caller named the three caps the driver lifts for
            /// itself (Auto.Uncap).  `NodesGiven`'s precedent, and for the
            /// same reason: a default the driver overrides is a default, but a
            /// number the caller typed is an instruction.
            public bool MaxKeysGiven, PushDepthGiven, SgDepthGiven;
            public int Stride = 1;
            public readonly HashSet<int> Difficulty = new HashSet<int>();
            public HashSet<int> Only;      // --levels-list, null when unused
            public string RankDump, LpbList, ProfileOut;
            public bool DoAnalyze;
            public string AnalyzeTsv, ReadDumpOut, PolishPath, PushLine, GoalBoard;
            public string PushSeed;

            /// --push-seed, replayed: the state every worker's search starts
            /// from, plus what it took to get there for the report and the
            /// banner.  Null when the flag was not given; see LoadSeed.
            public EngineSnapshot Seed;
            public int SeedK, SeedKeys, SeedChanges;

            /// --goal-board, loaded.  Null when the flag was not given; see
            /// Goal.cs, and LoadGoals for what a run with it set may not do.
            public Dictionary<string, GoalBoard> Goals;
            public readonly SolveOptions Opt = new SolveOptions();
        }

        /// The flags a report row records, so that a solution can be traced
        /// back to the search that produced it.
        ///
        /// **This exists because two of this project's best results survived
        /// only as directory names.**  `LaserTank.lvl` 8 in 308 keys and 9 in
        /// 114 sat in a gitignored `build/w/w8-2048/` and `build/w/b9-b/`, and
        /// when that directory went, all that was left of *how* was the "2048"
        /// in a path -- the report rows beside them carried `keys`, `nodes`,
        /// `ms`, `method`, `stop` and nothing whatever about configuration.
        /// Both files were recovered in session 48 (`bench/recovered/`), which
        /// is luck rather than a process; this is the process.
        /// `bench/README.md`'s rule is that an output carries the command that
        /// produced it, and until now the solver's own output could not obey it.
        ///
        /// **Paths are dropped and everything else is kept.**  A path is
        /// machine-specific and is the one part of a command line that does not
        /// reproduce anywhere else; every other flag either changes what the
        /// search does or changes what it cost.  A path-valued flag keeps its
        /// name and gets `<path>` for a value, so the row says the flag was
        /// there and the line reads as elided rather than as broken.
        ///
        /// It does not capture what a *driver rung* configures on top of it --
        /// `--push-beam 2048` never appears in the driver's argv, it comes from
        /// `Auto.Ladder` -- which is what `Outcome.Rung` is for.
        private static string ConfigString(string[] argv)
        {
            // The flags whose value is a path.  --polish and --push-seed name
            // files the run read; --levels-list is a list this process wrote in
            // a temp directory half the time.  The *fact* of them matters, so
            // the flag is kept and its value replaced.
            HashSet<string> paths = new HashSet<string>
            {
                "--levels", "--out", "--report", "--levels-list", "--goal-board",
                "--push-seed", "--polish", "--profile", "--rank-dump",
                "--read-dump", "--analyze-tsv", "--push-line", "--lpb-list",
            };
            List<string> parts = new List<string>();
            for (int i = 0; i < argv.Length; i++)
            {
                string k = argv[i];
                if (paths.Contains(k)) { parts.Add(k); parts.Add("<path>"); i++; continue; }
                // A bare FILE.lvl -- the driver's whole command line -- is a
                // path too, and it is the one token here with no flag in front
                // of it to say so.
                if (k.Length > 0 && k[0] != '-'
                    && k.EndsWith(".lvl", StringComparison.OrdinalIgnoreCase)) continue;
                parts.Add(k);
            }
            return string.Join(" ", parts);
        }

        public static int Main(string[] argv)
        {
            Args a = new Args();
            a.Config = ConfigString(argv);
            if (argv.Length == 0) { Usage(); return 2; }
            try
            {
                for (int i = 0; i < argv.Length; i++)
                {
                    string k = argv[i];
                    string V() => argv[++i];
                    switch (k)
                    {
                        case "--levels": a.Levels = V(); break;
                        case "--out": a.Out = V(); a.OutGiven = true; break;
                        case "--report": a.Report = V(); break;
                        case "--author": a.Author = V(); break;
                        case "--level": a.From = a.To = int.Parse(V()); break;
                        case "--levels-list":
                            a.Only = new HashSet<int>();
                            foreach (string line in File.ReadAllLines(V()))
                            {
                                string t = line.Trim();
                                if (t.Length > 0 && t[0] != '#') a.Only.Add(int.Parse(t));
                            }
                            break;
                        case "--from": a.From = int.Parse(V()); break;
                        case "--to": a.To = int.Parse(V()); break;
                        case "--limit": a.Limit = int.Parse(V()); break;
                        case "--stride": a.Stride = Math.Max(1, int.Parse(V())); break;
                        case "--jobs": a.Jobs = Math.Max(1, int.Parse(V())); break;
                        case "--lanes": a.Lanes = Math.Max(1, int.Parse(V())); break;
                        case "--max-round":
                        {
                            // Negative is "no last round", which is what the
                            // default was before it became 5.  Math.Max(0, ..)
                            // used to fold it to 0 -- a single round -- so
                            // there was no way to ask for the old behaviour.
                            int v = int.Parse(V());
                            a.MaxRound = v < 0 ? int.MaxValue : v;
                            break;
                        }
                        case "--iteration": a.Iteration = Math.Max(0, int.Parse(V())); break;
                        case "--no-report": a.NoReport = true; break;
                        case "--trim-ratio": a.TrimRatio = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--budget-ms": a.Opt.TimeBudgetMs = int.Parse(V()); break;
                        case "--nodes": a.Opt.NodeBudget = long.Parse(V()); a.NodesGiven = true; break;
                        case "--beam": a.Opt.BeamWidth = int.Parse(V()); break;
                        case "--max-keys": a.Opt.MaxKeys = int.Parse(V()); a.MaxKeysGiven = true; break;
                        case "--max-keys-record": a.MaxKeysRecord = true; break;
                        // Spelling it out asks for the ratio rule *on its own*,
                        // which is not the default any more: it is how the
                        // campaign's `bor` arm is told apart from its `shots`
                        // arm now that the shot test is what a bare run gets.
                        case "--best-of-round":
                            a.BestOfRound = true;
                            a.BestOfShots = false;
                            // The ratio is optional, so it is only consumed
                            // when the next token parses as one -- otherwise a
                            // bare --best-of-round would eat the flag after it.
                            if (i + 1 < argv.Length
                                && double.TryParse(argv[i + 1], NumberStyles.Float,
                                                   CultureInfo.InvariantCulture,
                                                   out double br))
                            { a.BestRatio = br; i++; }
                            break;
                        // Implies --best-of-round rather than needing it
                        // spelled beside it: it is a rule for keeping a round
                        // open, and on its own it would silently do nothing.
                        // The optional number is read the same way.
                        case "--best-of-shots":
                            a.BestOfRound = a.BestOfShots = true;
                            if (i + 1 < argv.Length
                                && double.TryParse(argv[i + 1], NumberStyles.Float,
                                                   CultureInfo.InvariantCulture,
                                                   out double sr))
                            { a.ShotRatio = sr; i++; }
                            break;
                        case "--no-best-of-round":
                            a.BestOfRound = a.BestOfShots = false;
                            break;
                        case "--beat-banked": a.BeatBanked = true; break;
                        case "--no-beat-banked": a.BeatBanked = false; break;
                        case "--ida-depth": a.Opt.IdaMaxDepth = int.Parse(V()); break;
                        case "--no-ida": a.Opt.RunIda = false; break;
                        case "--no-beam": a.Opt.RunBeam = false; break;
                        case "--bfs": a.Opt.RunBfs = true; break;
                        case "--bfs-states": a.Opt.BfsMaxStates = long.Parse(V()); break;
                        case "--macro": a.Opt.RunMacro = true; break;
                        case "--no-macro": a.Opt.RunMacro = false; break;
                        case "--macro-first": a.Opt.MacroLast = false; break;
                        case "--beam-share": a.Opt.BeamShare = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--closed": a.Opt.CloseOnGenerate = V() != "expand"; break;
                        case "--push": a.Opt.RunPush = true; break;
                        case "--push-beam": a.Opt.PushBeamWidth = int.Parse(V()); break;
                        case "--push-width-record":
                            a.Opt.PushWidthRecord = double.Parse(V(), CultureInfo.InvariantCulture);
                            break;
                        case "--push-per-board": a.Opt.PushPerBoard = int.Parse(V()); break;
                        case "--push-depth": a.Opt.PushDepth = int.Parse(V()); a.PushDepthGiven = true; break;
                        case "--push-closure": a.Opt.PushClosureNodes = int.Parse(V()); break;
                        case "--push-closure-depth": a.Opt.PushClosureDepth = int.Parse(V()); break;
                        case "--push-run": a.Opt.PushRun = int.Parse(V()); break;
                        case "--push-shot-run": a.Opt.PushShotRun = int.Parse(V()); break;
                        case "--push-stop": a.Opt.PushStop = int.Parse(V()); break;
                        case "--push-fire": a.Opt.PushFire = int.Parse(V()); break;
                        case "--push-fire-tier": a.Opt.PushFireTier = true; break;
                        case "--push-rare": a.Opt.PushRare = true; break;
                        case "--push-dead": a.Opt.PushDead = int.Parse(V()); break;
                        case "--push-hall": a.Opt.PushHall = true; break;
                        case "--push-reach": a.Opt.PushReach = true; break;
                        case "--push-shield": a.Opt.PushShield = int.Parse(V()); break;
                        case "--push-ferry-maze": a.Opt.PushFerryMaze = true; break;
                        case "--push-ferry-match": a.Opt.PushFerryMatch = true; break;
                        case "--push-phases": a.Opt.PushPhases = true; break;
                        case "--push-phase-nodes": a.Opt.PushPhaseNodes = long.Parse(V()); break;
                        case "--push-ferry-stage": a.Opt.PushFerryStage = true; break;
                        case "--push-trace-board": a.Opt.PushTrace = true; a.Opt.PushTraceBoard = true; break;
                        case "--push-move-only": a.Opt.PushMoveOnlyK = int.Parse(V()); break;
                        case "--push-eval": a.Opt.PushEval = Key(V()); break;
                        case "--push-hand-scale": a.Opt.PushHandScale = int.Parse(V()); break;
                        case "--push-restarts": a.Opt.PushRestarts = int.Parse(V()); break;
                        case "--push-ferry": a.Opt.PushFerry = int.Parse(V()); break;
                        case "--push-closed": a.Opt.PushCloseOnExpand = V() != "generate"; break;
                        case "--push-read": a.Opt.PushRead = true; break;
                        case "--push-read-opens": a.Opt.PushReadOpens = int.Parse(V()); break;
                        case "--push-enables": a.Opt.PushEnables = int.Parse(V()); break;
                        case "--push-enables-poses": a.Opt.PushEnablesPoses = int.Parse(V()); break;
                        case "--push-trace": a.Opt.PushTrace = true; break;
                        case "--push-time": a.Opt.PushTime = true; break;
                        case "--push-fess-trace": a.Opt.PushFessTrace = true; break;
                        case "--push-fess-bin": a.Opt.PushFessTrace = true; a.Opt.PushFessBin = int.Parse(V()); break;
                        case "--push-memo": a.Opt.PushMemo = true; break;
                        case "--no-push-memo": a.Opt.PushMemo = false; break;
                        case "--push-share": a.Opt.PushShare = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--goal-board": a.GoalBoard = V(); break;
                        case "--goal-weight": a.Opt.GoalWeight = int.Parse(V()); break;
                        case "--goal-miss": a.Opt.GoalMiss = int.Parse(V()); break;
                        case "--subgoal": a.Opt.RunSubgoal = true; break;
                        case "--subgoal-first": a.Opt.SubgoalLast = false; break;
                        case "--subgoal-share": a.Opt.SubgoalShare = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--sg-width": a.Opt.SgWidth = int.Parse(V()); break;
                        case "--sg-depth": a.Opt.SgDepth = int.Parse(V()); a.SgDepthGiven = true; break;
                        case "--sg-closure": a.Opt.SgClosureNodes = int.Parse(V()); break;
                        case "--sg-closure-depth": a.Opt.SgClosureDepth = int.Parse(V()); break;
                        case "--sg-candidates": a.Opt.SgCandidates = int.Parse(V()); break;
                        case "--sg-fallback": a.Opt.SgFallbackK = int.Parse(V()); break;
                        case "--sg-slack": a.Opt.SgSlack = int.Parse(V()); break;
                        case "--sg-strict": a.Opt.SgStrict = true; break;
                        case "--sg-closed": a.Opt.SgCloseOnExpand = V() != "generate"; break;
                        case "--sg-aim": a.Opt.SgAim = true; break;
                        case "--sg-trace": a.Opt.SgTrace = true; break;
                        case "--sg-restarts": a.Opt.SgRestarts = int.Parse(V()); break;
                        case "--sg-noise": a.Opt.SgNoise = int.Parse(V()); break;
                        case "--sg-reuse": a.Opt.SgReuse = V() != "root"; break;
                        case "--sg-reserve": a.Opt.SgReserve = int.Parse(V()); break;
                        case "--sg-reserve-depth": a.Opt.SgReservePerDepth = int.Parse(V()); break;
                        case "--sg-grow": a.Opt.SgGrow = true; break;
                        case "--sg-eval": a.Opt.SgEval = Key(V()); break;
                        case "--eval-weights": a.Opt.Eval = Eval.Load(V()); break;
                        case "--rank-dump": a.RankDump = V(); break;
                        case "--lpb-list": a.LpbList = V(); break;
                        case "--profile": a.ProfileOut = V(); break;
                        case "--analyze": a.DoAnalyze = true; break;
                        case "--analyze-tsv": a.DoAnalyze = true; a.AnalyzeTsv = V(); break;
                        case "--read-dump": a.ReadDumpOut = V(); break;
                        case "--push-line": a.PushLine = V(); break;
                        case "--push-seed": a.PushSeed = V(); break;
                        case "--read-opens": a.Opt.ReadOpensCap = int.Parse(V()); break;
                        case "--read-antitank-wall":
                            a.Opt.ReadAntiTankWall = true; break;
                        case "--read-enables": a.Opt.ReadEnables = true; break;
                        case "--read-rare": a.Opt.ReadRareMax = int.Parse(V()); break;
                        case "--sg-no-grow": a.Opt.SgGrow = false; break;
                        case "--macro-beam": a.Opt.MacroBeamWidth = int.Parse(V()); break;
                        case "--macro-depth": a.Opt.MacroDepth = int.Parse(V()); break;
                        case "--closure-nodes": a.Opt.ClosureNodes = int.Parse(V()); break;
                        case "--closure-depth": a.Opt.ClosureDepth = int.Parse(V()); break;
                        case "--move-only": a.Opt.MoveOnlyK = int.Parse(V()); break;
                        case "--ida-share": a.Opt.IdaShare = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--macro-share": a.Opt.MacroShare = double.Parse(V(), CultureInfo.InvariantCulture); break;
                        case "--order": a.ByNumber = V() == "number"; break;
                        case "--difficulty":
                            foreach (string s in V().Split(',')) a.Difficulty.Add(int.Parse(s));
                            break;
                        case "--no-polish": a.Polish = false; break;
                        case "--no-replan": a.DoReplan = false; break;
                        case "--replan-width": a.ReplanWidth = int.Parse(V()); break;
                        case "--replan-nodes": a.ReplanNodes = long.Parse(V()); break;
                        case "--polish": a.PolishPath = V(); break;
                        case "--force": a.Force = true; break;
                        case "--quiet": a.Quiet = true; break;
                        case "--verbose": a.Verbose = true; break;
                        default:
                            // A bare FILE.lvl is the interactive driver's whole
                            // command line; everything else still needs a flag.
                            if (k.Length > 0 && k[0] != '-' && a.Levels == null)
                            {
                                a.Levels = k;
                                a.Auto = true;
                                break;
                            }
                            Usage();
                            return 2;
                    }
                }
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException || ex is FormatException)
            {
                Usage();
                return 2;
            }
            if (a.Levels == null || !File.Exists(a.Levels))
            {
                Console.Error.WriteLine("lasertank-solve: need an existing --levels FILE.lvl");
                return 2;
            }

            // **A default has no token in argv, and `config` is read off argv.**
            // That was harmless while every round rule had to be asked for; it
            // stops being harmless the moment one of them ships on, because two
            // rows produced by two different rules would then carry the same
            // empty `config` and nothing on disk would tell them apart -- which
            // is the exact hole `config` was added to close for --push-beam.
            // So the *effective* rule is appended, always, whether it came from
            // a flag or from the default.
            a.Config = (a.Config + " [round-rule "
                        + (!a.BestOfRound ? "off"
                           : a.BestOfShots
                             ? "shots " + a.ShotRatio.ToString("0.#", CultureInfo.InvariantCulture)
                             : "ratio " + a.BestRatio.ToString("0.#", CultureInfo.InvariantCulture))
                        + (a.BeatBanked ? " beat-banked" : "") + "]").Trim();

            if (LoadGoals(a) != 0) return 2;
            if (LoadSeed(a) != 0) return 2;

            if (a.PolishPath != null) return PolishAll(a);
            if (a.ReadDumpOut != null) return ReadDumpAll(a);
            if (a.DoAnalyze) return AnalyzeAll(a);
            if (a.ProfileOut != null) return ProfileAll(a);
            if (a.RankDump != null) return RankDumpAll(a);
            if (a.PushLine != null) return PushLineOne(a);
            if (a.Auto) return Auto.Run(a);

            string ghsPath = Path.ChangeExtension(a.Levels, ".ghs");
            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            string outDir = Path.Combine(a.Out, collection);
            Directory.CreateDirectory(outDir);

            List<Job> jobs = Plan(a, ghsPath, outDir);
            if (jobs.Count == 0)
            {
                Console.WriteLine("nothing to do (all solved? use --force)");
                return 0;
            }

            object gate = new object();
            StreamWriter report = a.Report == null ? null
                : new StreamWriter(a.Report, append: true, new UTF8Encoding(false));
            List<Summary.Row> rows = new List<Summary.Row>(jobs.Count);
            Progress bar = new Progress(collection, jobs.Count);
            int done = 0, solved = 0;
            DateTime t0 = DateTime.UtcNow;

            if (!a.Quiet)
                Console.WriteLine("{0}: {1} levels, {2} workers, {3} ms + {4} nodes each, beam {5}{6}",
                    Ansi.Bold(collection), jobs.Count, a.Jobs, a.Opt.TimeBudgetMs,
                    a.Opt.NodeBudget, a.Opt.BeamWidth,
                    a.Opt.RunMacro ? ", macro beam " + a.Opt.MacroBeamWidth
                                     + " x closure " + a.Opt.ClosureNodes : "");

            Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = a.Jobs }, job =>
            {
                Outcome o = SolveOne(a, job, Clone(a.Opt));
                lock (gate)
                {
                    done++;
                    if (o.Solved) solved++;
                    rows.Add(o.Row());
                    if (report != null) { report.WriteLine(o.Json(collection)); report.Flush(); }
                    if (a.Verbose) { bar.Clear(); Console.WriteLine(o.Line()); }
                    else if (o.Error != null) { bar.Clear(); Console.WriteLine(o.Line()); }
                    if (!a.Quiet) bar.Paint(done, solved, "lv " + job.Level + " " + job.Name);
                }
            });

            bar.Paint(done, solved, "done", force: true);
            bar.Clear();
            report?.Dispose();
            Summary.Print(collection, rows, (DateTime.UtcNow - t0).TotalSeconds, outDir);
            return 0;
        }

        /// --goal-board: load the bank, and put the run's output somewhere an
        /// honest run's output is not.
        ///
        /// **The honesty condition, and it is not a convention -- it is this
        /// function.**  A level solved against a scraped goal board is
        /// hint-assisted, and the one thing that must never happen is a
        /// hint-assisted .lpb landing in the directory whose file count is the
        /// solver's rate.  So the default output moves rather than the run
        /// being refused: `solutions-hint` in batch, `data/solutions-hint` in
        /// the interactive driver (Auto.cs).  An explicit --out is honoured --
        /// the user has said where -- and the report row carries the stamp
        /// either way, which is the half a directory name cannot do.
        ///
        /// Returns non-zero when the bank will not load.  A bank that half
        /// parsed is worse than no bank: the levels it silently dropped would
        /// solve as ordinary levels and be banked as hint-assisted anyway.
        private static int LoadGoals(Args a)
        {
            if (a.GoalBoard == null) return 0;
            try
            {
                a.Goals = GoalBank.Load(a.GoalBoard);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("lasertank-solve: --goal-board " + a.GoalBoard
                                        + ": " + ex.Message);
                return 2;
            }

            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            int mine = 0;
            foreach (GoalBoard g in a.Goals.Values) if (g.Collection == collection) mine++;
            if (!a.OutGiven) a.Out = a.Out + "-hint";

            Console.WriteLine(Ansi.Yellow(
                "hint-assisted run: --goal-board " + a.GoalBoard + " has "
                + a.Goals.Count + " goal boards, " + mine + " of them in "
                + collection + ".  Solutions are NOT part of the solver's rate;"
                + " every report row says hint=goal-board."));
            return 0;
        }

        /// --push-seed FILE.lpb:K -- item 15, and the honesty condition is
        /// LoadGoals' one, reused rather than re-argued: a win from a human
        /// prefix is hint-assisted, so the default output moves to
        /// <out>-hint and every report row carries hint=push-seed:K.
        ///
        /// The K-th board change, not the K-th keypress: that is layer 5's own
        /// unit, the unit basin.py reports the ascent in, and the unit the
        /// answer is wanted in -- *how many board changes from the end can this
        /// search finish?*
        ///
        /// The path is split at its LAST colon, because a Windows path has one
        /// of its own two characters in.  K=0 is legal and is the control: the
        /// ordinary root, run through the same code path, so a sweep's first
        /// row is comparable with the rest by construction.
        private static int LoadSeed(Args a)
        {
            if (a.PushSeed == null) return 0;
            int cut = a.PushSeed.LastIndexOf(':');
            if (cut <= 0 || !int.TryParse(a.PushSeed.Substring(cut + 1), out int k) || k < 0)
            {
                Console.Error.WriteLine(
                    "lasertank-solve: --push-seed wants FILE.lpb:K, K a board-change count");
                return 2;
            }
            string path = a.PushSeed.Substring(0, cut);
            if (!File.Exists(path))
            {
                Console.Error.WriteLine("lasertank-solve: no such recording " + path);
                return 2;
            }

            TRECORDREC rec = LevelFile.ReadPlayback(path, out byte[] keys);
            int level = a.From == a.To ? a.From : rec.Level;
            // A throwaway Solver, because the replay leaves its engine dirty
            // (quirk #12) and what travels to the workers is the snapshot.
            //
            // The replay's own keystream cap has to hold the whole recording or
            // it overruns RecBuffer mid-prefix, which surfaces as an index
            // error from inside the engine rather than as the flag's problem.
            // The *search's* cap is checked below, against the prefix that
            // actually came back.
            SolveOptions seedOpt = Clone(a.Opt);
            seedOpt.MaxKeys = Math.Max(seedOpt.MaxKeys, keys.Length + 1);
            Solver t = new Solver(a.Levels, seedOpt);
            bool ok;
            try
            {
                ok = t.Seed(level, keys, k, out EngineSnapshot seed,
                            out int used, out int changes, out bool won);
                a.Seed = seed;
                a.SeedK = k;
                a.SeedKeys = used;
                a.SeedChanges = changes;
                if (!ok)
                {
                    Console.Error.WriteLine(
                        "lasertank-solve: " + Path.GetFileName(path) + " level " + level
                        + (won ? " wins at board change " + changes
                               + ", which is before K=" + k
                               : " has " + changes + " board changes in " + used
                                 + " keypresses, fewer than K=" + k));
                    return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("lasertank-solve: --push-seed: " + ex.Message);
                return 2;
            }

            if (a.Seed.KeyLen >= a.Opt.MaxKeys)
            {
                Console.Error.WriteLine(
                    "lasertank-solve: --push-seed replays " + a.Seed.KeyLen
                    + " keypresses and --max-keys is " + a.Opt.MaxKeys
                    + ": raise --max-keys above the prefix (the search's depth cap is"
                    + " the whole keystream, prefix included)");
                return 2;
            }
            if (a.MaxKeysRecord)
                Console.Error.WriteLine(
                    "lasertank-solve: --push-seed with --max-keys-record: the cap is"
                    + " computed from the record and may land under the prefix");

            if (!a.OutGiven && !a.Out.EndsWith("-hint")) a.Out = a.Out + "-hint";
            a.From = a.To = level;
            Console.WriteLine(Ansi.Yellow(
                "hint-assisted run: --push-seed " + Path.GetFileName(path) + " replayed "
                + a.SeedKeys + " keypresses to board change " + k + " of level " + level
                + ".  Solutions are NOT part of the solver's rate; every report row says"
                + " hint=push-seed:" + k + "."));
            return 0;
        }

        // ---- planning ------------------------------------------------------

        internal sealed class Job
        {
            public int Level;
            public string Name = "", Author = "";
            public int Diff;
            public int GhsMoves, GhsShots;
            public string LpbPath;
        }

        private static List<Job> Plan(Args a, string ghsPath, string outDir)
        {
            int n = LevelFile.CountLevels(a.Levels);
            List<Job> jobs = new List<Job>();
            int to = Math.Min(a.To, n);
            for (int lv = Math.Max(1, a.From); lv <= to; lv++)
            {
                TLEVEL info = LevelFile.ReadLevel(a.Levels, lv);
                if (info == null) break;
                if (a.Stride > 1 && (lv - 1) % a.Stride != 0) continue;
                if (a.Only != null && !a.Only.Contains(lv)) continue;
                if (a.Difficulty.Count > 0 && !a.Difficulty.Contains(info.SDiff)) continue;

                string lpb = Path.Combine(outDir, string.Format("{0:D5}.lpb", lv));
                if (!a.Force && File.Exists(lpb)) continue;

                LevelFile.ReadHighScore(ghsPath, lv, out ushort gm, out ushort gs);
                jobs.Add(new Job
                {
                    Level = lv,
                    Name = info.LName,
                    Author = info.Author,
                    Diff = info.SDiff,
                    GhsMoves = gm,
                    GhsShots = gs,
                    LpbPath = lpb,
                });
            }

            if (!a.ByNumber)
                jobs.Sort(static (p, q) =>
                {
                    int cp = Cost(p), cq = Cost(q);
                    return cp != cq ? cp - cq : p.Level - q.Level;
                });
            if (jobs.Count > a.Limit) jobs.RemoveRange(a.Limit, jobs.Count - a.Limit);
            return jobs;

            // A .ghs of 0 means "no target recorded"; 65500 is RecMax, the
            // recording cap, and appears exactly once in the whole corpus
            // (Special-I level 304, "Theoretical Max").  Both sort last.
            static int Cost(Job j)
            {
                int t = j.GhsMoves + j.GhsShots;
                return t <= 0 || j.GhsMoves >= 65500 ? int.MaxValue : t;
            }
        }

        // ---- one level -----------------------------------------------------

        /// Poses one rung of the replan may walk, and cells one push run may
        /// climb.  Both are backstops rather than tuning -- a PF-preserving
        /// closure is bounded by the pose count (16x16x4) and a run by what the
        /// board lets a block travel -- so the defaults are chosen to be out of
        /// the way, and --replan-nodes is the knob that actually binds.
        internal const int ReplanPoses = 8000;
        internal const int ReplanRun = 16;

        /// The post-solve passes, in the order that never loses: polish,
        /// replan, polish again.
        ///
        /// **Why the polish goes first.**  It makes the replan both cheaper and
        /// better.  Cheaper, because the replan will not consider a route
        /// longer than the one it was handed, so a shorter input prunes its
        /// sweep harder; better, because the polish can delete a board change
        /// nobody needed, and that shortens the ladder the replan climbs.
        ///
        /// **Why the second polish, and why the shortest is kept rather than
        /// the last.**  A re-derived route is a different starting point for
        /// delta debugging and the deletions it offers are not a superset of
        /// the ones the first pass found.  Measured over the 416 solutions in
        /// `build/solutions/l0`, replan-then-polish beat polish-alone overall
        /// and still lost keys on two collections -- so the replan is only
        /// taken when what comes out the far end is actually shorter, which
        /// makes the whole pipeline no worse than the polish on its own.
        internal static byte[] Clean(Args a, int level, byte[] keys, int tickCap,
                                     ref bool polished, ref bool replanned,
                                     out Replan.Stats rp, out int replays)
        {
            rp = null;
            replays = 0;
            byte[] best = keys;

            if (a.Polish)
            {
                // Bounded by the solution's own length: the sweep is O(keys)
                // replays a round and a replay is O(keys) ticks, so an unbounded
                // budget would be quadratic on exactly the long solutions that
                // need it most.
                best = Trim.Polish(a.Levels, level, best, tickCap,
                                   Math.Max(4000, 120 * best.Length), out replays);
                if (best.Length < keys.Length) polished = true;
            }
            if (!a.DoReplan) return best;

            byte[] planned = Replan.Improve(a.Levels, level, best, tickCap, a.ReplanWidth,
                                            ReplanPoses, ReplanRun, a.ReplanNodes, out rp);
            if (planned.Length >= best.Length) return best;

            if (a.Polish)
            {
                int was = planned.Length;
                planned = Trim.Polish(a.Levels, level, planned, tickCap,
                                      Math.Max(4000, 120 * planned.Length), out int more);
                replays += more;
                if (planned.Length < was) polished = true;
            }
            if (planned.Length >= best.Length) return best;

            replanned = true;
            return planned;
        }

        internal sealed class Outcome
        {
            public Job J;
            public bool Solved, Trimmed, Polished, Replanned;
            public int Keys, Moves, Shots, RawKeys, Depth, Restarts;
            /// Item 5: phases --push-phases committed to.  Written only
            /// when it is non-zero, so every report banked before the flag
            /// existed stays byte-comparable with one written after it.
            public int Phases;
            /// Item 14: the width --push-width-record sized for this
            /// level, written only when it raised one above --push-beam,
            /// on the same rule Phases follows -- a report banked before
            /// the flag existed stays byte-comparable with one after it.
            public int Width;
            /// Item 4: what the interactive driver's --report adds, and
            /// nothing else writes.  `Rounds` is how many rounds the level
            /// took, `Wins` how many rungs solved the round that ended it
            /// and `Longest` the longest of those routes -- which is what
            /// a first-win-cancels run could have banked instead, and the
            /// whole of the evidence for keeping a won round open.
            /// `TotalNodes` / `TotalMs` are the *level's* bill, every rung
            /// of every round, against the winner's own `Nodes` / `Ms`.
            /// All five follow Width's rule: written only when non-zero,
            /// so a batch report is byte-identical to one written before
            /// the fields existed.
            public int Rounds, Wins, Longest;
            public long TotalNodes;
            public double TotalMs;

            /// The run's flags (`Args.Config`) and, in the driver, what the
            /// winning rung set on top of them.  **The reason both are here is
            /// in ConfigString**: a row that does not say how the search was
            /// configured cannot be traced back to a command, and this project
            /// has lost two of its best routes to exactly that.  `Rung` is null
            /// in batch, where the argv is the whole configuration.
            public string Config, Rung;
            public string Method = "-", Stop = "-";

            /// Which pass over the corpus produced this row -- `--iteration`.
            public int Iteration;

            /// **Every rung of the last round, not just the one that won.**
            /// `Emit` writes one row per level and on a failure that row was a
            /// synthetic Outcome carrying a give-up string and nothing else, so
            /// a ledger of 13,000 unsolved levels could not say *how* any of
            /// them failed -- which is the only question a next approach is
            /// designed from.  `Round` already reads every task's Outcome to
            /// pick the winner (the loop that deletes the losers' .lpb files);
            /// this keeps what it was throwing away.
            ///
            /// The last round only.  The rounds below it are the same searchers
            /// on smaller budgets and their stops are the same stops, so
            /// carrying all of them multiplies the file by six to say it again.
            public List<Attempt> Attempts;

            /// One rung's end, for `Attempts`.
            ///
            /// **What a rung was configured as is not here, and that is the
            /// point.** `Tuned` is a function of (rung, round) and nothing
            /// else, so writing it on every attempt of every level repeated
            /// ~1.2 KB of identical text 20,914 times -- half the ledger. It
            /// goes in the run's header row instead (`Auto.Header`), which
            /// satisfies ConfigString's rule once rather than per level: a row
            /// still traces back to a command, via the header above it.
            internal sealed class Attempt
            {
                public string Name, Stop;
                public bool Solved;
                public int Keys, Depth, Restarts;
                public long Nodes;
                public double Ms;
            }

            /// Non-null when this level was solved with something the solver
            /// did not derive.  "goal-board" is the only value so far; see
            /// Goal.cs.  It is written into the report row so that a rate
            /// computed over the report cannot count it by accident.
            public string Hint;
            public long Nodes;
            public double Ms;
            public string Error;

            /// The game's own score against the record's: (moves + shots) over
            /// the `.ghs` moves + shots, 0 when there is no record.
            ///
            /// **Not keys.**  A turn on the spot is a keypress but `ScoreMove`
            /// only counts in `UpDateTankPos`, so the record's two counters
            /// carry none of its holder's turns -- dividing our keystream by
            /// them charges us for every direction change and them for none.
            /// `Challenge-IV` 40 ties its record at 43 + 49 exactly and read
            /// as 1.3x, the 32 turns that route cannot do without; over the
            /// 4,754 solved levels with a record the keys ratio's p50 was
            /// 1.50x where this one is 1.00x.  Keys stays the measure of
            /// keystream length (`--trim-ratio`, `--max-keys`, picking the
            /// shortest win) and nothing else.
            public double Ratio
            {
                get
                {
                    int target = J.GhsMoves + J.GhsShots;
                    return target > 0 && target < 65500 ? (double)(Moves + Shots) / target : 0.0;
                }
            }

            public string Line() => string.Format(CultureInfo.InvariantCulture,
                "{0,-8} lv={1,-5} d={2,-2} keys={3,-5} ({4}m/{5}s) ghs={6}/{7} ratio={8,5:F1} "
                + "{9,-5} {10,-14} {11:F0}ms  {12}",
                Solved ? "SOLVED" : (Error != null ? "ERROR" : "unsolved"),
                J.Level, J.Diff, Solved ? Keys : 0, Moves, Shots, J.GhsMoves, J.GhsShots,
                Ratio, Method, Stop, Ms, Error ?? J.Name);

            public Summary.Row Row() => new Summary.Row
            {
                Level = J.Level,
                Difficulty = J.Diff,
                Keys = Keys,
                Score = Moves + Shots,
                Target = J.GhsMoves + J.GhsShots >= 65500 ? 0 : J.GhsMoves + J.GhsShots,
                Solved = Solved,
                Trimmed = Trimmed,
                Polished = Polished,
                Replanned = Replanned,
                Method = Method,
                Stop = Error != null ? "error" : Stop,
                Error = Error,
            };

            public string Json(string collection)
            {
                using MemoryStream ms = new MemoryStream();
                using (Utf8JsonWriter w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("collection", collection);
                    w.WriteNumber("level", J.Level);
                    w.WriteString("name", J.Name);
                    w.WriteNumber("difficulty", J.Diff);
                    w.WriteBoolean("solved", Solved);
                    w.WriteNumber("keys", Keys);
                    w.WriteNumber("raw_keys", RawKeys);
                    w.WriteNumber("moves", Moves);
                    w.WriteNumber("shots", Shots);
                    w.WriteNumber("ghs_moves", J.GhsMoves);
                    w.WriteNumber("ghs_shots", J.GhsShots);
                    // Renamed from "ratio" when it stopped being keys / record:
                    // rows before that carry the old field, and a reader that
                    // wants either computes it from the four counters above.
                    w.WriteNumber("score_ratio", Math.Round(Ratio, 3));
                    w.WriteBoolean("trimmed", Trimmed);
                    w.WriteBoolean("polished", Polished);
                    w.WriteBoolean("replanned", Replanned);
                    w.WriteString("method", Method);
                    w.WriteString("stop", Stop);
                    w.WriteNumber("depth", Depth);
                    w.WriteNumber("restarts", Restarts);
                    if (Width > 0) w.WriteNumber("width", Width);
                    if (Phases > 0) w.WriteNumber("phases", Phases);
                    if (Rounds > 0) w.WriteNumber("rounds", Rounds);
                    if (Wins > 0) w.WriteNumber("wins", Wins);
                    if (Longest > 0) w.WriteNumber("longest", Longest);
                    if (TotalNodes > 0) w.WriteNumber("total_nodes", TotalNodes);
                    if (TotalMs > 0) w.WriteNumber("total_ms", Math.Round(TotalMs, 1));
                    if (!string.IsNullOrEmpty(Config)) w.WriteString("config", Config);
                    if (!string.IsNullOrEmpty(Rung)) w.WriteString("rung", Rung);
                    w.WriteNumber("nodes", Nodes);
                    w.WriteNumber("ms", Math.Round(Ms, 1));
                    if (Hint != null) w.WriteString("hint", Hint);
                    if (Error != null) w.WriteString("error", Error);
                    // Both follow Width's rule -- written only when set, so a
                    // batch report stays byte-identical to one written before
                    // these fields existed.
                    if (Iteration > 0) w.WriteNumber("iteration", Iteration);
                    if (Attempts != null && Attempts.Count > 0)
                    {
                        w.WriteStartArray("attempts");
                        foreach (Attempt at in Attempts)
                        {
                            w.WriteStartObject();
                            w.WriteString("rung", at.Name);
                            w.WriteBoolean("solved", at.Solved);
                            w.WriteString("stop", at.Stop ?? "-");
                            if (at.Keys > 0) w.WriteNumber("keys", at.Keys);
                            if (at.Depth > 0) w.WriteNumber("depth", at.Depth);
                            if (at.Restarts > 0) w.WriteNumber("restarts", at.Restarts);
                            w.WriteNumber("nodes", at.Nodes);
                            w.WriteNumber("ms", Math.Round(at.Ms, 1));
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        internal static Outcome SolveOne(Args a, Job job, SolveOptions opt)
        {
            // The caller owns the SolveOptions and must not share one between
            // workers: Solve() clamps IdaMaxDepth in place, and two threads
            // sharing an options object would race.
            Outcome o = new Outcome { J = job, Config = a.Config };
            if (a.MaxKeysRecord) opt.MaxKeys = KeyCap(opt.MaxKeys, job);
            // Item 14: the same shape as the cap above -- a per-level
            // number the SolveOptions is the only channel for, and the
            // clone is this job's own, so writing it here races nothing.
            // RecMax (65500) means "no record", exactly as KeyCap reads it.
            if (opt.PushWidthRecord > 0 && job.GhsMoves < 65500)
                opt.RecordShots = job.GhsShots;
            try
            {
                Solver s = new Solver(a.Levels, opt);
                if (a.Goals != null && a.Goals.TryGetValue(
                        GoalBank.Key(Path.GetFileNameWithoutExtension(a.Levels), job.Level),
                        out GoalBoard g))
                {
                    s.SetGoal(g);
                    o.Hint = "goal-board";
                }
                if (a.Seed != null)
                {
                    s.SetSeed(a.Seed);
                    o.Hint = o.Hint == null ? "push-seed:" + a.SeedK
                                            : o.Hint + "+push-seed:" + a.SeedK;
                }
                SolveResult r = s.Solve(job.Level);
                o.Method = r.Method;
                o.Stop = r.Stop;
                o.Restarts = r.Restarts;
            o.Width = r.Width;
                o.Phases = r.Phases;
                o.Nodes = r.Nodes;
                o.Ms = r.Ms;
                o.Depth = r.Depth;
                if (!r.Solved) return o;

                byte[] keys = r.Keys;
                o.RawKeys = keys.Length;

                int target = job.GhsMoves + job.GhsShots;
                if (a.TrimRatio > 0 && target > 0 && target < 65500
                    && keys.Length > a.TrimRatio * target)
                {
                    byte[] shorter = Trim.Shrink(a.Levels, job.Level, keys, opt.TickCap,
                                                 (int)(a.TrimRatio * target), 4000, out _);
                    if (shorter.Length < keys.Length) { keys = shorter; o.Trimmed = true; }
                }

                // Polish and replan.  Ordered after Shrink so they clean up
                // whatever ddmin left behind, and both run on *every* solution
                // rather than only the long ones: a 1.6x solution full of turns
                // on the spot, shots at empty air and ferries that cancel out
                // is exactly the case they exist for.
                keys = Clean(a, job.Level, keys, opt.TickCap,
                             ref o.Polished, ref o.Replanned, out _, out _);

                // Never write a .lpb we have not replayed ourselves.
                Engine check = new Engine();
                if (!Trim.Wins(check, a.Levels, job.Level, keys, opt.TickCap,
                               out int mv, out int sh))
                {
                    o.Error = "solution failed its own replay -- not written";
                    return o;
                }

                LevelFile.WritePlayback(job.LpbPath, job.Name, a.Author, job.Level, keys);
                o.Solved = true;
                o.Keys = keys.Length;
                o.Moves = mv;
                o.Shots = sh;
            }
            catch (Exception ex)
            {
                o.Error = ex.GetType().Name + ": " + ex.Message;
            }
            return o;
        }

        // ---- layer 4's instrument -------------------------------------------

        /// Replay every .lpb in --lpb-list and dump the ranking groups.
        ///
        /// Not a solve, so it shares none of the batch harness: no budget, no
        /// .lpb written, no report row.  What it produces is a TSV that
        /// tools/fit_eval.py reads twice -- once for the distribution that says
        /// whether ranking is the lever at all, and once to fit weights if it is.
        ///
        /// The level number comes from the .lpb header, so the pairing is the
        /// recording's own claim about which level it plays rather than
        /// something inferred from a filename.
        /// --profile: the same --lpb-list, but each recording is replayed once
        /// and its heuristic profile written, rather than expanded into ranking
        /// groups.  Serial, because a whole corpus of recordings replayed once
        /// each is seconds and a lock around the writer would be the only thing
        /// parallelism bought.
        /// --analyze: the read, not a solve.  Prints what has to change and
        /// what can change it, one level at a time, and a verdict table when
        /// more than one level was asked for.
        ///
        /// Serial and cheap -- a few thousand ApplyKey calls a level -- so it
        /// shares none of the batch harness: no budget, no .lpb, no report row.
        /// --read-dump: the read, measured against a list of winning .lpb.
        /// Serial and cheap, like --profile, and the same --lpb-list.
        /// --polish: run Trim.Polish over .lpb files that already exist.
        ///
        /// The batch harness polishes what it writes, but recordings predate
        /// that -- and a solution that came from somewhere else is exactly the
        /// one worth cleaning.  In place, because a .lpb that wins is a .lpb
        /// that wins and the shorter one is strictly better; the level number
        /// comes from the file's own header, so nothing has to be inferred from
        /// the filename.
        private static int PolishAll(Args a)
        {
            List<string> files = new List<string>();
            if (Directory.Exists(a.PolishPath))
                files.AddRange(Directory.GetFiles(a.PolishPath, "*.lpb",
                                                  SearchOption.AllDirectories));
            else if (File.Exists(a.PolishPath)) files.Add(a.PolishPath);
            else
            {
                Console.Error.WriteLine("lasertank-solve: no such .lpb or directory: "
                                        + a.PolishPath);
                return 2;
            }
            files.Sort(StringComparer.Ordinal);

            int done = 0, changed = 0, failed = 0;
            long before = 0, after = 0;
            foreach (string path in files)
            {
                try
                {
                    TRECORDREC rec = LevelFile.ReadPlayback(path, out byte[] keys);
                    if (!Trim.Wins(a.Levels, rec.Level, keys, a.Opt.TickCap, out _, out _))
                    {
                        // Not an error worth stopping for: the corpus contains
                        // six recordings that deliberately do not win.
                        if (a.Verbose)
                            Console.WriteLine("  {0}  level {1}: does not win, left alone",
                                              Path.GetFileName(path), rec.Level);
                        continue;
                    }
                    done++;
                    before += keys.Length;

                    bool pol = false, rep = false;
                    byte[] clean = Clean(a, rec.Level, keys, a.Opt.TickCap,
                                         ref pol, ref rep, out Replan.Stats rp,
                                         out int replays);
                    if (a.Verbose && rp != null)
                        Console.WriteLine("  {0,-28} level {1,5}   replan {2} -> {3} keys, "
                                          + "{4} -> {5} board changes, {6} nodes, {7}",
                                          Path.GetFileName(path), rec.Level, rp.Before,
                                          rp.After, rp.Rungs, rp.RungsAfter, rp.Nodes,
                                          rp.Why);
                    after += clean.Length;
                    if (clean.Length >= keys.Length) continue;

                    // Never write one we have not replayed ourselves, the same
                    // rule the batch harness writes under.
                    if (!Trim.Wins(a.Levels, rec.Level, clean, a.Opt.TickCap, out _, out _))
                    {
                        failed++;
                        Console.Error.WriteLine("  " + path + ": polished stream failed its "
                                                + "own replay -- left alone");
                        after += keys.Length - clean.Length;
                        continue;
                    }
                    LevelFile.WritePlayback(path, rec.LName, rec.Author, rec.Level, clean);
                    changed++;
                    Console.WriteLine("  {0,-28} level {1,5}   {2,5} -> {3,5} keys  "
                                      + "(-{4}, {5} replays{6})",
                                      Path.GetFileName(path), rec.Level, keys.Length,
                                      clean.Length, keys.Length - clean.Length, replays,
                                      rep && rp.Skipped > 0
                                          ? ", replan dropped " + rp.Skipped + " of "
                                            + rp.Rungs + " board changes"
                                          : rep ? ", replanned" : "");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine(path + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            Console.WriteLine();
            Console.WriteLine("{0} winning recordings, {1} shortened, {2} keys -> {3} ({4:F1}% removed)"
                              + (failed > 0 ? ", " + failed + " FAILED" : ""),
                              done, changed, before, after,
                              before > 0 ? 100.0 * (before - after) / before : 0);
            return failed > 0 ? 1 : 0;
        }

        private static int ReadDumpAll(Args a)
        {
            if (a.LpbList == null || !File.Exists(a.LpbList))
            {
                Console.Error.WriteLine("lasertank-solve: --read-dump needs --lpb-list FILE");
                return 2;
            }
            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            using StreamWriter w = new StreamWriter(a.ReadDumpOut, append: false,
                                                    new UTF8Encoding(false));
            w.Write(Solver.ReadDumpHeader);
            int done = 0, skipped = 0, rows = 0;
            foreach (string line in File.ReadAllLines(a.LpbList))
            {
                string path = line.Trim();
                if (path.Length == 0 || path[0] == (char)35) continue;
                done++;
                try
                {
                    TRECORDREC rec = LevelFile.ReadPlayback(path, out byte[] keys);
                    Solver s = new Solver(a.Levels, Clone(a.Opt));
                    int n = s.ReadDump(rec.Level, keys, w, collection);
                    if (n == 0) skipped++; else rows += n;
                }
                catch (Exception ex)
                {
                    skipped++;
                    Console.Error.WriteLine(path + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            Console.WriteLine("{0}: {1} recordings, {2} with no win, {3} board changes read",
                              collection, done, skipped, rows);
            return 0;
        }

        private static int AnalyzeAll(Args a)
        {
            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            int n = LevelFile.CountLevels(a.Levels);
            int to = Math.Min(a.To, n);
            List<int> levels = new List<int>();
            for (int lv = Math.Max(1, a.From); lv <= to; lv++)
            {
                if (a.Stride > 1 && (lv - 1) % a.Stride != 0) continue;
                if (a.Only != null && !a.Only.Contains(lv)) continue;
                levels.Add(lv);
            }

            string[] text = new string[levels.Count];
            string[] tsv = new string[levels.Count];
            string[] verdicts = new string[levels.Count];
            Parallel.For(0, levels.Count, new ParallelOptions { MaxDegreeOfParallelism = a.Jobs },
                         i =>
            {
                int lv = levels[i];
                Solver s = new Solver(a.Levels, Clone(a.Opt));
                if (a.Goals != null
                    && a.Goals.TryGetValue(GoalBank.Key(collection, lv), out GoalBoard g))
                    s.SetGoal(g);
                byte[] board = s.StartBoard(lv);
                Read r = s.Analyze(lv);
                text[i] = Solver.Format(r, collection, board);
                tsv[i] = Solver.Tsv(r, collection);
                verdicts[i] = string.Format("{0,5}  {1,-11} {2}", lv, r.Verdict, r.Why);
            });

            if (!a.Quiet)
                foreach (string t in text) Console.Write(t + Environment.NewLine);
            if (a.AnalyzeTsv != null)
            {
                using StreamWriter w = new StreamWriter(a.AnalyzeTsv, append: false,
                                                        new UTF8Encoding(false));
                w.Write(Solver.TsvHeader);
                foreach (string t in tsv) w.Write(t);
            }
            if (levels.Count > 1 && !a.Quiet)
            {
                Console.WriteLine("  lvl  verdict     why");
                foreach (string v in verdicts) Console.WriteLine(v);
            }
            return 0;
        }

        /// --push-line: run the push beam over one level with a winning
        /// recording in hand, and report per depth what the width trim did to
        /// it.  Not a solve -- nothing is written -- so it forces the push
        /// searcher on and the others off rather than asking for three flags.
        private static int PushLineOne(Args a)
        {
            if (!File.Exists(a.PushLine))
            {
                Console.Error.WriteLine("lasertank-solve: no such recording " + a.PushLine);
                return 2;
            }
            TRECORDREC rec = LevelFile.ReadPlayback(a.PushLine, out byte[] keys);
            int level = a.From == a.To ? a.From : rec.Level;

            a.Opt.RunPush = true;
            a.Opt.RunIda = a.Opt.RunBeam = a.Opt.RunMacro = a.Opt.RunSubgoal = false;

            Solver t = new Solver(a.Levels, Clone(a.Opt));
            if (!t.TraceLine(level, keys))
            {
                Console.Error.WriteLine(
                    a.PushLine + ": does not win level " + level + " -- nothing to follow");
                return 2;
            }
            Console.WriteLine("{0} level {1}: {2} keypresses, {3} board changes",
                              Path.GetFileName(a.PushLine), level, keys.Length, t.LineLength);
            for (int i = 1; i < t.LineWhat.Length; i++)
                Console.WriteLine("  line d={0,3} h={1,4}  {2}", i, t.LineHs[i], t.LineWhat[i]);

            Solver s = new Solver(a.Levels, Clone(a.Opt));
            s.SetLine(t.LineHashes, t.LineBoards, t.LineHs);
            SolveResult r = s.Solve(level);
            Console.WriteLine(
                "{0}  stop={1}  nodes={2}  restarts={3}  followed to depth {4} of {5}, "
                + "lost at {6}",
                r.Solved ? "SOLVED" : "unsolved", r.Stop, r.Nodes, r.Restarts,
                s.LineReached, t.LineLength,
                s.LineLostAt < 0 ? "-- still on it" : s.LineLostAt.ToString());
            return 0;
        }

        private static int ProfileAll(Args a)
        {
            if (a.LpbList == null || !File.Exists(a.LpbList))
            {
                Console.Error.WriteLine("lasertank-solve: --profile needs --lpb-list FILE");
                return 2;
            }
            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            using StreamWriter w = new StreamWriter(a.ProfileOut, append: false,
                                                    new UTF8Encoding(false));
            int done = 0, skipped = 0, rows = 0;
            foreach (string line in File.ReadAllLines(a.LpbList))
            {
                string path = line.Trim();
                if (path.Length == 0 || path[0] == '#') continue;
                done++;
                try
                {
                    TRECORDREC rec = LevelFile.ReadPlayback(path, out byte[] keys);
                    Solver s = new Solver(a.Levels, Clone(a.Opt));
                    int n = s.Profile(rec.Level, keys, w, collection);
                    if (n == 0) skipped++; else rows += n;
                }
                catch (Exception ex)
                {
                    skipped++;
                    Console.Error.WriteLine(path + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }
            Console.WriteLine("{0}: {1} recordings, {2} with no win, {3} keypresses profiled",
                              collection, done, skipped, rows);
            return 0;
        }

        private static int RankDumpAll(Args a)
        {
            if (a.LpbList == null || !File.Exists(a.LpbList))
            {
                Console.Error.WriteLine("lasertank-solve: --rank-dump needs --lpb-list FILE");
                return 2;
            }
            List<string> files = new List<string>();
            foreach (string line in File.ReadAllLines(a.LpbList))
            {
                string t = line.Trim();
                if (t.Length > 0 && t[0] != '#') files.Add(t);
            }

            string collection = Path.GetFileNameWithoutExtension(a.Levels);
            object gate = new object();
            using StreamWriter w = new StreamWriter(a.RankDump, append: true,
                                                    new UTF8Encoding(false));
            int groups = 0, done = 0, skipped = 0;

            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = a.Jobs },
                             path =>
            {
                StringWriter buf = new StringWriter();
                int g = 0;
                string err = null;
                try
                {
                    TRECORDREC rec = LevelFile.ReadPlayback(path, out byte[] keys);
                    Solver s = new Solver(a.Levels, Clone(a.Opt));
                    g = s.RankDump(rec.Level, keys, buf, collection);
                }
                catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }

                lock (gate)
                {
                    done++;
                    groups += g;
                    if (g == 0) skipped++;
                    if (err != null) Console.Error.WriteLine(path + ": " + err);
                    else w.Write(buf.ToString());
                }
            });

            Console.WriteLine("{0}: {1} recordings, {2} with no win, {3} groups",
                              collection, done, skipped, groups);
            return 0;
        }

        /// `--max-keys-record`: the keystream cap from the level's own record
        /// rather than from a global.  The default 1,200 is a *silent* cap --
        /// a state past it is dropped and the level reports `budget` -- and it
        /// binds on exactly the population a push pass is for: over the
        /// SAMPLE=15 fourth-pass rehearsal the two arms that ran at 5,000
        /// banked solutions of 1,764 and 1,876 keys, which the three arms at
        /// the default could not have emitted at any budget.
        ///
        /// Five keys a recorded move plus a hundred, because a solver route is
        /// longer than a human's: the median solved arm row is 2.1x its record
        /// and the p90 is 5.9x.  It only ever *raises* the cap -- the floor is
        /// whatever --max-keys asked for -- so a run carrying the flag can
        /// reach every keystream the same run without it could, and a level
        /// with no record (0, or RecMax's 65500) keeps the global.
        internal static int KeyCap(int floor, Job job)
        {
            int rec = job.GhsMoves + job.GhsShots;
            if (rec <= 0 || job.GhsMoves >= 65500) return floor;
            return Math.Min(8000, Math.Max(floor, 5 * rec + 100));
        }

        internal static SolveOptions Clone(SolveOptions s) => new SolveOptions
        {
            MaxKeys = s.MaxKeys,
            BeamWidth = s.BeamWidth,
            RunMacro = s.RunMacro,
            MacroBeamWidth = s.MacroBeamWidth,
            MacroDepth = s.MacroDepth,
            ClosureNodes = s.ClosureNodes,
            ClosureDepth = s.ClosureDepth,
            MoveOnlyK = s.MoveOnlyK,
            IdaShare = s.IdaShare,
            MacroShare = s.MacroShare,
            CloseOnGenerate = s.CloseOnGenerate,
            MacroLast = s.MacroLast,
            BeamShare = s.BeamShare,
            NodeBudget = s.NodeBudget,
            TimeBudgetMs = s.TimeBudgetMs,
            TickCap = s.TickCap,
            ReadOpensCap = s.ReadOpensCap,
            ReadAntiTankWall = s.ReadAntiTankWall,
            ReadEnables = s.ReadEnables,
            ReadRareMax = s.ReadRareMax,
            PushRead = s.PushRead,
            PushReadOpens = s.PushReadOpens,
            PushEnables = s.PushEnables,
            PushEnablesPoses = s.PushEnablesPoses,
            IdaMaxDepth = s.IdaMaxDepth,
            RunIda = s.RunIda,
            RunBeam = s.RunBeam,
            RunBfs = s.RunBfs,
            BfsMaxStates = s.BfsMaxStates,
            RunSubgoal = s.RunSubgoal,
            SgWidth = s.SgWidth,
            SgDepth = s.SgDepth,
            SgClosureNodes = s.SgClosureNodes,
            SgClosureDepth = s.SgClosureDepth,
            SgCandidates = s.SgCandidates,
            SgFallbackK = s.SgFallbackK,
            SgSlack = s.SgSlack,
            SgStrict = s.SgStrict,
            SgCloseOnExpand = s.SgCloseOnExpand,
            SgAim = s.SgAim,
            SgTrace = s.SgTrace,
            SubgoalShare = s.SubgoalShare,
            SubgoalLast = s.SubgoalLast,
            SgRestarts = s.SgRestarts,
            SgNoise = s.SgNoise,
            SgReuse = s.SgReuse,
            SgReserve = s.SgReserve,
            SgReservePerDepth = s.SgReservePerDepth,
            SgGrow = s.SgGrow,
            SgEval = s.SgEval,
            RunPush = s.RunPush,
            PushBeamWidth = s.PushBeamWidth,
            PushWidthRecord = s.PushWidthRecord,
            PushPerBoard = s.PushPerBoard,
            PushDepth = s.PushDepth,
            PushClosureNodes = s.PushClosureNodes,
            PushClosureDepth = s.PushClosureDepth,
            PushRun = s.PushRun,
            PushShotRun = s.PushShotRun,
            PushStop = s.PushStop,
            PushFire = s.PushFire,
            PushFireTier = s.PushFireTier,
            PushRare = s.PushRare,
            PushDead = s.PushDead,
            PushHall = s.PushHall,
            PushReach = s.PushReach,
            PushShield = s.PushShield,
            PushFerryMaze = s.PushFerryMaze,
            PushFerryMatch = s.PushFerryMatch,
            PushPhases = s.PushPhases,
            PushPhaseNodes = s.PushPhaseNodes,
            PushFerryStage = s.PushFerryStage,
            PushTraceBoard = s.PushTraceBoard,
            PushMoveOnlyK = s.PushMoveOnlyK,
            PushEval = s.PushEval,
            PushHandScale = s.PushHandScale,
            PushTrace = s.PushTrace,
            PushTime = s.PushTime,
            PushFessTrace = s.PushFessTrace,
            PushFessBin = s.PushFessBin,
            PushMemo = s.PushMemo,
            PushCloseOnExpand = s.PushCloseOnExpand,
            PushFerry = s.PushFerry,
            GoalWeight = s.GoalWeight,
            GoalMiss = s.GoalMiss,
            PushRestarts = s.PushRestarts,
            PushShare = s.PushShare,
            Eval = s.Eval,
        };
    }
}
