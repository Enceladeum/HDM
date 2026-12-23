using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace HDM;

/// <summary>How a library entry plays. <see cref="Hold"/> = held base override (<c>AnimationService.Loop</c>),
/// <see cref="Once"/> = one-shot (<c>PlayOnce</c>), <see cref="IntroHold"/> = intro then held loop
/// (<c>PlaySequence</c>, <see cref="LibEntry.HoldId"/>).</summary>
public enum PosePlay { Once, Hold, IntroHold }

/// <summary>One named, playable library entry: a pose, gesture, warp or job skill. Ids stay internal (tooltip
/// only) — the DM picks by name and group, never by timeline id.</summary>
public sealed record LibEntry(string Name, PosePlay Play, ushort Id, ushort HoldId, string Key, string Note = "",
                              uint Icon = 0, HandProp? Prop = null, string Posture = "Standing");

/// <summary>A hand prop: a weapon-slot model (Set/Base/Variant) loaded into the main hand while posing — the way
/// the game's own cutscene props work. From Data/props.csv (Anamnesis, MIT).</summary>
public sealed record HandProp(string Name, ushort Set, ushort Base, ushort Variant, bool OffHand = false, HandProp? Second = null)
{
    /// <summary>b69: the main-hand prop and, when the pose holds two things (a quill and a notepad), the off-hand one.</summary>
    public string Label => Second == null ? Name : $"{Name} + {Second.Name}";
}

/// <summary>A named group of entries ("Hurt & collapse", "Dragoon (DRG)").</summary>
public sealed record LibGroup(string Name, IReadOnlyList<LibEntry> Items, uint JobId = 0);

/// <summary>
/// The humanoid pose + job-skill library (b18), built LIVE from the game sheets so it tracks the installed
/// patch with no offline regen. Two catalogs:
///
/// <para><b>Poses.</b> The game's NPC/cutscene poses — every <c>event_base/*</c> (719) and <c>event/*</c>
/// (365) ActionTimeline row, none of which HDM's offline catalog carried — grouped by what they look like
/// (Hurt &amp; collapse, Lying, Kneeling, Sitting, Talking, …) with readable names, so the DM never deals in
/// ids. Curated entries come first in their group, with hand-written names and play modes taken from
/// Marionette 0.2.0.1 (MusicManBowls, GPL-3.0, a Brio fork): 11 hurt poses (held), 24 talk gestures
/// (held "through the line" or once "at the start"), and the warp in/out animations. The rest are grouped by
/// keyword; <c>event_base</c> poses are base poses and hold, <c>event</c> poses play once, and a
/// <c>_start</c>/<c>_loop</c> pair plays intro-then-hold.</para>
///
/// <para><b>Per-body gate.</b> Event poses exist only for some bodies, so each entry is offered only when its
/// .pap exists for the subject's body: <c>chara/human/c{body}/animation/a0001/bt_common/{key}.pap</c>, else the
/// Hyur-male (c0101) file — except child bodies (cNN04), which get no fallback. Body = the drawn
/// <c>Human.RaceSexId</c>, so a glamoured/guised actor is checked against what it actually renders as.
/// Memoized per (body, timeline).</para>
///
/// <para><b>Job skills.</b> Player actions (non-PvP, with an animation) grouped by job, the skill's own
/// <c>AnimationEnd</c> timeline (its VFX ride inside that timeline). Base-class skills fold into their jobs
/// (a Lancer skill lists under Dragoon; an Arcanist skill under both Summoner and Scholar). Jobs in the game's
/// own order (ClassJob.UIPriority), skills by level.</para>
/// </summary>
public sealed class PoseLibrary
{
    private readonly IDataManager _data;
    private readonly Dictionary<ushort, string> _keyById = new(2048);
    private readonly Dictionary<(int Body, ushort Id), bool> _hasMemo = new(4096);
    private readonly Dictionary<int, IReadOnlyList<LibGroup>> _posesByBody = new(8);

    /// <summary>All pose groups, unfiltered (the per-body view is <see cref="PosesFor"/>).</summary>
    public IReadOnlyList<LibGroup> Poses { get; }

    /// <summary>Job-skill groups, one per job.</summary>
    public IReadOnlyList<LibGroup> JobSkills { get; }

    /// <summary>Every hand prop (Data/props.csv), sorted by name — the "In hand" picker's list.</summary>
    public IReadOnlyList<HandProp> Props { get; }

    private readonly IPluginLog? _log;

    public PoseLibrary(IDataManager data, string dataDir, IPluginLog log)
    {
        _data = data;
        _log = log;
        Poses = Array.Empty<LibGroup>();
        JobSkills = Array.Empty<LibGroup>();
        Props = LoadProps(System.IO.Path.Combine(dataDir, "props.csv"), log);
        try
        {
            foreach (var row in data.GetExcelSheet<ActionTimeline>())
            {
                var k = row.Key.ExtractText();
                if (k.Length > 0 && row.RowId <= ushort.MaxValue) _keyById[(ushort)row.RowId] = k;
            }
            _npcProps = BuildNpcProps(data, log);   // b57: the game's own pose -> prop pairing
            Poses = PlacePending(AttachAutoProps(BuildPoses()));
            log.Information($"PoseLibrary: {Poses.Sum(g => g.Items.Count)} poses in {Poses.Count} groups, " +
                            $"{Poses.Sum(g => g.Items.Count(e => e.Prop != null))} with an auto-prop.");
        }
        catch (Exception e) { log.Error(e, "PoseLibrary: pose catalog failed to build."); }
        try
        {
            JobSkills = BuildJobSkills(data);
            log.Information($"PoseLibrary: {JobSkills.Sum(g => g.Items.Count)} job skills in {JobSkills.Count} jobs.");
        }
        catch (Exception e) { log.Error(e, "PoseLibrary: job-skill catalog failed to build."); }
    }

    // ---- curated (Marionette 0.2.0.1) -------------------------------------------------------------------

    private static readonly (ushort Id, string Name)[] HurtPoses =
    [
        (4204, "Hurt, standing"), (5673, "Hurt, standing (other side)"), (733, "Staggering"),
        (9095, "Down on one knee"), (4222, "Clutching the chest"), (4206, "Hurt, on the ground"),
        (824, "Exhausted on the ground"), (5598, "Crawling"), (4324, "Lying in pain"),
        (4208, "Lying, suffering"), (4202, "Crying on the ground"),
    ];

    // Loops = true: holds "all through the line"; false: plays "once at the start".
    private static readonly (ushort Id, string Name, bool Loops)[] TalkGestures =
    [
        (799, "Standing talk", true), (5518, "Standing talk 2", true), (5608, "Standing talk 3", true),
        (9039, "Thinking as they talk", true), (9029, "Worried talk", true), (796, "Making a speech", true),
        (763, "Talk", false), (764, "Talk 2", false), (5695, "Talk 3", false), (5696, "Talk 4", false),
        (9196, "Talk 5", false), (9232, "Talk 6", false), (4218, "One hand", false), (4219, "Both hands", false),
        (950, "Big gesture", false), (9233, "Big gesture 2", false), (951, "Pleading", false),
        (933, "Raised finger", false), (9015, "Raised finger 2", false), (4194, "Pointing", false),
        (768, "Angry", false), (4220, "Joking", false), (5627, "Nodding yes", false), (4236, "Shaking no", false),
    ];

    private static readonly (ushort Id, string Name)[] Warps =
    [
        (7740, "Fade out"), (7750, "Fade in"), (7739, "Blink out"), (7749, "Blink in"),
        (5643, "Light warp"), (5644, "Ninja vanish"), (6192, "Forced warp"), (8488, "Return"),
    ];

    // b84 (F-21): poses group on TWO axes, from a reviewed taxonomy of every pose stem:
    // the ACTIVITY (what the pose is doing: the section) and the POSITION (standing, on a chair, lying...). The Stage
    // rail groups by either one; the other axis divides the rows inside a group. Keywords match WHOLE WORDS of the stem
    // (split on '_' and digits), first match wins. Token forms: "x" = a word starting with x; "x$" = a word that IS x;
    // "a_b" = that phrase in the stem.
    private static readonly (string Group, string[] Tokens)[] Positions =
    [
        ("Lying", "lie$ lie lying sleep nap$ nap snooze lay$ bed$ float faint dead ded$ dying knockdown down_pose downpose playdead".Split(' ')),
        ("On a chair", "chair seat bench stool sofa box_sit handrail_sit katana_chair_sit throne".Split(' ')),
        ("Kneeling", "kneel knee seiza both_knees".Split(' ')),
        ("On the ground", "sit$ sit ground floor agura stroke_sit rock_sit peep_sit".Split(' ')),
        ("Crouching", "crouch squat stoop headdown".Split(' ')),
        ("Hanging", "hang_body hang_down hangdman hermes_hang_down get_on_handrail".Split(' ')),
        ("Moving", "walk run$ step stroll wander jump fly_away ride riding".Split(' ')),
    ];

    /// <summary>The order positions appear in (rail in "By position", dividers in "By activity").</summary>
    public static readonly string[] PositionOrder =
        ["Standing", "On a chair", "On the ground", "Kneeling", "Crouching", "Lying", "Hanging", "Moving"];

    private static readonly (string Group, string[] Tokens)[] Keywords =
    [
        ("Hurt & collapse", "damage pain$ painful hurt injur suffer collapse faint dying dead ded$ stagger crawl exhaust wound bleed tired sick dizzy knockdown fall blowaway explosion groggy vomit nausea shudder chest_pain hold_head downpose".Split(' ')),
        ("Reading & writing", "read$ reading book memo write writing letter scroll paper note ledger study pen$ handbills map$ document report sign$ notebook".Split(' ')),
        ("Eating & drinking", "eat drink tea$ food meal cup$ bottle sake tobacco smoke pipe glass_set hotdrink tequila juice soup mug tumbler alcohol drunk drunker bite bread cake candy cookie dumpling rice sushi taco onigiri ice_cream coffee toast".Split(' ')),
        ("Music & dance", "dance danc sing$ song harp$ bowharp perform appeal sexy flute drum lute piano morin psyllium pirouette samisen juggl".Split(' ')),
        ("Magic & casting", "magic cast spell divination astrologian arcanist verthunder conjur incant summon".Split(' ')),
        ("Guarding & stances", "guard bodyguard stance warming_up soldier sentry patrol".Split(' ')),
        ("Combat & weapons", "battle stance sword spear bow_action yumi axe dagger attack fight fighter swing shoot shield warming_up harpoon archer colosseum rogue skirmish grapple sasumata katana gun gunblade weapon mock_battle samurai soldier ninja gladiator snipe practice_swing bandit chaser flamethrower guard".Split(' ')),
        ("Cooking", "cook$ cooking chef knead bake kitchen ladle stir".Split(' ')),
        ("Crafting & tools", "working$ working maining hammer sledgehammer craft leather carpenter smith alchemist weav weaving tailor saw sew forge repair maintenance drill welding machine panel_operation sculptor shipbuilder sharpen test_tube beaker paint draw_picture lantern_drawing build".Split(' ')),
        ("Farming & gathering", "dig diggy grass water manure plow harvest mowing reaping milking sericulture farmer gather scavenge pick_up fish fishing angler chop woodchop rake feeding growth_promoter mineral".Split(' ')),
        ("Cleaning & housework", "sweep broom scrub clean wash washing wipe shine sprinkle dust_off vacuum snow_removal mat_remove".Split(' ')),
        ("Shops & service", "shop waiter sell serve deliver count$ box_count money ledger order check_item".Split(' ')),
        ("Carrying & lifting", "carry lift box brick rammer cannon push_up pull_up".Split(' ')),
        ("Prayer & ceremony", "pray worship salute ceremony ritual oath bless healing jp_bow gentleman_bow greeting_respect".Split(' ')),
        ("Greetings & farewells", "greet greeting wave byebye welcome bow$ hello".Split(' ')),
        ("Calling & addressing", "call shout announce speech lecture teach coach guide direction explain order strategy_meeting school_lesson".Split(' ')),
        ("Talking", "talk speak add_ chat gossip".Split(' ')),
        ("Listening", "listen".Split(' ')),
        ("Looking & searching", "look search watch observe peep scope glasses onlooker take_look inspect check".Split(' ')),
        ("Thinking", "think ponder wonder muse inspiration perceive question doubt confus mysterious".Split(' ')),
        ("Worry & unease", "worr trouble uneasy fidget caution anxiety nervous".Split(' ')),
        ("Fear", "fear scare cower shiver tremble panic cold$ startle frighten escape captured bind jail hand_cold".Split(' ')),
        ("Sorrow", "cry$ sad sob weep grief mourn tear regret sorry depress orz sulk sigh disappoint".Split(' ')),
        ("Anger & provoking", "angry anger rage furious threat annoy provoke come_on menace brawl catfight".Split(' ')),
        ("Joy & cheer", "laugh joy happy cheer clap smile celebrat celeb excited appreciat confetti special_joy gal_peace skillget soulget relicget zodiacget kettleget spirit".Split(' ')),
        ("Gestures & reactions", "reaction shock surprise nod yes$ no$ please thank attention agree deny point beckon hand$ give blushing shy myself oneself finger_snap scratch touch_cheeks comfort$ cling protect rescue hold_out baby".Split(' ')),
        ("Holding & showing items", "item have_ hold_ flower present show offer tomestone photo".Split(' ')),
        ("Play & games", "pinwheel park_play play_light plane_play skipping_rope ken_ken_pa ufo_catcher omikuji sumo gymnastic cardgame swim diving_pool sauna therapy simulation link_lesson".Split(' ')),
        ("Animals & mounts", "chocobo horse cat$ dog bird pet$ feed alpaca punuty mount".Split(' ')),
        ("Resting & idle", "stand idle wait wall lean rest pose base comfortable old_person cute_stand arms$ adjust equip mask gird lipstick necklace stretch yawn breath inhale exhale sniff waist rubbing_hands table_elbow sit$ sit ground floor lie$ sleep nap kneel seiza crouch squat".Split(' ')),
    ];

    // b84: the DM's corrections to the keyword pass (by bare stem). make_paper is the physical craft, not writing;
    // paper_bag_listen is someone standing and talking with a bag; rub_brush scrubs a wall with a big hand brush.
    private static readonly Dictionary<string, string> SectionFixes = new(StringComparer.Ordinal)
    {
        ["make_paper"] = "Crafting & tools",
        ["paper_bag_listen"] = "Talking",
        ["rub_brush"] = "Cleaning & housework",
    };

    /// <summary>Not yet placed: the keyword pass found nothing, so the pose's prop decides once props are attached.</summary>
    private const string Pending = "\0pending";

    // Rows never offered: low-poly/test/vfx/no-sound duplicates, mount/monster-only and race-variant debris.
    private static readonly Regex Junk = new(@"lowpoly|^test$|^test_mount$|vfx|no_se|^m\d{4}_|buddychocobo|^id\d|_practice$");

    private static bool TokenMatch(string tok, string[] words, string stem)
    {
        if (tok.Contains('_')) return ("_" + stem + "_").Contains("_" + tok + "_") || ("_" + stem).Contains("_" + tok);
        if (tok.EndsWith('$')) return words.Contains(tok[..^1]);
        return words.Any(w => w.StartsWith(tok, StringComparison.Ordinal));
    }

    /// <summary>The library group for a bare event stem ("stand_eat_bread_yum" -> "Eating &amp; drinking").</summary>
    public static string GroupOf(string stem) => SectionFixes.TryGetValue(stem, out var f) ? f : Match(Keywords, stem) ?? "More";

    /// <summary>b84: where the body is in this pose ("Standing" when nothing says otherwise).</summary>
    public static string PositionOf(string stem) => Match(Positions, stem) ?? "Standing";

    private static string? Match((string Group, string[] Tokens)[] table, string stem)
    {
        var words = Regex.Split(stem, @"[_\d]+").Where(w => w.Length > 0).ToArray();
        foreach (var (g, toks) in table)
            if (toks.Any(t => TokenMatch(t, words, stem))) return g;
        return null;
    }

    /// <summary>"event_base/event_base_stand_read_loop" -> "stand_read".</summary>
    private static string BareStem(string key)
    {
        var leaf = key[(key.IndexOf('/') + 1)..];
        var m = Suffix.Match(leaf);
        if (m.Success) leaf = leaf[..m.Index];
        return Regex.Replace(leaf, @"^event_(base_)?", "");
    }

    /// <summary>The order sections appear in: everyday and social first, then moods, then work and play.</summary>
    public static readonly string[] GroupOrder =
    [
        "Resting & idle", "Talking", "Listening", "Calling & addressing", "Greetings & farewells", "Gestures & reactions",
        "Looking & searching", "Thinking", "Worry & unease", "Joy & cheer", "Sorrow", "Fear", "Anger & provoking",
        "Hurt & collapse", "Prayer & ceremony", "Reading & writing", "Eating & drinking", "Cooking", "Crafting & tools",
        "Farming & gathering", "Cleaning & housework", "Shops & service", "Carrying & lifting", "Holding & showing items",
        "Music & dance", "Play & games", "Magic & casting", "Combat & weapons", "Guarding & stances", "Animals & mounts",
        "Moving", "Warp in & out", "More",
    ];

    // Unplaced poses, by the prop the game's NPCs hold in them (the draft's tie-break; "paper bag" is not paper).
    private static readonly Regex ReadProp = new(@"book|scroll|paper(?! bag)|letter|notepad|quill|hingan brush", RegexOptions.IgnoreCase);
    private static readonly Regex EatProp = new(@"cup|mug|bottle|glass|bread|bowl|fork|spoon|pipe|food|slice|burger|cake", RegexOptions.IgnoreCase);

    /// <summary>b84: the second pass, once props are attached: a pose no keyword placed goes by its prop, then by
    /// movement or a non-standing position (Resting &amp; idle), else More.</summary>
    private static IReadOnlyList<LibGroup> PlacePending(IReadOnlyList<LibGroup> groups)
    {
        var map = groups.ToDictionary(g => g.Name, g => g.Items.ToList());
        if (map.Remove(Pending, out var pending))
            foreach (var e in pending)
            {
                var label = e.Prop?.Label ?? "";
                var g = ReadProp.IsMatch(label) ? "Reading & writing"
                      : EatProp.IsMatch(label) ? "Eating & drinking"
                      : e.Posture == "Moving" ? "Moving"
                      : e.Posture != "Standing" ? "Resting & idle"
                      : "More";
                if (!map.TryGetValue(g, out var l)) map[g] = l = new List<LibEntry>();
                l.Add(e);
            }
        return GroupOrder.Where(map.ContainsKey)
            .Select(g => new LibGroup(g, map[g]
                .OrderBy(e => IsCurated(e.Id) ? 0 : 1)
                .ThenBy(e => IsCurated(e.Id) ? CuratedRank(e.Id) : 0)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
    }

    private static readonly Regex Suffix = new(@"_(start|loop|end|st|lp|ed)$");

    private IReadOnlyList<LibGroup> BuildPoses()
    {
        var groups = new Dictionary<string, List<LibEntry>>();
        var used = new HashSet<ushort>();
        void Add(string g, LibEntry e)
        {
            e = e with { Posture = PositionOf(BareStem(e.Key)) };
            if (!groups.TryGetValue(g, out var l)) groups[g] = l = new List<LibEntry>();
            l.Add(e);
            used.Add(e.Id);
            if (e.HoldId != 0) used.Add(e.HoldId);
        }

        foreach (var (id, name) in HurtPoses)
            if (_keyById.TryGetValue(id, out var k)) Add("Hurt & collapse", new(name, PosePlay.Hold, id, 0, k));
        foreach (var (id, name, loops) in TalkGestures)
            if (_keyById.TryGetValue(id, out var k))
                Add("Talking", new(name, loops ? PosePlay.Hold : PosePlay.Once, id, 0, k,
                    loops ? "Holds all through the line." : "Plays once, at the start of a line."));
        foreach (var (id, name) in Warps)
            if (_keyById.TryGetValue(id, out var k)) Add("Warp in & out", new(name, PosePlay.Once, id, 0, k,
                "An entrance/exit animation; move or spawn the puppet around it."));

        // Uncurated event poses. Pair _start with its _loop (intro -> hold); a lone _loop holds; _end rows are the
        // release half of a pair and are not offered on their own.
        var byStem = new Dictionary<string, (ushort Start, ushort Loop, ushort Plain, bool Base)>();
        foreach (var (id, key) in _keyById)
        {
            var slash = key.IndexOf('/');
            if (slash < 0) continue;
            var lane = key[..slash];
            if (lane is not ("event" or "event_base")) continue;
            var leaf = key[(slash + 1)..];
            var m = Suffix.Match(leaf);
            var stem = m.Success ? leaf[..m.Index] : leaf;
            byStem.TryGetValue(stem, out var s);
            s.Base |= lane == "event_base";
            switch (m.Success ? m.Groups[1].Value : "")
            {
                case "start" or "st": s.Start = s.Start == 0 ? id : s.Start; break;
                case "loop" or "lp": s.Loop = s.Loop == 0 ? id : s.Loop; break;
                case "end" or "ed": break;
                default: s.Plain = s.Plain == 0 ? id : Math.Min(s.Plain, id); break;
            }
            byStem[stem] = s;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups.Values) foreach (var e in g) names.Add(e.Name);
        foreach (var (stem, s) in byStem.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            LibEntry e;
            var name = Pretty(stem);
            if (s.Start != 0 && s.Loop != 0) e = new(name, PosePlay.IntroHold, s.Start, s.Loop, _keyById[s.Loop]);
            else if (s.Loop != 0) e = new(name, PosePlay.Hold, s.Loop, 0, _keyById[s.Loop]);
            else if (s.Plain != 0) e = new(name, s.Base ? PosePlay.Hold : PosePlay.Once, s.Plain, 0, _keyById[s.Plain]);
            else if (s.Start != 0) e = new(name, PosePlay.Once, s.Start, 0, _keyById[s.Start]);
            else continue;
            if (used.Contains(e.Id)) continue;
            var unique = name;
            for (var n = 2; !names.Add(unique); n++) unique = $"{name} ({n})";
            if (unique != name) e = e with { Name = unique };
            var bare = Regex.Replace(stem, @"^event_(base_)?", "");
            if (Junk.IsMatch(bare)) continue;
            Add(SectionFixes.TryGetValue(bare, out var fix) ? fix : Match(Keywords, bare) ?? Pending, e);
        }

        // Sorted and the pending ones placed in PlacePending, after AttachAutoProps.
        return groups.Select(kv => new LibGroup(kv.Key, kv.Value)).ToList();
    }

    private static bool IsCurated(ushort id) => CuratedRank(id) < int.MaxValue;
    private static int CuratedRank(ushort id)
    {
        var i = Array.FindIndex(HurtPoses, p => p.Id == id); if (i >= 0) return i;
        i = Array.FindIndex(TalkGestures, p => p.Id == id); if (i >= 0) return 100 + i;
        i = Array.FindIndex(Warps, p => p.Id == id); if (i >= 0) return 200 + i;
        return int.MaxValue;
    }

    /// <summary>"event_base_stand_listen" -> "Stand listen"; "event_base_idle2" -> "Idle 2".</summary>
    private static string Pretty(string stem)
    {
        var s = Regex.Replace(stem, @"^event_(base_)?", "");
        s = Regex.Replace(s, @"(?<=[a-z])(?=\d)", " ").Replace('_', ' ').Trim();
        return s.Length == 0 ? stem : MobRow.Cap(s);
    }

    // ---- per-body gate ----------------------------------------------------------------------------------

    /// <summary>b28: how long a timeline runs, in seconds, from its .tmb header (TMDH frame count at 30 fps); 0 if
    /// unreadable. Used to freeze a one-shot on its last frame ("Hold the ending").</summary>
    public float ClipSeconds(LibEntry e) => ClipSeconds(e.Id);

    /// <summary>b34: the same, by timeline id (a peer's held ending arrives as an id).</summary>
    public float ClipSeconds(ushort id)
    {
        if (_clipSeconds.TryGetValue(id, out var cached)) return cached;
        if (!_keyById.TryGetValue(id, out var key)) return 0f;
        var secs = 0f;
        try
        {
            var f = _data.GetFile($"chara/action/{key}.tmb");
            var d = f?.Data;
            // TMLB header (12 bytes), then TMDH: magic(4) size(4) id(2) unk(2) duration(2, frames) unk(2).
            if (d is { Length: >= 0x1C } && d[0x0C] == (byte)'T' && d[0x0D] == (byte)'M' && d[0x0E] == (byte)'D' && d[0x0F] == (byte)'H')
                secs = BitConverter.ToUInt16(d, 0x18) / 30f;
        }
        catch { /* unreadable: caller falls back to plain once */ }
        _clipSeconds[id] = secs;
        return secs;
    }
    private readonly Dictionary<ushort, float> _clipSeconds = new();

    /// <summary>The subject's drawn human body (<c>Human.RaceSexId</c>, e.g. 101, 1801), or 0 when it isn't
    /// drawn as a human (then no per-body filtering is applied).</summary>
    public static unsafe int BodyOf(ICharacter? chara)
    {
        if (chara == null || chara.Address == nint.Zero) return 0;
        var ch = (NativeCharacter*)chara.Address;
        var draw = (CharacterBase*)ch->GameObject.DrawObject;
        if (draw == null || draw->GetModelType() != CharacterBase.ModelType.Human) return 0;
        return ((Human*)draw)->RaceSexId;
    }

    /// <summary>True when timeline <paramref name="id"/> has an animation for this body (Marionette's check).</summary>
    public bool HasAnimation(int body, ushort id)
    {
        if (body <= 0 || !_keyById.TryGetValue(id, out var key)) return true;
        if (_hasMemo.TryGetValue((body, id), out var ok)) return ok;
        // b31: the body's OWN file only. Proven in game (adjust cap, ground talk, ground rest on Midlander ♀ / Au Ra ♀):
        // the game does not fall back to another body for these bt_common event paps. UniversalPoses lifts that.
        ok = _data.FileExists($"chara/human/c{body:D4}/animation/a0001/bt_common/{key}.pap");
        _hasMemo[(body, id)] = ok;
        return ok;
    }

    /// <summary>b30: the body followed by its fallback bodies, depth first, read from each skeleton's .sklb header
    /// (u32 own id at 0x14, then up to four u32 parent ids at 0x18, 0xFFFFFFFF = none). Memoized.</summary>
    public IReadOnlyList<int> BodyChain(int body)
    {
        if (_chains.TryGetValue(body, out var hit)) return hit;
        var chain = new List<int>();
        void Walk(int b)
        {
            if (b <= 0 || chain.Contains(b) || chain.Count > 8) return;
            chain.Add(b);
            try
            {
                var d = _data.GetFile($"chara/human/c{b:D4}/skeleton/base/b0001/skl_c{b:D4}b0001.sklb")?.Data;
                if (d is not { Length: >= 0x28 } || BitConverter.ToUInt32(d, 0x14) != (uint)b) return;
                for (var o = 0x18; o < 0x28; o += 4)
                {
                    var parent = BitConverter.ToUInt32(d, o);
                    if (parent != uint.MaxValue) Walk((int)parent);
                }
            }
            catch { /* unreadable skeleton: own body only */ }
        }
        Walk(body);
        _chains[body] = chain;
        return chain;
    }
    private readonly Dictionary<int, IReadOnlyList<int>> _chains = new();

    /// <summary>Pose groups trimmed to what this body can play (empty groups dropped). Memoized per body.</summary>
    /// <summary>b31: true while UniversalPoses ports missing animations, so every body is offered every pose.</summary>
    public bool Universal
    {
        get => _universal;
        set { _universal = value; _posesByBody.Clear(); }
    }
    private bool _universal;

    /// <summary>The live porter (null until Plugin wires it), for the "plays natively on" info.</summary>
    public UniversalPoses? Porter { get; set; }

    /// <summary>b33: every event / event_base ActionTimeline key (what UniversalPoses ports).</summary>
    public IReadOnlyList<string> EventKeys => _eventKeys ??= _keyById.Values
        .Where(k => k.StartsWith("event/", StringComparison.Ordinal) || k.StartsWith("event_base/", StringComparison.Ordinal))
        .Distinct().ToList();
    private List<string>? _eventKeys;

    private static readonly int[] AdultBodies =
        [101, 201, 301, 401, 501, 601, 701, 801, 901, 1001, 1101, 1201, 1301, 1401, 1501, 1601, 1701, 1801];

#if HDM_LAB
    /// <summary>b82 (F-22, Lab): a body's look-at limits from chara/human/cRRRR/skeleton/base/b0001/skl_cRRRRb0001.skp
    /// (the skeleton parameter file). Four joint records from 0x25, 56 bytes each: f32 rangeA max/min, rangeB max/min,
    /// 3 x 0, 30 deg, offset A, offset B, 0, i32 1, f32 weight, i32 index. Degrees out; null if unreadable.</summary>
    public (float AMax, float AMin, float BMax, float Weight, float Offset)[]? LookAtLimits(int body)
    {
        try
        {
            var d = _data.GetFile($"chara/human/c{body:D4}/skeleton/base/b0001/skl_c{body:D4}b0001.skp")?.Data;
            if (d == null || d.Length < 0x25 + 4 * 56 || d[0] != 'p' || d[1] != 'l' || d[2] != 'k' || d[3] != 's') return null;
            var n = Math.Min((int)d[0x20], 8);
            var r = new (float, float, float, float, float)[n];
            const float Deg = 180f / MathF.PI;
            for (var i = 0; i < n; i++)
            {
                var o = 0x25 + i * 56;
                float F(int k) => BitConverter.ToSingle(d, o + 4 * k);
                r[i] = (F(0) * Deg, F(1) * Deg, F(2) * Deg, F(12), F(8) != 0 ? F(8) : F(9));
            }
            return r;
        }
        catch { return null; }
    }
#endif

    /// <summary>b73: the prop is an animated model (its weapon set ships its own animation file, e.g. a book that opens).</summary>
    public bool PropAnimates(HandProp p)
    {
        if (_propAnim.TryGetValue(p.Set, out var a)) return a;
        try { a = _data.FileExists($"chara/weapon/w{p.Set:D4}/animation/a0001/wp_common/resident/weapon.pap"); } catch { a = false; }
        return _propAnim[p.Set] = a;
    }
    private readonly Dictionary<ushort, bool> _propAnim = new();

    /// <summary>b42: does this timeline's animation spawn a visual effect of its own (a C012 node pointing at an .avfx
    /// inside the pap)? Such effects outlive an interrupted clip (touch ele shock's lightning stayed until a map change),
    /// so AnimationService redraws the actor when it releases one. Read once per id from the first body that ships it.</summary>
    public bool HasEffect(ushort id)
    {
        if (_hasEffect.TryGetValue(id, out var hit)) return hit;
        var yes = false;
        if (_keyById.TryGetValue(id, out var key))
            foreach (var b in AdultBodies)
            {
                var d = _data.GetFile($"chara/human/c{b:D4}/animation/a0001/bt_common/{key}.pap")?.Data;
                if (d == null) continue;
                yes = Contains(d, "C012"u8) && Contains(d, ".avfx"u8);
                break;
            }
        _hasEffect[id] = yes;
        return yes;
    }
    private readonly Dictionary<ushort, bool> _hasEffect = new();
    private static bool Contains(byte[] hay, ReadOnlySpan<byte> needle) => hay.AsSpan().IndexOf(needle) >= 0;

    public IReadOnlyList<LibGroup> PosesFor(int body)
    {
        if (body <= 0) return Poses;
        if (_universal && Porter is { Active: true } porter)
        {
            // b42: this body's own poses plus those another body can lend it (b61: swapped between identical skeletons, refitted otherwise).
            if (_posesByBody.TryGetValue(-body, out var all)) return all;
            bool Ok(ushort id) => !_keyById.TryGetValue(id, out var k) || HasAnimation(body, id) || porter.DonorFor(body, k) > 0;
            var u = Poses.Select(g => new LibGroup(g.Name, g.Items.Where(e => Ok(e.Id) && (e.HoldId == 0 || Ok(e.HoldId))).ToList()))
                         .Where(g => g.Items.Count > 0).ToList();
            _posesByBody[-body] = u;
            return u;
        }
        if (_posesByBody.TryGetValue(body, out var hit)) return hit;
        var result = Poses
            .Select(g => new LibGroup(g.Name, g.Items.Where(e => HasAnimation(body, e.Id) && (e.HoldId == 0 || HasAnimation(body, e.HoldId))).ToList()))
            .Where(g => g.Items.Count > 0).ToList();
        _posesByBody[body] = result;
        return result;
    }

    private readonly Dictionary<IReadOnlyList<LibGroup>, IReadOnlyList<LibGroup>> _byPosition = new(ReferenceEqualityComparer.Instance);

    /// <summary>b84: the same poses grouped by POSITION (Standing, On a chair, Lying...), each group in section order,
    /// so the rows inside still fall under their activity dividers. Keyed on the per-body list it regroups.</summary>
    public IReadOnlyList<LibGroup> PositionsFor(int body)
    {
        var src = PosesFor(body);
        if (_byPosition.TryGetValue(src, out var hit)) return hit;
        var r = PositionOrder
            .Select(p => new LibGroup(p, src.SelectMany(g => g.Items.Where(e => e.Posture == p)).ToList()))
            .Where(g => g.Items.Count > 0).ToList();
        _byPosition[src] = r;
        return r;
    }

    /// <summary>b84: the activity section an entry is listed under (for the dividers in "By position").</summary>
    public string SectionOf(LibEntry e)
    {
        if (_sectionById.Count == 0)
            foreach (var g in Poses) foreach (var x in g.Items) _sectionById[x.Id] = g.Name;
        return _sectionById.TryGetValue(e.Id, out var s) ? s : "More";
    }
    private readonly Dictionary<ushort, string> _sectionById = new();

    // ---- job skills --------------------------------------------------------------------------------------

    private static IReadOnlyList<LibGroup> BuildJobSkills(IDataManager data)
    {
        var jobs = data.GetExcelSheet<ClassJob>();
        // class -> its jobs (a job's ClassJobParent is its base class; a class is its own parent).
        var children = new Dictionary<uint, List<uint>>();
        foreach (var j in jobs)
        {
            var parent = j.ClassJobParent.RowId;
            if (j.RowId == 0 || parent == 0 || parent == j.RowId) continue;
            if (!children.TryGetValue(parent, out var l)) children[parent] = l = new List<uint>();
            l.Add(j.RowId);
        }

        var byJob = new Dictionary<uint, Dictionary<string, (byte Level, LibEntry Entry)>>();
        foreach (var a in data.GetExcelSheet<Lumina.Excel.Sheets.Action>())
        {
            if (!a.IsPlayerAction || a.IsPvP || a.AnimationEnd.RowId == 0 || a.AnimationEnd.RowId > ushort.MaxValue) continue;
            var name = a.Name.ExtractText().Trim();
            var cj = a.ClassJob.RowId;
            if (name.Length == 0 || cj == 0) continue;
            var key = a.AnimationEnd.ValueNullable?.Key.ExtractText() ?? "";
            var entry = new LibEntry(name, PosePlay.Once, (ushort)a.AnimationEnd.RowId, 0, key, $"Level {a.ClassJobLevel}", a.Icon);
            foreach (var job in children.TryGetValue(cj, out var kids) ? kids : [cj])
            {
                if (!byJob.TryGetValue(job, out var d)) byJob[job] = d = new Dictionary<string, (byte, LibEntry)>(StringComparer.OrdinalIgnoreCase);
                d.TryAdd(name, (a.ClassJobLevel, entry));
            }
        }

        return byJob
            .Select(kv => (Job: jobs.GetRowOrDefault(kv.Key), Skills: kv.Value.Values))
            .Where(x => x.Job is not null)
            .OrderBy(x => x.Job!.Value.UIPriority).ThenBy(x => x.Job!.Value.RowId)
            .Select(x => new LibGroup(
                $"{MobRow.Cap(x.Job!.Value.Name.ExtractText())} ({x.Job!.Value.Abbreviation.ExtractText()})",
                x.Skills.OrderBy(s => s.Level).ThenBy(s => s.Entry.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(s => s.Entry).ToList(), x.Job!.Value.RowId))
            .ToList();
    }

    // ---- hand props ---------------------------------------------------------------------------------------

    private readonly Dictionary<string, HandProp> _propByName = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<HandProp> LoadProps(string path, IPluginLog log)
    {
        var list = new List<HandProp>(800);
        try
        {
            foreach (var line in System.IO.File.ReadLines(path))
            {
                if (line.Length == 0 || line[0] == '#' || line.StartsWith("Name,", StringComparison.Ordinal)) continue;
                // Name may be quoted and contain commas; the last three fields are numeric.
                var c3 = line.LastIndexOf(','); var c2 = line.LastIndexOf(',', c3 - 1); var c1 = line.LastIndexOf(',', c2 - 1);
                if (c1 <= 0) continue;
                if (!ushort.TryParse(line.AsSpan(c1 + 1, c2 - c1 - 1), out var s) ||
                    !ushort.TryParse(line.AsSpan(c2 + 1, c3 - c2 - 1), out var b) ||
                    !ushort.TryParse(line.AsSpan(c3 + 1), out var v)) continue;
                var name = line[..c1].Trim();
                if (name.Length > 1 && name[0] == '"') name = name[1..^1].Replace("\"\"", "\"");
                var p = new HandProp(name, s, b, v);
                list.Add(p);
                _propByName.TryAdd(name, p);
            }
            // b77: book models the game ships but props.csv doesn't list (w9002 b5..b8, no NPC uses them): offered in the In
            // hand picker so the DM can see whether one is an open book made for the book poses' attach point.
            foreach (var bb in new ushort[] { 5, 6, 7, 8 })
            {
                var name = $"Book w9002 b{bb}";
                if (list.Any(x => x.Set == 9002 && x.Base == bb) || !_data.FileExists($"chara/weapon/w9002/obj/body/b{bb:D4}/model/w9002b{bb:D4}.mdl")) continue;
                var p = new HandProp(name, 9002, bb, 1);
                list.Add(p);
                _propByName.TryAdd(name, p);
            }
            log.Information($"PoseLibrary: {list.Count} hand props from {path}");
        }
        catch (Exception e) { log.Warning($"PoseLibrary: no hand props ({e.Message})."); }
        return list;
    }

    // Auto-props (b27, combed against all 1,084 event keys). First an exact-stem override (stem = the key leaf without
    // event_/event_base_ and _start/_loop), then word rules: a WORD of the stem -> a named prop, first rule wins, so
    // specific drinks precede the generic "drink". Whole words only: "teach" never gets a tea cup. "" = keep the hand
    // empty (a carry pose's load is two-handed and would sit wrong in one hand).
    private static readonly Dictionary<string, string> PropOverrides = new(StringComparer.Ordinal)
    {
        // b29, from the game's own pairing (what the world NPCs standing in these poses actually hold, from their sheets):
        //   stand_read: book w9002 b1 v1 in the OFF hand (69 NPCs; 23 main) - the main-hand book was why it sat backwards.
        //   stand_with_book, chair_read: the same book, main hand. arcanist_reading: an Arcanist book weapon, main hand.
        //   stand_read2 has no NPC or quest using it; it takes stand_read's pairing.
        ["stand_read"] = "Thick Book 1|off", ["stand_read2"] = "Thick Book 1|off",
        // b78: its two NPCs hold the thick book (two variants, so the tally's noise floor drops it); "book" gave Open Book.
        ["magic_take_book"] = "Thick Book 1",
        ["stand_with_book"] = "Thick Book 1", ["chair_read"] = "Thick Book 1",
        ["arcanist_reading"] = "w1709 b1 v1=Arcanist grimoire",
        ["look_front_glasses"] = "Opera Glasses", ["look_up_glasses"] = "Opera Glasses",
        ["look_front_scope"] = "Spyglass", ["look_up_scope"] = "Spyglass", ["look_down_scope"] = "Spyglass",
        ["stand_memo_brush"] = "Hingan Brush", ["stand_memo_up_brush"] = "Hingan Brush",
        ["seiza_memo_brush"] = "Hingan Brush", ["talk_memo_brush"] = "Hingan Brush",
        ["chair_drink_hotcoffee"] = "Coffee Cup",
        ["chair_tropical_juice"] = "Glass w/ Orange Liquid and Straw", ["stand_tropical_juice"] = "Glass w/ Orange Liquid and Straw",
        ["sit_drink_tequila"] = "Corked Alcohol Bottle", ["stand_talk_tequila"] = "Corked Alcohol Bottle",
        ["sit_drink_soup"] = "Bowl of Soup (Orange)", ["eat_rice"] = "Bowl of Rice", ["eat_sushi"] = "Salmon Sushi",
        ["eat_riceball"] = "Onigiri", ["seiza_eat_riceball"] = "Onigiri", ["eat_cake"] = "Cake Slice",
        ["eat_ice_cream"] = "Multi Scoop Ice Cream Cone", ["sell_ice_cream"] = "Multi Scoop Ice Cream Cone",
        ["eat_cookie"] = "Jack Cookie", ["bt_cookie_gaia"] = "Jack Cookie", ["bt_cookie_ryne"] = "Jack Cookie",
        ["eat_dumpling"] = "Half a Dumpling", ["eat_scoop"] = "Spoon", ["chair_cutlery"] = "Fork",
        ["cooking_spoon"] = "Large Wooden Spoon", ["bow_repair"] = "",
        ["old_person_stick"] = "Count Edmont's Walking Stick", ["stick_idle"] = "Count Edmont's Walking Stick",
        ["spray_paint"] = "Spraypaint", ["baby_hold"] = "Baby", ["leaf_fan"] = "Palm Leaf",
        ["paper_bag_listen"] = "Paper bag", ["handbills_call"] = "Paper", ["handbills_look"] = "Paper",
        ["hold_gun"] = "Handgun", ["gun_shoot"] = "Handgun", ["draw_picture"] = "Paint Brush", ["draw_picture2"] = "Paint Brush",
        ["lute_tuning"] = "Lute", ["morin_khuur"] = "Morin Khuur Fiddle",
        ["play_flute"] = "Flute", ["play_vertical_flute"] = "Flute",
        ["test_tube"] = "Test Tube", ["test_tube2"] = "Test Tube", ["beaker"] = "Test Tube",
        ["pinwheel"] = "Paper Pinwheel",
        ["bt_lipstick_gaia"] = "Lipstick", ["bt_lipstick_ryne"] = "Lipstick",
        ["bt_necklace_gaia"] = "Necklace", ["bt_necklace_ryne"] = "Necklace",
        ["guard_sasumata"] = "Pole", ["sasumata_action"] = "Pole", ["dagger_touch"] = "Knife",
        ["chair_cardgame"] = "Card Spread", ["cardgame"] = "Card Spread",
    };

    // b74: DM-observed fixes that beat even the NPCs' pairing (the NPC data is right about the model but the result looks
    // wrong in HDM). Same spec format as PropOverrides.
    private static readonly Dictionary<string, string> PropFixes = new(StringComparer.Ordinal)
    {
        // The NPC's fish (w9091) is an animated model that shows nothing when HDM puts it in the hand; a plain fish model.
        ["fish_call"] = "Large Fish",
        // (b78: the book poses' open-book stand-ins are gone; the pose's own timeline commands decide, see PropFromTimeline.)
        // b75: the game's own animated chef prop (Cooking Items w9017 b2, with a cbfw_base_chef clip); the NPC tally kept
        // a lone spoon, the commonest single item, and the off hand shook air.
        ["chef"] = "Cooking Items",
        // No NPC stands in it; the word rule gave a lantern to the hand that paints. A brush, and the paper lantern in the other.
        ["lantern_drawing"] = "Hingan Brush + Unlit Paper Lantern",
    };

    private static readonly (string[] Words, string Prop)[] AutoPropRules =
    [
        (["carry", "noitem"], ""),
        (["tomestone"], "Tomestone Phone"),
        (["tea"], "Tea Cup"), (["sake"], "Sake Cup"), (["wine"], "Wine Cup"),
        (["beer", "ale", "tankard", "beerhall"], "Tankard of Ale"),
        (["mug"], "Brass Mug"), (["tumbler"], "Glass with Caramel Drink"),
        (["drink", "hotdrink", "drunk", "tumbler", "cup"], "Cup"),
        (["tobacco", "smoke", "smoking", "pipe"], "White Smoking Pipe"),
        (["letter", "note"], "Letter or note"), (["scroll"], "Hingan Scroll"),
        (["book", "read", "reading", "study", "tome"], "Open Book"),
        (["write", "writing", "memo", "quill", "pen"], "Feather Quill"),
        (["sweep", "broom"], "Broom"),
        (["fan"], "Japanese Fan"), (["umbrella"], "Red Japanese Umbrella"), (["lantern"], "Lantern"),
        (["flower", "bouquet"], "Bouquet of Flowers"), (["basket"], "Basket"), (["bottle"], "Wine Bottle"),
        (["bread"], "Bread Bun"), (["tacos", "taco"], "Taco"),
        (["harp", "bowharp"], "Harp"),
        // tools: a pose whose motion clearly works a tool shouldn't do it empty-handed (bike maintenance)
        (["maintenance", "maintain", "repair", "fix", "mechanic", "wrench", "spanner"], "Wrench"),
        (["sledgehammer"], "Big Hammer"), (["hammer", "hammering", "smith", "anvil"], "Hammer"),
        (["paint", "painting"], "Paint Brush"), (["rake"], "Rake"), (["pitchfork"], "Pitchfork"),
        (["ladle", "stir", "cook", "cooking"], "Cooking Ladle"), (["oar", "rowing"], "Oar"),
        (["wipe", "scrub"], "Rag"), (["snow", "scoop", "diggy", "dig", "shovel"], "Shovel"),
        (["reaping", "mowing", "sickle"], "Sickle"), (["grass"], "Sickle"),
        (["axe", "woodchop"], "Axe"), (["katana"], "Katana"), (["harpoon"], "Spearfishing Gig"),
        (["brush"], "Hair Brush"), (["waiter"], "Tray with Glasses"),
    ];

    /// <summary>b26: a pose meant to be performed seated ON something (chair, bench, stool, sofa…), as opposed to
    /// on the ground. Used to snap the DM into a chair with a native /sit first.</summary>
    public static bool IsChairPose(LibEntry e)
    {
        var leaf = e.Key[(e.Key.IndexOf('/') + 1)..];
        var words = Regex.Split(leaf, @"[_\d]+");
        return words.Any(w => w is "chair" or "seat" or "bench" or "stool" or "sofa" or "couch" or "throne")
               && !words.Any(w => w is "ground" or "floor" or "agura");
    }

    // "Name" | "Name|off" | "wSET bBASE vVAR=Label" (a model not in props.csv) | either with "|off". "" = empty hand.
    private static readonly Regex ModelSpec = new(@"^w(\d+) b(\d+) v(\d+)=(.+)$");
    private HandProp? ParseOverride(string spec)
    {
        if (spec.Length == 0) return null;
        // b75: "Main + Off" = one prop per hand.
        var plus = spec.IndexOf(" + ", StringComparison.Ordinal);
        if (plus > 0 && ParseOverride(spec[..plus]) is { } a && ParseOverride(spec[(plus + 3)..].Replace("|off", "") + "|off") is { } b)
            return a with { OffHand = false, Second = b };
        var off = spec.EndsWith("|off", StringComparison.Ordinal);
        if (off) spec = spec[..^4];
        var m = ModelSpec.Match(spec);
        var p = m.Success
            ? new HandProp(m.Groups[4].Value, ushort.Parse(m.Groups[1].Value), ushort.Parse(m.Groups[2].Value), ushort.Parse(m.Groups[3].Value))
            : _propByName.GetValueOrDefault(spec);
        return p == null ? null : off ? p with { OffHand = true } : p;
    }

    // b78 (DM: "the game knows and uses them flawlessly, so there must be a lever"). A pose's PAP carries its own timeline,
    // and in it the game's commands for the held object (entry layouts from VFXEditor's TMB format, read only):
    //   C031 "Summon Animation" {id i16, time i16, duration i32, unk i32, WeaponTimeline u16, target u16 (0 main, 1 off)}:
    //        plays a WeaponTimeline animation on the prop (magic_stand_read plays weapon/event_base/event_base_stand_read,
    //        the clip that opens the book).
    //   C014 "Weapon Position" {id, time, enabled i32, unk i32, position i32 (4 = n_throw), control i32 (0 main, 1 off)}:
    //        moves the prop to another attach point.
    // Both name the HAND the prop must be in. A C031 also names the model it was made for: the prop of the pose whose
    // weapon animation it borrows. With the right model in the right hand, the game runs both commands itself.
    private readonly Dictionary<string, (HandProp Model, bool OffHand)?> _timelineProp = new(StringComparer.Ordinal);
    private static readonly int[] PapBodies = [101, 201, 301, 401, 501, 601, 701, 801, 901, 1001, 1101, 1201, 1301, 1401, 1501, 1601, 1701, 1801];

    private (HandProp Model, bool OffHand)? PropFromTimeline(string key, Func<string, HandProp?> propOf)
    {
        if (_timelineProp.TryGetValue(key, out var hit)) return hit;
        (HandProp, bool)? result = null;
        try
        {
            byte[]? d = null;
            foreach (var b in PapBodies)
                if ((d = _data.GetFile($"chara/human/c{b:D4}/animation/a0001/bt_common/{key}.pap")?.Data) != null) break;
            if (d != null && d.Length > 26)
            {
                int? hand = null; string? borrowed = null;
                var wts = _data.GetExcelSheet<Lumina.Excel.Sheets.WeaponTimeline>();
                for (var o = BitConverter.ToInt32(d, 22); o + 24 <= d.Length; o++)
                {
                    if (d[o] != 'C' || d[o + 1] != '0') continue;
                    var magic = System.Text.Encoding.ASCII.GetString(d, o, 4);
                    var size = BitConverter.ToInt32(d, o + 4);
                    if (magic == "C031" && size == 0x18)
                    {
                        var wt = BitConverter.ToUInt16(d, o + 20);
                        var tg = BitConverter.ToUInt16(d, o + 22);
                        if (tg <= 1) hand = tg;
                        var file = wts.GetRowOrDefault(wt)?.File.ExtractText() ?? "";
                        if (file.StartsWith("weapon/", StringComparison.Ordinal)) borrowed = file["weapon/".Length..];
                    }
                    else if (magic == "C014" && size == 0x1C)
                    {
                        var ctl = BitConverter.ToInt32(d, o + 24);
                        if (ctl is 0 or 1 && BitConverter.ToInt32(d, o + 12) != 0) hand ??= ctl;
                    }
                }
                if (hand is { } h)
                {
                    var model = borrowed != null && borrowed != key ? propOf(borrowed) : null;
                    model ??= propOf(key);
                    if (model != null) result = (model with { Second = null }, h == 1);
                }
            }
        }
        catch (Exception e) { _log?.Debug($"PoseLibrary: timeline commands of {key} unreadable ({e.Message})"); }
        _timelineProp[key] = result;
        return result;
    }

    /// <summary>The prop stem of a timeline key: the leaf without event_/event_base_ and _start/_loop.</summary>
    private static string StemOf(string key)
    {
        var leaf = key[(key.IndexOf('/') + 1)..];
        var m = Suffix.Match(leaf);
        return Regex.Replace(m.Success ? leaf[..m.Index] : leaf, @"^event_(base_)?", "");
    }

    // ---- b57: the game's own pose -> prop pairing -----------------------------------------------------------
    // DM: "always do things that do not require manual maintenance and use the game's own stuff". Every world NPC row
    // (ENpcBase) names the pose it stands in (EventHandler, an ActionTimeline id) and what it holds (ModelMainHand /
    // ModelOffHand, falling back to its NpcEquip row for an empty slot). Tallied per pose stem at load, the most common
    // held PROP model (the 9000-range w90xx sets; weapons on armed guards are ignored) is the pose's prop, in whichever
    // hand holds it more often (main on a tie). It stays right after every patch with nothing to ship. The hand-made
    // PropOverrides and word rules now only cover poses no NPC stands in.
    private Dictionary<string, HandProp> _npcProps = new(StringComparer.Ordinal);

    private Dictionary<string, HandProp> BuildNpcProps(IDataManager data, IPluginLog log)
    {
        var result = new Dictionary<string, HandProp>(StringComparer.Ordinal);
        try
        {
            var nameByModel = new Dictionary<(ushort, ushort, ushort), string>();
            foreach (var p in Props) nameByModel.TryAdd((p.Set, p.Base, p.Variant), p.Name);

            // stem -> (npc count, what each NPC holds as a PAIR (main, off), each a prop model or none). b69: tallied as pairs,
            // so a pose whose NPCs hold a quill AND a notepad gets both (it used to keep only the commoner of the two).
            var tally = new Dictionary<string, (int Npcs, Dictionary<((ushort, ushort, ushort)? Main, (ushort, ushort, ushort)? Off), int> Pairs)>(StringComparer.Ordinal);
            var rows = 0;
            foreach (var row in data.GetExcelSheet<ENpcBase>())
            {
                var tid = (uint)row.EventHandler;
                if (tid == 0 || tid > ushort.MaxValue || !_keyById.TryGetValue((ushort)tid, out var key)) continue;
                ulong main = row.ModelMainHand, off = row.ModelOffHand;
                if ((main == 0 || off == 0) && row.NpcEquip.RowId != 0 && row.NpcEquip.ValueNullable is { } eq)
                {
                    if (main == 0) main = eq.ModelMainHand;
                    if (off == 0) off = eq.ModelOffHand;
                }
                var stem = StemOf(key);
                if (!tally.TryGetValue(stem, out var t)) t = (0, new());
                t.Npcs++;
                var pair = (Prop(main), Prop(off));
                if (pair.Item1 != null || pair.Item2 != null) t.Pairs[pair] = t.Pairs.GetValueOrDefault(pair) + 1;
                tally[stem] = t;
                rows++;
            }

            var pairs = 0;
            foreach (var (stem, t) in tally)
            {
                if (t.Pairs.Count == 0) continue;
                var best = t.Pairs.OrderByDescending(kv => kv.Value).First();
                var holders = best.Value;
                // Noise floor: at least 2 NPCs and a fifth of the pose's NPCs hold it (a lone pose NPC counts).
                if (t.Npcs > 1 && (holders < 2 || holders * 5 < t.Npcs)) continue;
                HandProp Make((ushort, ushort, ushort) m, bool offHand)
                    => new(nameByModel.GetValueOrDefault(m) ?? $"w{m.Item1} b{m.Item2} v{m.Item3}", m.Item1, m.Item2, m.Item3, OffHand: offHand);
                var (bm, bo) = best.Key;
                result[stem] = bm is { } mm && bo is { } oo ? Make(mm, false) with { Second = Make(oo, true) }
                             : bm is { } m1 ? Make(m1, false)
                             : Make(bo!.Value, true);
                if (bm != null && bo != null) pairs++;
            }
            log.Information($"PoseLibrary: {pairs} poses hold a prop in each hand.");
            log.Information($"PoseLibrary: {result.Count} pose props from {rows} world NPCs ({tally.Count} poses NPCs stand in).");
            foreach (var check in new[] { "stand_read", "stand_with_book", "chair_read", "chair_read_eat" })
                if (tally.TryGetValue(check, out var ct))
                    log.Information($"PoseLibrary: check {check}: {ct.Npcs} NPCs; " +
                                    string.Join(", ", ct.Pairs.OrderByDescending(kv => kv.Value).Take(3)
                                        .Select(kv => $"main {kv.Key.Main?.ToString() ?? "-"} off {kv.Key.Off?.ToString() ?? "-"} x{kv.Value}")));
        }
        catch (Exception e) { log.Warning($"PoseLibrary: NPC pose props unavailable ({e.Message}); using the word rules."); }
        return result;

        static (ushort, ushort, ushort)? Prop(ulong v)
        {
            var set = (ushort)(v & 0xFFFF);
            if (set < 9000 || set == 0xFFFF) return null;   // empty, sentinel, or a real weapon (props are the w90xx sets)
            return (set, (ushort)((v >> 16) & 0xFFFF), (ushort)((v >> 32) & 0xFFFF));
        }
    }

    private IReadOnlyList<LibGroup> AttachAutoProps(IReadOnlyList<LibGroup> groups)
    {
        if (_propByName.Count == 0 && _npcProps.Count == 0) return groups;
        var differ = new HashSet<string>(StringComparer.Ordinal);
        HandProp? For(string key)
        {
            var stem = StemOf(key);
            if (PropFixes.TryGetValue(stem, out var fix)) return ParseOverride(fix);
            if (_npcProps.TryGetValue(stem, out var npc))
            {
                if (PropOverrides.TryGetValue(stem, out var hand) && ParseOverride(hand) is { } h
                    && (h.Set, h.Base, h.Variant, h.OffHand, h.Second) != (npc.Set, npc.Base, npc.Variant, npc.OffHand, npc.Second)
                    && differ.Add(stem))
                    _log?.Information($"PoseLibrary: {stem}: the NPCs hold {npc.Label} (w{npc.Set} b{npc.Base} v{npc.Variant}{(npc.OffHand ? " off" : "")}); the old hand-made pick was {h.Name}{(h.OffHand ? " off" : "")}.");
                return npc;
            }
            if (PropOverrides.TryGetValue(stem, out var named)) return ParseOverride(named);
            var words = Regex.Split(stem, @"[_\d]+").Where(w => w.Length > 0).ToHashSet(StringComparer.Ordinal);
            foreach (var (ws, prop) in AutoPropRules)
                if (ws.Any(words.Contains))
                    return prop.Length > 0 && _propByName.TryGetValue(prop, out var p) ? p : null;
            return null;
        }
        var byTimeline = 0;
        HandProp? Final(string key)
        {
            var p = For(key);
            var t = PropFromTimeline(key, For);
            if (t is { } tp && (p == null || p.Second == null))
            {
                // The game's own command names the hand (and, through the borrowed weapon animation, the model it animates).
                var model = p != null && p.Set == tp.Model.Set ? p : tp.Model;
                var q = model with { OffHand = tp.OffHand, Second = null };
                if (q != p) byTimeline++;
                return q;
            }
            return p;
        }
        var outGroups = groups.Select(g => g with { Items = g.Items.Select(e => Final(e.Key) is { } p ? e with { Prop = p } : e).ToList() }).ToList();
        _log?.Information($"PoseLibrary: {byTimeline} pose props set by the pose's own weapon commands (hand and animated model).");
        if (differ.Count > 0) _log?.Information($"PoseLibrary: {differ.Count} pose props now follow the NPCs instead of the old hand-made pick.");
        return outGroups;
    }
}
