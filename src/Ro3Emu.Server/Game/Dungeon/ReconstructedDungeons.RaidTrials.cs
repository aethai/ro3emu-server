using System.Collections.Frozen;
using System.Text.Json;

namespace Ro3Emu.Server.Game;

/// <summary>
/// Raid boss trials (Reconstructed/raid-trials.json), inferred as a whole: the original raid bosses ran server AI scripts
/// (NPCConfig _iAISpecial "Raid_S01_Boss01_Test", "RaidFive_Boss01"...) that the client does not ship. What it ships names
/// each scripted mechanic: the raid's on-screen tips (ChatConfig, "Pick up the Giant Blade and interrupt Orc Hero's
/// charging!"), the encounter guide (TenChallengeHandbookIDConfig), the mechanic's NPCs (a Bell Cage, a Golden Horn, a
/// note to collect), its buffs (a note, "Perfect State") and the scene editor's points. A trial puts those together as
/// one rule the party must satisfy within a window; the json gives every number its reason. Generic: nothing in the
/// engine (DungeonService.RaidTrials) knows a boss.
/// </summary>
public sealed partial class ReconstructedDungeons
{
    /// <summary>
    /// What the party must do before the window closes. Per player: <see cref="Stand"/> inside an object, <see cref="Avoid"/>
    /// every object's area, <see cref="Shelter"/> behind an object as seen from the boss, <see cref="Guard"/> (a marked
    /// player with a carrier beside), <see cref="Spread"/> (a marked player with nobody else beside). For the party:
    /// <see cref="Occupy"/> every object at once, <see cref="Collect"/> every object by walking into it, <see cref="Kill"/>
    /// every object (or the chosen one), <see cref="Carry"/> an object to the boss (touch it, then hit the boss),
    /// <see cref="Lure"/> the boss into an object's area (it stands there when the window closes), <see cref="Compose"/>
    /// activates every circle in the order the party chooses so the boss replays their recorded skills in that order,
    /// <see cref="Charge"/>: the boss charges each marked player down a lane, and an object on the lane stops it (the
    /// players in the lane up to where it stops are caught; <see cref="RaidTrial.Charge"/>).
    /// </summary>
    public enum TrialRule { Stand, Avoid, Shelter, Guard, Spread, Occupy, Collect, Kill, Carry, Lure, Compose, Charge }

    /// <summary>Who an outcome reaches: the players who failed (or passed), everyone present, the marked players, or the
    /// players inside an object left at the end (a ghost ship's lane).</summary>
    public enum TrialWho { Failing, All, Marked, Passing, Inside }

    /// <summary>What a trial object's interaction does: nothing (it is judged), hand its colour, or take the player to the
    /// next object of its kind.</summary>
    public enum TrialUse { None, Color, Warp }

    /// <summary>
    /// Where a trial's objects stand: scene-editor <paramref name="Points"/> or <paramref name="Regions"/> (their centres),
    /// a dungeon point <paramref name="Group"/>, under every marked player (<paramref name="OnMarked"/>) or every player
    /// (<paramref name="OnPlayers"/>), or at the boss (<paramref name="AtBoss"/>). <paramref name="Count"/> (or
    /// <paramref name="PerPlayer"/> per present player, within <paramref name="Min"/>-<paramref name="Max"/>) of the listed
    /// places are drawn at random; 0 takes them all. <paramref name="Inward"/> moves each place that share of the way
    /// toward the boss.
    /// </summary>
    public sealed record TrialPlace(IReadOnlyList<long> Points, IReadOnlyList<long> Regions, int Group, bool OnMarked, bool OnPlayers,
        bool AtBoss, int Count, int PerPlayer, int Min, int Max, float Inward);

    /// <summary>
    /// A trial's objects. <paramref name="Npcs"/> lists one NPCConfig id per colour (the trial's <see cref="RaidTrial.Colors"/>);
    /// a single id has no colour. A <paramref name="Monster"/> is a destructible unit: <paramref name="Hits"/> damaging hits
    /// per present player destroy it whatever their damage (0: its own HP), and with <paramref name="Match"/> only a player
    /// of its colour damages it. An object with a <paramref name="Use"/> is not judged: its NPC's own 32700 interaction
    /// hands the player the object's colour (Ilmo's notes) or takes the player to the next object of its kind (a
    /// wormhole). <paramref name="Chosen"/>: one object of them is the one that counts, shown by
    /// <paramref name="MarkBuff"/> for <paramref name="MarkMs"/> (0: the whole window). <paramref name="Lane"/>: the object's
    /// area is a rectangle (length, width) ahead of it along its facing instead of a circle.
    /// </summary>
    public sealed record TrialObject(IReadOnlyList<int> Npcs, TrialPlace Place, IReadOnlyList<int> Buffs, bool Monster, int Hits,
        bool Match, TrialUse Use, bool Chosen, int MarkBuff, int MarkMs, (float Length, float Width)? Lane)
    {
        /// <summary>A destructible monster that stands still and never strikes back even though its NPC has an AI
        /// (Baphomet's illusions).</summary>
        public bool Still { get; init; }

        /// <summary>A lane object that sweeps its lane: it walks the lane's length along its facing over the window, and
        /// a player its body reaches on the way is caught (Golden Thief Bug's sandstorm, guide 1050102 "a sandstorm that
        /// sweeps across the entire field, damaging players in its path").</summary>
        public bool Sweep { get; init; }

        /// <summary>A judged object whose NPC interaction still takes the player to the other object of its kind (Golden
        /// Thief Bug's two connected burrows, guide 1050101), unlike a <see cref="TrialUse.Warp"/> pickup.</summary>
        public bool Linked { get; init; }

        /// <summary>A sweeping coloured object that collides with other colliding objects along their lanes: different
        /// colours explode with the trial's <see cref="RaidTrial.Collide"/> outcome (Isti's bubbles, guide 1100102).</summary>
        public bool Collide { get; init; }

        /// <summary>When <see cref="Collide"/> is set, two objects of the same colour touching along their lanes vanish
        /// harmlessly (guide 1100102 "When bubbles of the same color touch, they disappear").</summary>
        public bool CancelSameColor { get; init; }

        /// <summary>A destructible monster that walks to the boss (it never fights) and takes this long from where it
        /// appears; one that gets within the trial's radius of the boss is gone, and the trial's fail outcome reaches the
        /// players once for it (Baphomet's illusions, guide 1050903 "move toward the centre"). 0: it does not walk.</summary>
        public int ApproachMs { get; init; }

        /// <summary>A line effect from the boss to the object while it lives (custom data 64 Battle_TwoTargetLine; Baphomet's
        /// 4399902 to his illusions). 0: none.</summary>
        public int Tether { get; init; }

        /// <summary>The object hunts a player: it walks toward its player's current place again and again (Moonlight
        /// Flower's spotlights, tip 5006).</summary>
        public TrialChase? Chase { get; init; }

        /// <summary>The objects trade places in view, two at a time (Moonlight Flower's Hidden Bell, guide 1050801).</summary>
        public TrialShuffle? Shuffle { get; init; }

        /// <summary>A gfx played on the chosen object when the trial starts, so the party can see and follow it (the charged
        /// bell's glow 4380649, fx_moonlight_skill_zhong_buff_01, 10.2 s). 0: none.</summary>
        public int ChosenGfx { get; init; }

        /// <summary>Some of the objects go off early (Moonlight Flower's charged bells, tip 5008 "They'll explode sooner").</summary>
        public TrialFuse? Fuse { get; init; }

        /// <summary>A skill show played on a destructible monster object when it spawns (Pharaoh's Coffin 4377501 -> show 43722,
        /// 10 s sinking animation Perf3 and fx_boss_pharaoh_skill_gc_chusheng). 0: none.</summary>
        public long Show { get; init; }

        /// <summary>A rotating beam emitter: shows ground warning rectangles, then fires radial beams and spins via 31085
        /// ContinueTurningChangeNtf (Pharaoh's Eye of the Pyramid Death Ray, guide 1050701).</summary>
        public TrialSpin? Spin { get; init; }

        /// <summary>A sweeping object pushes a player it reaches along its facing (Mistress's Hornet Advance, guide 1050402
        /// "knocking back any players they touch").</summary>
        public TrialKnock? Knock { get; init; }

        /// <summary>The object bursts: its lanes are drawn, then it is gone and its flyers sweep out of it in every
        /// direction (Mistress's Hornet Charge, guide 1050403 "When the warnings end, she summons Hornets that deal damage
        /// in eight directions").</summary>
        public TrialBurst? Burst { get; init; }

        /// <summary>A sweeping object comes in waves: every <see cref="TrialWaves.EveryMs"/> a fresh draw of its places
        /// sweeps across in <see cref="TrialWaves.CrossMs"/> (Mistress's marching rows, on the field for about 20 s in
        /// several waves in a recording of the live game).</summary>
        public TrialWaves? Waves { get; init; }
    }

    /// <summary>Waves: <paramref name="Count"/> draws of the object's places, one every <paramref name="EveryMs"/>, each
    /// sweeping its lanes in <paramref name="CrossMs"/> and gone once across.</summary>
    public sealed record TrialWaves(int Count, int EveryMs, int CrossMs);

    /// <summary>A knockback: <paramref name="Metres"/> along the sweeping object's facing on the displacement
    /// <paramref name="Effect"/> (EffectData m_kPoint.m_bMovement; its m_iMovementTime is the move's time). A player is
    /// pushed again only once the last push is over and <paramref name="AgainMs"/> more have passed.</summary>
    public sealed record TrialKnock(float Metres, int Effect, int AgainMs);

    /// <summary>A burst: <paramref name="WarnMs"/> before <paramref name="AtMs"/> into the window, <paramref name="Lanes"/>
    /// evenly spaced <paramref name="WarnEffect"/> rectangles are drawn out of the object (the first straight along its
    /// facing); at <paramref name="AtMs"/> the object is gone and a <see cref="Flyer"/> of <paramref name="Npc"/> stands on
    /// each lane, judged as sweeping it, <paramref name="Length"/> x <paramref name="Width"/> metres in <paramref name="Ms"/>:
    /// its own model is the charge down the lane (unit 33125 fx_boss_mistress_skill_juxing1_35), so it is not moved. An
    /// object of NPC 0 is a point: nothing is shown for it.</summary>
    public sealed record TrialBurst(int Npc, int Lanes, float Length, float Width, int AtMs, int Ms, int WarnEffect, int WarnMs, int GapMs)
    {
        /// <summary>The sweeping object each lane's flyer is judged as.</summary>
        public required TrialObject Flyer { get; init; }
    }

    /// <summary>A rotating beam emitter: draws <paramref name="WarnEffects"/> for <paramref name="WarnMs"/>, then plays
    /// <paramref name="BeamEffect"/> and smoothly rotates <paramref name="Degrees"/> over the rest of the trial window
    /// (randomly CW or CCW). <paramref name="Beams"/> evenly spaced rays of <paramref name="Length"/> x <paramref name="Width"/>
    /// metres catch fighters they sweep across.</summary>
    public sealed record TrialSpin(int WarnMs, IReadOnlyList<int> WarnEffects, int BeamEffect, int Beams, float Degrees,
        float Length, float Width);

    /// <summary>A hunting object: every <paramref name="EveryMs"/> it walks toward its player (players dealt out in turn;
    /// a player who is down or gone hands it to another) at <paramref name="Speed"/> metres a second, aiming at a random
    /// spot up to <paramref name="Wander"/> metres from them; a player it reaches is caught at once, once a trial.</summary>
    public sealed record TrialChase(int EveryMs, float Speed, float Wander);

    /// <summary>A shuffle: from <paramref name="StartMs"/>, <paramref name="Swaps"/> times every <paramref name="EveryMs"/>
    /// two of the objects trade places on <paramref name="Skill"/>'s displacement <paramref name="Effect"/>
    /// (<paramref name="MoveMs"/> long).</summary>
    public sealed record TrialShuffle(int StartMs, int Swaps, int EveryMs, long Skill, int Effect, int MoveMs);

    /// <summary>Early blasts: <paramref name="Count"/> of the objects carry <paramref name="Buff"/>, the
    /// <paramref name="Glow"/> and the <paramref name="EarlyGfx"/> circle and go off at <paramref name="AtMs"/>; the others
    /// carry <paramref name="LateGfx"/> and go off when the window closes. Both judge the trial's radius around them.</summary>
    public sealed record TrialFuse(int Count, int Buff, int AtMs, int EarlyGfx, int LateGfx, int Glow);

    /// <summary>
    /// A result: <paramref name="HpPercent"/> of the maximum HP of each player it reaches (with <paramref name="PerObject"/>,
    /// once per object left, up to <paramref name="CapPercent"/>), shown as <paramref name="Skill"/>'s hit; a
    /// <paramref name="Buff"/> for <paramref name="BuffMs"/>; a <paramref name="Say"/> line to them; the boss staggers
    /// (<paramref name="Stagger"/> show for <paramref name="StaggerMs"/>, its performance interrupted).
    /// </summary>
    public sealed record TrialOutcome(TrialWho Who, int HpPercent, bool PerObject, int CapPercent, long Skill, int Buff, int BuffMs,
        int Say, long Stagger, int StaggerMs);

    /// <summary>One recorded skill replayed by the boss after a <see cref="TrialRule.Compose"/> trial (Mirko's
    /// DungeonLua_3020104 skills 14780101-14780601): <paramref name="Shape"/> is "rect" (length <paramref name="Radius"/>,
    /// width <paramref name="Width"/>, turned <paramref name="YawDeg"/> from the boss), "circle" (<paramref name="Radius"/>),
    /// or "ring" (<paramref name="InnerRadius"/> to <paramref name="Radius"/>), with optional server-started ground warning
    /// <paramref name="WarnEffect"/> (14780108-14780608).</summary>
    public sealed record TrialReplayStep(long Skill, int WarnEffect, int DelayMs, string Shape, float Radius, float Width,
        float InnerRadius, float YawDeg, int HpPercent, int Buff, int BuffMs);

    /// <summary>The replay phase after a <see cref="TrialRule.Compose"/> trial: announces <paramref name="Tip"/>, plays
    /// <paramref name="Show"/>, and executes each recorded step every <paramref name="StepMs"/> in the order the party
    /// activated the circles. <paramref name="StepTip"/> notifies a player when a circle registers.</summary>
    public sealed record TrialReplay(int Tip, int StepTip, long Show, int StepMs, IReadOnlyList<TrialReplayStep> Pool);

    /// <summary>A <see cref="TrialRule.Charge"/> trial's charges: <paramref name="WarnEffect"/> (a rectangle from the boss
    /// that keeps facing its target, the trial's width) is drawn toward every marked player at once; charge i starts
    /// i x <paramref name="GapMs"/> in (its show and lane played again from the second on), takes its aim at
    /// <paramref name="AimMs"/> (the warning's end) and runs down the lane at <paramref name="AtMs"/> on
    /// <paramref name="Skill"/>'s displacement effect.</summary>
    public sealed record TrialCharge(long Skill, int WarnEffect, int AimMs, int AtMs, int GapMs);

    /// <summary>
    /// One trial: it starts <paramref name="FirstMs"/> after the boss engages and then every <paramref name="EveryMs"/>, and
    /// once at each of its <paramref name="Hp"/> thresholds (percent of the boss's HP). It sends its <paramref name="Tips"/>
    /// (or the <paramref name="TipByCount"/> line for the number of its objects; their ${1} is <paramref name="TipParam"/>:
    /// "countdown", the window's seconds, which a CombatCountdownTip counts down, or "marked", a marked player's name), holds the boss (<paramref name="Hold"/>,
    /// playing <paramref name="Show"/>) and judges <paramref name="Rule"/> after <paramref name="WindowMs"/>.
    /// <paramref name="Colors"/> are the buffs that give a player a colour; <paramref name="Assign"/> deals them out at the
    /// start. <paramref name="Marks"/> random players get <paramref name="MarkBuff"/> (a trap or a target; taken off at the
    /// end). <paramref name="Carry"/> is the buff a touched object gives, for its time, with a line to its carrier.
    /// <paramref name="Breakers"/>: boss skills whose landing area destroys the objects inside; <paramref name="Casts"/>:
    /// boss skills it casts at a random player every so often during the window (or beams it aims at one, <see cref="TrialCast"/>).
    /// </summary>
    public sealed record RaidTrial(string Name, int FirstMs, int EveryMs, IReadOnlyList<int> Hp, IReadOnlyList<int> Tips,
        IReadOnlyDictionary<int, int> TipByCount, string TipParam, int WindowMs, bool Hold, long Show, IReadOnlyList<int> Colors, bool Assign,
        int Marks, int MarkBuff, (int Buff, int Ms, int Say) Carry, TrialRule Rule, float Radius, float Width, float Depth,
        IReadOnlyList<TrialObject> Objects, TrialOutcome Fail, TrialOutcome? Success, IReadOnlyList<long> Breakers,
        IReadOnlyList<TrialCast> Casts)
    {
        /// <summary>An EffectData warning drawn at each marked player's position (or every fighter's) when the trial starts
        /// (Isti's 5 m per-player red circle 14722402).</summary>
        public int WarnEffect { get; init; }

        /// <summary>Optional interval (ms) to redraw <see cref="WarnEffect"/> at live player positions during the window
        /// when the warning effect's own duration is shorter than the window (14722402 lasts 2 s).</summary>
        public int WarnEveryMs { get; init; }

        /// <summary>Outcome when two <see cref="TrialObject.Collide"/> objects of different colours meet along their lanes.</summary>
        public TrialOutcome? Collide { get; init; }

        /// <summary>Skills replayed in activation order after a <see cref="TrialRule.Compose"/> trial.</summary>
        public TrialReplay? Replay { get; init; }

        /// <summary>The charges of a <see cref="TrialRule.Charge"/> trial.</summary>
        public TrialCharge? Charge { get; init; }

        /// <summary>The boss takes no damage while the trial runs (Baphomet at 20% HP, 4314474).</summary>
        public bool Invulnerable { get; init; }

        /// <summary>The boss draws the players in (Maya's Quicksand Storm, guide 1050502 "Maya first pulls players back to
        /// the center").</summary>
        public TrialPull? Pull { get; init; }

        /// <summary>The marked players are tied together in pairs (Maya's Silk Spit, guide 1050501).</summary>
        public TrialLink? Link { get; init; }
    }

    /// <summary>A pull: <paramref name="AtMs"/> into the window every player farther than <paramref name="StopMetres"/>
    /// from the boss is drawn to that distance in front of it, on the displacement <paramref name="Effect"/>.</summary>
    public sealed record TrialPull(int AtMs, float StopMetres, int Effect);

    /// <summary>A link: the marked players, in pairs as they were drawn, are joined by the line <paramref name="Line"/>
    /// (custom data 64 Battle_TwoTargetLine) for the window. A pair farther apart than <paramref name="Metres"/> is drawn
    /// together (each to <paramref name="Gap"/> m from their midpoint, on the displacement <paramref name="Effect"/>), its
    /// line shown as <paramref name="Stretched"/> for <paramref name="StretchedMs"/>; again only <paramref name="AgainMs"/>
    /// after the pull ends.</summary>
    public sealed record TrialLink(float Metres, int Line, int Stretched, int StretchedMs, int Effect, float Gap, int AgainMs);

    /// <summary>
    /// A boss skill during a trial's window, every <paramref name="EveryMs"/> at a random player: cast from the boss's set,
    /// or with a <paramref name="BeamWidth"/>, a beam: the skill's show aimed at the player (no hit, and the boss keeps
    /// fighting), whose line from the boss, <paramref name="BeamLength"/> metres long and that wide, destroys the trial's
    /// objects on it (Osiris's Dark Pulse detonating the Horongs).
    /// </summary>
    public sealed record TrialCast(long Skill, int EveryMs, float BeamLength, float BeamWidth);

    /// <summary>A raid boss's trials, for each of its difficulty NPCs (<paramref name="Bosses"/>).</summary>
    public sealed record RaidScript(string Key, string Name, IReadOnlyList<int> Bosses, IReadOnlyList<RaidTrial> Trials);

    private readonly Dictionary<int, RaidScript> _raids = [];
    private readonly Dictionary<int, FrozenSet<long>> _trialSkills = [];
    private readonly List<RaidScript> _raidList = [];

    public IReadOnlyList<RaidScript> AllRaids => _raidList;

    /// <summary>The trials of a raid boss NPC, when the switch is on.</summary>
    public RaidScript? Raid(int bossNpc) => Enabled && _raids.TryGetValue(bossNpc, out var r) ? r : null;

    /// <summary>
    /// The boss skills a raid boss's trials play themselves: a trial's show and its outcomes' hits and staggers (Mirko's
    /// Mechanic Starts 14783601, Isti's 40 s concerto 14724101 and Full-Arena Wave 14721101). They belong to the encounter
    /// script, so BossSkillSets leaves them out of the boss's rotation, switch on or off. A skill a trial casts from the
    /// boss's set or uses to break its objects stays there.
    /// </summary>
    public IReadOnlySet<long> TrialSkills(int bossNpc) =>
        _trialSkills.TryGetValue(bossNpc, out var skills) ? skills : [];

    internal static FrozenSet<long> CollectTrialSkills(RaidTrial[] trials)
    {
        var own = new HashSet<long>();
        foreach (var trial in trials)
        {
            if (trial.Show > 0) own.Add(trial.Show);
            if (trial.Charge is { Skill: > 0 } charge) own.Add(charge.Skill);
            AddOutcomeSkills(own, trial.Fail);
            AddOutcomeSkills(own, trial.Success);
            AddOutcomeSkills(own, trial.Collide);
            foreach (var spec in trial.Objects)
            {
                if (spec.Shuffle is { Skill: > 0 } shuffle) own.Add(shuffle.Skill);
                if (spec.Show > 0) own.Add(spec.Show);
            }
            if (trial.Replay is { } replay)
            {
                if (replay.Show > 0) own.Add(replay.Show);
                foreach (var step in replay.Pool) if (step.Skill > 0) own.Add(step.Skill);
            }
        }
        foreach (var trial in trials)
        {
            foreach (var cast in trial.Casts) own.Remove(cast.Skill);
            foreach (long breaker in trial.Breakers) own.Remove(breaker);
        }
        return own.Count > 0 ? own.ToFrozenSet() : [];
    }

    private static void AddOutcomeSkills(HashSet<long> own, TrialOutcome? outcome)
    {
        if (outcome == null) return;
        if (outcome.Skill > 0) own.Add(outcome.Skill);
        if (outcome.Stagger > 0) own.Add(outcome.Stagger);
    }

    private void LoadRaidTrials()
    {
        using var stream = typeof(ReconstructedDungeons).Assembly.GetManifestResourceStream("Ro3Emu.Server.Reconstructed.raid-trials.json")
            ?? throw new InvalidOperationException("Embedded Reconstructed/raid-trials.json is missing.");
        using var doc = JsonDocument.Parse(stream);
        foreach (var entry in doc.RootElement.GetProperty("raids").EnumerateObject())
        {
            var bosses = Ints(entry.Value, "bosses");
            var trials = entry.Value.GetProperty("trials").EnumerateArray().Select(Trial).ToArray();
            if (bosses.Count == 0 || trials.Length == 0) throw new InvalidOperationException($"Raid {entry.Name} has no boss or trial.");
            var raid = new RaidScript(entry.Name, entry.Value.GetProperty("name").GetString() ?? "", bosses, trials);
            var trialSkills = CollectTrialSkills(trials);
            _raidList.Add(raid);
            foreach (int boss in bosses)
            {
                if (!_raids.TryAdd(boss, raid)) throw new InvalidOperationException($"Boss {boss} has two raid scripts.");
                _trialSkills[boss] = trialSkills;
            }
        }
    }

    private static RaidTrial Trial(JsonElement t)
    {
        var start = t.GetProperty("start");
        var boss = t.TryGetProperty("boss", out var b) ? b : default;
        var rule = Enum.Parse<TrialRule>(t.GetProperty("rule").GetString()!, ignoreCase: true);
        var tipByCount = new Dictionary<int, int>();
        if (t.TryGetProperty("tipByCount", out var byCount))
            foreach (var p in byCount.EnumerateObject()) tipByCount[int.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture)] = p.Value.GetInt32();
        var marks = t.TryGetProperty("marks", out var m) ? m : default;
        var carry = t.TryGetProperty("carry", out var c) ? c : default;
        var trial = new RaidTrial(t.GetProperty("name").GetString() ?? "",
            Int(start, "firstMs"), Int(start, "everyMs"), Ints(start, "hp"), Ints(t, "tips"), tipByCount,
            t.TryGetProperty("tipParam", out var tipParam) ? tipParam.GetString() ?? "" : "", t.GetProperty("windowMs").GetInt32(),
            boss.ValueKind == JsonValueKind.Object && boss.TryGetProperty("hold", out var hold) && hold.GetBoolean(),
            boss.ValueKind == JsonValueKind.Object ? Int(boss, "show") : 0,
            Ints(t, "colors"), t.TryGetProperty("assign", out var assign) && assign.GetBoolean(),
            marks.ValueKind == JsonValueKind.Object ? Int(marks, "count") : 0, marks.ValueKind == JsonValueKind.Object ? Int(marks, "buff") : 0,
            (Int(carry, "buff"), Int(carry, "ms"), Int(carry, "say")),
            rule, Float(t, "radius"), Float(t, "width"), Float(t, "depth"),
            t.TryGetProperty("objects", out var objects) ? [.. objects.EnumerateArray().Select(Object)] : [],
            Outcome(t.GetProperty("fail")), t.TryGetProperty("success", out var success) ? Outcome(success) : null,
            boss.ValueKind == JsonValueKind.Object && boss.TryGetProperty("breakers", out var breakers)
                ? [.. breakers.EnumerateArray().Select(v => v.GetInt64())] : [],
            boss.ValueKind == JsonValueKind.Object && boss.TryGetProperty("casts", out var casts)
                ? [.. casts.EnumerateArray().Select(Cast)] : [])
        {
            WarnEffect = Int(t, "warnEffect"),
            WarnEveryMs = Int(t, "warnEveryMs"),
            Collide = t.TryGetProperty("collide", out var collide) ? Outcome(collide) : null,
            Replay = t.TryGetProperty("replay", out var replay) ? Replay(replay) : null,
            Charge = t.TryGetProperty("charge", out var charge) ? new TrialCharge(charge.GetProperty("skill").GetInt64(),
                Int(charge, "warnEffect"), Int(charge, "aimMs"), Int(charge, "atMs"), Int(charge, "gapMs")) : null,
            Invulnerable = boss.ValueKind == JsonValueKind.Object && Bool(boss, "invulnerable"),
            Pull = t.TryGetProperty("pull", out var pull) ? new TrialPull(Int(pull, "atMs"), Float(pull, "stopMetres"), Int(pull, "effect")) : null,
            Link = t.TryGetProperty("link", out var link) ? new TrialLink(Float(link, "metres"), Int(link, "line"), Int(link, "stretched"),
                Int(link, "stretchedMs"), Int(link, "effect"), Float(link, "gap"), Int(link, "againMs")) : null,
        };
        if (trial.WindowMs <= 0 || trial.FirstMs <= 0 && trial.Hp.Count == 0 || trial.EveryMs is > 0 and < 10000)
            throw new InvalidOperationException($"Raid trial '{trial.Name}' has no window or no start.");
        if (trial.Objects.Any(o => o.Shuffle is { } s && s.StartMs + (s.Swaps - 1) * s.EveryMs + s.MoveMs >= trial.WindowMs
            || o.Fuse is { } f && f.AtMs >= trial.WindowMs
            || o.Spin is { } sp && sp.WarnMs >= trial.WindowMs
            || o.Burst is { } burst && (burst.GapMs > 0 && Bursting(o, trial) < 0
                || burst.AtMs + (long)Math.Max(0, Bursting(o, trial) - 1) * burst.GapMs + burst.Ms >= trial.WindowMs)
            || o.Waves is { } w && (long)(w.Count - 1) * w.EveryMs + w.CrossMs > trial.WindowMs))
            throw new InvalidOperationException($"Raid trial '{trial.Name}' shuffles, spins, bursts, or sets off objects after its window.");
        if (trial.Rule != TrialRule.Avoid && trial.Objects.Any(o => o.Waves != null))
            throw new InvalidOperationException($"Raid trial '{trial.Name}' sends waves but is not judged as an avoid trial.");
        if (trial.Rule == TrialRule.Compose && trial.Replay is not { Pool.Count: > 0 })
            throw new InvalidOperationException($"Compose trial '{trial.Name}' has no replay pool.");
        if (trial.Rule == TrialRule.Charge && (trial.Charge is not { AtMs: > 0 } charges || trial.Marks <= 0 || trial.Width <= 0
            || charges.AimMs is < 0 || charges.AimMs > charges.AtMs || trial.Marks > 1 && charges.GapMs <= charges.AtMs
            || charges.AtMs + (trial.Marks - 1) * charges.GapMs >= trial.WindowMs))
            throw new InvalidOperationException($"Charge trial '{trial.Name}' needs marks, a width and charges inside its window.");
        if (trial.Pull is { } pl && (pl.AtMs < 0 || pl.AtMs >= trial.WindowMs || pl.StopMetres <= 0 || pl.Effect <= 0)
            || trial.Link is { } l && (trial.Marks < 2 || l.Metres <= 0 || l.Line <= 0 || l.Effect <= 0 || l.Gap <= 0 || l.Gap * 2 >= l.Metres
                || l.AgainMs < 0 || l.StretchedMs < 0))
            throw new InvalidOperationException($"Raid trial '{trial.Name}' pulls or links without a distance, an effect or two marks.");
        return trial;
    }

    private static TrialReplay Replay(JsonElement r) => new(Int(r, "tip"), Int(r, "stepTip"), Int(r, "show"),
        Math.Max(500, Int(r, "stepMs")), [.. r.GetProperty("pool").EnumerateArray().Select(ReplayStep)]);

    private static TrialReplayStep ReplayStep(JsonElement s) => new(s.GetProperty("skill").GetInt64(), Int(s, "warnEffect"),
        Int(s, "delayMs"), s.GetProperty("shape").GetString() ?? "circle", Float(s, "radius"), Float(s, "width"),
        Float(s, "innerRadius"), Float(s, "yawDeg"), Int(s, "hpPercent"), Int(s, "buff"), Int(s, "buffMs"));

    private static TrialObject Object(JsonElement o)
    {
        var npcs = o.GetProperty("npc") is { ValueKind: JsonValueKind.Array } list ? [.. list.EnumerateArray().Select(v => v.GetInt32())]
            : new[] { o.GetProperty("npc").GetInt32() };
        var at = o.GetProperty("at");
        var place = new TrialPlace(Longs(at, "points"), Longs(at, "regions"), Int(at, "group"), Bool(at, "onMarked"), Bool(at, "onPlayers"),
            Bool(at, "atBoss"), Int(at, "count"), Int(at, "perPlayer"), Int(at, "min"), at.TryGetProperty("max", out var max) ? max.GetInt32() : int.MaxValue,
            Float(at, "inward"));
        bool sweep = Bool(o, "sweep"), collide = Bool(o, "collide");
        if (sweep && !o.TryGetProperty("lane", out _))
            throw new InvalidOperationException($"Raid trial object {npcs[0]} sweeps without a lane.");
        if (collide && !sweep)
            throw new InvalidOperationException($"Raid trial object {npcs[0]} collides without sweeping.");
        if (Int(o, "approachMs") > 0 && (!Bool(o, "monster") || Bool(o, "still")))
            throw new InvalidOperationException($"Raid trial object {npcs[0]} walks to the boss but is no moving monster.");
        var made = new TrialObject(npcs, place, Ints(o, "buffs"), Bool(o, "monster"), Int(o, "hits"), Bool(o, "match"),
            o.TryGetProperty("use", out var use) ? Enum.Parse<TrialUse>(use.GetString()!, ignoreCase: true) : TrialUse.None,
            Bool(o, "chosen"), Int(o, "markBuff"), Int(o, "markMs"),
            o.TryGetProperty("lane", out var lane) ? (lane[0].GetSingle(), lane[1].GetSingle()) : null)
        {
            Still = Bool(o, "still"), Sweep = sweep, Linked = Bool(o, "linked"),
            Collide = collide, CancelSameColor = Bool(o, "cancelSameColor"), ApproachMs = Int(o, "approachMs"), Tether = Int(o, "tether"),
            Chase = o.TryGetProperty("chase", out var chase) ? new TrialChase(Int(chase, "everyMs"), Float(chase, "speed"), Float(chase, "wander")) : null,
            Shuffle = o.TryGetProperty("shuffle", out var shuffle) ? new TrialShuffle(Int(shuffle, "startMs"), Int(shuffle, "swaps"),
                Int(shuffle, "everyMs"), shuffle.GetProperty("skill").GetInt64(), Int(shuffle, "effect"), Int(shuffle, "moveMs")) : null,
            Fuse = o.TryGetProperty("fuse", out var fuse) ? new TrialFuse(Int(fuse, "count"), Int(fuse, "buff"), Int(fuse, "atMs"),
                Int(fuse, "early"), Int(fuse, "late"), Int(fuse, "glow")) : null,
            ChosenGfx = Int(o, "chosenGfx"),
            Show = o.TryGetProperty("show", out var show) ? show.GetInt64() : 0,
            Spin = o.TryGetProperty("spin", out var spin) ? new TrialSpin(Int(spin, "warnMs"), Ints(spin, "warnEffects"),
                Int(spin, "beamEffect"), Int(spin, "beams"), Float(spin, "degrees"), Float(spin, "length"), Float(spin, "width")) : null,
            Knock = o.TryGetProperty("knock", out var knock) ? new TrialKnock(Float(knock, "metres"), Int(knock, "effect"), Int(knock, "againMs")) : null,
            Burst = o.TryGetProperty("burst", out var burst) ? Burst(burst) : null,
            Waves = o.TryGetProperty("waves", out var waves) ? new TrialWaves(Int(waves, "count"), Int(waves, "everyMs"), Int(waves, "crossMs")) : null,
        };
        CheckMoves(made);
        return made;
    }

    /// <summary>How many objects of a spec can burst one after another (its marks, its count, or every place it lists); -1
    /// when the placement has no known bound (on every player, a whole group, per player).</summary>
    private static int Bursting(TrialObject o, RaidTrial trial)
    {
        var p = o.Place;
        if (p.OnPlayers || p.Group != 0 || p.PerPlayer > 0) return -1;
        int listed = p.Points.Count + p.Regions.Count;
        // With marks or the boss every listed place is taken too (TrialPlaces); else its count of them.
        return p.OnMarked || p.AtBoss ? listed + (p.OnMarked ? trial.Marks : 0) + (p.AtBoss ? 1 : 0) : p.Count > 0 ? p.Count : listed;
    }

    private static TrialBurst Burst(JsonElement b)
    {
        int npc = b.GetProperty("npc").GetInt32();
        float length = Float(b, "length"), width = Float(b, "width");
        var flyer = new TrialObject([npc], new TrialPlace([], [], 0, false, false, false, 0, 0, 0, int.MaxValue, 0), [], false, 0, false,
            TrialUse.None, false, 0, 0, (length, width))
        { Sweep = true };
        return new TrialBurst(npc, Int(b, "lanes"), length, width, Int(b, "atMs"), Int(b, "ms"), Int(b, "warnEffect"), Int(b, "warnMs"),
            Int(b, "gapMs"))
        {
            Flyer = flyer,
        };
    }

    /// <summary>The object's own moves must be able to run: a hunter needs a pace and a speed, a shuffle monsters and a
    /// pace, a fuse at least one early object, a show a monster, and a spin beams with positive geometry.</summary>
    private static void CheckMoves(TrialObject o)
    {
        string? wrong = o.Chase is { EveryMs: <= 0 } or { Speed: <= 0 } ? "hunts without a pace or a speed"
            : o.Shuffle is { } s && (!o.Monster || s.Swaps <= 0 || s.EveryMs <= 0 || s.MoveMs <= 0) ? "shuffles without monsters or a pace"
            : o.Fuse is { Count: <= 0 } or { AtMs: <= 0 } ? "has a fuse without early objects or a time"
            : o.Show > 0 && !o.Monster ? "plays a show without being a monster"
            : o.Spin is { } sp && (o.Monster || sp.WarnMs < 0 || sp.Beams <= 0 || sp.Degrees <= 0 || sp.Length <= 0 || sp.Width <= 0) ? "spins without a prop or valid beams and sweep geometry"
            : o.Knock is { } k && (!o.Sweep || k.Metres <= 0 || k.Effect <= 0 || k.AgainMs < 0) ? "knocks back without sweeping, a distance or an effect"
            : o.Npcs.Contains(0) && (o.Burst == null || o.Npcs.Count > 1 || o.Monster || o.Use != TrialUse.None || o.Linked || o.Chosen
                || o.Lane != null || o.Tether > 0 || o.Chase != null || o.Shuffle != null || o.Fuse != null || o.Spin != null)
                ? "is a point (NPC 0) that does anything but burst"
            : o.Burst is { } bu && (o.Monster || o.Sweep || bu.Lanes <= 0 || bu.Length <= 0 || bu.Width <= 0 || bu.AtMs <= 0 || bu.Ms <= 0
                || bu.WarnMs < 0 || bu.WarnMs > bu.AtMs || bu.GapMs < 0) ? "bursts without a standing prop, lanes, a time or a flight"
            : o.Waves is { } wv && (!o.Sweep || o.Monster || o.Npcs.Count != 1 || wv.Count < 1 || wv.CrossMs <= 0 || wv.Count > 1 && wv.EveryMs <= 0)
                ? "comes in waves without sweeping, a single NPC, a count or a pace"
            : null;
        if (wrong != null) throw new InvalidOperationException($"Raid trial object {o.Npcs[0]} {wrong}.");
    }

    private static TrialCast Cast(JsonElement c) => new(c.GetProperty("skill").GetInt64(), c.GetProperty("everyMs").GetInt32(),
        c.TryGetProperty("beam", out var beam) ? beam[0].GetSingle() : 0, c.TryGetProperty("beam", out var wide) ? wide[1].GetSingle() : 0);

    private static TrialOutcome Outcome(JsonElement o) => new(
        o.TryGetProperty("who", out var who) ? Enum.Parse<TrialWho>(who.GetString()!, ignoreCase: true) : TrialWho.Failing,
        Int(o, "hpPercent"), Bool(o, "perObject"), o.TryGetProperty("capPercent", out var cap) ? cap.GetInt32() : 100, Int(o, "skill"),
        Int(o, "buff"), Int(o, "buffMs"), Int(o, "say"), Int(o, "stagger"), Int(o, "staggerMs"));

    private static int Int(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.GetInt32() : 0;
    private static float Float(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetSingle() : 0;
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.GetBoolean();
    private static List<int> Ints(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        ? [.. v.EnumerateArray().Select(x => x.GetInt32())] : [];
    private static List<long> Longs(JsonElement e, string name) => e.TryGetProperty(name, out var v)
        ? [.. v.EnumerateArray().Select(x => x.GetInt64())] : [];
}
